# ADR 0001: Per-purpose model providers and the voice transport

- **Status:** accepted
- **Date:** 2026-12-02
- **Related:** [model providers](../../backend/model-providers.md), [voice engines](../../backend/voice-engines.md)

## Context

Jarvis ran every model purpose on one provider (Codex, optionally OpenRouter for chat and embeddings), and voice mode was the Codex CLI's realtime session. We want:

- every purpose (chat, fast tasks, embeddings, speech to text, text to speech, native realtime, the voice pipeline's language model) on its own provider and model;
- Vercel AI Gateway as the preferred provider, with OpenRouter, Codex and ElevenLabs kept;
- a voice mode that feels like conversation: a "heard you" cue in 150 ms or less, a speculative reply in 300 ms or less, a regular reply in 800 ms or less, and interruption in 80 ms or less. These are engineering targets, measured end to end.

## What we validated against the real services (2026-12-02)

| Check | Result |
|-------|--------|
| Gateway catalog `GET https://ai-gateway.vercel.sh/v1/models` | 521 models. Each has a `type` (language 324, embedding 28, speech 25, transcription 18, realtime 11, and others), `modalities`, `tags` (`tool-use`, `vision`, `reasoning`, `websocket-speech`, `websocket-transcription`, `websocket-realtime`), `reasoning_options` with effort values, and per-unit `pricing` (`input`/`output` per token, `speech_input_character_cost`, `transcription_duration_cost_per_second`, `audio_*_token_cost`, `realtime_session_duration_cost_per_second`). No hard-coded model lists are needed. |
| Gateway chat, OpenAI compatible (`/v1/chat/completions`) | Works with the existing OpenAI client. `openai/gpt-5-mini`: first token 1.9 s, because it reasons first. Non-reasoning models answered in 0.4–0.8 s to first byte through the sandbox proxy. |
| Gateway TTS REST `POST /v4/ai/speech-model` (`ai-model-id`, `ai-speech-model-specification-version: 4`, `ai-gateway-protocol-version: 0.0.1`) | `elevenlabs/eleven-flash-v2.5`: one sentence of WAV in 0.5–1.3 s. |
| Gateway STT REST `POST /v4/ai/transcription-model` | `elevenlabs/scribe-v2`: an exact transcript in 0.6 s. |
| Free-tier account limits | DeepSeek Flash and Gemini Flash answer `403 no_providers_available` ("Free tier users do not have access to this model"). ElevenLabs through the gateway is limited to **5 requests per minute** on this team. |
| Gateway WebSocket routes (`/v4/ai/{speech,transcription,realtime}-model?ai-model-id=…`) | Could not be opened from the development sandbox: its egress proxy does not support WebSocket upgrades. The wire protocol was taken from the gateway's own client, `@ai-sdk/gateway` 4.0.160 and `@ai-sdk/provider-utils` 5.0.87. Those packages document themselves as the single source of truth for the server, covering the start/delta/done envelopes, the marker subprotocols `ai-gateway-{speech,transcription,realtime}.v1`, and the normalized realtime events. Jarvis' clients are tested against an in-process server that speaks those envelopes. The real-provider tests (`RealProviderTests`, `JARVIS_TEST_WEBSOCKETS=1`) cover the live sockets where the network allows them. |
| ElevenLabs direct (`api.elevenlabs.io`) | Not exercised: no ElevenLabs key was available. Implemented to the documented multi-context TTS WebSocket and Scribe realtime protocols, and covered by unit tests only. |

## Decision

1. **Providers are pluggable behind purpose slots.**
   - `ModelSettings` v2 stores `assignments[slot] = { provider, model, reasoningEffort?, voice? }` plus up to three `fallbacks` per slot.
   - Version 1 documents keep working. Version 1 fields are read when no assignment exists, and are mirrored from the primary and fast slots on save.
   - Catalogs come live from each provider and are cached for 10 minutes, served stale while one refresh runs.
   - The catalog decides which slots a model can serve. Saving refuses: a provider without a key, an unknown model, a model of the wrong kind, a chat model without tool calling, and an unsupported reasoning effort. A model that was already saved is not re-checked, so a catalog outage never blocks unrelated edits.
2. **Fallbacks switch provider only before the first token.** A circuit breaker (3 failures, then 30 s open) puts an unhealthy provider last. A model this account cannot use is marked unavailable in the catalog.
3. **Speech uses the gateway by default and ElevenLabs directly as an option.**
   - The gateway gives one key and one bill for Scribe, Flash and the realtime models, and it is the only practical way to reach several vendors' realtime models.
   - ElevenLabs direct adds a persistent multi-context TTS socket: each reply is a new context on an open connection, so there is no per-reply handshake, and an interruption closes only that context.
   - It also adds Scribe with manual commit, so Jarvis' own turn detector decides when the turn ends.
   - Owners who measure the gateway hop as too slow can switch the STT and TTS slots to ElevenLabs without code changes.
4. **Voice is an engine behind one transport.** `VoiceRoomSession` owns LiveKit, playback, captions, persistence and metrics, and `IVoiceEngine` is one of:
   - `codex-realtime`: the previous behaviour, unchanged.
   - `native-realtime`: a gateway realtime model with Jarvis tools.
   - `cascade`: streaming STT, then the voice language model, then streaming TTS.

   If the chosen engine cannot start, the session falls back to Codex realtime.
5. **The cascade owns turn-taking.**
   - **Turn detection:** an energy VAD with an adaptive noise floor, plus semantic completeness of the live transcript. A finished sentence ends after about 220–520 ms, adapted to the speaker; "and…" or "um" waits 1.1 s.
   - **Speculation:** generation starts in the pause, with audio muted, and is released on commit when the intent matches (contractions and fillers normalized; short requests must match word for word). **Tool calls never run before the turn is confirmed:** every tool waits on a `ToolGate`.
   - **Interruption:** speech over a reply pauses playback within the VAD window and becomes an interruption after 240 ms of sustained speech; a cough resumes playback.
   - **Playback:** paced, so LiveKit holds about 120 ms. Every frame carries its reply's epoch, so nothing from an interrupted reply plays.
   - **"Heard you" cue:** shown as soon as a finished sentence goes quiet.
   - **Short acknowledgments:** played during long, unfinished turns. A filler is played when a tool takes more than 700 ms.

## Measured latency

The latency benchmark is `tests/bench/Jarvis.VoiceBench`. It drives the real `CascadeVoiceEngine` with synthetic microphone audio in real time. Results are p50 / p95 in ms.

| Scenario | Heard you | Speculative reply | Regular reply | Interruption |
|----------|-----------|-------------------|---------------|--------------|
| Simulated providers at the default profile (STT 150, first token 350, TTS 120) | 131 / 134 | 604 / 759 | 757 / 763 | 40 / 43 |
| Simulated providers at a fast profile (STT 120, first token 120, TTS 75, ElevenLabs' published Scribe/Flash numbers) | 98 / 102 | **294 / 302** | 480 / 483 | 39 / 42 |
| Real gateway in the sandbox (Llama 3.1 8B, Flash v2.5 over REST sentences, STT simulated) | 130 | 1146–1862 | 1249–1541 | 41 |

Reading the table:
- Jarvis' own overhead (turn detection, speculation, chunking, playback) meets every target.
- The speculative 300 ms target needs a provider stack whose STT, first token and first audio add up to about 300 ms. That is reachable with Scribe v2 Realtime, a fast non-reasoning model and Flash v2.5 over WebSockets, and not with a reasoning model.
- The sandbox's real-mode numbers use REST sentence synthesis, the only path its proxy allows. Each sentence costs a full request, and the free tier's 5 requests per minute rate-limited some turns. **Streaming over the WebSocket (one request per reply) is therefore the production path; REST sentences remain only as the fallback for models without streaming.**

## Consequences

- Settings → Models lists providers (keys, health, latency) and one row per purpose with a purpose-filtered picker. Settings → Voice picks the engine and shows measured p50 against the targets (`GET /voice/metrics`, OpenTelemetry `jarvis.voice.*`).
- Speech usage is recorded with estimated cost: characters for TTS, seconds for STT. Gateway chat calls are priced from the catalog.
- **Follow-up: run the WebSocket real-provider tests and the benchmark in real mode** (`--real --websockets`) from an environment with direct network access, and record the numbers here.
- **Follow-up: a device test of the cascade and native realtime engines over LiveKit.** Engine behaviour is covered by unit tests and the benchmark, not by a phone.
