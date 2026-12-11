#!/bin/sh
# Regenerates every app icon from the drawing in assets/bike_body.png (or the image
# given): the macOS .icns, the Windows .ico, and the site's icon.png and favicon.png.
# macOS only (swift, iconutil). Run from the repo root.
set -eu
source="${1:-assets/bike_body.png}"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

swift scripts/make-icons.swift "$source" "$work"

mkdir "$work/AppIcon.iconset"
for pair in 16:16x16 32:16x16@2x 32:32x32 64:32x32@2x 128:128x128 256:128x128@2x \
    256:256x256 512:256x256@2x 512:512x512 1024:512x512@2x; do
    cp "$work/${pair%%:*}.png" "$work/AppIcon.iconset/icon_${pair#*:}.png"
done
iconutil -c icns "$work/AppIcon.iconset" -o apps/macos/Assets/AppIcon.icns

# An .ico of PNG entries, which Windows Vista and later read.
python3 - "$work" apps/windows/Assets/Trainpane.ico <<'PY'
import struct, sys
src, dest = sys.argv[1], sys.argv[2]
sizes = [16, 24, 32, 48, 64, 128, 256]
images = [open(f"{src}/{s}.png", "rb").read() for s in sizes]
entries, offset = b"", 6 + 16 * len(sizes)
for size, data in zip(sizes, images):
    entries += struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(data), offset)
    offset += len(data)
open(dest, "wb").write(struct.pack("<HHH", 0, 1, len(sizes)) + entries + b"".join(images))
PY

cp "$work/256.png" web/icon.png
cp "$work/64.png" web/favicon.png
echo "Icons regenerated from $source"
