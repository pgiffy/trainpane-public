// Lets trainpane.com (WEB_ORIGINS) call the API from a browser: the beta signup form and
// the account page. Other origins get no CORS headers, so browsers refuse them. Answers
// preflights itself, ahead of any sign-in check.

function cors(origins) {
    return (req, res, next) => {
        const origin = req.get("Origin");
        if (origin && origins.includes(origin)) {
            res.set("Access-Control-Allow-Origin", origin);
            res.set("Vary", "Origin");
            res.set("Access-Control-Allow-Methods", "GET, POST, PUT, PATCH, DELETE");
            res.set("Access-Control-Allow-Headers", "Content-Type, Authorization");
            res.set("Access-Control-Max-Age", "86400");
        }
        if (req.method === "OPTIONS") return res.status(204).end();
        next();
    };
}

module.exports = { cors };
