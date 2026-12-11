// The free trial and the paid subscription: what an account is entitled to, and keeping
// each account's copy of its Stripe subscription current. See docs/platform.md, "Free
// trial and payments".

const User = require("./models/User");

const DAY_MS = 24 * 60 * 60 * 1000;
/// Stripe statuses that still give access. `past_due` keeps it while Stripe retries the
/// card; the account page asks for a new one.
const PAID = new Set(["active", "trialing"]);

/// When the account's free trial ends: set by hand on the account, or `trial.days` after
/// the later of its creation and the trial's launch.
function trialEnd(user, trial) {
    if (user.trialEndsAt) return new Date(user.trialEndsAt);
    const created = new Date(user.createdAt ?? Date.now()).getTime();
    const launched = trial.startsAt ? trial.startsAt.getTime() : 0;
    return new Date(Math.max(created, launched) + trial.days * DAY_MS);
}

/// What the account may do now, worked out on the server so a patched app can't extend
/// it. `status`: `active` (paid, or free: `free` is then true), `past_due` (paid, card
/// failing), `trialing` or `expired`.
function entitlement(user, config, now = Date.now()) {
    const trialEndsAt = trialEnd(user, config.trial);
    if (config.freeAccounts?.has(user.authgearId)) {
        return {
            status: "active",
            free: true,
            trialEndsAt,
            renewsAt: null,
            cancelAtPeriodEnd: false,
            canSubscribe: false,
            canManageBilling: Boolean(config.stripe) && Boolean(user.stripeCustomerId),
        };
    }
    const sub = user.subscription;
    let status;
    if (sub && PAID.has(sub.status)) status = "active";
    else if (sub && sub.status === "past_due") status = "past_due";
    else status = now < trialEndsAt.getTime() ? "trialing" : "expired";
    const paying = status === "active" || status === "past_due";
    return {
        status,
        trialEndsAt,
        renewsAt: paying ? sub.currentPeriodEnd ?? null : null,
        cancelAtPeriodEnd: paying ? Boolean(sub.cancelAtPeriodEnd) : false,
        // Billing is switched on, and the account isn't already paying.
        canSubscribe: Boolean(config.stripe) && !paying,
        // There's a Stripe customer, so the customer portal has something to show.
        canManageBilling: Boolean(config.stripe) && Boolean(user.stripeCustomerId),
    };
}

/// The subscription a webhook event is about, or null for events that don't concern one.
function subscriptionIdOf(event) {
    const object = event.data?.object || {};
    switch (event.type) {
        case "checkout.session.completed":
            return object.mode === "subscription" ? object.subscription : null;
        case "customer.subscription.created":
        case "customer.subscription.updated":
        case "customer.subscription.deleted":
            return object.id;
        case "invoice.paid":
        case "invoice.payment_failed":
            // Where the subscription sits on an invoice depends on the API version.
            return object.parent?.subscription_details?.subscription ?? object.subscription ?? null;
        default:
            return null;
    }
}

const live = (status) => PAID.has(status) || status === "past_due";

/// Re-reads the subscription from Stripe and saves it on its account. Reading it fresh,
/// rather than trusting the event's copy, makes duplicate and out-of-order events
/// harmless. Returns the account, or null when no account has that customer.
async function syncSubscription(stripe, subscriptionId) {
    const sub = await stripe.getSubscription(subscriptionId);
    const customerId = typeof sub.customer === "string" ? sub.customer : sub.customer?.id;
    const user = await User.findOne({ stripeCustomerId: customerId });
    if (!user) return null;
    // Someone who cancelled and subscribed again has two subscriptions: a late event about
    // the old, ended one mustn't replace the one they're paying for.
    const current = user.subscription;
    if (current && current.id !== sub.id && live(current.status) && !live(sub.status)) return user;
    const item = sub.items?.data?.[0];
    user.subscription = {
        id: sub.id,
        status: sub.status,
        priceId: item?.price?.id ?? "",
        // On the item in current API versions, on the subscription in older ones.
        currentPeriodEnd: unixDate(item?.current_period_end ?? sub.current_period_end),
        cancelAtPeriodEnd: Boolean(sub.cancel_at_period_end),
        updatedAt: new Date(),
    };
    return user.save();
}

function unixDate(seconds) {
    return typeof seconds === "number" ? new Date(seconds * 1000) : null;
}

module.exports = { entitlement, trialEnd, subscriptionIdOf, syncSubscription };
