// The athlete's own webhook: each pushed workout is POSTed as JSON to a URL they choose,
// with HTTP Basic auth if they give a username and password. Strava is one destination;
// this is the other, for a personal site, a home server or an automation service.
//
// The API makes these requests from its own network, so the URL must never reach
// anything private: HTTPS only, no IP literals or names that resolve to loopback,
// private, link-local or other reserved addresses (checked when it's saved and again at
// every delivery, since DNS can change), and no redirects.

const dns = require("dns").promises;
const net = require("net");
const { buildTcx } = require("./tcx");
const { jobView } = require("./views");

const TIMEOUT_MS = 10_000;
const MAX_URL_LENGTH = 2048;

class WebhookError extends Error {}

/// True for addresses the API must never call: loopback, private, link-local, CGNAT,
/// multicast, unspecified and documentation ranges, for IPv4 and IPv6.
function isPrivateAddress(address) {
    if (net.isIPv4(address)) {
        const [a, b] = address.split(".").map(Number);
        return a === 0 || a === 10 || a === 127 || a >= 224
            || (a === 100 && b >= 64 && b <= 127)
            || (a === 169 && b === 254)
            || (a === 172 && b >= 16 && b <= 31)
            || (a === 192 && b === 168)
            || (a === 192 && b === 0)
            || (a === 198 && (b === 18 || b === 19));
    }
    if (net.isIPv6(address)) {
        const lower = address.toLowerCase();
        const mapped = lower.match(/^::ffff:(\d+\.\d+\.\d+\.\d+)$/);
        if (mapped) return isPrivateAddress(mapped[1]);
        return lower === "::" || lower === "::1"
            || /^f[cd]/.test(lower)              // unique local fc00::/7
            || /^fe[89ab]/.test(lower)           // link-local fe80::/10
            || /^ff/.test(lower)                 // multicast
            || lower.startsWith("2001:db8");     // documentation
    }
    return true;
}

/// The URL's own problems, or null. Doesn't look the host up; `assertPublicHost` does.
function invalidUrlReason(value) {
    if (typeof value !== "string" || !value.trim() || value.length > MAX_URL_LENGTH) return "Enter the webhook's URL";
    let url;
    try {
        url = new URL(value.trim());
    } catch {
        return "That isn't a valid URL";
    }
    if (url.protocol !== "https:") return "The webhook must use https://";
    if (url.username || url.password) return "Put the username and password in their own fields, not in the URL";
    const host = url.hostname.replace(/^\[|\]$/g, "");
    if (host === "localhost" || host.endsWith(".localhost") || host.endsWith(".local") || host.endsWith(".internal")) {
        return "The webhook must be reachable on the public internet";
    }
    if (net.isIP(host) && isPrivateAddress(host)) return "The webhook must be reachable on the public internet";
    return null;
}

/// Throws unless every address the host resolves to is public.
async function assertPublicHost(hostname, resolve = (host) => dns.lookup(host, { all: true, verbatim: true })) {
    const host = hostname.replace(/^\[|\]$/g, "");
    const addresses = net.isIP(host) ? [{ address: host }] : await resolve(host).catch(() => {
        throw new WebhookError(`Couldn't find ${host}`);
    });
    if (!addresses.length || addresses.some(({ address }) => isPrivateAddress(address))) {
        throw new WebhookError("The webhook must be reachable on the public internet");
    }
}

/// What the webhook receives for a workout.
function payloadFor(job, { test = false } = {}) {
    const { id, ...workout } = jobView(job);
    return {
        event: test ? "test" : "workout.pushed",
        sent_at: new Date().toISOString(),
        workout: {
            id,
            ...workout,
            startDateUtc: job.start_date_utc,
            description: job.description || "",
            trainer: job.trainer !== false,
            source: job.source || "",
            samples: job.samples || [],
        },
        tcx: buildTcx(job),
    };
}

/// POSTs `payload` to the user's webhook. Throws a WebhookError with a message for the
/// athlete when the destination refuses it or can't be reached.
async function deliver(webhook, payload, deps) {
    const reason = invalidUrlReason(webhook.url);
    if (reason) throw new WebhookError(reason);
    const url = new URL(webhook.url);
    await assertPublicHost(url.hostname, deps.resolveHost);

    const headers = { "Content-Type": "application/json", "User-Agent": "TrainPane-Webhook/1" };
    if (webhook.username || webhook.password) {
        const password = webhook.password ? deps.sealer.open(webhook.password) : "";
        headers.Authorization = `Basic ${Buffer.from(`${webhook.username || ""}:${password}`).toString("base64")}`;
    }
    let response;
    try {
        response = await (deps.webhookFetch || fetch)(url.toString(), {
            method: "POST",
            headers,
            body: JSON.stringify(payload),
            redirect: "manual",
            signal: AbortSignal.timeout(TIMEOUT_MS),
        });
    } catch (error) {
        throw new WebhookError(error.name === "TimeoutError" ? "The webhook didn't answer within 10 seconds" : `Couldn't reach the webhook: ${error.message}`);
    }
    if (response.status >= 300 && response.status < 400) throw new WebhookError(`The webhook redirected (${response.status}); use the final URL`);
    if (response.status === 401 || response.status === 403) throw new WebhookError(`The webhook refused the username or password (${response.status})`);
    if (!response.ok) throw new WebhookError(`The webhook answered ${response.status}`);
}

module.exports = { deliver, payloadFor, invalidUrlReason, assertPublicHost, isPrivateAddress, WebhookError };
