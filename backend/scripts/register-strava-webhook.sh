#!/bin/sh
# Registers the Strava webhook for the TrainPane API app. Strava allows one subscription
# per app, covering every athlete, so this runs once per deployment address.
#
#   STRAVA_CLIENT_ID=… STRAVA_CLIENT_SECRET=… STRAVA_WEBHOOK_VERIFY_TOKEN=… \
#   PUBLIC_URL=https://api.trainpane.com scripts/register-strava-webhook.sh
#
# The API must already be reachable at PUBLIC_URL: Strava calls it to check the
# verify token before it answers.
set -eu

: "${STRAVA_CLIENT_ID:?}" "${STRAVA_CLIENT_SECRET:?}" "${STRAVA_WEBHOOK_VERIFY_TOKEN:?}" "${PUBLIC_URL:?}"
api=https://www.strava.com/api/v3/push_subscriptions

echo "Existing subscriptions:"
curl -sS -G "$api" -d client_id="$STRAVA_CLIENT_ID" -d client_secret="$STRAVA_CLIENT_SECRET"
echo
echo "Creating one for ${PUBLIC_URL%/}/api/strava/webhook:"
curl -sS -X POST "$api" \
    -F client_id="$STRAVA_CLIENT_ID" \
    -F client_secret="$STRAVA_CLIENT_SECRET" \
    -F callback_url="${PUBLIC_URL%/}/api/strava/webhook" \
    -F verify_token="$STRAVA_WEBHOOK_VERIFY_TOKEN"
echo
echo "An \"already exists\" error means a subscription is set; delete it first to move it:"
echo "  curl -X DELETE \"$api/<id>?client_id=\$STRAVA_CLIENT_ID&client_secret=\$STRAVA_CLIENT_SECRET\""
