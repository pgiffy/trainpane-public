# Roadmap

What's left before TrainPane opens to the public, in order, and what's done. Decisions and how things work are in [platform.md](platform.md); the LLC, bank and costs are in [business.md](business.md); where to find users is in [marketing.md](marketing.md).

**Where things stand (2026-11-03):** both apps are released (0.4.6) and download from trainpane.com, the backend and Strava connection work for up to 10 athletes, and TrainPane LLC has its EIN and a Mercury account. **The plan changed on 2026-11-03** from a free invite-only beta to a 30-day free trial and a paid subscription, which adds two tracks below: Strava's review for more athletes, and payments.

**Where things stand (2026-11-12):** 0.4.17 is out with the free trial, the $1.99 subscription (Stripe Managed Payments, live since 2026-11-11) and the trial lock in both apps. What's left before calling it ready for release is signing: Apple (D-U-N-S 150069018 issued; enrollment waits on a transfer to the company account) and Windows (Azure validation of TrainPane LLC, submitted 2026-11-07). Strava's review waits for 10 connected athletes and doesn't block release.

## Now: business setup

Steps and details in [business.md](business.md).

- [ ] Wait for the D-U-N-S number (requested 2026-11-02; D&B's documents sent by 2026-11-07, case #11228780; expect it a few business days after, then up to 2 more before Apple sees it)
- [x] Sign a single-member operating agreement (noted 2026-11-06)
- [x] Record the startup expenses: a capital contribution (2026-11-07); the receipt amounts still go in the table in [business.md](business.md#paid-personally-before-the-llc)
- [x] Move the bills to the Mercury card: Render, Strava, Google Workspace, Bluehost (2026-11-07)
- [x] Put the LLC on the Strava app's owner details: app name, website, description and icon, and the admin@trainpane.com profile (2026-11-07)
- [x] Start Azure Artifact Signing (formerly Trusted Signing) for Windows (2026-11-07): pay-as-you-go subscription, Basic signing account `trainpane`, organization identity validation for TrainPane LLC submitted (1–20 business days; confirm the email to admin@trainpane.com within 7 days)
- [x] Validation passed (2026-11-25, identity validation `be8ffdae-353a-4b00-bc4a-f9435013bb93`): Public Trust certificate profile `trainpane-public` (CN=TrainPane LLC, Kalispell, Montana; Azure reissues the short-lived certificate itself), app registration `trainpane-github-signing` with a federated credential for the GitHub environment `release` and the **Artifact Signing Certificate Profile Signer** role on the profile; secrets `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`

## Before launch: signed apps and testing

- [ ] Apple Developer Program ($99/year), enrolled as TrainPane LLC with the D-U-N-S number, then Developer ID signing and notarization in the release pipeline. Waiting (2026-11-12) on a transfer into the Mercury account to pay the $99 with the company card. D-U-N-S 150069018; `admin@trainpane.com` already has an Apple ID (reset its password, or use another trainpane.com address); business phone (406) 602-5443 in the form, a real cell as the two-factor number
- [ ] Sparkle auto-update on the Mac, with the appcast on trainpane.com, once builds are signed
- [x] Windows code signing in the release pipeline (2026-11-25): vpk signs Setup.exe and every .exe in the package (TrainPane.exe, its stub, Squirrel.exe the updater) through Artifact Signing, and the release fails if any isn't signed by TrainPane LLC; first signed release 0.4.26. The GitHub OIDC subject uses the ID form (repo:pgiffy@31419317/trainpane@1357339091:environment:release), so the app registration has a federated credential for it beside the name form. SmartScreen reputation still builds up over the first downloads
- [ ] Test the Windows app on real hardware: trainer and ERG, treadmill, heart-rate strap, footpod, Zwift Ride; overlay click-through, including over a full-screen video; the Web page and Landscape panels following their panels; sign-in with email and with Google (Google may refuse the in-app browser)
- [ ] Check a Windows update from one release to the next: with an older version installed, open and quit TrainPane after the next release, confirm the new version launches, and that uninstall leaves `%LOCALAPPDATA%\TrainPane\Logs`
- [x] A device is listed as confirmed by riders after ✓ reports from 2 different riders, with no open ✕ pattern (decided 2026-11-12; [hardware-and-usage-data.md](hardware-and-usage-data.md))

## Strava review: more athletes

New since the trial decision: a public trial will pass 10 connected athletes quickly, so apply for Strava's review instead of waiting (the 2026-10-13 decision was to apply only if needed). Review can take weeks, so submit as early as the prep allows; until it's approved, the waitlist (`stravaWaitlist` on the user) holds everyone past the cap, and the trial still works without Strava. The rules are in [platform.md](platform.md#strava-api-app).

Prep:

- [x] **Owner details** (2026-11-07): the Strava app names TrainPane LLC, with trainpane.com, `support@trainpane.com`, the privacy policy and terms URLs, and an up-to-date description and icon
- [x] **Brand check** (2026-11-07, results in [strava-review.md](strava-review.md#brand-check)): "Open on Strava" is now "View on Strava" everywhere. Was: on every screen that mentions Strava: Strava's own "Connect with Strava" button asset, unmodified; "Powered by Strava" or "Compatible with Strava" where Strava appears; nothing with "Strava" in TrainPane's name or icon. Check the link-back wording against Strava's current brand guidelines (they may want "View on Strava" where the apps and portal say "Open on Strava")
- [x] **Use Strava's own Connect with Strava button** in both apps and on the account page, in place of TrainPane's own keys (2026-11-07)
- [x] **Screenshots** (2026-11-12, Mac and web; Windows skipped; list in [strava-review.md](strava-review.md#screenshots)) of every place Strava appears, Mac and Windows: the setup sheet's Strava step, the account key (connect, connected, disconnect, waitlist), the push popover before and after upload with its Strava link; the web account page (connect, upload history); the landing page and `/start/` guide where they mention Strava; and Strava's own authorize screen as users see it
- [x] **Consent flow** written up: Connect → Strava's authorize page with the requested scopes → back to the app or portal; the scope check; disconnect; the deauthorization webhook — written up in [strava-review.md](strava-review.md) (2026-11-07)
- [x] **Data and deletion**: the privacy policy is current (including the trial and Stripe); TrainPane stores only the Strava activity ID and the athlete's name and tokens; deletion within 30 days of disconnect or account deletion and within 48 hours of an activity deleted on Strava. Confirm the 48-hour path with the webhook's handling, and close the open §6.3 check — done 2026-11-07: disconnect and deauthorization now also clear the activity and upload IDs on the athlete's workouts; written up in [strava-review.md](strava-review.md)
- [x] **Pricing statement** for §5.8: the subscription pays for TrainPane's own features (panels, overlay, ERG, plans); Strava upload is never a paid add-on. Write this into the application and the pricing page — written 2026-11-07, in [strava-review.md](strava-review.md) and on the drafted pricing section
- [x] **AI statement** for §5.3 / §5.16: TrainPane sends no Strava data to any AI feature, LLM, MCP server or agent — written 2026-11-07, in [strava-review.md](strava-review.md)
- [x] **Capacity and rate limits**: ask for a specific number of athletes for the first year (for example 500), with the estimate behind it. Each push costs a handful of requests (upload, a few polls, an occasional token refresh; my estimate, to check against the worker's logs), and the worker already backs off short of the 15-minute and daily limits — 500 athletes, estimate in [strava-review.md](strava-review.md) (2026-11-07); check requests per push against the worker's logs; checked against the worker's code 2026-11-12 (one upload, status checks every 3 s, an occasional token refresh: about 4–6 for a typical push), kept as written
- [ ] Submit the review once 10 athletes are connected: Strava's Developer Program form (https://share.hsforms.com/1VXSwPUYqSH6IxK0y51FjHwcnkd8) won't take an app below its 10-athlete limit (found 2026-11-12). Everything else is ready: answers in [strava-review.md](strava-review.md), support site https://trainpane.com/start/, the 12 screenshots (retake any whose screen has changed by then). Reviews reportedly take a week to months, so submit the day the 10th athlete connects
- [ ] Once approved: raise `STRAVA_ATHLETE_CAP` in Render and email the waitlist in order (`db.users.find({ stravaWaitlist: { $ne: null } }).sort({ "stravaWaitlist.requestedAt": 1 })`)

## Free trial and payments

Design in [platform.md](platform.md#free-trial-and-payments); Stripe account, tax and payouts in [business.md](business.md#payments).

Decide:

- [x] The price: $1.99/month, monthly only (2026-11-11; was $2.99, decided 2026-11-03)
- [x] Stripe's Managed Payments as merchant of record, sold worldwide (2026-11-11; replaces US only from 2026-11-03 and TrainPane LLC as the seller from 2026-11-06)

Set up:

- [x] Stripe account as TrainPane LLC with the EIN, paying out to Mercury, two-factor on, statement descriptor `TRAINPANE` (2026-11-11)
- [x] The live product and monthly price, `trainpane_monthly` (2026-11-11)
- [x] Sandbox product and $1.99 price, tax code set (2026-11-06; price replaced 2026-11-11)
- [x] Stripe Tax threshold monitoring on, with the head office address (2026-11-11)
- [x] Managed Payments on in the Dashboard (Settings → Managed Payments; Stripe reviews eligibility), the support email current in business details (Link escalates to it), and the terms and privacy links in Checkout settings. Checkout turns it on per session (2026-11-11); blocking non-US cards is no longer needed
- [x] Customer Portal settings: cancel at period end, card updates, invoice history; Smart Retries, failed-payment emails and automatic card updates; invoice branding (2026-11-11)

Build:

- [x] Backend: the trial and the Stripe customer and subscription on `User`; `billing` on `GET /api/me`; `POST /api/billing/checkout` and `/portal`; the signed Stripe webhook; delete account cancels the subscription (2026-11-06, in test mode)
- [x] Render: `STRIPE_SECRET_KEY`, `STRIPE_WEBHOOK_SECRET`, `STRIPE_PRICE_ID` and `TRIAL_STARTS_AT` (2026-11-11), and the webhook destination for `api.trainpane.com/api/stripe/webhook`; billing live 2026-11-11
- [x] Both apps: a Subscription key in the Account popover that opens the account page; no billing screens in the apps (2026-11-06)
- [x] Both apps: act on an expired trial (2026-11-11): the panels give way to a lock screen (Sign in, Subscribe on the account page, Check again) when the account's trial or subscription has lapsed, when signed out for more than 30 days since the first launch, or after 7 days without reaching the API; never mid-workout; checked hourly and when the app comes to the front
- [x] Paying made optional (2026-11-22): the lock becomes a Support TrainPane ask (Support, Not now) that comes back weekly until the account subscribes; the offline lock and the sign-in requirement are gone; site, account page, setup guide and terms say so
- [x] Web portal: trial status, Subscribe and Manage billing on the account page (2026-11-06)
- [x] Site, drafted 2026-11-07 and live 2026-11-11 with billing: a Pricing section on the home page in place of the beta signup form ("Start your free trial" leads to the downloads), the `/start/` guide as a setup guide with the trial, and the nav links
- [x] Test end to end in Stripe's test mode (2026-11-11, the real API against the sandbox with a test clock): a trial running out, subscribing through Managed Payments Checkout, renewal, a failed payment (`past_due`, still open), cancelling, deleting the account (its Stripe customer too)

Legal, before anyone is charged:

- [x] Rewrite the terms' beta section for the trial and subscription: what's charged and when, renewal, cancelling online, refunds (drafted 2026-11-07 in `web/terms/`, effective 2026-11-11)
- [x] Add Stripe to the privacy policy as a payment processor, with the trial and subscription data (drafted 2026-11-07 in `web/privacy/`)
- No lawyer review: the drafted terms and privacy policy go live as written, effective at launch (decided 2026-11-07, replacing the 2026-10-13 plan to have them reviewed before charging)

## After launch

- [ ] Direct sync to intervals.icu, once users ask for it (deferred 2026-10-13). To register: email david@intervals.icu with the app name, description, website (`https://trainpane.com`), a square logo URL (`https://trainpane.com/icon.png`), the privacy policy URL, the redirect URI (`https://api.trainpane.com/api/intervals/callback`) and your intervals.icu athlete ID; then put the client ID and secret in Render (`INTERVALS_CLIENT_ID`, `INTERVALS_CLIENT_SECRET`). Build: a connection on the account beside Strava, upload each pushed workout (TCX, scope `ACTIVITY:WRITE`), and add intervals.icu to the privacy policy
- [ ] Pacer ride system
- Not planned (2026-10-17): local workout saving, distance/FTP %/cadence/heart-rate plan steps (`.zwo` import was added after all, 2026-11-12), treadmill control from run plans, and further ERG control-point work (feature flags, spin-down)

## Done

Business:

- [x] Name chosen (TrainPane) and trainpane.com bought (2026-10-06); everything renamed from Wattpane in code, the repo and folders
- [x] TrainPane LLC formed through Northwest Registered Agent (ordered 2026-10-13, approved 2026-10-28); the terms, privacy policy and footers name it
- [x] EIN and Mercury business account (2026-11-02)
- [x] Legal pages for the beta: launch on the current drafts, with a full review before charging money (decided 2026-10-13)

Platform:

- [x] Monorepo layout; multi-user backend with Authgear sign-in (email and Google) and per-user Strava OAuth; deployed and tested end to end (2026-10-10)
- [x] Product Strava account and API app on `admin@trainpane.com`, its subscription, capacity raised to 10, webhook registered (2026-10-09 to 10-10)
- [x] Authgear project out of demo mode, with TrainPane's own Google OAuth client (2026-10-11)
- [x] Rate-limit backoff and 429 handling (2026-10-12 to 10-13)
- [x] Strava waitlist past the athlete cap (2026-10-13)
- [x] Web portal at `trainpane.com/account/` (2026-10-12)
- [x] Webhook push to the athlete's own URL (2026-10-13)
- [x] Crash reports, equipment reports and opt-in usage data, each with the privacy policy updated (2026-10-12 to 10-17)
- [x] Google Analytics on trainpane.com, off in the EU, UK and Switzerland until a visitor allows it (2026-10-31)
- [x] Admin endpoint for the beta signup list

Apps and site:

- [x] Account in the apps: sign-in, Strava connect, push or trash, delete account; local TCX export; workout UUID in the push payload
- [x] First-run setup sheet with the safety notice; feedback with log attachment; crash reporting
- [x] Device discovery by service, known brands and an All devices switch; FTMS Indoor Bike Data and footpods (2026-10-12)
- [x] Windows port (2026-10-13), its installer and auto-update through Velopack (2026-10-14), checked on a clean PC
- [x] Release pipeline: a `v*` tag builds both apps, publishes them on trainpane.com with `latest.json`, and rebuilds the What's New page; the Mac download is a disk image (2026-10-11 to 10-14)
- [x] Landing page with beta signup, privacy policy and terms (2026-10-10), live on trainpane.com (2026-10-11); tester guide at `/start/`, hardware page at `/hardware/` (2026-10-17), workout guide at `/workouts/`
- [x] Landscape panel improvements (2026-10-13)
- [x] Mac overlay stays over full-screen videos (0.4.6, 2026-11-03)
- [x] Release download checked on another Mac
