#!/usr/bin/env bash
# Builds the release artifacts for the Silksong Co-op mod.
#
# Usage:
#   ManagedDir="/path/to/Hollow Knight Silksong_Data/Managed" ./scripts/package-release.sh [output-dir]
#
# Produces in <output-dir> (default: dist/):
#   SilksongCoop_v<version>.zip              -- Windows, self-contained (bundles BepInEx 5.4.21 x64)
#   SilksongCoop_v<version>_plugin-only.zip  -- plugin DLLs only (Linux/macOS or existing BepInEx install)
#   SilksongCoop_v<version>_Thunderstore.zip -- Thunderstore package (mod manager format)
#
# Optional environment variables:
#   BEPINEX_ZIP     Path to a local BepInEx_x64_5.4.21.0.zip (skips the download)
#   BEPINEX_SHA256  Expected SHA-256 of that zip; release builds should pin it
#   NUGET_CONFIG    Path to a NuGet.config used for restore (offline/local feeds)
#   SKIP_BUNDLE     If set to 1, only the plugin-only package is produced
#
# The version is read from src/SilksongCoop.Mod/SilksongCoop.Mod.csproj, so bump it there first.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUT_DIR="${1:-$ROOT/dist}"
BEPINEX_VERSION="5.4.21"
BEPINEX_URL="https://github.com/BepInEx/BepInEx/releases/download/v${BEPINEX_VERSION}/BepInEx_x64_${BEPINEX_VERSION}.0.zip"

VERSION="$(sed -n 's/.*<Version>\([^<]*\)<\/Version>.*/\1/p' "$ROOT/src/SilksongCoop.Mod/SilksongCoop.Mod.csproj" | head -1)"
if [ -z "$VERSION" ]; then
    echo "error: could not read <Version> from SilksongCoop.Mod.csproj" >&2
    exit 1
fi
if [ -z "${ManagedDir:-}" ]; then
    echo "error: ManagedDir is not set (path to the game's *_Data/Managed folder)" >&2
    exit 1
fi

BUILD_ARGS=(-c Release "-p:ManagedDir=$ManagedDir")
if [ -n "${NUGET_CONFIG:-}" ]; then
    BUILD_ARGS+=(--configfile "$NUGET_CONFIG")
fi

echo "==> Building $VERSION (Managed: $ManagedDir)"
dotnet build "$ROOT/SilksongCoop.sln" "${BUILD_ARGS[@]}" -p:TreatWarningsAsErrors=true

MOD_BIN="$ROOT/src/SilksongCoop.Mod/bin/Release/netstandard2.1"
CORE_BIN="$ROOT/src/SilksongCoop.Core/bin/Release/netstandard2.1"
for f in "$MOD_BIN/SilksongCoop.Mod.dll" "$CORE_BIN/SilksongCoop.Core.dll" "$MOD_BIN/SilksongCoop.Mod.pdb" "$CORE_BIN/SilksongCoop.Core.pdb"; do
    [ -f "$f" ] || { echo "error: missing build output $f" >&2; exit 1; }
done
[ -f "$ROOT/assets/com.silksong.coop.cfg.example" ] || { echo "error: missing assets/com.silksong.coop.cfg.example" >&2; exit 1; }
[ -f "$ROOT/assets/manifest.json" ] || { echo "error: missing assets/manifest.json" >&2; exit 1; }
[ -f "$ROOT/assets/icon.png" ] || { echo "error: missing assets/icon.png" >&2; exit 1; }

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
# Absolutize: later steps `cd` into staging directories, so a relative OUT_DIR
# would resolve against the wrong cwd and zip would fail.
mkdir -p "$OUT_DIR"
OUT_DIR="$(cd "$OUT_DIR" && pwd)"

copy_mod_plugin_files() {
    local dest="$1"
    mkdir -p "$dest"
    cp "$MOD_BIN/SilksongCoop.Mod.dll" "$CORE_BIN/SilksongCoop.Core.dll" "$dest/"
    cp "$MOD_BIN/SilksongCoop.Mod.pdb" "$CORE_BIN/SilksongCoop.Core.pdb" "$dest/"
    cp "$ROOT/assets/com.silksong.coop.cfg.example" "$dest/com.silksong.coop.cfg.example"
    cp "$ROOT/README.md" "$dest/"
    for doc in README.ru.md CHANGELOG.md; do
        if [ -f "$ROOT/$doc" ]; then cp "$ROOT/$doc" "$dest/"; fi
    done
    if [ -f "$ROOT/assets/INSTALL.txt" ]; then
        cp "$ROOT/assets/INSTALL.txt" "$dest/"
        if sed --version >/dev/null 2>&1; then
            sed -i "s/__VERSION__/$VERSION/g" "$dest/INSTALL.txt"
        else
            sed -i '' "s/__VERSION__/$VERSION/g" "$dest/INSTALL.txt"
        fi
    fi
}

