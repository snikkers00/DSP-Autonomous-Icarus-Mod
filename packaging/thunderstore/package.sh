#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
DIST_DIR="${REPO_ROOT}/dist"
STAGE_DIR="${DIST_DIR}/thunderstore_stage"
DLL_PATH="${REPO_ROOT}/src/AutonomousIcarus/bin/Release/net472/AutonomousIcarus.dll"
MANIFEST_PATH="${REPO_ROOT}/packaging/thunderstore/manifest.json"
README_PATH="${REPO_ROOT}/README.md"
ICON_PATH="${REPO_ROOT}/packaging/thunderstore/icon.png"

dotnet build "${REPO_ROOT}/src/AutonomousIcarus/AutonomousIcarus.csproj" -c Release

rm -rf "${STAGE_DIR}"
mkdir -p "${STAGE_DIR}/plugins"

cp "${MANIFEST_PATH}" "${STAGE_DIR}/manifest.json"
cp "${README_PATH}" "${STAGE_DIR}/README.md"
cp "${DLL_PATH}" "${STAGE_DIR}/plugins/AutonomousIcarus.dll"

if [[ -f "${ICON_PATH}" ]]; then
  cp "${ICON_PATH}" "${STAGE_DIR}/icon.png"
else
  # Generate a minimal valid 256x256 placeholder PNG via python3 if no icon.png is committed yet
  python3 - "${STAGE_DIR}/icon.png" <<'PY'
import struct, sys, zlib

def write_solid_png(path, w, h, rgb):
    raw = b"".join(b"\x00" + bytes(rgb) * w for _ in range(h))
    def chunk(tag, data):
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)
    png = b"\x89PNG\r\n\x1a\n"
    png += chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0))
    png += chunk(b"IDAT", zlib.compress(raw, 9))
    png += chunk(b"IEND", b"")
    with open(path, "wb") as f:
        f.write(png)

write_solid_png(sys.argv[1], 256, 256, (28, 76, 132))
PY
fi

VERSION="$(python3 -c "import json; print(json.load(open('${MANIFEST_PATH}'))['version_number'])")"
ZIP_PATH="${DIST_DIR}/snikkers00-AutonomousIcarus-${VERSION}.zip"
rm -f "${ZIP_PATH}"

python3 - "${STAGE_DIR}" "${ZIP_PATH}" <<'PY'
import os, sys, zipfile
stage, out_zip = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(out_zip, "w", zipfile.ZIP_DEFLATED) as zf:
    for root, _, files in os.walk(stage):
        for fn in sorted(files):
            full = os.path.join(root, fn)
            rel = os.path.relpath(full, stage)
            zf.write(full, rel)
print(f"Created Thunderstore package: {out_zip}")
PY
