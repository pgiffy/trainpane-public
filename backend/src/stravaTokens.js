// A user's current Strava access token, refreshed when it is within five minutes of
// expiring (they last about six hours).

const User = require("./models/User");

class NotConnectedError extends Error {
    constructor() {
        super("Strava is not connected for this account");
        this.notConnected = true;
    }
}

async function validAccessToken(user, { strava, sealer, now = () => Date.now() }) {
    if (!user.strava) throw new NotConnectedError();
    const nowSeconds = Math.floor(now() / 1000);
    if (user.strava.expiresAt > nowSeconds + 300) {
        return sealer.open(user.strava.accessToken);
    }

    const fresh = await strava.refresh(sealer.open(user.strava.refreshToken));
    const update = {
        "strava.accessToken": sealer.seal(fresh.access_token),
        "strava.refreshToken": sealer.seal(fresh.refresh_token),
        "strava.expiresAt": fresh.expires_at,
    };
    await User.updateOne({ _id: user._id }, { $set: update });
    Object.assign(user.strava, {
        accessToken: update["strava.accessToken"],
        refreshToken: update["strava.refreshToken"],
        expiresAt: fresh.expires_at,
    });
    return fresh.access_token;
}

module.exports = { validAccessToken, NotConnectedError };
