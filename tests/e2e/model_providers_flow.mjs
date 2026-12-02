// Per-purpose model routing against a local API whose AiGateway__BaseUrl points at fake_ai_gateway.mjs:
// provider keys and health, purpose-filtered catalogs, compatibility checks on save, live slot tests,
// speech preview, read-aloud, dictation, voice engine readiness and the voice metrics endpoint.
import assert from 'node:assert/strict';

const origin = process.env.JARVIS_API_URL ?? 'http://localhost:5082';
const base = origin + '/api/v1';
const results = [];

async function request(method, path, data, statuses = [200], raw = false) {
  const response = await fetch(base + path, {
    method,
    headers: data && !(data instanceof FormData) ? { 'Content-Type': 'application/json' } : {},
    body: data instanceof FormData ? data : data ? JSON.stringify(data) : undefined,
    signal: AbortSignal.timeout(60_000),
  });
  if (raw) {
    assert(statuses.includes(response.status), `${method} ${path}: ${response.status}`);
    return { status: response.status, bytes: Buffer.from(await response.arrayBuffer()),
      type: response.headers.get('content-type') };
  }
  const body = await response.text();
  assert(statuses.includes(response.status), `${method} ${path}: ${response.status} ${body}`);
  return { status: response.status, data: body ? JSON.parse(body) : null };
}

async function step(name, action) {
  try {
    const evidence = await action();
    results.push({ name, status: 'passed' });
    console.log(`PASS ${name}` + (evidence ? ` — ${JSON.stringify(evidence).slice(0, 200)}` : ''));
  } catch (error) {
    results.push({ name, status: 'failed', error: error.message });
    console.log(`FAIL ${name}: ${error.message}`);
  }
}

const original = (await request('GET', '/settings/models')).data;
const originalVoice = (await request('GET', '/settings/voice')).data;

await step('lists every provider and slot, gateway recommended', async () => {
  assert.equal(original.version, 2);
  assert.deepEqual(new Set(original.slots), new Set(['primary', 'fast', 'embedding', 'stt', 'tts', 'realtime', 'voice']));
  const vercel = original.providerStatuses.find(p => p.id === 'vercel');
  assert(vercel.preferred && vercel.needsKey);
  return original.providerStatuses.map(p => `${p.id}:${p.keyConfigured}`);
});

await step('a provider without a key cannot be chosen', async () => {
  await request('DELETE', '/settings/models/providers/vercel/key');
  const refused = await request('PUT', '/settings/models', {
    assignments: { tts: { provider: 'vercel', model: 'elevenlabs/eleven-flash-v2.5', voice: 'hpp4J3VqNfWAUOO0d1Us' } },
  }, [400]);
  return refused.data.errors;
});

await step('saving a gateway key checks it and never returns it', async () => {
  const saved = (await request('PUT', '/settings/models/providers/vercel/key', { value: 'vck_e2e_test_key' })).data;
  assert(!JSON.stringify(saved).includes('vck_e2e_test_key'));
  const vercel = saved.providerStatuses.find(p => p.id === 'vercel');
  assert.equal(vercel.keyConfigured, true);
  assert.equal(vercel.health.status, 'healthy');
  return vercel.health;
});

await step('catalogs list only models that fit each purpose', async () => {
  const tts = (await request('GET', '/settings/models/catalog?slot=tts&provider=vercel')).data;
  assert.deepEqual(tts.models.map(m => m.id), ['elevenlabs/eleven-flash-v2.5']);
  assert.equal(tts.models[0].pricing.find(p => p.kind === 'characters').usd, 40);
  const chat = (await request('GET', '/settings/models/catalog?slot=primary&provider=vercel')).data;
  assert(!chat.models.some(m => m.id === 'test/no-tools'), 'tool-less model offered for chat');
  const fast = (await request('GET', '/settings/models/catalog?slot=fast&provider=vercel')).data;
  assert(fast.models.some(m => m.id === 'test/no-tools'));
  const streaming = (await request('GET', '/settings/models/catalog?slot=stt&provider=vercel&capabilities=streaming')).data;
  assert.deepEqual(streaming.models.map(m => m.id), ['elevenlabs/scribe-v2-realtime']);
  return { tts: tts.total, chat: chat.total, fast: fast.total };
});

