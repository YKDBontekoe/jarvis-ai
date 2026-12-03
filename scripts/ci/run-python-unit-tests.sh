#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "${repo_root}"

python3 -m unittest \
  tests/unit/altstore/test_generate_source.py \
  tests/unit/release/test_semver.py \
  tests/unit/release/test_orchestrate_checks.py \
  tests/unit/release/test_pr_discovery.py \
  tests/unit/compose/test_remote_up.py \
  tests/unit/compose/test_prepare_host.py
