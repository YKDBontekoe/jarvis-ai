# Jarvis documentation

This folder is the canonical reference for humans and coding agents working in the Jarvis repository. The root [`AGENTS.md`](../AGENTS.md) file is the fast entry point; use this index when you need depth.

## Start here

| If you need… | Read |
|--------------|------|
| Where to look for a task (routing) | [for-agents/task-routing.md](for-agents/task-routing.md) |
| Project map and key paths | [for-agents/code-navigation.md](for-agents/code-navigation.md) |
| System purpose and major subsystems | [architecture/overview.md](architecture/overview.md) |
| Layering and project dependencies | [architecture/layers-and-dependencies.md](architecture/layers-and-dependencies.md) |
| Chat, tools, approvals, SignalR | [architecture/chat-agent-runtime.md](architecture/chat-agent-runtime.md) |
| Event spine, entity refs and links, reactions, autonomy levels | [architecture/event-spine.md](architecture/event-spine.md) |
| Auth, owner scope, secrets | [architecture/security-and-ownership.md](architecture/security-and-ownership.md) |

## Backend

| Topic | Document |
|-------|----------|
| HTTP API surface (`/api/v1`, hubs, A2A) | [backend/api-reference.md](backend/api-reference.md) |
| Agent tools and contributors | [backend/agent-tools.md](backend/agent-tools.md) |
| Model providers, purposes, catalogs, keys, fallbacks | [backend/model-providers.md](backend/model-providers.md) |
| Voice engines, turn-taking, speculation, latency | [backend/voice-engines.md](backend/voice-engines.md) |
| Decision records | [architecture/adr/](architecture/adr/) |
| Assistant profiles | [backend/assistant-profiles.md](backend/assistant-profiles.md) |
| Temporal workflows and worker | [backend/temporal.md](backend/temporal.md) |
| Memory, knowledge graph, learning | [backend/memory-knowledge-learning.md](backend/memory-knowledge-learning.md) |
| MCP, integrations, channels, browser | [backend/integrations-and-mcp.md](backend/integrations-and-mcp.md) |
| Timeline, inbox, finance, studio, library, modes, missions | [backend/life-features.md](backend/life-features.md) |
| Ongoing proactive work, bounded capabilities, receipts, scheduling and API | [backend/proactive-work.md](backend/proactive-work.md) |

## Client and operations

| Topic | Document |
|-------|----------|
| Flutter mobile/web app | [mobile/client-architecture.md](mobile/client-architecture.md) |
| Design playbook (tokens, motion, components, patterns) and mockups | [design/playbook.md](design/playbook.md), [design/mockups/](design/mockups/README.md) |
| Local dev (Aspire, Codex) | [operations/local-development.md](operations/local-development.md) |
| Tests and evals | [operations/testing.md](operations/testing.md) |
| Numbered list of shipped improvements and open gaps | [operations/improvements-ledger.md](operations/improvements-ledger.md) |
| Production, CI, releases | [operations/deployment-and-ci.md](operations/deployment-and-ci.md) |
| Backups and restore | [operations/backup-and-restore.md](operations/backup-and-restore.md) |
| Configuration keys | [operations/configuration.md](operations/configuration.md) |

## Repository map (top level)

```
apps/mobile/          Flutter client
src/                  .NET solution (API, Application, Domain, Infrastructure, Agents, Workflows, …)
workers/Jarvis.Worker Temporal activity host
src/Jarvis.AppHost/   Aspire AppHost: local dev and the generated production deployment
infra/compose/        API/worker Dockerfile, production env template, browser proxy config
tests/                unit, integration (Testcontainers), e2e Node fixtures
evals/                behavioral eval JSONL
scripts/              deploy, release, iOS packaging, AltStore
```

The product README at [`../README.md`](../README.md) remains the operator-facing runbook (deploy commands, production checklist, feature list). Prefer **this docs tree** for architecture and code navigation.
