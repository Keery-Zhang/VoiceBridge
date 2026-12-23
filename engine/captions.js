const ui = Object.fromEntries(
  ['start', 'stop', 'status']
    .map((id) => [id, document.getElementById(id)]),
);
let active = null;
let ready = false;
let activeTab = 0;
let idle = '正在检查本地模型…';

function controls() {
  ui.start.disabled = !ready || Boolean(active);
  ui.stop.disabled = !active || active.stopping;
}

function begin(status) {
  const session = { queue: [], previewQueue: [], cancel: new AbortController(), tab: activeTab };
  active = session;
  ui.status.textContent = status;
  controls();
  return session;
}

function finish(session, status) {
  if (session !== active) return;
  active = null;
  clearTimeout(session.flushTimer);
  session.cancel.abort();
  session.stream?.getTracks().forEach((track) => track.stop());
  session.capture?.disconnect();
  session.capture?.port.close();
  session.context?.close().catch(() => {});
  ui.status.textContent = status;
  controls();
}

async function sendPreviews(session) {
  if (active !== session || session.previewing || session.stopping) return;
  session.previewing = true;
  try {
    while (active === session && !session.stopping && session.previewQueue.length) {
      const { audio, sequence, offset, hasOverlap } = session.previewQueue.shift();
      const query = new URLSearchParams({ tab: session.tab, seq: sequence, offset, overlap: Number(hasOverlap) });
      try {
        await fetch('/caption-preview?' + query, {
          method: 'POST',
          headers: { 'Content-Type': 'application/octet-stream' },
          body: audio,
          signal: AbortSignal.any([session.cancel.signal, AbortSignal.timeout(1300)]),
        });
      } catch {}
    }
  } finally {
    session.previewing = false;
  }
}

async function drain(session) {
  if (active !== session || session.processing) return;
  session.processing = true;
  try {
    while (active === session && session.queue.length) {
      const { audio, sequence, reachedLimit, hasOverlap } = session.queue.shift();
      const query = new URLSearchParams({
        tab: session.tab, seq: sequence, limit: Number(reachedLimit), overlap: Number(hasOverlap),
      });
      const response = await fetch('/caption?' + query, {
        method: 'POST',
        headers: { 'Content-Type': 'application/octet-stream' },
        body: audio,
        signal: AbortSignal.any([session.cancel.signal, AbortSignal.timeout(90000)]),
      });
      if (active !== session) return;
      if (!response.ok && response.status !== 429) throw new Error('本地识别失败。');
    }
    if (session.flushed) {
      await fetch('/caption-finish?tab=' + session.tab, {
        method: 'POST',
        signal: AbortSignal.any([session.cancel.signal, AbortSignal.timeout(3000)]),
      });
      finish(session, session.finalStatus ?? '已停止。字幕保留在桌面窗口。');
    }
  } catch (error) {
    finish(session, error.name === 'TimeoutError' ? '本地推理超时。' : error.message);
  } finally {
    session.processing = false;
  }
}

function stop(session, finalStatus) {
  if (active !== session || session.stopping) return;
  if (!session.capture) {
    finish(session, finalStatus ?? '已停止。');
    return;
  }
  session.stopping = true;
  session.finalStatus = finalStatus;
  ui.status.textContent = '已停止采集，正在处理剩余字幕…';
  controls();
  session.stream.getTracks().forEach((track) => track.stop());
  session.capture.port.postMessage('flush');
  session.flushTimer = setTimeout(() => {
    session.flushed = true;
    drain(session);
  }, 1500);
}

async function start() {
  if (active || !ready) return;
  const session = begin('等待浏览器授权音频…');
  try {
    const media = navigator.mediaDevices;
    const captured = await media.getDisplayMedia({
      video: true, audio: true, systemAudio: 'exclude',
      selfBrowserSurface: 'exclude', monitorTypeSurfaces: 'exclude',
    });
    if (session !== active) {
      captured.getTracks().forEach((track) => track.stop());
      return;
    }
    session.stream = captured;
    if (captured.getVideoTracks()[0]?.getSettings().displaySurface !== 'browser') {
      throw new Error('请选择一个网页标签页。');
    }
    const [track] = captured.getAudioTracks();
    if (!track) throw new Error('共享源没有音频。请选择有声音的标签页并勾选共享音频。');
    for (const item of captured.getTracks()) {
      item.addEventListener('ended', () => stop(session), { once: true });
    }
    const context = new AudioContext({ sampleRate: 16000 });
    session.context = context;
    if (context.sampleRate !== 16000) throw new Error('浏览器无法创建所需的 16 kHz 音频流。');
    await context.audioWorklet.addModule('/capture.js');
    if (session !== active) return;
    const source = context.createMediaStreamSource(new MediaStream([track]));
    const capture = new AudioWorkletNode(context, 'caption-capture', {
      channelCount: 1,
      channelCountMode: 'explicit',
    });
    session.capture = capture;
    capture.port.onmessage = ({ data }) => {
      if (active !== session) return;
      if (data.type === 'preview') {
        if (session.previewQueue.length >= 5) session.previewQueue.shift();
        session.previewQueue.push(data);
        sendPreviews(session);
        return;
      }
      if (data.type === 'audio') {
        if (session.queue.length >= 3) {
          session.queue.shift();
          if (!session.stopping) ui.status.textContent = '本地推理暂时跟不上，已跳过较早的积压音频。';
        }
        session.queue.push(data);
      } else if (data.type === 'finished') {
        clearTimeout(session.flushTimer);
        session.flushed = true;
      }
      drain(session);
    };
    source.connect(capture).connect(context.destination);
    await context.resume();
    if (active === session && !session.stopping) ui.status.textContent = '本地字幕运行中。';
  } catch (error) {
    finish(session, error.name === 'NotAllowedError' ? '音频授权未完成。' : error.message);
  }
}

ui.start.addEventListener('click', start);
ui.stop.addEventListener('click', () => { if (active) stop(active); });
window.addEventListener('pagehide', () => { if (active) finish(active, '已停止。'); });

async function checkStatus() {
  const labels = {
    starting: '正在启动模型…',
    whisper: '正在加载英文语音识别模型，首次运行会下载模型…',
    translation: '正在加载英译中模型，首次运行会下载模型…',
    ready: '本地模型已就绪。点击开始后选择浏览器标签页。',
    failed: '模型加载失败。请查看终端，检查网络后重启。',
  };
  let phase;
  try {
    const response = await fetch('/status');
    ({ phase, activeTab } = await response.json());
  } catch { activeTab = 0; }
  ready = phase === 'ready' && activeTab !== 0;
  idle = labels[phase] ?? '正在连接桌面字幕程序…';
  if (phase === 'ready' && !ready) idle = '请在桌面字幕程序中启动单网页模式。';
  if (active && active.tab !== activeTab) finish(active, '桌面字幕程序已停止网页采集。');
  if (!active) ui.status.textContent = idle;
  controls();
  setTimeout(checkStatus, 1000);
}
checkStatus();
