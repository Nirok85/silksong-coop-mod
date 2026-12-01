#!/usr/bin/env python3
"""Verify the stable tag's CI archives and the live checks performed on them."""

import argparse
import base64
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
from tempfile import TemporaryDirectory

REPOSITORY = "Nirok85/silksong-coop-mod"
ROOT = Path(__file__).resolve().parents[1]
PUBLISH_WORKFLOW = f"{REPOSITORY}/.github/workflows/publish-stable.yml@refs/heads/master"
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


def verify_publish_environment() -> None:
    environment = json.loads(gh("api", f"repos/{REPOSITORY}/environments/silksong-stable-release"))
    rules = environment.get("protection_rules", [])
    require(any(rule.get("type") == "required_reviewers" and
                rule.get("prevent_self_review") is True and rule.get("reviewers") for rule in rules),
            "Configure independent reviewers and prevent self-review in the silksong-stable-release environment.")


def verify_run(run: dict, tag: str, commit: str) -> None:
    workflow = str(run.get("path", "")).split("@", maxsplit=1)[0]
    require(workflow == ".github/workflows/ci.yml", "Use a run of the Build and Test workflow.")
    require(run.get("head_sha") == commit and run.get("head_branch") == tag,
            "CI must run on the stable tag itself at its exact commit.")
    require(run.get("event") in ("push", "workflow_dispatch"), "Use a release tag CI run.")
    require(run.get("status") == "completed" and run.get("conclusion") == "success", "CI must pass.")


def verify_jobs(run: dict) -> None:
    jobs = json.loads(gh("api", f"repos/{REPOSITORY}/actions/runs/{run['id']}/attempts/{run['run_attempt']}/jobs"))
    game_jobs = [job for job in jobs["jobs"] if job["name"] == "Mod - compile against game assemblies (self-hosted)"]
    require(len(game_jobs) == 1 and game_jobs[0].get("conclusion") == "success" and
            "silksong" in game_jobs[0].get("labels", []), "The protected game-backed Mod job must pass.")
    steps = {step["name"]: step["conclusion"] for step in game_jobs[0]["steps"]}
    for name in ("Run full release preflight against game assemblies", "Package stable tag and record verification",
                 "Upload stable archives and build evidence"):
        require(steps.get(name) == "success", f"The Mod job must pass: {name}.")


def parse_time(value: str) -> datetime:
    parsed = datetime.fromisoformat(value)
    require(parsed.utcoffset() is not None, "A timestamp must include a time zone.")
    return parsed


def verify_notes(notes: Path, version: str, commit: str, directory: Path) -> None:
    source = json.loads(gh("api", f"repos/{REPOSITORY}/contents/CHANGELOG.md?ref={commit}"))
    changelog = directory / "CHANGELOG.md"
    changelog.write_bytes(base64.b64decode(source["content"]))
    generated = subprocess.check_output(
        ["pwsh", "-NoProfile", "-File", str(ROOT / "scripts/release-notes.ps1"), "-Version", version,
         "-ChangelogPath", str(changelog)], text=True,
    )
    require(bool(generated.strip()) and notes.read_text(encoding="utf-8-sig").strip() == generated.strip(),
            "Release notes must match the stable entry in the tagged CHANGELOG.md.")


def verify_assets(directory: Path, tag: str, commit: str, run: dict) -> tuple[dict, list[Path]]:
    build = read_object(directory / "build-evidence.json")
    require(build.get("tag") == tag and build.get("commit") == commit, "Build evidence must match the stable tag.")
    require(build.get("run_id") == run["id"] and build.get("run_attempt") == run["run_attempt"],
            "Build evidence must identify the verified CI attempt.")
    verified = parse_time(build["verified_at"])
    require(parse_time(run["run_started_at"]) <= verified <= parse_time(run["updated_at"]),
            "Build evidence time must fall within the verified CI run.")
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
    expected_files = archive_names | {sums.name, "build-evidence.json"}
    optional_files = {"binding-report.txt"}
    actual_files = {path.name for path in directory.iterdir()}
    require(expected_files <= actual_files <= (expected_files | optional_files) and
            all(path.is_file() for path in directory.iterdir()), "CI artifact must contain only the expected files.")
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
    subprocess.run(["pwsh", "-NoProfile", "-File", str(ROOT / "scripts/verify-artifacts.ps1"),
                    "-Version", tag[1:], "-Directory", str(directory), "-ExpectedCommit", commit], check=True)
    return build, [*archives, sums]


