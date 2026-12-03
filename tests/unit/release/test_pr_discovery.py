"""Run the actual release workflow step against delayed/paginated GitHub responses."""
import json
import os
import shutil
import subprocess
import tempfile
import textwrap
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[3]
SHA = "a" * 40
MERGED = {"number": 165, "merged_at": "2026-12-02T16:43:54Z", "merge_commit_sha": SHA,
          "base": {"ref": "main"}, "body": "## SemVer impact\n- [x] **SemVer bump: minor**"}


@unittest.skipUnless(shutil.which("jq"), "The release step requires jq")
class PullRequestDiscoveryTests(unittest.TestCase):
    def run_step(self, responses):
        workflow = (ROOT / ".github/workflows/create-release-tag.yml").read_text()
        step = workflow.split("      - name: Load merged pull request body\n", 1)[1]
        step = step.split("\n      - name:", 1)[0]
        script = textwrap.dedent(step.split("        run: |\n", 1)[1])
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "responses.json").write_text(json.dumps(responses))
            bin_dir = root / "bin"
            bin_dir.mkdir()
            gh = bin_dir / "gh"
            gh.write_text("#!/usr/bin/env python3\n" + textwrap.dedent('''\
                import json
                import os
                import sys
                from pathlib import Path
                root = Path(os.environ["TEST_ROOT"])
                calls = root / "calls"
                count = int(calls.read_text()) if calls.exists() else 0
                calls.write_text(str(count + 1))
                responses = json.loads((root / "responses.json").read_text())
                response = responses[min(count, len(responses) - 1)]
                if isinstance(response, int):
                    sys.exit(response)
                print(json.dumps(response))
                '''))
            sleep = bin_dir / "sleep"
            sleep.write_text('#!/bin/sh\nprintf "wait\\n" >> "$TEST_ROOT/waits"\n')
            gh.chmod(0o755)
            sleep.chmod(0o755)
            result = subprocess.run(["bash", "-c", script], cwd=root, capture_output=True, text=True, timeout=15,
                                    env={**os.environ, "PATH": str(bin_dir) + os.pathsep + os.environ["PATH"],
                                         "TEST_ROOT": str(root), "GITHUB_REPOSITORY": "owner/repo",
                                         "GITHUB_SHA": SHA, "GITHUB_OUTPUT": str(root / "output")})
            output = (root / "output").read_text() if (root / "output").exists() else ""
            body = (root / "pr-body.md").read_text() if (root / "pr-body.md").exists() else None
            waits = (root / "waits").read_text().count("wait") if (root / "waits").exists() else 0
            return result, output, body, int((root / "calls").read_text()), waits

    def test_waits_until_the_merge_is_associated_and_preserves_the_body(self):
        result, output, body, calls, waits = self.run_step([[[]], [[]], [[MERGED]]])
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("found=true\nnumber=165\n", output)
        self.assertEqual(MERGED["body"], body)
        self.assertEqual((3, 2), (calls, waits))

    def test_selects_the_matching_merged_main_pr_across_pages(self):
        unrelated = [{**MERGED, "merged_at": None}, {**MERGED, "merge_commit_sha": "b" * 40},
                     {**MERGED, "base": {"ref": "develop"}}]
        result, output, _, calls, waits = self.run_step([[unrelated, [MERGED]]])
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("number=165", output)
        self.assertEqual((1, 0), (calls, waits))

    def test_direct_push_still_skips_after_bounded_retries_with_a_warning(self):
        result, output, body, calls, waits = self.run_step([[[]]])
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("found=false\n", output)
        self.assertIsNone(body)
        self.assertIn("::warning::", result.stdout)
        self.assertEqual((12, 11), (calls, waits))

    def test_api_failure_is_not_reported_as_a_missing_pr(self):
        result, output, body, calls, waits = self.run_step([1])
        self.assertNotEqual(0, result.returncode)
        self.assertEqual("", output)
        self.assertIsNone(body)
        self.assertEqual((1, 0), (calls, waits))
