# Model providers and purposes

Every model purpose (a **slot**) is routed to its own provider and model. Decision record: [ADR 0001](../architecture/adr/0001-multi-provider-models-and-voice-transport.md).

## Slots

| Slot | Used for | When not set |
|------|----------|--------------|
| `primary` | Conversations, tool use, reflection, durable tasks | Codex with the account default |
| `fast` | Memory extraction, reranking, short structured jobs | `primary` |
| `voice` | The language model of the streaming voice pipeline | `fast`, then `primary` |
| `embedding` | Memory and file search vectors | The server's own embedding model (`Embeddings:*`) |
| `stt` | Dictation, voice notes, live transcription in voice mode | Off |
| `tts` | Read-aloud and spoken replies of the voice pipeline | Off |
| `realtime` | The native speech-to-speech engine | Off (Codex realtime is the default voice engine) |

Code: `src/Jarvis.Application/Models/ModelRouting.cs` (`ModelSlots`, `ModelProviderIds`, `ModelAssignment`), and `ModelSettings.Assignment/Effective` in `src/Jarvis.Application/Settings/ModelSettings.cs`.

## Providers

| Id | Provider | Key | Serves |
|----|----------|-----|--------|
| `vercel` | Vercel AI Gateway (preferred) | `jarvis-model-vercel` | every slot |
| `openrouter` | OpenRouter | `jarvis-model-openrouter` | everything except `realtime` |
| `elevenlabs` | ElevenLabs directly | `jarvis-model-elevenlabs` | `stt`, `tts` |
| `codex` | The host's Codex CLI (ChatGPT account) | none | `primary`, `fast`, `voice`, `realtime` |

Keys live encrypted in the credential store (secret `api_key`), are never returned by the API, and are checked on save. The checks:

| Provider | Check endpoint |
|----------|----------------|
| Gateway | `GET /v1/credits` |
| OpenRouter | `GET /key` |
| ElevenLabs | `GET /v1/user` |

## Code map

| Piece | File |
|-------|------|
| Live catalogs (no hard-coded models) | `src/Jarvis.Agents/ModelProviders/Catalog/CatalogSources.cs`: the gateway `type`/`tags`/`pricing`, OpenRouter `output_modalities`, Codex CLI, ElevenLabs `/v1/models` + voices |
| Cache, purpose queries, compatibility, prices | `Catalog/ModelCatalogService.cs`, `ModelCompatibility` |
| Routing, decorators, fallbacks | `ChatClientResolver.cs`, `FallbackChatClient.cs`, `ProviderHealthMonitor.cs`, `ProviderHealthChecker.cs` |
| OpenAI-compatible clients (gateway, OpenRouter) | `OpenAiCompatibleClientFactory.CreateChatClient/CreateEmbeddingGenerator` |
| Speech | `src/Jarvis.Agents/Speech/`: gateway REST and WebSocket envelopes (`GatewaySpeech.cs`), gateway realtime (`GatewayRealtime.cs`), ElevenLabs direct (`ElevenLabsSpeech.cs`), OpenRouter audio and adapters for non-streaming models (`SpeechAdapters.cs`), `SpeechResolver` |
| Save validation | `src/Jarvis.Api/Endpoints/ModelAssignmentValidator.cs` |

## HTTP

All routes are under `/api/v1/settings/models`; see [api-reference.md](api-reference.md).

- `GET ""`: version 1 fields, plus `assignments`, `fallbacks`, `providerStatuses` (key, health, latency) and `slots`.
- `PUT ""`: either the version 1 fields, or `{ assignments: { slot: assignment | null }, fallbacks: { slot: [...] } }`. Only the named slots change.
- `PUT|DELETE /providers/{provider}/key`. Removing a key returns that provider's slots to their defaults, and the voice engine to Codex if it no longer works. `/openrouter-key` remains as an alias.
- `GET /catalog?slot=&provider=&search=&capabilities=tools,vision,reasoning,streaming,free&sort=name|price|context|newest`
- `GET /voices?provider=&model=`
- `POST /test?slot=`: chat ping, embedding, TTS sample, STT round trip (TTS then STT), realtime handshake.
- `POST /speech/preview`
- `GET /health`, `POST /health/{provider}`
- Read-aloud and dictation: `POST /api/v1/speech/synthesize` (text or `messageId`, MP3) and `POST /api/v1/speech/transcribe` (multipart audio, 25 MB or less).

## Testing

| Test | What it covers |
|------|----------------|
| Unit | `ModelRoutingTests` (settings v2 and v1 compatibility, catalogs from a trimmed live gateway response, compatibility, fallbacks, health), `GatewaySpeechProtocolTests` (an in-process gateway that speaks the envelopes) |
| Real providers | `RealProviderTests`, skipped unless `JARVIS_TEST_AI_GATEWAY_KEY` is set; WebSockets also need `JARVIS_TEST_WEBSOCKETS=1` |
| Full stack | `tests/e2e/fake_ai_gateway.mjs` with `AiGateway__BaseUrl=http://localhost:5198 scripts/dev/smoke.sh up`, then `smoke.sh test model_providers_flow.mjs` |