await step('incompatible and unknown models are refused on save', async () => {
  const wrongKind = await request('PUT', '/settings/models', {
    assignments: { embedding: { provider: 'vercel', model: 'deepseek/deepseek-v4.1-flash' } },
  }, [400]);
  const noTools = await request('PUT', '/settings/models', {
    assignments: { primary: { provider: 'vercel', model: 'test/no-tools' } },
  }, [400]);
  const unknown = await request('PUT', '/settings/models', {
    assignments: { tts: { provider: 'vercel', model: 'nobody/nothing', voice: 'x' } },
  }, [400]);
  return [wrongKind, noTools, unknown].map(r => Object.values(r.data.errors).flat()[0]);
});

await step('each purpose routes to its own model, with fallbacks', async () => {
  const saved = (await request('PUT', '/settings/models', {
    assignments: {
      voice: { provider: 'vercel', model: 'deepseek/deepseek-v4.1-flash', reasoningEffort: 'low' },
      stt: { provider: 'vercel', model: 'elevenlabs/scribe-v2' },
      tts: { provider: 'vercel', model: 'elevenlabs/eleven-flash-v2.5', voice: 'hpp4J3VqNfWAUOO0d1Us' },
      embedding: { provider: 'vercel', model: 'openai/text-embedding-3-small' },
    },
    fallbacks: { voice: [{ provider: 'codex', model: null }] },
  })).data;
  assert.equal(saved.assignments.tts.voice, 'hpp4J3VqNfWAUOO0d1Us');
  assert.equal(saved.assignments.primary.provider, original.assignments.primary.provider);
  assert.equal(saved.fallbacks.voice[0].provider, 'codex');
  return saved.assignments;
});

await step('live tests answer for chat, speech and transcription', async () => {
  const voice = (await request('POST', '/settings/models/test?slot=voice')).data;
  assert(voice.ok, voice.error);
  const tts = (await request('POST', '/settings/models/test?slot=tts')).data;
  assert(tts.ok, tts.error);
  const stt = (await request('POST', '/settings/models/test?slot=stt')).data;
  assert(stt.ok, stt.error);
  const embedding = (await request('GET', '/settings/models/embedding')).data;
  assert.equal(embedding.source, 'vercel');
  return { voice: voice.latencyMs, tts: tts.detail, stt: stt.detail };
});

await step('voices, preview, read-aloud and dictation use the chosen models', async () => {
  const voices = (await request('GET', '/settings/models/voices?provider=vercel&model=elevenlabs/eleven-flash-v2.5')).data;
  assert(voices.some(v => v.id === 'hpp4J3VqNfWAUOO0d1Us'));
  const preview = await request('POST', '/settings/models/speech/preview', {}, [200], true);
  assert(preview.bytes.length > 1000);
  const read = await request('POST', '/speech/synthesize', { text: 'Read this aloud.' }, [200], true);
  assert(read.bytes.length > 1000);
  const form = new FormData();
  form.append('file', new Blob([preview.bytes], { type: 'audio/wav' }), 'note.wav');
  const dictated = (await request('POST', '/speech/transcribe', form)).data;
  assert.match(dictated.text, /Jarvis/);
  return { voices: voices.length, previewBytes: preview.bytes.length, dictated: dictated.text };
});

await step('voice engines report readiness and the pipeline can be chosen', async () => {
  const voice = (await request('GET', '/settings/voice')).data;
  const engines = Object.fromEntries(voice.engines.map(e => [e.id, e]));
  assert.equal(engines.cascade.ready, true);
  assert.equal(engines['native-realtime'].ready, false);
  assert.match(engines['native-realtime'].reason, /realtime model/);
  const refused = await request('PUT', '/settings/voice', { ...voice, engine: 'native-realtime' }, [400]);
  const chosen = (await request('PUT', '/settings/voice', { ...voice, engine: 'cascade', speculation: true })).data;
  assert.equal(chosen.engine, 'cascade');
  const metrics = (await request('GET', '/voice/metrics')).data;
  assert.equal(metrics.targets.perceivedMs, 150);
  return { refused: Object.values(refused.data.errors).flat()[0], engine: chosen.engine, turns: metrics.turns };
});

await step('removing the key returns every gateway purpose to its default', async () => {
  const after = (await request('DELETE', '/settings/models/providers/vercel/key')).data;
  assert(!Object.values(after.assignments).some(a => a.provider === 'vercel'));
  const voice = (await request('GET', '/settings/voice')).data;
  assert.equal(voice.engine, 'codex-realtime');
  return after.assignments;
});

// Leave the owner's settings as they were.
await request('PUT', '/settings/voice', originalVoice);
await request('PUT', '/settings/models', { assignments: original.assignments, fallbacks: original.fallbacks });

const failed = results.filter(result => result.status === 'failed');
console.log(`\n${results.length - failed.length}/${results.length} passed`);
process.exit(failed.length === 0 ? 0 : 1);
