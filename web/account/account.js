// The account page. Signs in with Authgear's browser client (authorization code + PKCE,
// no secret), then calls the TrainPane API with the access token, as the app does.
// The refresh token lives in sessionStorage: it survives the trip to Strava and back in
// this tab, and is gone when the tab closes.

const AUTHGEAR = "https://trainpane.authgear.cloud";
// The app's Authgear client, with this page's address added to its redirect URIs. Both are
// public PKCE clients. If Authgear ever refuses a browser token request for it, give the
// page its own Single Page Application client and put that ID here.
const CLIENT_ID = "8aeae66fb1d40eb3";
const LOCAL = ["localhost", "127.0.0.1"].includes(location.hostname);
const API = LOCAL ? "http://localhost:4000" : "https://api.trainpane.com";
const REDIRECT = `${location.origin}/account/`;

const $ = (id) => document.getElementById(id);
const store = {
    get: (key) => { try { return sessionStorage.getItem(key); } catch { return null; } },
    set: (key, value) => { try { sessionStorage.setItem(key, value); } catch { /* private mode */ } },
    remove: (key) => { try { sessionStorage.removeItem(key); } catch { /* private mode */ } },
};

let accessToken = null;
let accessExpiry = 0;

function notice(message, kind = "") {
    $("notice").textContent = message;
    $("notice").className = `form-status ${kind}`;
}

// MARK: PKCE sign-in

