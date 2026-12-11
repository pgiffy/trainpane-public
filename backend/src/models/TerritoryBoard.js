const mongoose = require("mongoose");

// The athlete's Territory board, saved by the app as the core's snapshot bytes
// (`core/src/territory.rs`): who owns which ground and where everyone was. One per
// account, deleted with it.
const TerritoryBoardSchema = new mongoose.Schema({
    userId: { type: mongoose.Schema.Types.ObjectId, ref: "User", required: true, unique: true },
    board: { type: Buffer, required: true },
    updatedAt: { type: Date, default: Date.now },
});

module.exports = mongoose.models.TerritoryBoard || mongoose.model("TerritoryBoard", TerritoryBoardSchema);
