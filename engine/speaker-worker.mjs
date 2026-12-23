import { createServer } from 'node:http';
import { SpeakerTracker } from './speakers.mjs';
import { createOnlinePreview } from './online-preview.mjs';

const port = Number(process.env.CAPTION_SPEAKER_PORT);
const token = process.env.CAPTION_SPEAKER_TOKEN;
if (!Number.isInteger(port) || port < 1 || port > 65535 || !token) {
  throw new Error('Speaker service configuration is missing.');
}
const tracker = await SpeakerTracker.load();
let preview;
try { preview = createOnlinePreview(); }
catch (error) { console.error('无法启动逐词预览，仍可输出整句字幕。', error); }

createServer(async (request, response) => {
  if (request.headers.host !== `127.0.0.1:${port}` || request.headers.authorization !== `Bearer ${token}`) {
    response.writeHead(403).end();
    return;
  }
  const url = new URL(request.url, `http://127.0.0.1:${port}`);
  if (request.method === 'GET' && url.pathname === '/status') {
    response.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify({ preview: Boolean(preview) }));
    return;
  }
  const size = Number(request.headers['content-length']);
  const isPreview = url.pathname === '/preview';
  if (request.method !== 'POST' || (!isPreview && url.pathname !== '/speakers') ||
      request.headers['content-type'] !== 'application/octet-stream' ||
      !Number.isInteger(size) || size < 4 || size > 16000 * (isPreview ? 0.5 : 7) * 4 || size % 4 !== 0) {
    response.writeHead(400).end();
    return;
  }
  try {
    const audio = new Float32Array(size / 4);
    const payload = new Uint8Array(audio.buffer);
    let offset = 0;
    for await (const chunk of request) {
      payload.set(chunk, offset);
      offset += chunk.length;
    }
    if (offset !== size || audio.some((sample) => !Number.isFinite(sample))) {
      response.writeHead(400).end();
      return;
    }
    let result;
    if (isPreview) {
      const key = url.searchParams.get('key');
      const start = Number(url.searchParams.get('offset'));
      if (!key || key.length > 64 || !Number.isSafeInteger(start) || start < 0) {
        response.writeHead(400).end();
        return;
      }
      result = { text: preview?.(key, start, audio) ?? '' };
    } else result = tracker.track(audio);
    response.writeHead(200, { 'Content-Type': 'application/json' }).end(JSON.stringify(result));
  } catch (error) {
    console.error('说话人分析失败。', error);
    response.writeHead(500).end();
  }
}).listen(port, '127.0.0.1');
