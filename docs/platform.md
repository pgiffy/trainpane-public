# Platform

How the hosted side of TrainPane is set up, and why: the backend, accounts, the Strava API app, the apps' account features, the web portal, and the free trial and payments. What's still to do is in [roadmap.md](roadmap.md); the business side (the LLC, the bank, costs) is in [business.md](business.md).

## Overview

Any athlete can make a TrainPane account, connect their own Strava account and push finished workouts from the Mac or Windows app.

- One Strava API app shared by all users, with a Strava token stored for each user
- Each user signed in through Authgear
- Sign-in inside the apps, and a push-or-trash choice when a workout ends
- A 30-day free trial, then an optional subscription through Stripe that the app asks for but never requires (see [Free trial and payments](#free-trial-and-payments))

The backend can't be dropped. Strava's token exchange needs the `client_secret` and doesn't support PKCE, so the secret can't ship inside a distributed app.

## Backend hosting

**Decision: a dedicated service and a new Strava API app, separate from the personal site (`~/dev/peter-lee-gifford.com`), with the backend and website in this repo as a monorepo alongside the apps.**

Why not the personal site's backend:

- **Shared Strava app.** The personal backend uses Strava app 106608 for my own integrations, including MCP and agent features that its own `docs/strava-verification-and-app-path.md` flags as likely conflicts with Strava API Policy §5.3 (no AI use of Strava data) and §5.16 (no MCP or agent pass-through). If testers connected through that app, Strava revoking it would break every tester.
- **Blast radius.** That backend runs finance sync, agents, social posting and many cron schedulers. A bad deploy there shouldn't take down the product, and testers' tokens shouldn't sit beside my finance data.
- **Separate lifecycles.** The product needs its own domain, uptime, privacy policy, deletion rules and possibly other contributors.

Same stack as the personal site (Node 22, Express, Mongoose, Render), so its TCX encoder, upload flow and Strava OAuth code carried over with little change.

```
apps/macos/      Swift app
apps/windows/    C# app (WPF, WinRT Bluetooth, WebView2)
core/            Rust core
backend/         Node/Express API: auth, Strava OAuth, ingest, upload worker
web/             landing page, privacy policy, terms, account page
docs/
```

Deployed as Render `trainpane-api` (Starter, Oregon) at `https://api.trainpane.com` with MongoDB Atlas M0 (AWS us-west-2), and the static site `trainpane-web` at trainpane.com. Secrets (`client_secret`, the token encryption key) live in Render, never the repo.

## Name

**TrainPane** (decided 2026-10-13): a training window pane, after the transparent overlay that shows metrics over whatever else is on screen. It covers runs as well as rides, which the earlier working names (Kickr Telemetry, Wattpane) didn't. "Kickr" is Wahoo's trademark and "Strava" can't appear in the name.

Everything people read says TrainPane, and the business is TrainPane LLC. Identifiers keep their old form so installs, sign-ins and links keep working: the bundle ID `com.trainpane.Trainpane` (and the Keychain and Windows credential names built from it), the log and settings folders (`~/Library/Logs/Trainpane`, `%APPDATA%\Trainpane`), the download URLs (`Trainpane.dmg`, `Trainpane-Windows-Setup.exe`), the C# namespace and the generated `TrainpaneMethods`, and lowercase `trainpane` in the domain, crate and paths.

trainpane.com was bought on 2026-10-06; a web search then found no existing product called TrainPane.

## Accounts

**Decision: TrainPane accounts through Authgear**, in its own project (`https://trainpane.authgear.cloud`), separate from the personal site's. Users sign in with email and password or with Google (TrainPane's own Google OAuth client). Strava is a connection added to an account, not the login, so an account survives disconnecting Strava and can add other destinations.

- The apps sign in through Authgear's hosted page (authorization code + PKCE) and call the API with Authgear's access token, which the API verifies against Authgear's JWKS. The account is created on first use.
- Uploads: when a workout ends, the app asks whether to push it or trash it. Pushing uploads at once; there is no auto-upload setting or separate approval step (decided 2026-10-10).
- Sessions are Authgear's own. Signing out revokes the refresh token; users can see and end sessions on Authgear's settings page.
- If the app ever ships on the Mac App Store, guideline 4.8 requires Sign in with Apple next to Google. Distribution is direct download for now (decided 2026-10-10).

## Strava API app

A Strava app for the product alone, owned by `admin@trainpane.com` (registered 2026-10-09; Strava allows one API app per account). My personal athlete connects to it like any tester and uses one of the slots. Figures are from the API Policy effective June 1, 2026, confirmed in the API settings on 2026-10-12.

| Item | Note |
| --- | --- |
| Callback domain | `api.trainpane.com` |
| Scopes | `activity:write` (plus `read` for the athlete profile). The backend checks the granted scope, because users can untick it |
| Subscription | Every Standard tier app needs a Strava subscription on the owner's account, from 1 athlete up. It's on `admin@trainpane.com` ($11.99/month) |
| Athlete capacity | 1 by default, 10 self-serve (done 2026-10-10), up to 9,999 after Strava's review, 10,000+ as Extended Access case by case. At the cap, Connect Strava becomes "Join Strava waitlist" (`STRAVA_ATHLETE_CAP`, default 10) |
| Rate limits | Shared by the whole app. Standard-10: 400 requests per 15 min and 4,000 per day. The worker pauses at 90% of the 15-minute limit and 95% of the daily one (`backend/src/rateLimit.js`) |
| Review (over 10) | Screenshots of every place Strava appears and of the Connect button, the privacy policy, and the consent flow. Prep list in [roadmap.md](roadmap.md#strava-review-more-athletes) |
| Brand | Strava's own "Connect with Strava" button, linking to `strava.com/oauth/authorize`. "Powered by Strava" or "Compatible with Strava" wording. The product name and icon can't contain "Strava" or anything like it, or show Strava more prominently than the product |
| §2.3 display | Show a user's Strava data only to that user |
| §5.3 / §5.16 AI and agents | No Strava data in any AI feature, LLM context, MCP server or agent interface |
| §5.8 pricing | Can't charge for functionality gated on Strava. The subscription pays for TrainPane itself (the panels, overlay, ERG and plans), never for the Strava upload; see [Free trial and payments](#free-trial-and-payments) |
| §6.3 / §7.4 deletion | Delete Strava-derived data within 30 days of disconnect or account deletion, and within 48 hours of the athlete deleting the activity on Strava. TrainPane stores only the activity ID, which the webhook clears |

## Backend

Built in `backend/`; see [backend/README.md](../backend/README.md) for setup and the API. The backend holds the Strava secret and every user's Strava tokens; the apps hold only their Authgear session.

- Strava connect with a single-use `state`, a scope check and one TrainPane account per athlete. Tokens sealed with AES-256-GCM, refreshed within 5 minutes of expiry.
- Ingest is idempotent on `workout_id` and queues the upload at once. The worker uploads TCX to `POST /uploads` with `external_id` = `trainpane-<workout_id>` and polls; failures back off up to 5 attempts, and a 429 pauses the worker until the window it hit resets.
- Webhook (subscription 376026): deauthorization drops tokens, deleted activities are forgotten.
- Disconnect Strava and delete account revoke at Strava and delete workouts.
- Also: crash reports, equipment reports and opt-in usage data (each kept 90 days or deleted with the account), the athlete's own webhook push, FTP, and the beta signup list.

## Apps

Both apps (`apps/macos`, `apps/windows`) have the same account features; see the README's "TrainPane account" section.

- Account key: sign in with email or Google; the refresh token goes in the Keychain (Mac) or Windows Credential Manager.
- Connect and disconnect Strava, sign out, delete account behind a confirmation.
- The push popover opens when a workout ends: Push or Trash, then View on Strava once uploaded.
- First-run setup sheet: welcome, safety notice to accept, Bluetooth and pairing, account and Strava, units. Help → Setup & Safety… reopens it.
- Distribution: direct download from trainpane.com. Windows installs and updates through Velopack; the Mac needs Developer ID signing, notarization and Sparkle (see [roadmap.md](roadmap.md)).

## Web portal

The account page at `trainpane.com/account/` (`web/account/`), using the apps' Authgear client with authorization code + PKCE in the browser and the refresh token in sessionStorage. It has Strava connect and disconnect, upload history with View on Strava and Remove, the webhook settings, and delete account. Strava connect returns to the portal when started there (`returnTo: "web"`) and to `trainpane://strava` from the apps. CORS on the signed-in API routes allows `WEB_ORIGINS`.

## Free trial and payments

**Decision (2026-11-22): paying is optional.** After the 30-day trial, the apps ask for a $1.99/month subscription on a screen with **Support** and **Not now**, ask again a week after Not now, and never lock anything. It's called a supporter subscription, not a donation: TrainPane LLC is a for-profit company, so "donation" would suggest a tax-deductible gift, and keeping it a subscription to the software keeps Managed Payments' tax handling as it is. This replaces the 2026-11-11 trial lock.

**Decision (2026-11-03): a 30-day free trial, then a paid subscription through Stripe, paid out to the LLC's Mercury account.** This replaced the plan of a free invite-only beta followed by pricing later. The checklist is in [roadmap.md](roadmap.md#free-trial-and-payments); the Stripe account, tax and bookkeeping side is in [business.md](business.md#payments).

### How the trial works

- **The trial belongs to the account, with a soft one for signed-out use.** The account's trial starts at its creation (`User.createdAt`) and lasts 30 days; the server decides it (`billing.status` turns `expired`). Signed out, the trial runs 30 days from the first launch of a version with the trial (`firstLaunchAt` in the app's settings). That clock lives on the computer, so clearing the app's settings resets it, which only delays the ask.
- **No card to start the trial** (recommended). People sign up with just an account, and subscribe when the trial ends. Asking for a card up front converts better, but it turns the trial into an automatic renewal, which brings in auto-renewal laws (California's among them) that require clear disclosure, a reminder before the first charge and easy online cancellation. Without a card, nobody is charged without acting.
- **After the trial** (decided 2026-11-22), the app covers the panels with a Support TrainPane screen when it's open, not during a workout: **Support** opens the account page, **Not now** closes it, and either way it comes back 7 days later (`supportAskDismissedAt` in the app's settings) until the account subscribes. Everything keeps working, Strava upload included, so §5.8 isn't touched. Signed out, the ask appears too, and the account page handles sign-in.
- **No offline check.** With nothing locked there's nothing to enforce, so the 7-day offline grace and the "can't check your subscription" lock were removed (2026-11-22). The app remembers the API's last `billing.status` only to know whether to ask.
- **No beta testers to carry over** (none were active on 2026-11-03), so new accounts get 30 days from their creation, and accounts made before the trial ships get 30 days from the day it ships (their `createdAt` is weeks old). The owner's own account, and any given away, is listed in `FREE_ACCOUNTS` in Render (Authgear user IDs, comma-separated): `billing` then says `active` with `free: true`, and nothing is ever charged (2026-11-11).

### Stripe

Stripe takes the payments and pays out to Mercury (any US business checking account works as a payout account; Mercury also connects to Stripe directly for bookkeeping). Stripe fees, as of my information (check stripe.com/pricing): 2.9% + 30¢ per US card charge, plus 0.7% for Billing (subscriptions), plus Managed Payments' own fee (about 3.5%). Sold worldwide through Managed Payments, which works out and remits tax ([business.md](business.md#sales-tax-and-vat)). The plan was checked against Stripe's implementation planner on 2026-11-06, which agreed on hosted Checkout, a flat price, the Customer Portal and Smart Retries.

- **Checkout**: Stripe's hosted Checkout page for subscribing, opened in the browser from the app or the web portal. No card details ever touch TrainPane.
- **Customer Portal**: Stripe's hosted page for changing card, cancelling and seeing invoices, linked from the app and the account page.
- **$1.99/month, monthly only** (decided 2026-11-11; was $2.99 from 2026-11-03), in any country Managed Payments sells to; Adaptive Pricing shows it in the buyer's currency. About 44¢ of each $1.99 goes to Stripe fees, leaving about $1.55 ([business.md](business.md#what-199-a-month-brings-in)).
- **Managed Payments** (decided 2026-11-11, replacing the 2026-11-06 decision to be the seller): every Checkout session turns it on, so Link (Stripe) is the merchant of record. Stripe works out, collects and remits sales tax and VAT, screens for fraud, handles disputes, and sends receipts and subscription emails from Link; buyers see "Sold through Link" and `LINK.COM* TRAINPANE` on their statement, and can manage the subscription at link.com as well as in the Customer Portal. Link support may refund within 60 days, and may refund without asking if TrainPane doesn't answer an escalation to `support@trainpane.com` within 48 hours.
- **Stripe objects**: product TrainPane with tax code `txcd_10103100` (SaaS, electronic download, personal use) and the $1.99 monthly price, lookup key `trainpane_monthly`. Classic Customer objects, one per account, made at the first Checkout. New subscriptions use flexible billing mode.

### What was built (backend, 2026-11-06)

The backend part is in `backend/src/billing.js`, `stripe.js` and `routes/billing.js`; the endpoints are in [backend/README.md](../backend/README.md). Billing lives on the account page, and the apps only link to it (decided 2026-11-06); the site copy is still to do.


| Piece | Change |
| --- | --- |
| `User` model | `trialEndsAt` (`createdAt` + 30 days, stored so it can be extended by hand), `stripeCustomerId`, `subscription: { id, status, priceId, currentPeriodEnd, cancelAtPeriodEnd }` |
| `GET /api/me` | Adds `billing: { status: trialing \| active \| past_due \| expired, trialEndsAt, renewsAt, cancelAtPeriodEnd, canSubscribe, canManageBilling }`, worked out on the server. `TRIAL_STARTS_AT` gives accounts from before launch their 30 days from launch |
| `POST /api/billing/checkout` | Creates a Checkout session for the signed-in user (making the Stripe customer if needed) and returns its URL |
| `POST /api/billing/portal` | Returns a Customer Portal URL |
| `POST /api/stripe/webhook` | Verifies Stripe's signature over the raw body, then on `checkout.session.completed`, `customer.subscription.created`/`updated`/`deleted`, `invoice.paid` and `invoice.payment_failed` re-reads the subscription from Stripe and saves it. Reading it fresh makes duplicate and out-of-order events harmless, so there's no event-ID log; a late event about an old, ended subscription never replaces a live one |
| Delete account | Deletes the Stripe customer first, which cancels the subscription at once; a Stripe failure stops the deletion |
| Apps | A **Subscription ↗** key in the signed-in Account popover opens trainpane.com/account (decided 2026-11-06: no billing screens in the apps). After the trial, the weekly Support TrainPane ask (2026-11-22; it replaced the 2026-11-11 lock) |
| Web portal | A Subscription section on the account page: the trial's days left or the subscription's renewal, Subscribe (Checkout) and Manage billing (Customer Portal), and messages when Stripe sends the athlete back |
| Site and legal | Pricing on the home page; terms for subscriptions, renewal, cancellation and refunds; Stripe added to the privacy policy as a processor |
