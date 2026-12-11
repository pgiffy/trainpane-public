// Strava tokens are encrypted at rest with AES-256-GCM, so a database dump alone does not
// give anyone write access to users' Strava accounts.

const crypto = require("crypto");

function keyFrom(base64Key) {
    const key = Buffer.from(base64Key, "base64");
    if (key.length !== 32) {
        throw new Error("TOKEN_ENCRYPTION_KEY must be 32 bytes, base64-encoded (openssl rand -base64 32)");
    }
    return key;
}

function createSealer(base64Key) {
    const key = keyFrom(base64Key);
    return {
        /// "v1.<iv>.<tag>.<ciphertext>", each part base64url.
        seal(plaintext) {
            const iv = crypto.randomBytes(12);
            const cipher = crypto.createCipheriv("aes-256-gcm", key, iv);
            const ciphertext = Buffer.concat([cipher.update(String(plaintext), "utf8"), cipher.final()]);
            const tag = cipher.getAuthTag();
            return ["v1", iv, tag, ciphertext].map((part) => (typeof part === "string" ? part : part.toString("base64url"))).join(".");
        },
        open(sealed) {
            const [version, iv, tag, ciphertext] = String(sealed).split(".");
            if (version !== "v1" || !iv || !tag || ciphertext === undefined) throw new Error("Not a sealed token");
            const decipher = crypto.createDecipheriv("aes-256-gcm", key, Buffer.from(iv, "base64url"));
            decipher.setAuthTag(Buffer.from(tag, "base64url"));
            return Buffer.concat([decipher.update(Buffer.from(ciphertext, "base64url")), decipher.final()]).toString("utf8");
        },
    };
}

module.exports = { createSealer };
