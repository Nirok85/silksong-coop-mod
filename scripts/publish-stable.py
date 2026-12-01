#!/usr/bin/env python3
"""Verify the stable tag's CI archives and the live checks performed on them."""

import argparse
from datetime import datetime
import hashlib
import json
from pathlib import Path
import re
import subprocess
from tempfile import TemporaryDirectory

REPOSITORY = "Nirok85/silksong-coop-mod"
REQUIRED_CHECKS = (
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


def gh(*args: str) -> str:
    return subprocess.check_output(["gh", *args], text=True)


def sha256(path: Path) -> str:
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def read_object(path: Path) -> dict:
    value = json.loads(path.read_text(encoding="utf-8-sig"))
    if not isinstance(value, dict):
        raise ValueError(f"{path.name} must contain a JSON object")
    return value


def require(condition: bool, message: str) -> None:
    if not condition:
        raise ValueError(message)


def verify_run(run: dict, commit: str) -> None:
    workflow = str(run.get("path", "")).split("@", maxsplit=1)[0]
    require(workflow == ".github/workflows/ci.yml", "Use a run of the Build and Test workflow.")
    require(run.get("head_sha") == commit, "CI did not build the stable tag's commit.")
    require(run.get("event") in ("push", "workflow_dispatch"), "Use a release tag CI run.")
    require(run.get("status") == "completed" and run.get("conclusion") == "success", "CI must pass.")


def verify_assets(directory: Path, tag: str, commit: str) -> tuple[dict, list[Path]]:
    build = read_object(directory / "build-evidence.json")
    require(build.get("tag") == tag and build.get("commit") == commit, "Build evidence must match the stable tag.")
    require(bool(re.fullmatch(r"[1-9]\d*", str(build.get("game_build", "")))), "Build evidence needs the Steam build ID.")
    require(bool(build.get("os")) and bool(build.get("verified_at")), "Build evidence needs the runner OS and time.")
    require(
        bool(re.fullmatch(r"[0-9a-f]{64}", str(build.get("game_assembly_sha256", "")))),
        "Build evidence needs the game assembly SHA-256.",
    )
    for check in ("mod_build", "game_bindings", "core_and_adapter_tests", "archive_verification"):
        require(build.get(check) == "pass", f"Build evidence is missing a pass for {check}.")

    base = f"SilksongCoop_{tag}"
    archive_names = {f"{base}{suffix}.zip" for suffix in ("", "_plugin-only", "_Thunderstore")}
    sums = directory / f"{base}_SHA256SUMS.txt"
    require(sha256(sums) == build.get("manifest_sha256"), "The checksum manifest differs from the CI evidence.")
    hashes = {}
    for line in sums.read_text(encoding="utf-8-sig").splitlines():
        if not line.strip():
            continue
        match = re.fullmatch(r"([0-9a-fA-F]{64})\s+\*?([^/\\]+)", line)
        require(match is not None, "Invalid archive checksum entry.")
        checksum, name = match.groups()
        require(name not in hashes, f"Duplicate checksum for {name}.")
        hashes[name] = checksum.lower()

    require(hashes.keys() == archive_names, "The checksum manifest must list all three release ZIPs.")
    archives = [directory / name for name in sorted(archive_names)]
    for archive in archives:
        require(sha256(archive) == hashes[archive.name], f"SHA-256 mismatch for {archive.name}.")
    return build, [*archives, sums]


def verify_smoke(smoke: dict, build: dict) -> None:
    for key in ("tag", "commit", "game_build", "manifest_sha256"):
        require(smoke.get(key) == build[key], f"Live verification must match CI {key}.")
    checks = smoke.get("checks")
    require(isinstance(checks, dict), "Live verification needs a checks object.")
    for name in REQUIRED_CHECKS:
        check = checks.get(name)
        require(isinstance(check, dict) and check.get("result") == "pass", f"Live check {name} must pass.")
        for field in ("os", "notes"):
            require(isinstance(check.get(field), str) and bool(check[field].strip()), f"Live check {name} needs {field}.")
        try:
            observed = datetime.fromisoformat(check["tested_at"])
            require(observed.utcoffset() is not None, f"Live check {name} needs a time zone.")
            require(
                observed >= datetime.fromisoformat(build["verified_at"]),
                f"Live check {name} must test the CI archives.",
            )
        except (KeyError, TypeError, ValueError) as error:
            raise ValueError(f"Live check {name} needs a valid test time after the build.") from error


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("tag", help="Stable vX.Y.Z tag")
    parser.add_argument("--run", required=True, type=int, help="Successful CI run ID for the tag")
    parser.add_argument("--smoke", required=True, type=Path, help="Manual verification JSON for the CI archives")
    parser.add_argument("--notes", type=Path, help="Release notes file, required with --publish")
    parser.add_argument("--publish", action="store_true", help="Create the stable release after verification")
    args = parser.parse_args()
    require(bool(re.fullmatch(r"v\d+\.\d+\.\d+", args.tag)), "Use a stable vX.Y.Z tag.")
    require(args.run > 0, "Pass a positive CI run ID.")
    if args.publish:
        require(args.notes is not None and args.notes.is_file(), "Pass the release notes using --notes.")

    tag = json.loads(gh("api", f"repos/{REPOSITORY}/git/ref/tags/{args.tag}"))
    commit = json.loads(gh("api", f"repos/{REPOSITORY}/commits/{args.tag}"))["sha"]
    require(tag.get("ref") == f"refs/tags/{args.tag}", "The stable tag must exist on GitHub.")
    run = json.loads(gh("api", f"repos/{REPOSITORY}/actions/runs/{args.run}"))
    verify_run(run, commit)

    with TemporaryDirectory(prefix="silksong-stable-") as temp:
        directory = Path(temp)
        gh("run", "download", str(args.run), "--repo", REPOSITORY, "--name", "silksong-stable", "--dir", temp)
        build, assets = verify_assets(directory, args.tag, commit)
        verify_smoke(read_object(args.smoke), build)
        print(f"Verified {args.tag} at {commit} from {run['html_url']}.")
        if args.publish:
            evidence = directory / "live-verification.json"
            evidence.write_bytes(args.smoke.read_bytes())
            print(gh(
                "release", "create", args.tag, "--repo", REPOSITORY,
                "--verify-tag", "--latest", "--title", f"Silksong Co-op {args.tag}",
                "--notes-file", str(args.notes),
                *(str(path) for path in [*assets, directory / "build-evidence.json", evidence]),
            ).strip())


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, KeyError, subprocess.CalledProcessError) as error:
        raise SystemExit(f"Stable release blocked: {error}") from error
