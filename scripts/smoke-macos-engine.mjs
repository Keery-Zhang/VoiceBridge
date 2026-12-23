import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createServer } from 'node:net';
import { join, resolve } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';

async function availablePort() {
  const server = createServer();
  await new Promise((ready, fail) => server.once('error', fail).listen(0, '127.0.0.1', ready));
  const { port } = server.address();
  await new Promise((ready, fail) => server.close(error => error ? fail(error) : ready()));
  return port;
}

const resources = resolve(process.argv[2]);
const main = await availablePort();
let speaker = await availablePort();
while (speaker === main) speaker = await availablePort();
const options = {
  cwd: join(resources, 'engine'),
  env: {
    ...process.env,
    CAPTION_PORT: String(main),
    CAPTION_SPEAKER_PORT: String(speaker),
    CAPTION_SPEAKER_TOKEN: 'local-development-test',
  },
  stdio: 'inherit',
};
const children = ['speaker-worker.mjs', 'server.mjs'].map(script => spawn(join(resources, 'node'), [script], options));
try {
  let state;
  const origin = `http://127.0.0.1:${main}`;
  for (let attempt = 0; attempt < 180; attempt++) {
    assert.ok(children.every(child => child.exitCode === null), 'An engine process exited before warmup.');
    state = await fetch(`${origin}/status`).then(response => response.json()).catch(() => null);
    if (state?.phase === 'ready' || state?.phase === 'failed') break;
    await delay(500);
  }
  assert.equal(state?.phase, 'ready');
  assert.equal(state?.previewAvailable, true);
  const page = await fetch(`${origin}/tab`);
  assert.ok(page.ok);
  assert.match(await page.text(), /capture\.js|captions\.js/);
  const blank = new Float32Array(16000);
  const result = await fetch(`${origin}/caption?seq=1`, {
    method: 'POST', body: blank, headers: { Origin: origin, 'Content-Type': 'application/octet-stream' },
  });
  assert.equal((await result.json()).accepted, true);
  assert.deepEqual(await fetch(`${origin}/caption-events?after=0`).then(response => response.json()), []);
  console.log('Local speech, translation and speaker/preview services are ready. Silence emitted no subtitle.');
} finally {
  for (const child of children) child.kill();
}
