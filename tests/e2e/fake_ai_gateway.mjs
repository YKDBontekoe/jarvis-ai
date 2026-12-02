#!/usr/bin/env node
// Deterministic stand-in for Vercel AI Gateway used by local full-flow tests (model_providers_flow.mjs).
// Start it, then run the stack with AiGateway__BaseUrl=http://localhost:5198 (smoke.sh passes it through).
// It serves the same shapes as the real gateway:
//   GET  /v1/models                 catalog with type, modalities, tags and per-unit pricing
//   GET  /v1/credits                key check (keys must start with "vck_")
//   POST /v1/chat/completions       streaming and non-streaming replies
//   POST /v1/embeddings             hashed vectors
//   POST /v4/ai/speech-model        { audio: base64 WAV }
//   POST /v4/ai/transcription-model { text, language, durationInSeconds }
// The WebSocket routes (speech, transcription, realtime) are covered by the .NET protocol tests.
import http from 'node:http';
import crypto from 'node:crypto';

const PORT = Number(process.env.FAKE_AI_GATEWAY_PORT ?? 5198);
const SPOKEN = 'Hello, this is Jarvis. How can I help you today?';
const language = (id, name, input, output, tags = ['tool-use']) => ({
  id, name, type: 'language', description: `${name} (fake)`, context_window: 128000, tags,
  modalities: { input: ['text'], output: ['text'] },
  supported_parameters: tags.includes('tool-use') ? ['tools', 'reasoning'] : ['reasoning'],
  reasoning_options: [{ type: 'effort', values: ['low', 'medium', 'high'] }],
  pricing: { input, output },
});
const MODELS = [
  language('deepseek/deepseek-v4.1-flash', 'DeepSeek V4.1 Flash', '0.0000001', '0.0000004'),
  language('openai/gpt-5-mini', 'GPT-5 mini', '0.00000025', '0.000002', ['tool-use', 'reasoning', 'vision']),
  language('test/no-tools', 'No Tools', '0', '0', []),
  { id: 'openai/text-embedding-3-small', name: 'text-embedding-3-small', type: 'embedding',
    modalities: { input: ['text'], output: ['text'] }, pricing: { input: '0.00000002' } },
  { id: 'elevenlabs/eleven-flash-v2.5', name: 'Eleven Flash v2.5', type: 'speech', tags: ['websocket-speech'],
    modalities: { input: ['text'], output: ['audio'] },
    pricing: { input: '0.00004', speech_input_character_cost: '0.00004' } },
  { id: 'elevenlabs/music-v2', name: 'Music v2', type: 'speech', tags: ['music'],
    modalities: { input: ['text'], output: ['audio'] }, pricing: {} },
  { id: 'elevenlabs/scribe-v2', name: 'Scribe v2', type: 'transcription',
    modalities: { input: ['audio'], output: ['text'] },
    pricing: { input: '0', transcription_duration_cost_per_second: '0.000061112' } },
  { id: 'elevenlabs/scribe-v2-realtime', name: 'Scribe v2 Realtime', type: 'transcription',
    tags: ['websocket-transcription'], modalities: { input: ['audio'], output: ['text'] }, pricing: {} },
  { id: 'openai/gpt-realtime-2', name: 'gpt-realtime-2', type: 'realtime', tags: ['websocket-realtime'],
    modalities: { input: ['text', 'audio'], output: ['text', 'audio'] },
    pricing: { input: '0.000004', output: '0.000024', audio_input_token_cost: '0.000032' } },
];
const requests = [];

