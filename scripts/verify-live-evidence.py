#!/usr/bin/env python3
"""Verify completeness and integrity of release build and live matrix evidence."""

from __future__ import annotations

import argparse
from datetime import datetime, timezone
import hashlib
import json
from pathlib import Path
import re
import sys

REQUIRED_LIVE_CHECKS = (
    "steam_p2p",
    "udp_lan_or_vpn",
    "reconnect",
    "scene_change",
    "death_revive",
    "pickup_during_join",
    "save_before_after",
    "save_sharing_permissions",
    "windows_full_install",
    "plugin_only_upgrade",
)

HEX40_RE = re.compile(r"^[0-9a-f]{40}$")
HEX64_RE = re.compile(r"^[0-9a-f]{64}$")
STABLE_TAG_RE = re.compile(r"^v[0-9]+\.[0-9]+\.[0-9]+$")
RELEASE_TAG_RE = re.compile(r"^v[0-9]+\.[0-9]+\.[0-9]+(?:-beta\.[1-9][0-9]*)?$")
GAME_BUILD_RE = re.compile(r"^[1-9]\d*$")


def fail(message: str) -> None:
    raise ValueError(message)


def require(condition: bool, message: str) -> None:
    if not condition:
        fail(message)


def read_json_object(path: Path) -> dict:
    require(path.is_file(), f"Missing JSON file: {path}")
    try:
        data = json.loads(path.read_text(encoding="utf-8-sig"))
    except json.JSONDecodeError as exc:
        fail(f"Invalid JSON in {path}: {exc}")
    require(isinstance(data, dict), f"Expected a JSON object in {path}.")
    return data


def parse_utc(text: object, label: str) -> datetime:
    require(isinstance(text, str) and bool(text.strip()), f"{label} needs an ISO-8601 timestamp.")
    raw = text.strip()
    if raw.endswith(("Z", "z")):
        raw = raw[:-1] + "+00:00"
    try:
        dt = datetime.fromisoformat(raw)
    except ValueError as exc:
        fail(f"Invalid timestamp for {label}: {exc}")
    require(dt.tzinfo is not None, f"{label} needs an explicit UTC or offset timezone.")
    return dt.astimezone(timezone.utc)


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        while chunk := handle.read(65536):
            digest.update(chunk)
    return digest.hexdigest().lower()


def parse_checksum_manifest(path: Path, expected_names: set[str]) -> dict[str, str]:
    require(path.is_file(), f"Missing checksum manifest: {path}")
    hashes: dict[str, str] = {}
    for line in path.read_text(encoding="utf-8-sig").splitlines():
        if not line.strip():
            continue
        match = re.fullmatch(r"([0-9a-fA-F]{64})\s+\*?([^\s/\\]+)", line.strip())
        require(match is not None, f"Malformed checksum entry in {path}: {line}")
        digest, name = match.group(1).lower(), match.group(2)
        require(name not in hashes, f"Duplicate checksum entry for {name} in {path}.")
        hashes[name] = digest
    require(set(hashes.keys()) == expected_names, f"Checksum manifest {path} does not match expected archives.")
    return hashes


def verify_build_evidence(
    build: dict,
    *,
    expected_tag: str | None = None,
    expected_commit: str | None = None,
    require_stable_tag: bool = True,
) -> datetime:
    tag_re = STABLE_TAG_RE if require_stable_tag else RELEASE_TAG_RE
    tag = build.get("tag")
    require(isinstance(tag, str) and tag_re.fullmatch(tag) is not None, "build-evidence.json has invalid tag.")
    if expected_tag is not None:
        require(tag == expected_tag, f"build-evidence tag {tag!r} does not match expected {expected_tag!r}.")

    commit = build.get("commit")
    require(isinstance(commit, str) and HEX40_RE.fullmatch(commit.lower()) is not None,
            "build-evidence.json needs a 40-char commit SHA.")
    if expected_commit is not None:
        require(commit.lower() == expected_commit.lower(),
                f"build-evidence commit {commit} does not match expected {expected_commit}.")

    game_build = build.get("game_build")
    require(isinstance(game_build, str) and GAME_BUILD_RE.fullmatch(game_build) is not None,
            "build-evidence.json needs numeric Steam game_build.")

    game_hash = build.get("game_assembly_sha256")
    require(isinstance(game_hash, str) and HEX64_RE.fullmatch(game_hash.lower()) is not None,
            "build-evidence.json needs game_assembly_sha256.")

    manifest_hash = build.get("manifest_sha256")
    require(isinstance(manifest_hash, str) and HEX64_RE.fullmatch(manifest_hash.lower()) is not None,
            "build-evidence.json needs manifest_sha256.")

    run_id = build.get("run_id")
    run_attempt = build.get("run_attempt")
    require(type(run_id) is int and run_id > 0, "build-evidence.json needs positive integer run_id.")
    require(type(run_attempt) is int and run_attempt > 0, "build-evidence.json needs positive integer run_attempt.")

    require(isinstance(build.get("os"), str) and bool(build["os"].strip()), "build-evidence.json needs non-empty os.")
    verified_at = parse_utc(build.get("verified_at"), "build-evidence.verified_at")

    for field in ("mod_build", "game_bindings", "core_and_adapter_tests", "archive_verification"):
        require(build.get(field) == "pass", f"build-evidence.json requires {field} == 'pass'.")

    return verified_at


