# Testing

## Unit tests (.NET)

```sh
dotnet test --project tests/unit/Jarvis.UnitTests/Jarvis.UnitTests.csproj
```

Covers domain rules, agents, endpoints helpers, compaction, MCP redaction, and related logic.

The .NET suites use xunit.v3 on Microsoft.Testing.Platform (opted in through `global.json`), so pass the project with
`--project`; the old positional path form is rejected. xUnit1051 (use `TestContext.Current.CancellationToken`) is
advisory in `tests/.editorconfig` until the existing call sites are migrated; new tests should follow it.

## Python unit tests (release/altstore, generated production Compose)

```sh
scripts/ci/run-python-unit-tests.sh
python3 -m unittest tests/unit/compose/test_production_compose.py   # needs a .NET 10 SDK (or Docker) and docker compose
python3 -m unittest tests/unit/compose/test_remote_up.py           # failure ordering with Docker/Compose stubs
python3 -m unittest tests/unit/compose/test_prepare_host.py        # private disk cache on fresh/existing hosts
python3 -m unittest tests/integration/compose/test_mcp_cache.py    # disk cache execution/reuse, ephemeral session homes
python3 -m unittest tests/integration/compose/test_temporal_bootstrap.py  # disposable production Temporal stack
python3 -m unittest tests/integration/compose/test_browser_bootstrap.py   # real browser + proxy, public page only
```

## Integration tests

The production Temporal bootstrap check uses the AppHost-generated Compose file with a unique project name and
disposable volumes. It starts only Temporal/PostgreSQL and the setup jobs, verifies both fresh and existing namespace
bootstrap, and checks frontend health from the application network while the server is attached to two networks.
It publishes no ports and removes its stack and volumes afterwards. The backend CI job runs it after Compose checks.

Requires Docker (Testcontainers + pgvector image):

```sh
dotnet test --project tests/integration/Jarvis.IntegrationTests/Jarvis.IntegrationTests.csproj
```

## Flutter

```sh
cd apps/mobile && flutter test
```

## End-to-end (Node)

Fixtures under `tests/e2e/`:

| Script | Covers |
|--------|--------|
| `local_fixture_flow.mjs` | Streaming, tools, approvals, memory, reminders, Temporal task |
| `channels_flow.mjs` | WhatsApp Cloud/Signal photos, files and text with `fake_channels.mjs` (QR linking is covered by unit and widget tests) |
| `platform_flow.mjs` | A2A, devices, voice options; `JARVIS_PLATFORM_CHAT=1` for `RenderUi` |
| `model_providers_flow.mjs` | Per-purpose models with `fake_ai_gateway.mjs`: provider keys and health, purpose-filtered catalogs, refused incompatible models, slot tests, speech preview, read-aloud, dictation, voice engine readiness and metrics. Start the fake (`node tests/e2e/fake_ai_gateway.mjs`) and run the stack with `AiGateway__BaseUrl=http://localhost:5198` |
| `image_input_flow.mjs` | Photos, follow-ups and image sources reach the model as images (fake Codex counts the image inputs) |
| `document_upload_flow.mjs` | Word, PowerPoint, TSV, YAML and calendar uploads are indexed and found by search (fixtures in `fixtures/docs`); a file whose bytes do not match its type is refused; an unreadable one fails at once |
| `real_vision_flow.mjs` | Vision on **real** Codex with the images in `fixtures/vision`: receipt totals, follow-up without the photo, comparing photos, instructions inside an image are not obeyed, a text-free photo is searchable, whiteboard to reminders |

Quickest path (also in cloud sessions): `scripts/dev/smoke.sh` starts the AppHost with `verification`, waits for
`/health`, and runs `local_fixture_flow.mjs` and `ask_file_flow.mjs` (a real upload through ClamAV, object storage and indexing) (`up`, `test [flow.mjs …]` and `down` run the steps separately; logs in
`artifacts/smoke/`). In Claude Code cloud sessions it skips the WhatsApp bridge image, whose `npm ci` cannot run inside
`docker build` behind the sandbox proxy.

With Aspire, turn on the `verification` feature to run the whole stack on the fake Codex app server and fake MCP
server, then run the scripts against `http://localhost:5082`:

```sh
JARVIS_FEATURES=verification dotnet run --project src/Jarvis.AppHost &
(cd tests/e2e && npm ci && node local_fixture_flow.mjs)
```

Without Aspire, run the API and worker directly on `fake_codex_app_server.mjs` instead of real Codex:

```sh
export ASPNETCORE_ENVIRONMENT=Development DOTNET_ENVIRONMENT=Development
export ConnectionStrings__jarvis="Host=localhost;Database=jarvis;Username=jarvis;Password=jarvis"
export Codex__ExecutablePath="$PWD/tests/e2e/fake_codex_app_server.mjs" Codex__EnableWebSearch=false
dotnet run --project src/Jarvis.Api --no-launch-profile -- --urls http://localhost:5082 &
dotnet run --project workers/Jarvis.Worker --no-launch-profile &
(cd tests/e2e && npm ci && node local_fixture_flow.mjs)
```

## Behavioral evals

Model-agnostic scenarios: `evals/jarvis-core-v1.jsonl` — see [evals/README.md](../../evals/README.md). Run against a disposable deployment through the public API.