# ---------------- plugin-only package ----------------
PLUGIN="$WORK/plugin"
PLUGIN_MOD_DIR="$PLUGIN/BepInEx/plugins/SilksongCoop"
copy_mod_plugin_files "$PLUGIN_MOD_DIR"
cp "$ROOT/LICENSE" "$ROOT/THIRD-PARTY-NOTICES.md" "$PLUGIN_MOD_DIR/"
cp -r "$ROOT/LICENSES" "$PLUGIN_MOD_DIR/"

PLUGIN_ZIP="$OUT_DIR/SilksongCoop_v${VERSION}_plugin-only.zip"
rm -f "$PLUGIN_ZIP"
(cd "$PLUGIN" && zip -qr "$PLUGIN_ZIP" .)
echo "  -> $PLUGIN_ZIP"

# ---------------- Thunderstore package ----------------
TS="$WORK/thunderstore"
TS_MOD_DIR="$TS/plugins/SilksongCoop"
mkdir -p "$TS_MOD_DIR"

cp "$MOD_BIN/SilksongCoop.Mod.dll" "$CORE_BIN/SilksongCoop.Core.dll" "$TS_MOD_DIR/"
cp "$MOD_BIN/SilksongCoop.Mod.pdb" "$CORE_BIN/SilksongCoop.Core.pdb" "$TS_MOD_DIR/"
cp "$ROOT/assets/com.silksong.coop.cfg.example" "$TS_MOD_DIR/com.silksong.coop.cfg.example"

cp "$ROOT/assets/manifest.json" "$TS/manifest.json"
if command -v python3 >/dev/null 2>&1; then
    python3 -c "import json, sys; p=sys.argv[1]; v=sys.argv[2]; data=json.load(open(p)); data['version_number']=v; json.dump(data, open(p, 'w'), indent=2)" "$TS/manifest.json" "$VERSION"
else
    sed -i "s/\"version_number\": *\"[^\"]*\"/\"version_number\": \"$VERSION\"/" "$TS/manifest.json"
fi

cp "$ROOT/assets/icon.png" "$TS/icon.png"
cp "$ROOT/README.md" "$TS/README.md"
cp "$ROOT/CHANGELOG.md" "$TS/CHANGELOG.md"
cp "$ROOT/LICENSE" "$TS/LICENSE"

TS_ZIP="$OUT_DIR/SilksongCoop_v${VERSION}_Thunderstore.zip"
rm -f "$TS_ZIP"
(cd "$TS" && zip -qr "$TS_ZIP" .)
echo "  -> $TS_ZIP"

hash_files() {
    if command -v sha256sum >/dev/null 2>&1; then
        sha256sum "$@"
    else
        shasum -a 256 "$@"
    fi
}

write_bundle_skipped_manifest() {
    HASH_FILE="$OUT_DIR/SilksongCoop_v${VERSION}_SHA256SUMS.txt"
    (cd "$OUT_DIR" && hash_files "SilksongCoop_v${VERSION}_plugin-only.zip" "SilksongCoop_v${VERSION}_Thunderstore.zip" > "$HASH_FILE")
    cat "$HASH_FILE"
}

if [ "${SKIP_BUNDLE:-0}" = "1" ]; then
    echo "==> SKIP_BUNDLE=1 — skipping self-contained package"
    echo "==> SHA256"
    write_bundle_skipped_manifest
    exit 0
fi

# ---------------- self-contained (Windows) package ----------------
DEFAULT_BEPINEX_SHA="2af69fe0aaf821e95c4cd3e4d53860e667c54648f97dca6f971a5bcd3c22aa34"
if [ -n "${BEPINEX_ZIP:-}" ] && [ -z "${BEPINEX_SHA256:-}" ] && [ "${ALLOW_UNPINNED_BEPINEX:-0}" != "1" ]; then
    echo "error: BEPINEX_ZIP requires BEPINEX_SHA256 (set ALLOW_UNPINNED_BEPINEX=1 only for local tests)" >&2
    exit 1
fi

BEPINEX_SRC="${BEPINEX_ZIP:-}"
if [ -z "$BEPINEX_SRC" ] && [ -f "$ROOT/.cache/BepInEx_x64_${BEPINEX_VERSION}.0.zip" ]; then
    BEPINEX_SRC="$ROOT/.cache/BepInEx_x64_${BEPINEX_VERSION}.0.zip"
    echo "==> Using cached BepInEx $BEPINEX_VERSION"