function randomURLSafe(bytes) {
    const buffer = crypto.getRandomValues(new Uint8Array(bytes));
    return btoa(String.fromCharCode(...buffer)).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

async function challengeFor(verifier) {
    const digest = await crypto.subtle.digest("SHA-256", new TextEncoder().encode(verifier));
    return btoa(String.fromCharCode(...new Uint8Array(digest))).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

async function signIn() {
    const verifier = randomURLSafe(32);
    const state = randomURLSafe(16);
    store.set("pkce_verifier", verifier);
    store.set("pkce_state", state);
    const params = new URLSearchParams({
        client_id: CLIENT_ID,
        redirect_uri: REDIRECT,
        response_type: "code",
        scope: "openid offline_access",
        code_challenge: await challengeFor(verifier),
        code_challenge_method: "S256",
        state,
    });
    location.assign(`${AUTHGEAR}/oauth2/authorize?${params}`);
}

async function tokenRequest(fields) {
    const response = await fetch(`${AUTHGEAR}/oauth2/token`, {
        method: "POST",
        headers: { "Content-Type": "application/x-www-form-urlencoded" },
        body: new URLSearchParams({ client_id: CLIENT_ID, ...fields }),
    });
    if (!response.ok) throw new Error("Authgear refused the sign-in");
    const tokens = await response.json();
    accessToken = tokens.access_token;
    accessExpiry = Date.now() + (tokens.expires_in - 60) * 1000;
    if (tokens.refresh_token) store.set("refresh_token", tokens.refresh_token);
    if (tokens.id_token) store.set("email", claim(tokens.id_token, "email") || "");
}

/// Reads a claim from a JWT for display only; the API verifies tokens itself.
function claim(jwt, name) {
    try {
        const payload = jwt.split(".")[1].replace(/-/g, "+").replace(/_/g, "/");
        return JSON.parse(atob(payload))[name];
    } catch {
        return null;
    }
}

/// Finishes a sign-in redirect, if this page load is one.
async function completeSignIn(query) {
    const code = query.get("code");
    if (!code) return;
    const expected = store.get("pkce_state");
    const verifier = store.get("pkce_verifier");
    store.remove("pkce_state");
    store.remove("pkce_verifier");
    if (!expected || query.get("state") !== expected || !verifier) throw new Error("The sign-in link expired; sign in again");
    await tokenRequest({ grant_type: "authorization_code", code, redirect_uri: REDIRECT, code_verifier: verifier });
}

async function validAccessToken() {
    if (accessToken && Date.now() < accessExpiry) return accessToken;
    const refresh = store.get("refresh_token");
    if (!refresh) throw Object.assign(new Error("Sign in"), { signedOut: true });
    try {
        await tokenRequest({ grant_type: "refresh_token", refresh_token: refresh });
    } catch {
        signOutLocally();
        throw Object.assign(new Error("Your sign-in expired; sign in again"), { signedOut: true });
    }
    return accessToken;
}

function signOutLocally() {
    accessToken = null;
    accessExpiry = 0;
    store.remove("refresh_token");
    store.remove("email");
}

async function signOut() {
    const refresh = store.get("refresh_token");
    signOutLocally();
    if (refresh) {
        // Best effort: ends this browser's Authgear session for this client.
        fetch(`${AUTHGEAR}/oauth2/revoke`, {
            method: "POST",
            headers: { "Content-Type": "application/x-www-form-urlencoded" },
            body: new URLSearchParams({ token: refresh, client_id: CLIENT_ID }),
        }).catch(() => {});
    }
    render(null);
    notice("Signed out.");
}

// MARK: API

async function api(method, path, body) {
    const response = await fetch(`${API}/${path}`, {
        method,
        headers: {
            Authorization: `Bearer ${await validAccessToken()}`,
            ...(body ? { "Content-Type": "application/json" } : {}),
        },
        body: body ? JSON.stringify(body) : undefined,
    });
    if (response.status === 204) return null;
    const data = await response.json().catch(() => ({}));
    if (!response.ok) throw new Error(data.message || `TrainPane answered ${response.status}`);
    return data;
}

// MARK: Page

const STRAVA_OUTCOMES = {
    connected: ["Strava connected.", "ok"],
    denied: ["Strava access was declined.", "error"],
    missing_scope: ["Allow \"Upload your activities\" on Strava's page to connect.", "error"],
    athlete_in_use: ["That Strava account is linked to another TrainPane account.", "error"],
    expired: ["The Strava page timed out. Try again.", "error"],
    error: ["Strava couldn't be connected. Try again.", "error"],
};

const STATUS_LABELS = {
    approved: "Waiting to upload",
    processing: "Uploading",
    complete: "On Strava",
    failed: "Failed",
    skipped: "Not sent to Strava",
};

// Coming back from Stripe's Checkout page.
const BILLING_OUTCOMES = {
    success: ["Thanks for supporting TrainPane.", "ok"],
    cancelled: ["Checkout was cancelled; nothing was charged.", ""],
};

const DAY_MS = 24 * 60 * 60 * 1000;
const day = (iso) => new Date(iso).toLocaleDateString(undefined, { month: "short", day: "numeric", year: "numeric" });

/// One line for the account's trial or subscription (`user.billing`, from the API).
function billingStatus(billing) {
    switch (billing.status) {
        case "active":
            if (billing.free) return "Free account · nothing to pay";
            if (!billing.renewsAt) return "Subscribed";
            return billing.cancelAtPeriodEnd ? `Subscribed · ends ${day(billing.renewsAt)}` : `Subscribed · renews ${day(billing.renewsAt)}`;
        case "past_due":
            return "Payment failed · update your card under Manage billing";
        case "trialing": {
            const days = Math.max(1, Math.ceil((new Date(billing.trialEndsAt) - Date.now()) / DAY_MS));
            return `Free trial · ${days} ${days === 1 ? "day" : "days"} left (ends ${day(billing.trialEndsAt)})`;
        }
        default:
            return "Free plan · subscribing is optional";
    }
}

const WEBHOOK_LABELS = {
    pending: "webhook sending",
    delivered: "webhook delivered",
    failed: "webhook failed",
};

function render(user, jobs = []) {
    $("signed-out").hidden = Boolean(user);
    $("signed-in").hidden = !user;
    if (!user) return;

    $("email").textContent = store.get("email") || "Signed in";
    // Hidden against an API without billing.
    const { billing } = user;
    $("billing").hidden = !billing;
    if (billing) {
        $("billing-status").textContent = billingStatus(billing);
        $("billing-subscribe").hidden = !billing.canSubscribe;
        $("billing-manage").hidden = !billing.canManageBilling;
    }
    const { strava } = user;
    $("strava-status").textContent = strava.connected
        ? `Connected · ${strava.athleteName || "athlete " + strava.athleteId}`
        : strava.waitlisted ? "Not connected · you're on the waitlist"
        : strava.full ? "Not connected · every beta spot is taken"
        : "Not connected";
    const form = $("webhook-form");
    const webhook = user.webhook || { configured: false };
    // Fill the form from the saved webhook, unless the athlete is mid-edit.
    if (!form.contains(document.activeElement)) {
        form.url.value = webhook.url || "";
        form.username.value = webhook.username || "";
        form.password.value = "";
        form.password.placeholder = webhook.hasPassword ? "Saved (leave blank to keep)" : "";
    }
    $("webhook-test").hidden = !webhook.configured;
    $("webhook-remove").hidden = !webhook.configured;
    // While every athlete spot Strava allows is taken, Connect becomes a waitlist.
    $("strava-connect").hidden = strava.connected || strava.full || strava.waitlisted;
    $("strava-waitlist").hidden = strava.connected || !strava.full || strava.waitlisted;
    $("strava-disconnect").hidden = !user.strava.connected;

    const body = $("uploads").querySelector("tbody");
    body.replaceChildren();
    $("uploads").hidden = jobs.length === 0;
    $("uploads-empty").hidden = jobs.length > 0;
    for (const job of jobs) {
        const row = document.createElement("tr");
        const name = document.createElement("td");
        name.textContent = `${job.name} · ${job.sportType}`;
        const date = document.createElement("td");
        date.textContent = (job.startDateLocal || "").replace("T", " ").slice(0, 16);
        const status = document.createElement("td");
        status.textContent = [STATUS_LABELS[job.status] || job.status, WEBHOOK_LABELS[job.webhookStatus]].filter(Boolean).join(" · ");
        const problems = [job.status === "failed" && job.error, job.webhookStatus === "failed" && job.webhookError].filter(Boolean);
        if (problems.length) status.title = problems.join("\n");
        const actions = document.createElement("td");
        if (job.stravaActivityUrl) {
            const link = document.createElement("a");
            link.href = job.stravaActivityUrl;
            // Strava's brand guidelines: links back read "View on Strava".
            link.textContent = "View on Strava";
            link.className = "strava-link";
            link.rel = "noopener";
            actions.append(link);
        }
        if (["complete", "failed", "skipped"].includes(job.status) && job.webhookStatus !== "pending") {
            const remove = document.createElement("button");
            remove.type = "button";
            remove.className = "link-button";
            remove.textContent = "Remove";
            remove.title = "Remove from TrainPane. Anything on Strava stays there.";
            remove.addEventListener("click", () => run(async () => {
                await api("DELETE", `api/workouts/${job.id}`);
                return "Removed from TrainPane.";
            }));
            actions.append(remove);
        }
        row.append(name, date, status, actions);
        body.append(row);
    }
}

async function load() {
    const [{ user }, { jobs }] = await Promise.all([api("GET", "api/me"), api("GET", "api/workouts")]);
    render(user, jobs);
}

/// Runs an action, shows its outcome, and reloads the account.
async function run(action) {
    try {
        const message = await action();
        await load();
        if (message) notice(message, "ok");
    } catch (error) {
        if (error.signedOut) render(null);
        notice(error.message, "error");
    }
}

$("sign-in").addEventListener("click", () => signIn().catch((error) => notice(error.message, "error")));
$("sign-out").addEventListener("click", signOut);
$("login-settings").href = `${AUTHGEAR}/settings`;
$("strava-connect").addEventListener("click", () => run(async () => {
    const { url } = await api("POST", "api/strava/connect", { returnTo: "web" });
    location.assign(url);
    return null;
}));
$("webhook-form").addEventListener("submit", (event) => {
    event.preventDefault();
    const form = event.target;
    const body = { url: form.url.value.trim(), username: form.username.value.trim() };
    // A blank password keeps the saved one.
    if (form.password.value) body.password = form.password.value;
    run(async () => {
        await api("PUT", "api/me/webhook", body);
        form.password.value = "";
        return "Webhook saved. Workouts you push from now on are sent to it.";
    });
});
$("webhook-test").addEventListener("click", () => run(async () => {
    await api("POST", "api/me/webhook/test");
    return "Test sent. Your webhook answered OK.";
}));
$("webhook-remove").addEventListener("click", () => run(async () => {
    await api("DELETE", "api/me/webhook");
    return "Webhook removed.";
}));
// Both open a Stripe page in this tab, which sends the athlete back here afterwards.
$("billing-subscribe").addEventListener("click", () => run(async () => {
    const { url } = await api("POST", "api/billing/checkout");
    location.assign(url);
    return null;
}));
$("billing-manage").addEventListener("click", () => run(async () => {
    const { url } = await api("POST", "api/billing/portal");
    location.assign(url);
    return null;
}));
$("strava-waitlist").addEventListener("click", () => run(async () => {
    await api("POST", "api/strava/waitlist", { email: store.get("email") || "" });
    return "You're on the Strava waitlist. We'll email you when a spot opens.";
}));
$("strava-disconnect").addEventListener("click", () => run(async () => {
    await api("DELETE", "api/strava");
    return "Strava disconnected.";
}));
$("delete-account").addEventListener("click", async () => {
    if (!window.confirm("Delete your TrainPane account? This disconnects Strava and deletes every workout TrainPane holds. It can't be undone.")) return;
    try {
        await api("DELETE", "api/me");
        signOutLocally();
        render(null);
        notice("Your TrainPane account is deleted. To remove your login too, sign in under Login settings and delete it there.", "ok");
    } catch (error) {
        notice(error.message, "error");
    }
});

(async () => {
    const query = new URLSearchParams(location.search);
    const outcome = STRAVA_OUTCOMES[query.get("status")] || BILLING_OUTCOMES[query.get("billing")];
    const subscribed = query.get("billing") === "success";
    try {
        await completeSignIn(query);
    } catch (error) {
        notice(error.message, "error");
    }
    // Keep the address bar clean of codes and statuses.
    if (query.toString()) history.replaceState(null, "", REDIRECT);
    if (!store.get("refresh_token") && !accessToken) {
        render(null);
        return;
    }
    try {
        await load();
        if (outcome) notice(...outcome);
        // Stripe's webhook can land a moment after Checkout sends the athlete back: look
        // again a few times so the page shows the subscription.
        for (let tries = 0; subscribed && tries < 5 && !$("billing-subscribe").hidden; tries++) {
            await new Promise((resolve) => setTimeout(resolve, 2000));
            await load();
        }
    } catch (error) {
        if (error.signedOut) render(null);
        notice(error.message, "error");
    }
})();
