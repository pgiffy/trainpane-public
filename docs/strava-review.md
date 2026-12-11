# Strava review

What to send Strava to raise TrainPane's athlete capacity past 10, and what was checked to get there. The rules themselves are in [platform.md](platform.md#strava-api-app); the checklist is in [roadmap.md](roadmap.md#strava-review-more-athletes). Prepared 2026-11-07 against Strava's brand guidelines as last revised 2025-09-29 (developers.strava.com/guidelines).

## Before submitting

- [x] **Use Strava's own "Connect with Strava" button** (2026-11-07): the orange file from Strava's button ZIP, unmodified, 48 px tall (`apps/macos/Assets/ConnectWithStrava.png` and @2x, `apps/windows/Assets/ConnectWithStrava.png`, `web/strava/connect-with-strava.svg`), in the setup sheet, the Account popover and the push popover of both apps and on the account page. It starts the same flow, which ends on `https://www.strava.com/oauth/authorize`
- [x] Ship a release with the "View on Strava" wording (below), so the screenshots show it (0.4.11, 2026-11-08)
- [x] Publish the updated privacy policy and terms (trial and Stripe), so the URLs in the application are current (2026-11-11)
- [x] Take the screenshots (2026-11-12, below)

## Brand check

| Rule (guidelines section) | TrainPane | Status |
|---|---|---|
| Links back to Strava read "View on Strava", bold, underlined or orange `#FC5200` (§3) | The push popover in both apps and the account page's upload list said "Open on Strava". Now "View on Strava": an orange `#FC5200` key in the apps, a bold orange link on the account page; the `/start/` guide too | Fixed 2026-11-07 |
| "Connect with Strava" button linking to Strava's authorize page (§1.1) | Strava's orange button file, unmodified, 48 px tall, everywhere TrainPane offers to connect; it leads to `strava.com/oauth/authorize` | Fixed 2026-11-07 |
| "Powered by Strava" or "Compatible with Strava" for interoperability (§4) | "Compatible with Strava" in every site footer and on the account page; plain-text mentions ("Push to Strava") elsewhere, which §4 allows | OK |
| Strava's logo near but apart from TrainPane's, never more prominent, never implying Strava made it (§2) | TrainPane shows no Strava logo; the terms and privacy policy say TrainPane isn't made, sponsored or endorsed by Strava | OK |
| No "Strava" in the app's name, no Strava logo in its icon (§4, §2) | TrainPane; the icon is a cyclist drawing | OK |

## Application text

**Description.** TrainPane is desktop training software for Mac and Windows, made by TrainPane LLC. It reads indoor trainers, treadmills and heart-rate straps over Bluetooth, shows live data in panels that can float over other apps, and runs structured workouts. When a workout ends, the athlete chooses whether to push it; a pushed workout is uploaded to their own Strava account as a TCX file through `POST /uploads`. TrainPane only writes the athlete's own activities. It doesn't read their other activities, and shows nothing from Strava to anyone but that athlete.

