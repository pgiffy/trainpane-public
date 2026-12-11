// The signed-in user's Territory board. The app owns the format; the API only checks it
// is one (the `TPT1` magic) and keeps the latest.

const express = require("express");
const TerritoryBoard = require("../models/TerritoryBoard");

/// A board is runs of ground, usually a few kilobytes; this is far beyond any real one.
const MAX_BOARD_BYTES = 3 * 1024 * 1024;

function territoryRoutes() {
    const router = express.Router();
    // Its own parser: a board, base64'd, can pass the 1 MB every other request gets.
    router.use(express.json({ limit: "5mb" }));

    router.get("/", async (req, res, next) => {
        try {
            const saved = await TerritoryBoard.findOne({ userId: req.user._id });
            res.json(saved
                ? { board: saved.board.toString("base64"), updatedAt: saved.updatedAt }
                : { board: null, updatedAt: null });
        } catch (error) {
            next(error);
        }
    });

    router.put("/", async (req, res, next) => {
        try {
            const { board } = req.body || {};
            const bytes = typeof board === "string" && /^[A-Za-z0-9+/]*={0,2}$/.test(board) ? Buffer.from(board, "base64") : null;
            if (!bytes || bytes.length < 4 || bytes.subarray(0, 4).toString("latin1") !== "TPT1") {
                return res.status(400).json({ message: "board must be a base64 Territory board" });
            }
            if (bytes.length > MAX_BOARD_BYTES) return res.status(413).json({ message: "Payload too large" });
            const updatedAt = new Date();
            await TerritoryBoard.updateOne(
                { userId: req.user._id },
                { $set: { board: bytes, updatedAt } },
                { upsert: true }
            );
            res.json({ updatedAt });
        } catch (error) {
            next(error);
        }
    });

    return router;
}

module.exports = { territoryRoutes };
