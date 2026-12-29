import { createServer } from 'node:http';
import { readFile } from 'node:fs/promises';
import { setTimeout as delay } from 'node:timers/promises';
import { loadModels, recognizeAudio, stripPreviewNonSpeech, translateSentence } from './models.mjs';
import { SentenceStream } from './sentences.mjs';

const host = '127.0.0.1';
const port = Number(process.env.CAPTION_PORT ?? 8767);
const origin = `http://${host}:${port}`;
const maxBytes = 16000 * 4 * 7;
const previewPort = Number(process.env.CAPTION_SPEAKER_PORT);
const previewToken = process.env.CAPTION_SPEAKER_TOKEN;
const demoOnly = process.argv.includes('--demo');
const assets = new Map([
  ['/tab', ['index.html', 'text/html']],
  ['/captions.js', ['captions.js', 'text/javascript']],
  ['/capture.js', ['capture.js', 'text/javascript']],
]);
let phase = demoOnly ? 'demo' : 'starting';
let previewAvailable = false;
let busy = false;
let distinguishSpeakers = process.env.CAPTION_DISTINGUISH_SPEAKERS !== '0';
let activeTab = 0;
let tabGeneration = 0;
let eventSequence = 0;
let segmentSequence = 0;
let completedSequence = 0;
let previewEpoch = 0;
let settleTimer;
const previews = new Map();
const captions = [];
const eventWaiters = new Set();
const sentences = new SentenceStream(publishCaption, translateSentence);

function json(response, status, data) {
  response.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8' });
  response.end(JSON.stringify(data));
}

function publishCaption(payload) {
  captions.push({ id: ++eventSequence, ...payload });
  if (captions.length > 500) captions.shift();
  for (const reply of eventWaiters) reply();
}

function captionEvents(response, after) {
  if (eventSequence > after) return json(response, 200, captions.filter(({ id }) => id > after));
  const reply = () => {
    clearTimeout(timer);
    eventWaiters.delete(reply);
    json(response, 200, captions.filter(({ id }) => id > after));
  };
  const timer = setTimeout(reply, 750);
  eventWaiters.add(reply);
  response.once('close', () => {
    clearTimeout(timer);
    eventWaiters.delete(reply);
  });
}

function finishCaptions() {
  clearTimeout(settleTimer);
  sentences.reset();
  segmentSequence = 0;
  completedSequence = 0;
  previewEpoch++;
  previews.clear();
}

function isCurrentTab(tab) {
  return tab === null ? !activeTab : activeTab && Number(tab) === activeTab;
}

async function readAudio(request, size) {
  const samples = new Float32Array(size / 4);
  const bytes = new Uint8Array(samples.buffer);
  let offset = 0;
  for await (const chunk of request) {
    bytes.set(chunk, offset);
    offset += chunk.length;
  }
  return offset === size && samples.every(Number.isFinite) ? samples : null;
}

function scheduleSettle(delay) {
  clearTimeout(settleTimer);
  settleTimer = setTimeout(() => {
    sentences.clearPreview();
    sentences.finish();
  }, delay);
}

function showNextPreview() {
  const next = previews.get(completedSequence + 1);
  if (next) sentences.preview(next.text, next.overlap);
}

async function recognizePreview(request, response, url) {
  const tab = url.searchParams.get('tab');
  if (request.headers.origin !== origin || !isCurrentTab(tab)) return json(response, 403, { code: 'origin' });
  const sequence = Number(url.searchParams.get('seq'));
  const offset = Number(url.searchParams.get('offset'));
  const size = Number(request.headers['content-length']);
  if (!Number.isSafeInteger(sequence) || sequence < 1 || !Number.isSafeInteger(offset) || offset < 0 ||
      request.headers['content-type'] !== 'application/octet-stream' ||
      !Number.isInteger(size) || size < 4 || size > 32000 || size % 4 !== 0) {
    return json(response, 400, { code: 'invalid_audio' });
  }
  if (phase !== 'ready' || !previewAvailable || sequence <= completedSequence) {
    request.resume();
    return json(response, 200, { accepted: false });
  }
  const epoch = previewEpoch;
  try {
    const samples = await readAudio(request, size);
    if (!samples) return json(response, 400, { code: 'invalid_audio' });
    const query = new URLSearchParams({ key: `${epoch}-${sequence}`, offset });
    const decoded = await fetch(`http://127.0.0.1:${previewPort}/preview?${query}`, {
      method: 'POST',
      body: samples,
      headers: { 'Content-Type': 'application/octet-stream', Authorization: `Bearer ${previewToken}` },
      signal: AbortSignal.timeout(1100),
    });
    if (decoded.ok && epoch === previewEpoch && isCurrentTab(tab) && sequence > completedSequence) {
      const result = await decoded.json();
      const text = stripPreviewNonSpeech(result.text ?? '');
      if (text && epoch === previewEpoch && sequence > completedSequence) {
        previews.set(sequence, { text, overlap: url.searchParams.get('overlap') === '1' });
        // Keep only the most recent pending drafts if formal recognition falls behind.
        while (previews.size > 5) previews.delete(previews.keys().next().value);
        showNextPreview();
        scheduleSettle(4800);
      }
    }
  } catch {
    // A slow or unavailable preview never blocks verified captions.
  }
  json(response, 200, { accepted: true });
}