**Scopes.** `read` (the athlete's name, shown back to them as "Connected · name") and `activity:write` (the upload). The backend checks the granted scope and won't connect without `activity:write`.

**Consent flow.**

1. The athlete signs in to TrainPane (Authgear: email or Google), in the app or on trainpane.com/account.
2. They click Connect Strava. TrainPane's API makes a single-use `state` and sends them to `https://www.strava.com/oauth/authorize` with `scope=read,activity:write`.
3. On Strava's page they approve, and can untick the upload permission.
4. Strava redirects to `https://api.trainpane.com/api/strava/callback`. The API checks the `state`, exchanges the code with the client secret (held only on the server), checks the scope, and stores the tokens encrypted (AES-256-GCM). One TrainPane account per Strava athlete.
5. They land back in the app (`trainpane://strava`) or on the account page, which shows "Connected".
6. After each workout the app asks Push or Trash; nothing is uploaded without that choice.
7. Disconnect (in the app or on the account page) revokes TrainPane at Strava (`/oauth/deauthorize`) and deletes everything Strava-derived (below). Revoking on strava.com does the same through the deauthorization webhook.

**Data and deletion.** TrainPane stores, per athlete: the Strava athlete ID and name, the granted scope, and the access and refresh tokens (encrypted); and per uploaded workout, the Strava upload ID and activity ID, used to show the athlete a "View on Strava" link. The workouts themselves are TrainPane's own recordings from the athlete's sensors, not Strava data.

- Disconnect, or deauthorization on strava.com (webhook subscription 376026): the tokens, athlete ID and name, and every upload and activity ID on the athlete's workouts are deleted at once (`disconnectStrava` and the webhook in `backend/src/routes/strava.js`; tested in `backend/test/api.test.js`). Within the 30 days §6.3 allows.
- An activity deleted on Strava: the webhook's `activity` `delete` event clears that activity ID at once. Within the 48 hours §7.4 allows.
- Account deletion: revokes at Strava, then deletes the account and every workout.
- Privacy policy: https://trainpane.com/privacy/ · Terms: https://trainpane.com/terms/

**Pricing (§5.8).** TrainPane is $1.99 a month after a 30-day free trial. The subscription pays for TrainPane itself: the live panels and overlay, ERG trainer control, structured workouts and the other features. Strava upload is included for every subscriber and trial user and is never sold separately or as a premium extra; nothing about Strava is behind a different price.

**AI and agents (§5.3, §5.16).** TrainPane has no AI features. No Strava data is sent to any AI model, LLM, MCP server or agent, used to train one, or passed to any third party. The only Strava data TrainPane holds is listed above. (The owner's personal integrations use a separate Strava app, 106608, on a different account; nothing is shared with it.)

**Capacity.** Ask for 500 athletes for the first year.

- Requests per pushed workout, as the worker does it: one `POST /uploads`, then `GET /uploads/{id}` every 3 seconds until Strava finishes processing (usually one to a few polls), and a token refresh when the token is within 5 minutes of expiry (at most once every 6 hours per athlete). About 3 to 6 requests a push. Checked against the worker's code on 2026-11-12; that day's test push took about 15 s to finish, which fits.
- 500 athletes pushing about four workouts a week is about 285 pushes a day, so roughly 900 to 1,700 requests a day, inside the 4,000 daily limit. The worker pauses at 90% of the 15-minute limit and 95% of the daily one (`backend/src/rateLimit.js`), and a 429 holds the queue until the window resets, so a busy evening delays uploads rather than failing them.
- Until review, athletes past the cap join a waitlist (`stravaWaitlist`) and can save TCX files to upload by hand.

## Screenshots

Mac and Windows unless noted, after the release with the new button and wording:

**Status (2026-11-12):** all taken on the Mac, in `~/Desktop/Strava screenshots/`: 1 (the setup sheet's Strava step with the "30 days free, then $1.99 a month" wording, shown already connected; 2a shows the Connect with Strava button), 2a, 2b, 3, 4a–4c (a synthetic 5-minute ride, pushed to the TrainPane LLC Strava account and since deleted there), and the web shots 5a, 5b, 6a, 6b, 6c. Windows shots skipped (decided 2026-11-12). **Retake 5–6 if the website copy changes before submitting**, and 1–4 if the app's wording does.

1. The setup sheet's Strava step (Connect with Strava)
2. The Account popover: not connected (Connect with Strava), connected ("Connected · name", Disconnect Strava), and at the cap (Join Strava waitlist)
3. Strava's own authorize page, as the athlete sees it from TrainPane
4. The push popover when a workout ends (Push to Strava, Trash), while uploading, and done (View on Strava)
5. The account page on trainpane.com: Strava connected and not connected, and the upload history with View on Strava (web only)
6. The landing page and the `/start/` guide where they mention Strava, with "Compatible with Strava" in the footer (web only)
