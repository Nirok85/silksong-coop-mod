#!/usr/bin/env bash
# Bash entry point for the shared PowerShell packager (PowerShell 7+).
# ManagedDir="/path/to/Hollow Knight Silksong_Data/Managed" ./scripts/package-release.sh [output-dir]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
if ! command -v pwsh >/dev/null 2>&1; then
    echo "error: PowerShell 7 (pwsh) is required for release packaging" >&2
    exit 1
fi
if [ "$#" -gt 1 ]; then
    echo "usage: $0 [output-dir]" >&2
    exit 2
fi

args=(-NoProfile -File "$ROOT/scripts/package-release.ps1")
if [ "$#" -eq 1 ]; then args+=(-OutputDir "$1"); fi
if [ "${SKIP_BUNDLE:-0}" = 1 ]; then args+=(-SkipBundle); fi
if [ "${ALLOW_UNPINNED_BEPINEX:-0}" = 1 ]; then args+=(-AllowUnpinnedBepInEx); fi
if [ "${NO_RESTORE:-0}" = 1 ]; then args+=(-NoRestore); fi
exec pwsh "${args[@]}"
