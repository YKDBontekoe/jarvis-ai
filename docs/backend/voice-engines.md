# Voice engines

Voice mode is one LiveKit room per session (`VoiceRoomSession` in `src/Jarvis.Api/Realtime/VoiceRuntime.cs`) running one `IVoiceEngine` (`src/Jarvis.Api/Realtime/Engines/`).

- **The room** owns:
  - the LiveKit connection, full-duplex audio and rejoin grace;
  - captions (`voice.caption`) and phases (`jarvis.voice.phase`), plus the running engine (`jarvis.voice.engine`);
  - persistence of both sides of the conversation, and latency metrics.
- **The engine** turns microphone audio into transcripts and reply audio.

The owner picks the engine in Settings → Voice (`VoiceSettings.Engine`). `VoiceEngineFactory` builds it. If the chosen engine cannot start, the session falls back to Codex realtime.

| Engine | How it works | Tools |
|--------|--------------|-------|
| `codex-realtime` | Codex CLI app-server realtime on the host's ChatGPT account (unchanged behaviour). | Voice MCP bridge, then `VoiceBackendSession` |
| `native-realtime` | One gateway realtime model (`openai/gpt-realtime-2`, ElevenLabs Realtime, Gemini Live, Grok Voice) over the normalized `/v4/ai/realtime-model` WebSocket. Barge-in cancels the response and truncates the item to what was heard. | `VoiceToolInvoker` |
| `cascade` | Streaming STT (`stt` slot), the `voice` language model, and streaming TTS (`tts` slot). | `VoiceToolInvoker` behind a `ToolGate` |

All engines go through the same approvals, standing grants, companion cards and conversation history, so voice and text stay one conversation.

## The cascade

- **Connections:**
  - The STT socket opens when the session starts.
  - One TTS stream is kept warm (`WarmPool`), and the last 20 messages of the conversation are loaded as history.
  - ElevenLabs direct keeps one multi-context socket for the whole session.
- **Turn-taking:**
  - `VoiceActivityDetector` (energy, adaptive noise floor, 20 ms frames) and `TurnDetector` (semantic completeness of the live transcript, adaptive pause) live in `src/Jarvis.Agents/Voice/TurnTaking.cs`.
  - A finished sentence ends after about 220–520 ms; a trailing "and" or "um" waits 1.1 s.
- **"Heard you":** a `Considering` event shows the thinking phase as soon as a finished sentence goes quiet. It is withdrawn if the user keeps talking.
- **Speculation:**
  - The reply starts in the pause with its audio muted.
  - On commit, `TurnDetector.SameIntent` keeps it (contractions and fillers normalized; short requests must match exactly) or discards it.
  - Tool calls wait on the turn's `ToolGate`, so nothing runs before the user has finished.
- **Speaking:** `TextChunker` flushes at the first clause ("Sure,"), then at sentence ends. PCM 24 kHz goes straight to LiveKit.
- **Interruption:**
  - Speech over a reply sends `PlaybackHold` at once; the audio pauses and stays queued.
  - 240 ms of sustained speech makes it an `Interrupted`: the epoch moves on and every older frame is dropped.
  - A short noise sends `PlaybackResume`.
- **Playback:** `OrderedAudioOutput` keeps only about 120 ms in LiveKit, so a hold or interruption is heard within one frame. Frames carry their reply's epoch.
- **Acknowledgments:** `BackchannelPolicy` allows an "mm-hm" in long unfinished turns, at most once per turn and rarely. A filler ("One moment.") plays when a tool takes more than 700 ms. Both can be switched off.
- **Echo:** client AEC and NS are on (`AudioCaptureOptions`). Transcripts that echo Jarvis' own words are ignored while it speaks (`VoiceSpeech.IsEcho`).

## Metrics

Each turn records a `VoiceTurnTimeline`:
- the end of speech
- commit
- the STT final
- the first token
- the first TTS audio
- the first feedback
- the first published audio
- interruption latency

`VoiceMetricsStore` emits these as OpenTelemetry histograms (`jarvis.voice.perceived_latency`, `response_latency`, `interruption_latency`, `stage_latency`), sends `voice.metrics` over SignalR, and keeps a per-owner window for `GET /api/v1/voice/metrics`.

Targets come from configuration (`Voice:Targets:*`, defaults 150 / 300 / 800 / 80 ms).

## Benchmark

```bash
dotnet run --project tests/bench/Jarvis.VoiceBench -- --turns 10
dotnet run --project tests/bench/Jarvis.VoiceBench -- --stt-ms 120 --llm-ms 120 --tts-ms 75
JARVIS_BENCH_AI_GATEWAY_KEY=… dotnet run --project tests/bench/Jarvis.VoiceBench -- --real --websockets --model <fast model>
```

The benchmark drives the real `CascadeVoiceEngine` with synthetic audio in real time and prints p50/p95 against the targets. The ADR has the latest numbers.