async function waitForPreview() {
  if (!previewPort || !previewToken) return false;
  const limit = performance.now() + 9000;
  while (performance.now() < limit) {
    try {
      const response = await fetch(`http://127.0.0.1:${previewPort}/status`, {
        headers: { Authorization: `Bearer ${previewToken}` },
        signal: AbortSignal.timeout(500),
      });
      if (response.ok) return (await response.json()).preview === true;
    } catch {}
    await delay(150);
  }
  return false;
}

async function recognize(request, response, url) {
  const tab = url.searchParams.get('tab');
  if (request.headers.origin !== origin) return json(response, 403, { code: 'origin' });
  if (!isCurrentTab(tab)) return json(response, 403, { code: 'inactive_source' });
  if (phase !== 'ready') return json(response, 503, { code: 'not_ready' });
  if (busy) return json(response, 429, { code: 'busy' });
  const size = Number(request.headers['content-length']);
  if (request.headers['content-type'] !== 'application/octet-stream' ||
      !Number.isInteger(size) || size < 4 || size > maxBytes || size % 4 !== 0) {
    return json(response, 400, { code: 'invalid_audio' });
  }

  busy = true;
  try {
    const samples = await readAudio(request, size);
    if (!samples) return json(response, 400, { code: 'invalid_audio' });
    clearTimeout(settleTimer);
    const sequence = Number(url.searchParams.get('seq'));
    if (sequence > 0) {
      if (segmentSequence && sequence !== segmentSequence + 1) sentences.reset();
      segmentSequence = sequence;
    }
    const boundary = url.searchParams.get('limit') === '1' ? 'limit' : 'pause';
    const overlap = url.searchParams.get('overlap') === '1';
    const turns = await recognizeAudio(samples, distinguishSpeakers);
    if (isCurrentTab(tab)) {
      sentences.push(turns, { boundary, overlap });
      sentences.clearPreview();
      completedSequence = Math.max(completedSequence, sequence);
      for (const key of previews.keys()) if (key <= completedSequence) previews.delete(key);
      showNextPreview();
      scheduleSettle(previews.size || boundary === 'limit' ? 4600 : 1350);
    }
    json(response, 200, { accepted: true });
  } catch (error) {
    console.error('本地推理失败', error);
    scheduleSettle(1350);
    json(response, 500, { code: 'inference_failed' });
  } finally {
    busy = false;
  }
}

const server = createServer(async (request, response) => {
  response.setHeader('Cache-Control', 'no-store');
  response.setHeader('X-Content-Type-Options', 'nosniff');
  response.setHeader('Content-Security-Policy',
    "default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; connect-src 'self'; worker-src 'self'; frame-ancestors 'none'");
  if (request.headers.host !== `${host}:${port}`) return json(response, 403, { code: 'host' });
  try {
    const url = new URL(request.url, origin);
    if (request.method === 'GET' && assets.has(url.pathname)) {
      const [file, type] = assets.get(url.pathname);
      const body = await readFile(new URL(file, import.meta.url));
      response.writeHead(200, { 'Content-Type': `${type}; charset=utf-8` });
      return response.end(body);
    }
    if (request.method === 'GET' && url.pathname === '/status') {
      return json(response, 200, { phase, activeTab, distinguishSpeakers, previewAvailable });
    }
    if (request.method === 'GET' && url.pathname === '/caption-events') {
      const after = Math.max(0, Number(url.searchParams.get('after')) || 0);
      return captionEvents(response, after);
    }
    if (request.method === 'POST' && url.pathname === '/tab-control') {
      if (request.headers.origin !== origin) return json(response, 403, { code: 'origin' });
      finishCaptions();
      activeTab = url.searchParams.get('enabled') === '1' ? ++tabGeneration : 0;
      return json(response, 200, { activeTab });
    }
    if (request.method === 'POST' && url.pathname === '/caption-finish') {
      if (request.headers.origin !== origin) return json(response, 403, { code: 'origin' });
      if (!isCurrentTab(url.searchParams.get('tab'))) return json(response, 403, { code: 'inactive_source' });
      finishCaptions();
      return json(response, 200, { finished: true });
    }
    if (request.method === 'POST' && url.pathname === '/speaker-control') {
      if (request.headers.origin !== origin) return json(response, 403, { code: 'origin' });
      const enabled = url.searchParams.get('enabled');
      if (enabled !== '1' && enabled !== '0') return json(response, 400, { code: 'invalid_speaker_mode' });
      distinguishSpeakers = enabled === '1';
      return json(response, 200, { distinguishSpeakers });
    }
    if (request.method === 'POST' && url.pathname === '/caption') {
      return await recognize(request, response, url);
    }
    if (request.method === 'POST' && url.pathname === '/caption-preview') {
      return await recognizePreview(request, response, url);
    }
    json(response, 404, { code: 'not_found' });
  } catch {
    json(response, 500, { code: 'server_error' });
  }
});

server.on('error', (error) => {
  console.error(`字幕服务无法启动（${error.code ?? 'unknown'}）。`);
  process.exitCode = 1;
});
server.listen(port, host, async () => {
  console.log(`字幕页已启动：${origin}`);
  if (demoOnly) return;
  try {
    const [, available] = await Promise.all([
      loadModels((nextPhase) => {
        phase = nextPhase;
        console.log(`正在加载本地模型：${nextPhase}`);
      }),
      waitForPreview(),
    ]);
    previewAvailable = available;
    phase = 'ready';
    console.log('本地模型已就绪。');
  } catch (error) {
    phase = 'failed';
    console.error('无法加载模型。首次启动需要联网下载依赖和模型。', error);
  }
});
