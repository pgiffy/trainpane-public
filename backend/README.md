# TrainPane API

Accounts, per-user Strava connections, workout ingest and upload for the TrainPane apps.
Node 22+, Express, Mongoose. The upload worker runs in the same process.

```text
app ──Authgear sign-in (PKCE)──▶ Authgear
 │
 ├─ Bearer <Authgear access token>
 ▼
/api/me              account, settings, delete account
/api/strava/connect  → Strava consent page → /api/strava/callback → trainpane://strava?status=…
/api/workouts        ingest (idempotent on workout_id), list, delete
 │
 └─ worker: approved → TCX → POST strava.com/api/v3/uploads → poll → complete
```

## Run it

```sh
cd backend
npm install
cp .env.example .env   # fill it in, see below
npm run dev            # restarts on change; `npm start` in production
npm test               # in-memory Mongo, fake Authgear, Strava and Stripe: no network or accounts needed
```

## Setup

**Mongo.** Any MongoDB 6+; `MONGODB_URI` names the database.

**Authgear.** A project of its own (not the personal site's), with email/password and
Google enabled as login methods. Add an application of type *Native App*:

- Redirect URI: `trainpane://oauth-callback`
- Issue JWT as access token: on (the API verifies the token against
  `<AUTHGEAR_ENDPOINT>/oauth2/jwks` and checks its issuer)

The app needs the endpoint and the client ID; see "Pointing the app at a server" in the
root README.

**Strava.** The TrainPane API app, owned by the product's own Strava account:

- Authorization Callback Domain: the host of `PUBLIC_URL`
- Webhook, once the API is reachable at `PUBLIC_URL` (one subscription covers every athlete):
  `scripts/register-strava-webhook.sh`, with the four variables it names set.

**`TOKEN_ENCRYPTION_KEY`.** `openssl rand -base64 32`. Strava tokens are stored sealed with
it (AES-256-GCM); changing it orphans every stored connection, so users would have to
reconnect Strava.

**Stripe.** Optional: without `STRIPE_SECRET_KEY`, `STRIPE_WEBHOOK_SECRET` and
`STRIPE_PRICE_ID` there are no billing routes, and `billing.canSubscribe` is false. The
design is in `docs/platform.md` ("Free trial and payments"); Stripe's Managed Payments is the
merchant of record (`docs/business.md`).

- Product **TrainPane**, tax code `txcd_10103100` (SaaS, electronic download, personal use),
  with a $1.99/month price, lookup key `trainpane_monthly`: its `price_…` ID is
  `STRIPE_PRICE_ID`. The sandbox has them already (`prod_VaBUtWxhrvZ9u1`,
  `price_1Uajw59A6C2UZ0kh0Vdd4uHU`, $1.99); live mode has its own (`prod_VbxMiikWgEb0uk`,
  `price_1UajSEGELHjCXD8aXqaiWKII`, made 2026-11-11).
- Checkout turns Managed Payments on for every session (`managed_payments[enabled]=true`):
  Link (Stripe) is the merchant of record, works out and remits tax, screens for fraud and
  sends receipts. The session mustn't set `automatic_tax`, `payment_method_types`,
  `customer_update`, `invoice_creation` or `subscription_data.invoice_settings`, which
  Managed Payments controls.
- Webhook locally: `stripe listen --forward-to localhost:4000/api/stripe/webhook` prints a
  `whsec_…` secret for `STRIPE_WEBHOOK_SECRET`. In production: a webhook destination for
  `PUBLIC_URL/api/stripe/webhook` with the six events listed under API below.

## Deploying

`render.yaml` at the repo root is a Render Blueprint for one web service (Starter plan:
the upload worker runs in-process, and a free instance would sleep). Mongo is a MongoDB
Atlas cluster in the same region (AWS `us-west-2` for Render's Oregon).

1. Atlas: a cluster, a database user, network access from anywhere (`0.0.0.0/0`, since
   Render's outbound addresses aren't fixed), and the connection string with `/trainpane`
   as the database.
2. Render: New → Blueprint → this repo. Fill in `MONGODB_URI`, `PUBLIC_URL`, the Strava
   client ID and secret, and `TOKEN_ENCRYPTION_KEY`; the webhook verify token is generated.
3. `PUBLIC_URL/health` answers `{"ok":true}`; then set the Strava app's callback domain
   and register the webhook.

## API

All `/api` routes take `Authorization: Bearer <Authgear access token>` except the Strava
callback and webhook, and `/api/admin`, which takes `Authorization: Bearer <ADMIN_TOKEN>`
(a secret set in Render; unset, those routes answer 404). The account is created on the first authenticated request. Errors
are `{ "message": "…" }`.

| Route | |
| --- | --- |
| `POST /api/crash-reports` | From the app after a crash, only if the athlete says yes: `{ report, log?, note?, app_version, build, macos, report_name }`, up to 2 MB. Signed in or not; a signed-in report is tied to the account and deleted with it. Kept 90 days. Read them with `node scripts/crash-reports.js` |
| `POST /api/beta-signups` | Public, from the landing page (CORS for `WEB_ORIGINS`): `{ email, platform: macos\|windows, name?, equipment? }`. 201 for new and repeat emails alike; one entry per email; a filled-in hidden `website` field is dropped as a bot |
| `GET /api/admin/beta-signups` | Admin: `{ signups: [{ id, email, name, platform, equipment, invitedAt, createdAt, updatedAt }] }`, newest first |
| `PATCH /api/admin/beta-signups/:id` | Admin: `{ invited: true\|false }` sets `invitedAt` to now or clears it; returns `{ signup }` in the list's shape. 400 for another body, 404 for an unknown id |
| `DELETE /api/admin/beta-signups/:id` | Admin: clears that signup off the list. 204, or 404 for an unknown id |
| `GET /api/admin/metrics?days=N` | Admin: totals for the metrics dashboard on peter-lee-gifford.com (`src/metrics.js`) over the last N days (1 to 90, default 30): `{ range, accounts, betaSignups, usage, uploads, hardware, crashes }`, with daily series for usage and uploads. Counts only: no emails, install IDs, account IDs, crash logs or workout data |
| `GET /api/me` | `{ user: { id, strava: { connected, athleteId, athleteName, scope }, webhook: { configured, url, username, hasPassword }, billing } }`; when not connected, `strava` also has `full` and `waitlisted`; never the webhook password. `billing` is `{ status: trialing\|active\|past_due\|expired, trialEndsAt, renewsAt, cancelAtPeriodEnd, canSubscribe, canManageBilling }`, worked out on the server (`src/billing.js`): `past_due` still has access while Stripe retries the card |
| `PUT /api/me/webhook` | `{ url, username?, password? }`. HTTPS only, and the host must resolve to public addresses. An omitted password keeps the saved one; `""` clears it. The password is sealed like Strava tokens |
| `DELETE /api/me/webhook` | Removes the webhook |
| `PUT /api/me/ftp` | `{ watts, test }`: the FTP an FTP test came to, a whole number of watts from 30 to 2000, and `test` `ramp` or `twentyMinute`. Replaces the last one; `GET /api/me` returns it as `ftp: { watts, test, measuredAt }`, `null` before the first test |
| `POST /api/me/webhook/test` | Sends a test workout (`event: "test"`) to the saved webhook; 502 with the reason if it refuses |
| `DELETE /api/me` | Deletes the Stripe customer first (which cancels any subscription at once; a Stripe error other than 404 stops the deletion, so the account is never charged without existing), then revokes Strava, deletes every workout, the user's crash reports, the Territory board and the account. The Authgear login is deleted from Authgear's settings page |
| `POST /api/billing/checkout` | Only with Stripe configured. Makes the account's Stripe customer on first use, then returns `{ url }` of a Checkout page for the monthly price (`STRIPE_PRICE_ID`). 409 when already paying |
| `POST /api/billing/portal` | Only with Stripe configured. Returns `{ url }` of Stripe's customer portal (card, invoices, cancel). 409 before the account has a Stripe customer |
| `POST /api/stripe/webhook` | From Stripe, signed with `STRIPE_WEBHOOK_SECRET` over the raw body (400 otherwise). On `checkout.session.completed`, `customer.subscription.created/updated/deleted`, `invoice.paid` and `invoice.payment_failed` it re-reads the subscription from Stripe and saves it on the account; 500 if that fails, so Stripe retries. Other events get 200 and are ignored |
| `POST /api/strava/connect` | `{ url }`: Strava's consent page; 409 with `full: true` when `STRAVA_ATHLETE_CAP` athletes are already connected. Body `{ returnTo: "web" }` from the account page sends the callback to `WEB_ACCOUNT_URL`; otherwise it returns to the app |
| `GET /api/strava/callback` | Strava's redirect. Stores the tokens and redirects to `trainpane://strava?status=connected` (or `denied`, `missing_scope`, `athlete_in_use`, `expired`, `error`) |
| `POST /api/strava/waitlist` | `{ email? }`: asks for a spot while every one is taken; a repeat keeps the original place. 409 if already connected |
| `DELETE /api/strava` | Revokes the connection at Strava and forgets it |
| `GET/POST /api/strava/webhook` | Subscription check; drops the tokens of an athlete who deauthorized TrainPane on strava.com |
| `GET /api/territory` | `{ board, updatedAt }`: the saved Territory board, base64, or `board: null` when there isn't one |
| `PUT /api/territory` | `{ board }`: replaces the saved board, base64 of the core's snapshot (`TPT1…`, up to 3 MB). Its own 5 MB body limit |
| `POST /api/workouts` | The app's push payload (`workout_id`, `sport_type`, `start_date_utc`, `samples`, …). The athlete confirmed it in the app, so the job is queued for upload at once. 201 with the new job, or 200 with the existing one for a repeated `workout_id`; 409 with neither Strava nor a webhook. Without Strava the job is `skipped` (webhook only); with a webhook it also gets `webhookStatus: pending` |
| `GET /api/workouts` | The user's last 100 jobs, newest first, without samples. `?status=` filters |
| `GET /api/workouts/:id` | One job, with `stravaActivityUrl` once uploaded |
| `DELETE /api/workouts/:id` | Any job not mid-upload |

**Webhook deliveries** (`src/webhook.js`): the worker POSTs each pushed workout to the athlete's webhook as JSON, `{ event: "workout.pushed", sent_at, workout: { …the job, startDateUtc, description, trainer, source, samples }, tcx }`, with HTTP Basic auth when a username or password is set and `User-Agent: TrainPane-Webhook/1`. Any 2xx is delivered; redirects aren't followed; 10-second timeout; up to five attempts with backoff, then `webhookStatus: failed` with the reason in `webhookError`. The host is checked against private, loopback and link-local addresses again at every delivery. Webhooks run independently of Strava and aren't held up by its rate limits.

The signed-in routes answer CORS for `WEB_ORIGINS`, for the account page at trainpane.com/account.

Job statuses: `approved` → `processing` → `complete`, or `failed` (with `error`). The worker reads Strava's `X-RateLimit-Usage` on every response and pauses at 90% of the 15-minute limit or 95% of the daily one until that window resets (`src/rateLimit.js`); the limits are shared by every user. A Strava 429 puts the job back for the next 15-minute window;
other failures retry with backoff, up to five attempts.

## Layout

```text
src/
  server.js       wires config, Mongo, Authgear, Strava, the app and the worker
  app.js          the Express app, built from its dependencies
  config.js       environment variables
  auth.js         Authgear JWT verification, account lookup
  crypto.js       sealing Strava tokens
  strava.js       Strava OAuth and upload client
  stripe.js       Stripe API client and webhook signatures
  billing.js      the free trial, what an account may do, syncing subscriptions
  stravaTokens.js current access token, refreshing when near expiry
  worker.js       approved → uploaded
  tcx.js          TCX encoder (Rust twin: core/src/tcx.rs)
  views.js        what the API returns for a user or job
  models/         User, WorkoutJob, OAuthState, TerritoryBoard, …
  routes/         me, strava, workouts, territory, …
test/             API and worker tests
```
