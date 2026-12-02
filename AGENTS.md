# Agent instructions (Jarvis repository)

This file is the **fast entry point** for Cursor Cloud Agents and other coding agents. Detailed references live under [`docs/`](docs/README.md).

## What this repo is

Self-hosted personal assistant: **.NET monolith** (`src/`, `workers/`) + **Flutter** client (`apps/mobile/`), **PostgreSQL**, **Temporal**, **Codex CLI** (primary inference), optional **OpenRouter**. Owner-scoped data; tool approvals for sensitive actions.

## Read order

1. **[docs/for-agents/task-routing.md](docs/for-agents/task-routing.md)** — pick the right doc and code path for the task.
2. **[docs/for-agents/code-navigation.md](docs/for-agents/code-navigation.md)** — directory map and grep anchors.
3. **[docs/architecture/overview.md](docs/architecture/overview.md)** — system diagram and domain table.

Full index: **[docs/README.md](docs/README.md)**.

## Common tasks → documentation

| Task | Document |
|------|----------|
| HTTP API or auth | [docs/backend/api-reference.md](docs/backend/api-reference.md) |
| Agent tools / Codex turn | [docs/backend/agent-tools.md](docs/backend/agent-tools.md), [docs/architecture/chat-agent-runtime.md](docs/architecture/chat-agent-runtime.md) |
| Reminders, tasks, watches, dreams | [docs/backend/temporal.md](docs/backend/temporal.md), [docs/backend/memory-knowledge-learning.md](docs/backend/memory-knowledge-learning.md) |
| MCP / integrations / channels | [docs/backend/integrations-and-mcp.md](docs/backend/integrations-and-mcp.md) |
| Assistant profiles | [docs/backend/assistant-profiles.md](docs/backend/assistant-profiles.md) |
| Model providers per purpose (AI Gateway, OpenRouter, ElevenLabs, Codex) | [docs/backend/model-providers.md](docs/backend/model-providers.md) |
| Voice engines, latency and the voice benchmark | [docs/backend/voice-engines.md](docs/backend/voice-engines.md) |
| Flutter UI | [docs/mobile/client-architecture.md](docs/mobile/client-architecture.md) |
| UI design, motion, components, mockups | [docs/design/playbook.md](docs/design/playbook.md) |
| Run locally / test | [docs/operations/local-development.md](docs/operations/local-development.md), [docs/operations/testing.md](docs/operations/testing.md) |
| Config keys | [docs/operations/configuration.md](docs/operations/configuration.md) |
| Deploy / CI | [docs/operations/deployment-and-ci.md](docs/operations/deployment-and-ci.md) |
| Backups / restore | [docs/operations/backup-and-restore.md](docs/operations/backup-and-restore.md) |
| Security / owner scope | [docs/architecture/security-and-ownership.md](docs/architecture/security-and-ownership.md) |

Operator runbook (deploy commands, feature list): **[README.md](README.md)** — prefer `docs/` for architecture and navigation.

## Engineering rules

- Respect **owner scope** (`ICurrentUser.OwnerId`) on every persistence and API change.
- Sensitive agent actions → **approvals** (`ApprovalRequiredAIFunction`); never bypass without explicit product intent.
- **No secrets** in logs, tests, or docs; follow MCP credential redaction in `Jarvis.Mcp`.
- **Layering**: Domain → Application → Infrastructure; Agents call Application services, not EF directly.
- New HTTP routes → `src/Jarvis.Api/Endpoints/` + register in `Program.cs`.
- New agent capabilities → `IAgentToolContributor` / `IAgentContextContributor` in `Jarvis.Agents`.
- **UI changes** follow [docs/design/playbook.md](docs/design/playbook.md) (tokens, motion, components, mockup-first); update it when you add a token, component or pattern.

## Verify every change (required)

Never hand back a new feature or fix on the strength of compiling alone. Before reporting done:

1. **Tests** — add or extend tests for the change and run the affected suites (`dotnet test …UnitTests`, `flutter test`; integration tests when persistence changes, Docker is running in cloud sessions).
2. **Smoke test the running thing** — backend changes: `scripts/dev/smoke.sh` starts the full stack on the fake Codex/MCP servers and runs `tests/e2e/local_fixture_flow.mjs`; then exercise your own endpoint or flow against `http://localhost:5082/api/v1` (curl, or another `tests/e2e/*.mjs` via `smoke.sh test <flow>`), and `smoke.sh down` when done. When a new agent context block or tool-result shape changes the prompt, update `tests/e2e/fake_codex_app_server.mjs` in the same change. See [docs/operations/testing.md](docs/operations/testing.md).
3. **Screenshots for any UI change** — run the screenshot suites (`cd apps/mobile && flutter test --no-pub test/screenshots/app_screenshots.dart`, plus `ui_polish.dart` / `layout_audit.dart`), add a case to `app_screenshots.dart` for new screens, and look at the PNGs in `apps/mobile/build/screenshots/`.
4. **Video for flows and interactions** — `flutter build web -t tool/ui_preview.dart --profile` then `node tool/record_web.mjs --steps "Chats,Everything,…"` (taps by accessible name) → `apps/mobile/build/recordings/recording.mp4` plus per-step PNGs.
5. **Show the evidence** — send the screenshots/video to the user (and attach or describe them in the PR). If a step could not run, say which and why; never substitute made-up results.

## Build and test (minimal)

Cloud agent bootstrap:

```sh
bash .cursor/install.sh
```

```sh
dotnet test --project tests/unit/Jarvis.UnitTests/Jarvis.UnitTests.csproj
```

Flutter: `cd apps/mobile && flutter test`.

Full-stack fixture flow: [docs/operations/testing.md](docs/operations/testing.md).

## Local dependencies

- **Aspire**: `dotnet run --project src/Jarvis.AppHost` (after `infra/compose/.env` and Codex login).
- **Docker** required for Aspire containers and integration tests; see [docs/operations/local-development.md](docs/operations/local-development.md).

The AppHost is the only orchestration. Never add a hand-written Compose file: change `src/Jarvis.AppHost` (production lives in `ProductionDeployment.cs`) and run `python3 -m unittest tests/unit/compose/test_production_compose.py`.

## Cursor Cloud environment

- Install: `.cursor/install.sh` (pinned .NET SDK, Docker, `dotnet build`).
- Optional terminal: `dockerd` via `.cursor/dockerd.sh` per `.cursor/environment.json`.

When adding cloud-specific setup steps that agents should always follow, extend this section or `.cursor/environment.json` in the same PR as the code that depends on them.
