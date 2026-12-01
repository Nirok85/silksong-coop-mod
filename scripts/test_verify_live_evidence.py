#!/usr/bin/env python3
"""Unit tests for scripts/verify-live-evidence.py."""

from datetime import datetime, timedelta, timezone
import hashlib
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

SCRIPT_PATH = Path(__file__).resolve().parent / "verify-live-evidence.py"
SPEC = importlib.util.spec_from_file_location("verify_live_evidence", SCRIPT_PATH)
assert SPEC and SPEC.loader
MOD = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MOD)


def make_build(dist_dir: Path | None = None, tag: str = "v4.0.4") -> dict:
    manifest_sha = "b" * 64
    if dist_dir is not None:
        lines = []
        for name in (
            f"SilksongCoop_{tag}.zip",
            f"SilksongCoop_{tag}_plugin-only.zip",
            f"SilksongCoop_{tag}_Thunderstore.zip",
        ):
            payload = f"payload:{name}".encode("utf-8")
            (dist_dir / name).write_bytes(payload)
            digest = hashlib.sha256(payload).hexdigest().lower()
            lines.append(f"{digest}  {name}")
        sums_path = dist_dir / f"SilksongCoop_{tag}_SHA256SUMS.txt"
        sums_path.write_text("\n".join(lines) + "\n", encoding="utf-8")
        manifest_sha = hashlib.sha256(sums_path.read_bytes()).hexdigest().lower()

    return {
        "tag": tag,
        "run_id": 12345,
        "run_attempt": 1,
        "commit": "a" * 40,
        "game_build": "22479045",
        "game_assembly_sha256": "c" * 64,
        "os": "Linux/X64",
        "verified_at": "2025-12-01T12:00:00Z",
        "mod_build": "pass",
        "game_bindings": "pass",
        "core_and_adapter_tests": "pass",
        "archive_verification": "pass",
        "manifest_sha256": manifest_sha,
    }


def make_live(build: dict) -> dict:
    return {
        "tag": build["tag"],
        "commit": build["commit"],
        "game_build": build["game_build"],
        "manifest_sha256": build["manifest_sha256"],
        "run_id": build["run_id"],
        "run_attempt": build["run_attempt"],
        "checks": {
            name: {
                "result": "pass",
                "os": "Windows 11 + Linux",
                "executor": "Nirok",
                "tested_at": "2025-12-01T13:00:00Z",
                "notes": f"Verified {name} on two clients.",
            }
            for name in MOD.REQUIRED_LIVE_CHECKS
        },
    }


class VerifyLiveEvidenceTests(unittest.TestCase):
    def test_valid_evidence_binding_report_and_dist_pass(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            dist = root / "dist"
            dist.mkdir()
            build = make_build(dist)
            live = make_live(build)
            build_path = root / "build-evidence.json"
            live_path = root / "live-verification.json"
            report_path = root / "binding.txt"
            build_path.write_text(json.dumps(build), encoding="utf-8")
            live_path.write_text(json.dumps(live), encoding="utf-8")
            report_path.write_text("Verified 43 game method bindings and 7 fields.\n",
                                   encoding="utf-8")

            rc = MOD.main([
                "--live-json", str(live_path),
                "--build-evidence", str(build_path),
                "--binding-report", str(report_path),
                "--dist-dir", str(dist),
            ])
            self.assertEqual(rc, 0)

    def test_missing_executor_is_rejected(self) -> None:
        build = make_build()
        live = make_live(build)
        live["checks"]["steam_p2p"]["executor"] = ""
        with self.assertRaisesRegex(ValueError, "executor"):
            MOD.verify_live_evidence(live, build)

    def test_pending_check_is_rejected(self) -> None:
        build = make_build()
        live = make_live(build)
        live["checks"]["reconnect"]["result"] = "pending"
        with self.assertRaisesRegex(ValueError, "did not pass"):
            MOD.verify_live_evidence(live, build)

    def test_prerelease_tag_rejected_for_stable(self) -> None:
        build = make_build()
        build["tag"] = "v4.0.4-beta.2"
        live = make_live(build)
        with self.assertRaisesRegex(ValueError, "invalid tag"):
            MOD.verify_live_evidence(live, build, require_stable_tag=True)
        # Allowed only when prerelease check is explicitly requested
        MOD.verify_live_evidence(live, build, require_stable_tag=False)

    def test_beta_archive_names_include_the_full_tag(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            directory = Path(tmp)
            build = make_build(directory, tag="v4.0.4-beta.2")
            MOD.verify_live_evidence(make_live(build), build, require_stable_tag=False)
            MOD.verify_dist_dir(directory, build)
            beta = directory / "SilksongCoop_v4.0.4-beta.2.zip"
            beta.rename(directory / "SilksongCoop_v4.0.4.zip")
            with self.assertRaisesRegex(ValueError, "Missing release archive"):
                MOD.verify_dist_dir(directory, build)

    def test_timestamp_must_be_after_build_and_at_or_before_now(self) -> None:
        build = make_build()
        live = make_live(build)
        future = datetime.now(timezone.utc) + timedelta(days=1)
        for tested_at in ("2025-12-01T11:59:59Z", build["verified_at"], future.isoformat()):
            with self.subTest(tested_at=tested_at):
                live["checks"]["death_revive"]["tested_at"] = tested_at
                with self.assertRaisesRegex(ValueError, "after the CI build and at or before now"):
                    MOD.verify_live_evidence(live, build)

    def test_template_example_fails_verification(self) -> None:
        example_path = SCRIPT_PATH.parent.parent / "docs" / "live-verification.example.json"
        build = make_build()
        live = MOD.read_json_object(example_path)
        with self.assertRaises(ValueError):
            MOD.verify_live_evidence(live, build)


if __name__ == "__main__":
    unittest.main()