elif [ -z "$BEPINEX_SRC" ]; then
    BEPINEX_SRC="$WORK/bepinex.zip"
    echo "==> Downloading BepInEx $BEPINEX_VERSION"
    curl -sSL --fail --retry 3 -o "$BEPINEX_SRC" "$BEPINEX_URL"
fi

ACTUAL_BEPINEX_SHA="$(hash_files "$BEPINEX_SRC" | awk '{print $1}')"
echo "    BepInEx SHA256: $ACTUAL_BEPINEX_SHA"
if [ -n "${BEPINEX_SHA256:-}" ]; then
    EXPECTED_BEPINEX_SHA="$(printf '%s' "$BEPINEX_SHA256" | tr '[:upper:]' '[:lower:]')"
    if [ "$ACTUAL_BEPINEX_SHA" != "$EXPECTED_BEPINEX_SHA" ]; then
        echo "error: BepInEx SHA256 mismatch (expected $EXPECTED_BEPINEX_SHA)" >&2
        exit 1
    fi
    echo "  [ok]   BepInEx SHA256 matches the pinned value"
elif [ -z "${BEPINEX_ZIP:-}" ]; then
    if [ "$ACTUAL_BEPINEX_SHA" != "$DEFAULT_BEPINEX_SHA" ]; then
        echo "error: downloaded BepInEx SHA256 does not match the built-in pin $DEFAULT_BEPINEX_SHA" >&2
        exit 1
    fi
    echo "  [ok]   downloaded BepInEx matches the built-in SHA256"
else
    echo "  [warn] BepInEx SHA256 is not pinned (ALLOW_UNPINNED_BEPINEX=1); do not publish this archive"
fi

WIN="$WORK/win"
mkdir -p "$WIN"
python3 - "$BEPINEX_SRC" "$WIN" <<'PYZIP'
import pathlib
import stat
import sys
import zipfile

archive_path, destination = sys.argv[1:]
with zipfile.ZipFile(archive_path) as archive:
    seen = set()
    for entry in archive.infolist():
        name = entry.orig_filename
        parts = name.rstrip("/").split("/")
        mode = stat.S_IFMT(entry.external_attr >> 16)
        if (not name or name != entry.filename or "\\" in name or
                any(part in ("", ".", "..") or ":" in part or
                    part.endswith((".", " ")) for part in parts) or
                mode not in (0, stat.S_IFREG, stat.S_IFDIR)):
            raise SystemExit(f"Unsafe BepInEx ZIP entry: {name!r}")
        key = "/".join(parts).casefold()
        if key in seen:
            raise SystemExit(f"Duplicate BepInEx ZIP entry: {name!r}")
        seen.add(key)
    archive.extractall(pathlib.Path(destination))
PYZIP

# Strip XML documentation files from BepInEx core
rm -f "$WIN/BepInEx/core/"*.xml 2>/dev/null || true

# Remove duplicate BepInEx changelog if present
rm -f "$WIN/changelog.txt" 2>/dev/null || true

# Ensure no active config exists in staging
rm -f "$WIN/BepInEx/config/com.silksong.coop.cfg" 2>/dev/null || true

# Copy mod plugin files into BepInEx/plugins/SilksongCoop
WIN_MOD_DIR="$WIN/BepInEx/plugins/SilksongCoop"
copy_mod_plugin_files "$WIN_MOD_DIR"

# Root of full ZIP contains only loader files (winhttp.dll, doorstop_config.ini, LICENSE, THIRD-PARTY-NOTICES.md, LICENSES/)
cp "$ROOT/LICENSE" "$ROOT/THIRD-PARTY-NOTICES.md" "$WIN/"
cp -r "$ROOT/LICENSES" "$WIN/"

FULL_ZIP="$OUT_DIR/SilksongCoop_v${VERSION}.zip"
rm -f "$FULL_ZIP"
(cd "$WIN" && zip -qr "$FULL_ZIP" .)
echo "  -> $FULL_ZIP"

echo "==> SHA256"
HASH_FILE="$OUT_DIR/SilksongCoop_v${VERSION}_SHA256SUMS.txt"
(cd "$OUT_DIR" && hash_files "SilksongCoop_v${VERSION}.zip" "SilksongCoop_v${VERSION}_plugin-only.zip" "SilksongCoop_v${VERSION}_Thunderstore.zip" > "$HASH_FILE")
cat "$HASH_FILE"

echo "==> Done"