def verify_smoke(smoke: dict, build: dict) -> None:
    for key in ("tag", "commit", "game_build", "manifest_sha256", "run_id", "run_attempt"):
        require(smoke.get(key) == build[key], f"Live verification must match CI {key}.")
    checks = smoke.get("checks")
    require(isinstance(checks, dict) and set(checks) == set(REQUIRED_CHECKS),
            "Live evidence must contain the complete stable check matrix.")
    for name in REQUIRED_CHECKS:
        check = checks.get(name)
        require(isinstance(check, dict) and check.get("result") == "pass", f"Live check {name} must pass.")
        for field in ("os", "executor", "notes"):
            require(isinstance(check.get(field), str) and bool(check[field].strip()), f"Live check {name} needs {field}.")
        try:
            observed = parse_time(check["tested_at"])
            require(parse_time(build["verified_at"]) < observed <= datetime.now(timezone.utc),
                    f"Live check {name} must test the CI archives after packaging.")
        except (KeyError, TypeError, ValueError) as error:
            raise ValueError(f"Live check {name} needs a valid test time after the build.") from error


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("tag", help="Stable vX.Y.Z tag")
    parser.add_argument("--run", required=True, type=int, help="Successful CI run ID for the tag")
    parser.add_argument("--smoke", required=True, type=Path, help="Manual verification JSON for the CI archives")
    parser.add_argument("--notes", required=True, type=Path, help="Release notes generated from the stable tag")
    parser.add_argument("--publish", action="store_true", help="Create the stable release after verification")
    args = parser.parse_args()
    require(bool(re.fullmatch(r"v\d+\.\d+\.\d+", args.tag)), "Use a stable vX.Y.Z tag.")
    require(args.run > 0, "Pass a positive CI run ID.")
    require(args.notes.is_file(), "Pass the release notes using --notes.")
    if args.publish:
        require(os.environ.get("GITHUB_ACTIONS") == "true" and
                os.environ.get("GITHUB_WORKFLOW_REF") == PUBLISH_WORKFLOW,
                "Stable publication must run through the protected Publish stable workflow on master.")
        verify_publish_environment()

    tag = json.loads(gh("api", f"repos/{REPOSITORY}/git/ref/tags/{args.tag}"))
    commit = json.loads(gh("api", f"repos/{REPOSITORY}/commits/{args.tag}"))["sha"]
    require(tag.get("ref") == f"refs/tags/{args.tag}", "The stable tag must exist on GitHub.")
    run = json.loads(gh("api", f"repos/{REPOSITORY}/actions/runs/{args.run}"))
    verify_run(run, args.tag, commit)
    verify_jobs(run)

    with TemporaryDirectory(prefix="silksong-stable-") as temp:
        directory = Path(temp)
        archives = directory / "archives"
        gh("run", "download", str(args.run), "--repo", REPOSITORY, "--name", "silksong-stable", "--dir", str(archives))
        build, assets = verify_assets(archives, args.tag, commit, run)
        verify_smoke(read_object(args.smoke), build)
        verify_notes(args.notes, args.tag[1:], commit, directory)
        cmd = [
            sys.executable,
            str(ROOT / "scripts/verify-live-evidence.py"),
            "--live-json", str(args.smoke),
            "--build-evidence", str(archives / "build-evidence.json"),
            "--dist-dir", str(archives),
        ]
        binding_report = archives / "binding-report.txt"
        if binding_report.is_file():
            cmd.extend(["--binding-report", str(binding_report)])
        subprocess.run(cmd, check=True)
        print(f"Verified {args.tag} at {commit} from {run['html_url']}.")
        if args.publish:
            evidence = directory / "live-verification.json"
            evidence.write_bytes(args.smoke.read_bytes())
            # Fail closed if a published release or a draft already occupies this tag.
            releases = gh("api", "--paginate", f"repos/{REPOSITORY}/releases?per_page=100",
                          "--jq", ".[].tag_name").splitlines()
            require(args.tag not in releases, "A release or draft already exists for the stable tag.")
            remote_commit = json.loads(gh("api", f"repos/{REPOSITORY}/commits/{args.tag}"))["sha"]
            require(remote_commit == commit, "The stable tag changed during verification.")
            print(gh(
                "release", "create", args.tag, "--repo", REPOSITORY,
                "--verify-tag", "--latest", "--title", f"Silksong Co-op {args.tag}",
                "--notes-file", str(args.notes),
                *(str(path) for path in [*assets, archives / "build-evidence.json", evidence]),
            ).strip())


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, TypeError, KeyError, subprocess.CalledProcessError) as error:
        raise SystemExit(f"Stable release blocked: {error}") from error