### Real-model flows on the local stack

`behavior_evaluations.mjs` and `extended_flow.mjs` need a real model, so run the AppHost without the fake Codex server
(`JARVIS_FEATURES=" " scripts/dev/smoke.sh up`, after `codex login`) and give the API and worker the verification MCP
fixture (`JarvisMcpServers.Verification` in `src/Jarvis.AppHost/JarvisFeatures.cs` lists its `Mcp__Servers__0__*`
variables). From the repository root:

```sh
python3 tests/e2e/create_identity_fixture.py
node tests/e2e/model_catalog.mjs > artifacts/verification/model-catalog.json
JARVIS_E2E_URL=http://localhost:5082 node tests/e2e/extended_flow.mjs        # stores the fixture MCP token first
JARVIS_E2E_URL=http://localhost:5082 node tests/e2e/behavior_evaluations.mjs
```

- `extended_flow.mjs` reads fixture MCP calls from `/tmp/jarvis-verification-mcp-calls.jsonl` (set
  `JARVIS_VERIFICATION_API_CONTAINER` when the API runs in a container). Its coding case needs a `verification`
  repository: `Coding__Repositories__0__Name=verification`, `Coding__Repositories__0__Path` pointing at a git
  checkout in `artifacts/verification/coding/fixture`, and `Coding__WorktreeRoot=artifacts/verification/coding/worktrees`.
  Where api.github.com is not reachable, set `JARVIS_E2E_PUBLIC_JSON_URL` and `JARVIS_E2E_PUBLIC_JSON_PATH` to another
  public JSON number (for example `https://api.npmjs.org/downloads/point/last-week/react` and `downloads`).
- The evals expect the owner's time zone as the app sets it on first launch
  (`POST /api/v1/briefings/daily/default` with the device zone).
- `JARVIS_EVAL_CASES=id,id` and `JARVIS_EXTENDED_CASES=name,name` rerun selected cases into the same report.
- `agent-discovers-mcp-tools-before-registration` needs a public HTTPS MCP endpoint at `tools.example.net`; the
  discovery tool's SSRF guard refuses local addresses, so it only passes on a deployment that provides one.

Component evals for memory (no deployment needed): `tests/eval/Jarvis.MemoryEval` scores retrieval against a scratch
PostgreSQL database, and `tests/eval/Jarvis.ExtractionEval` scores memory extraction against a real model (`--dry-run`
only validates its dataset). `tests/eval/Jarvis.FileEval` scores file search (chunking, keyword and hybrid retrieval)
against a scratch database.

**Learning evals gate on their recorded baselines.** `Jarvis.ExtractionEval` and `Jarvis.DreamingEval` end with a gate
(`EvalGate`, shared in `tests/eval/EvalGate.cs`) and exit 1 when a number falls below the baseline in their README
(flags such as `--min-pass` and `--max-harmful` override the defaults, for a model that scores differently).
`tests/eval/Jarvis.LessonEval` checks how failed turns become lessons: its mining, counting and selection scenarios
need no model and run in seconds; `-- --model` adds lesson drafting with a real model. The nightly
[`learning-evals.yml`](../../.github/workflows/learning-evals.yml) workflow (also manual) runs the lesson rules and the
extraction eval; the Codex-backed dreaming and drafting evals are run by hand. They are not part of pull request CI.

Lesson and skill-refinement flows that need seeded failures run against the smoke stack:
`JARVIS_E2E_PG_CONTAINER=<postgres container> scripts/dev/smoke.sh test failure_lessons_flow.mjs skill_refinement_flow.mjs self_evolution_flow.mjs`.
`self_evolution_flow.mjs` reports a capability gap in two chats, mines it, runs `/improvements/evolve` (the fixture model
judges it not feasible, since the runner has no network there) and accepts it. In cloud sessions Docker Hub may answer
429; pulling the stack's images from `mirror.gcr.io/<image>` and tagging them with the plain name works around it.

## CI expectations

[`.github/workflows/ci.yml`](../../.github/workflows/ci.yml) runs on every pull request to `main`: backend unit and integration tests (the backend job also publishes the AppHost and checks the generated production Compose with `tests/unit/compose/test_production_compose.py`), Python release/AltStore tests, Flutter analyze and widget tests, and API/worker image builds (no push). Release tags start `release.yml`, which checks `deploy-backend.yml` and `release-ios.yml` before the single production approval.

## Agent guidance

When fixing bugs, prefer adding or extending **unit tests** in the project that owns the logic. Use e2e scripts when the failure spans HTTP + SignalR + Temporal.

## Real providers and voice latency

- `RealProviderTests` (unit project, category `RealProvider`) call the real Vercel AI Gateway when `JARVIS_TEST_AI_GATEWAY_KEY` is set: live catalogs for every purpose, chat streaming, and a TTS-then-STT round trip. The WebSocket speech, transcription and realtime tests also need `JARVIS_TEST_WEBSOCKETS=1`. Latencies go to the test output.
- `tests/bench/Jarvis.VoiceBench` measures the streaming voice engine (perceived, speculative and regular response, interruption) against the targets; see [voice-engines.md](../backend/voice-engines.md#benchmark).
