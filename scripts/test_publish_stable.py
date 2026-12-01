#!/usr/bin/env python3
"""Exercise the stable verifier entry point with local CI fixtures."""

import base64
import contextlib
import io
import json
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

from test_verify_live_evidence import make_build, make_live

SCRIPT = Path(__file__).with_name("publish-stable.py").resolve()


class PublishStableTests(unittest.TestCase):
    def exercise_entry_point(self, *, include_binding_report: bool) -> str:
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            notes = root / "notes.md"
            notes.write_text("Test release notes.\n", encoding="utf-8")
            smoke = root / "live.json"
            build = make_build(tag="v3.2.1")
            tag, commit = build["tag"], build["commit"]
            run = {
                "id": build["run_id"],
                "run_attempt": build["run_attempt"],
                "path": ".github/workflows/ci.yml",
                "head_sha": commit,
                "head_branch": tag,
                "event": "push",
                "status": "completed",
                "conclusion": "success",
                "run_started_at": "2025-12-01T11:00:00Z",
                "updated_at": "2025-12-01T12:05:00Z",
                "html_url": "https://example.invalid/ci",
            }
            jobs = {"jobs": [{
                "name": "Mod - compile against game assemblies (self-hosted)",
                "conclusion": "success",
                "labels": ["silksong"],
                "steps": [{"name": name, "conclusion": "success"} for name in (
                    "Run full release preflight against game assemblies",
                    "Package release tag and record verification",
                    "Upload release archives and build evidence",
                )],
            }]}

            def check_output(cmd: list[str], *, text: bool) -> str:
                self.assertTrue(text)
                if cmd[0] == "pwsh":
                    self.assertEqual(Path(cmd[3]).name, "release-notes.ps1")
                    self.assertEqual(cmd[5], "3.2.1")
                    return notes.read_text(encoding="utf-8")
                self.assertEqual(cmd[0], "gh")
                if cmd[1:3] == ["run", "download"]:
                    self.assertEqual(cmd[cmd.index("--name") + 1], "silksong-stable")
                    archives = Path(cmd[cmd.index("--dir") + 1])
                    archives.mkdir()
                    evidence = make_build(archives, tag)
                    (archives / "build-evidence.json").write_text(json.dumps(evidence), encoding="utf-8")
                    if include_binding_report:
                        (archives / "binding-report.txt").write_text(
                            "Verified 43 game method bindings and 7 fields.\n", encoding="utf-8",
                        )
                    smoke.write_text(json.dumps(make_live(evidence)), encoding="utf-8")
                    return ""
                endpoint = cmd[2]
                if endpoint.endswith(f"/git/ref/tags/{tag}"):
                    return json.dumps({"ref": f"refs/tags/{tag}"})
                if endpoint.endswith(f"/commits/{tag}"):
                    return json.dumps({"sha": commit})
                if endpoint.endswith("/jobs"):
                    return json.dumps(jobs)
                if endpoint.endswith(f"/actions/runs/{run['id']}"):
                    return json.dumps(run)
                if endpoint.endswith(f"/contents/CHANGELOG.md?ref={commit}"):
                    return json.dumps({"content": base64.b64encode(notes.read_bytes()).decode()})
                self.fail(f"Unexpected command: {cmd}")

            real_run = subprocess.run

            def run_command(cmd: list[str], *, check: bool) -> subprocess.CompletedProcess:
                self.assertTrue(check)
                if cmd[0] == "pwsh":
                    self.assertEqual(Path(cmd[3]).name, "verify-artifacts.ps1")
                    self.assertEqual(cmd[5], "3.2.1")
                    self.assertEqual(cmd[-2:], ["-ExpectedCommit", commit])
                    return subprocess.CompletedProcess(cmd, 0)
                self.assertEqual(cmd[0], sys.executable)
                self.assertEqual(Path(cmd[1]).name, "verify-live-evidence.py")
                self.assertEqual(Path(cmd[cmd.index("--binding-report") + 1]).name, "binding-report.txt")
                return real_run(cmd, check=True, capture_output=True, text=True)

            output = io.StringIO()
            args = [str(SCRIPT), tag, "--run", str(run["id"]), "--smoke", str(smoke), "--notes", str(notes)]
            with patch.object(sys, "argv", args), patch.object(subprocess, "check_output", side_effect=check_output), \
                 patch.object(subprocess, "run", side_effect=run_command), contextlib.redirect_stdout(output):
                runpy.run_path(str(SCRIPT), run_name="__main__")
            return output.getvalue()

    def test_entry_point_verifies_tag_evidence(self) -> None:
        self.assertIn("Verified v3.2.1", self.exercise_entry_point(include_binding_report=True))

    def test_entry_point_requires_binding_report(self) -> None:
        with self.assertRaisesRegex(SystemExit, "must contain binding-report.txt"):
            self.exercise_entry_point(include_binding_report=False)


if __name__ == "__main__":
    unittest.main()