def verify_live_evidence(
    live: dict,
    build: dict,
    *,
    require_stable_tag: bool = True,
) -> None:
    verified_at = verify_build_evidence(build, require_stable_tag=require_stable_tag)

    for key in ("tag", "commit", "game_build", "manifest_sha256"):
        val = live.get(key)
        expected = build.get(key)
        require(isinstance(val, str) and isinstance(expected, str), f"live-verification.json needs string {key}.")
        if key in ("commit", "manifest_sha256"):
            require(val.lower() == expected.lower(), f"Live evidence {key} mismatch ({val} != {expected}).")
        else:
            require(val == expected, f"Live evidence {key} mismatch ({val!r} != {expected!r}).")

    for int_key in ("run_id", "run_attempt"):
        require(type(live.get(int_key)) is int and live.get(int_key) == build.get(int_key),
                f"Live evidence {int_key} mismatch.")

    checks = live.get("checks")
    require(isinstance(checks, dict) and set(checks.keys()) == set(REQUIRED_LIVE_CHECKS),
            "Live verification must cover all required matrix scenarios cleanly with no missing or extra keys.")

    now = datetime.now(timezone.utc)
    for name in REQUIRED_LIVE_CHECKS:
        entry = checks[name]
        require(isinstance(entry, dict), f"Live check {name} must be a JSON object.")
        require(entry.get("result") == "pass", f"Live check {name} did not pass (result={entry.get('result')!r}).")
        for text_field in ("os", "executor", "notes"):
            require(isinstance(entry.get(text_field), str) and bool(entry[text_field].strip()),
                    f"Live check {name} needs non-empty {text_field}.")
        tested_at = parse_utc(entry.get("tested_at"), f"checks.{name}.tested_at")
        require(verified_at < tested_at <= now, f"Live check {name} timestamp must be after the CI build and at or before now.")


def verify_binding_report(report_path: Path) -> None:
    require(report_path.is_file(), f"Missing binding report: {report_path}")
    text = report_path.read_text(encoding="utf-8", errors="replace")
    require(re.search(r"Verified\s+[1-9]\d*\s+game method bindings\s+and\s+[1-9]\d*\s+fields\.?", text) is not None,
            f"Binding report {report_path} does not match SilksongCoop.BindingCheck verification output.")
    require("error" not in text.lower() and "missing" not in text.lower() and "mismatch" not in text.lower(),
            f"Binding report {report_path} contains binding errors.")


def verify_dist_dir(dist_dir: Path, build: dict) -> None:
    tag = build["tag"]
    sums_path = dist_dir / f"SilksongCoop_{tag}_SHA256SUMS.txt"
    require(sha256_file(sums_path) == build["manifest_sha256"].lower(),
            f"Checksum manifest SHA-256 does not match build-evidence.json ({sums_path}).")
    expected_zips = {
        f"SilksongCoop_{tag}.zip",
        f"SilksongCoop_{tag}_plugin-only.zip",
        f"SilksongCoop_{tag}_Thunderstore.zip",
    }
    hashes = parse_checksum_manifest(sums_path, expected_zips)
    for name, expected_digest in hashes.items():
        archive = dist_dir / name
        require(archive.is_file(), f"Missing release archive: {archive}")
        require(sha256_file(archive) == expected_digest, f"Archive SHA-256 mismatch for {name}.")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Verify Silksong Co-op build and live verification evidence.")
    parser.add_argument("--live-json", type=Path, required=True, help="Path to live-verification.json")
    parser.add_argument("--build-evidence", type=Path, required=True, help="Path to build-evidence.json")
    parser.add_argument("--binding-report", type=Path, default=None, help="Optional SilksongCoop.BindingCheck output log")
    parser.add_argument("--dist-dir", type=Path, default=None, help="Optional release archive directory")
    parser.add_argument("--allow-prerelease", action="store_true", help="Allow vX.Y.Z-beta.N tags when checking beta evidence")
    args = parser.parse_args(argv)

    try:
        build = read_json_object(args.build_evidence)
        live = read_json_object(args.live_json)
        verify_live_evidence(live, build, require_stable_tag=not args.allow_prerelease)
        if args.binding_report is not None:
            verify_binding_report(args.binding_report)
        if args.dist_dir is not None:
            verify_dist_dir(args.dist_dir, build)
    except ValueError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1

    print(f"Verified build-evidence and all {len(REQUIRED_LIVE_CHECKS)} live matrix checks for {build['tag']} ({build['commit'][:12]}).")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
