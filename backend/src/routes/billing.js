// Paying for TrainPane after the trial: Stripe Checkout to subscribe, Stripe's customer
// portal to change the card or cancel, and the webhook that keeps each account's
// subscription current. Mounted only when Stripe is configured (STRIPE_* in .env).

const express = require("express");
const User = require("../models/User");
const { entitlement, subscriptionIdOf, syncSubscription } = require("../billing");
const { verifyWebhook } = require("../stripe");

/// Signed-in routes: /api/billing/checkout and /api/billing/portal.
function billingRoutes(deps) {
    const router = express.Router();
    const { stripe: stripeConfig } = deps.config;

    /// Returns `{ url }` of a Checkout page for the $1.99/month subscription.
    router.post("/checkout", async (req, res, next) => {
        try {
            const current = entitlement(req.user, deps.config, deps.now?.() ?? Date.now());
            if (!current.canSubscribe) return res.status(409).json({ message: "Already subscribed" });
            const user = await ensureCustomer(req.user, deps);
            const session = await deps.stripe.createCheckoutSession({
                mode: "subscription",
                customer: user.stripeCustomerId,
                client_reference_id: String(user._id),
                line_items: [{ price: stripeConfig.priceId, quantity: 1 }],
                subscription_data: {
                    metadata: { userId: String(user._id) },
                    billing_mode: { type: "flexible" },
                },
                // Managed Payments: Link (Stripe) is the merchant of record and handles tax,
                // fraud and receipts, so TrainPane can sell outside the US (docs/business.md).
                managed_payments: { enabled: true },
                success_url: withQuery(stripeConfig.returnUrl, "billing=success"),
                cancel_url: withQuery(stripeConfig.returnUrl, "billing=cancelled"),
            });
            res.json({ url: session.url });
        } catch (error) {
            next(error);
        }
    });

    /// Returns `{ url }` of Stripe's customer portal: card, invoices, cancel.
    router.post("/portal", async (req, res, next) => {
        try {
            if (!req.user.stripeCustomerId) return res.status(409).json({ message: "No billing account yet" });
            const session = await deps.stripe.createPortalSession({
                customer: req.user.stripeCustomerId,
                returnUrl: stripeConfig.returnUrl,
            });
            res.json({ url: session.url });
        } catch (error) {
            next(error);
        }
    });

    return router;
}

/// POST /api/stripe/webhook: from Stripe, signed, with the raw body (mounted ahead of the
/// JSON parser). Answers 400 for a bad signature and 500 when syncing fails, so Stripe
/// retries; anything else is 200, including events TrainPane doesn't use.
function stripeWebhook(deps) {
    return [
        express.raw({ type: "application/json", limit: "1mb" }),
        async (req, res) => {
            let event;
            try {
                const nowSeconds = Math.floor((deps.now?.() ?? Date.now()) / 1000);
                event = verifyWebhook(req.body, req.headers["stripe-signature"], deps.config.stripe.webhookSecret, nowSeconds);
            } catch (error) {
                return res.status(400).json({ message: error.message });
            }
            const subscriptionId = subscriptionIdOf(event);
            if (!subscriptionId) return res.json({ received: true });
            try {
                const user = await syncSubscription(deps.stripe, subscriptionId);
                if (!user) console.warn(`Stripe ${event.type} ${event.id}: no account for subscription ${subscriptionId}`);
                res.json({ received: true });
            } catch (error) {
                console.error(`Stripe ${event.type} ${event.id}:`, error);
                res.status(500).json({ message: "Sync failed" });
            }
        },
    ];
}

/// The account's Stripe customer, made on first use. Saved only if the account still has
/// none, so two Checkout clicks at once can't leave it with two.
async function ensureCustomer(user, deps) {
    if (user.stripeCustomerId) return user;
    const customer = await deps.stripe.createCustomer({ userId: String(user._id) });
    const saved = await User.findOneAndUpdate(
        { _id: user._id, stripeCustomerId: null },
        { $set: { stripeCustomerId: customer.id } },
        { new: true }
    );
    return saved || User.findById(user._id);
}

function withQuery(url, query) {
    return `${url}${url.includes("?") ? "&" : "?"}${query}`;
}

module.exports = { billingRoutes, stripeWebhook };