const server = http.createServer(async (request, response) => {
  try {
    const url = new URL(request.url, `http://localhost:${PORT}`);
    requests.push(`${request.method} ${url.pathname} ${request.headers['ai-model-id'] ?? ''}`.trim());
    if (request.method === 'GET' && url.pathname === '/v1/models')
      return json(response, 200, { object: 'list', data: MODELS });
    if (request.method === 'GET' && url.pathname === '/__requests') return json(response, 200, requests);
    if (!/^Bearer vck_/.test(request.headers.authorization ?? ''))
      return json(response, 401, { error: { message: 'Invalid API key.', type: 'authentication_error' } });
    if (request.method === 'GET' && url.pathname === '/v1/credits')
      return json(response, 200, { balance: '5.00', total_used: '0.10' });
    const body = JSON.parse((await readBody(request)) || '{}');
    if (url.pathname === '/v1/chat/completions') return chat(response, body);
    if (url.pathname === '/v1/embeddings') return embeddings(response, body);
    if (url.pathname === '/v4/ai/speech-model') {
      if (!body.text) return json(response, 400, { error: { message: 'text is required' } });
      return json(response, 200, { audio: wav(Math.min(2, 0.2 + body.text.length / 40)).toString('base64'), warnings: [] });
    }
    if (url.pathname === '/v4/ai/transcription-model')
      return json(response, 200, { text: SPOKEN, segments: [], language: 'eng', durationInSeconds: 3.2, warnings: [] });
    return json(response, 404, { error: { message: 'Not found' } });
  } catch (error) {
    json(response, 500, { error: { message: String(error?.message ?? error) } });
  }
});
server.listen(PORT, () => console.log(`fake AI Gateway listening on ${PORT}`));

function chat(response, body) {
  const text = 'OK from the gateway.';
  if (!body.stream)
    return json(response, 200, {
      id: 'gen_fake', object: 'chat.completion', model: body.model,
      choices: [{ index: 0, finish_reason: 'stop', message: { role: 'assistant', content: text } }],
      usage: { prompt_tokens: 12, completion_tokens: 5, total_tokens: 17 },
    });
  response.writeHead(200, { 'Content-Type': 'text/event-stream' });
  for (const word of text.split(' '))
    response.write(`data: ${JSON.stringify({ id: 'gen_fake', object: 'chat.completion.chunk', model: body.model,
      choices: [{ index: 0, delta: { content: word + ' ' } }] })}\n\n`);
  response.write(`data: ${JSON.stringify({ id: 'gen_fake', object: 'chat.completion.chunk', model: body.model,
    choices: [{ index: 0, delta: {}, finish_reason: 'stop' }],
    usage: { prompt_tokens: 12, completion_tokens: 5, total_tokens: 17 } })}\n\n`);
  response.end('data: [DONE]\n\n');
}

function embeddings(response, body) {
  const inputs = Array.isArray(body.input) ? body.input : [body.input];
  json(response, 200, {
    object: 'list', model: body.model,
    data: inputs.map((text, index) => {
      const vector = new Array(256).fill(0);
      for (const word of String(text).toLowerCase().match(/[a-z0-9]+/g) ?? [])
        vector[crypto.createHash('sha1').update(word).digest()[0]] += 1;
      return { object: 'embedding', index, embedding: body.encoding_format === 'base64'
        ? Buffer.from(new Float32Array(vector).buffer).toString('base64') : vector };
    }),
    usage: { prompt_tokens: 4, total_tokens: 4 },
  });
}

function wav(seconds, rate = 24000) {
  const samples = Math.round(seconds * rate);
  const buffer = Buffer.alloc(44 + samples * 2);
  buffer.write('RIFF', 0); buffer.writeInt32LE(36 + samples * 2, 4); buffer.write('WAVEfmt ', 8);
  buffer.writeInt32LE(16, 16); buffer.writeInt16LE(1, 20); buffer.writeInt16LE(1, 22);
  buffer.writeInt32LE(rate, 24); buffer.writeInt32LE(rate * 2, 28); buffer.writeInt16LE(2, 32);
  buffer.writeInt16LE(16, 34); buffer.write('data', 36); buffer.writeInt32LE(samples * 2, 40);
  for (let i = 0; i < samples; i++) buffer.writeInt16LE(Math.round(3000 * Math.sin(i * 2 * Math.PI * 220 / rate)), 44 + i * 2);
  return buffer;
}

function json(response, status, payload) {
  response.writeHead(status, { 'Content-Type': 'application/json' });
  response.end(JSON.stringify(payload));
}

function readBody(request) {
  return new Promise((resolve, reject) => {
    let data = '';
    request.on('data', chunk => { data += chunk; });
    request.on('end', () => resolve(data));
    request.on('error', reject);
  });
}
