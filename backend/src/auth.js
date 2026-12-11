// Every /api route except the Strava callback and webhook needs an Authgear access token.
// The app signs in with Authgear directly (authorization code + PKCE) and sends the
// token as `Authorization: Bearer …`; the API only verifies it. Authgear's client has
// to issue JWT access tokens for this to work (an option on the application in the
// Authgear portal).

const { createRemoteJWKSet, jwtVerify } = require("jose");
const User = require("./models/User");

/// Returns `verify(token) → { sub }`, checking the signature against the project's
/// JWKS and the issuer against its endpoint.
function authgearVerifier(endpoint) {
    const jwks = createRemoteJWKSet(new URL(`${endpoint}/oauth2/jwks`));
    return async (token) => {
        const { payload } = await jwtVerify(token, jwks, { issuer: endpoint });
        if (!payload.sub) throw new Error("Token has no subject");
        return { sub: payload.sub };
    };
}

/// Loads (or, on the first call, creates) the TrainPane account for the token's user as
/// `req.user`.
function requireUser(verify) {
    return async (req, res, next) => {
        const header = req.headers.authorization || "";
        if (!header.startsWith("Bearer ")) {
            return res.status(401).json({ message: "Sign in required" });
        }
        let claims;
        try {
            claims = await verify(header.slice("Bearer ".length));
        } catch {
            return res.status(401).json({ message: "Invalid or expired token" });
        }
        try {
            req.user = await User.findOneAndUpdate(
                { authgearId: claims.sub },
                { $setOnInsert: { authgearId: claims.sub } },
                { upsert: true, new: true }
            );
            next();
        } catch (error) {
            next(error);
        }
    };
}

module.exports = { authgearVerifier, requireUser };
