import { fileURLToPath } from 'node:url';
import { availableParallelism } from 'node:os';
import { speakerCount, splitBySpeaker } from './speakers.mjs';

let transcribe;
let translate;
const speakerPort = Number(process.env.CAPTION_SPEAKER_PORT);
const speakerToken = process.env.CAPTION_SPEAKER_TOKEN;

const nonSpeechCue = /^(?:blank audio|no ?speech|no audio|inaudible(?: speech)?|silence|silent|paus(?:e[sd]?|ing)|(?:brief|short|long) pause|mumbl(?:e[sd]?|ing)|indistinct (?:speech|chatter)|(?:background )?(?:noise|music|applause|laughter|chatter)|laughing|clapping|breathing|coughing|sighing|thud(?:s|ding)?|rumbl(?:e[sd]?|ing)|typing(?: sounds?)?|(?:keyboard|mouse)(?: (?:typing|click(?:ing|s)?|clack(?:ing|s)?|sounds?|tapping))*|(?:暂停|停顿|静音|无语音|空白音频|背景噪音|含糊不清|听不清|嘟囔|隆隆(?:声)?|键盘敲击声|键盘卡吱吱作响|键盘咔哒声|打字声|鼠标点击声|音乐|掌声|笑声))[.!…]*$/iu;

const annotation = /\[[^\]]*\]|\([^)]*\)|【[^】]*】|（[^）]*）|［[^］]*］|<\|[^<>]*\|>/gu;
const asteriskAnnotation = /\*{1,2}([^*\r\n]+)\*{1,2}/gu;
const soundAction = /^(?:clear(?:s|ed|ing)? (?:(?:his|her|their|my|the) )?throat|throat clear(?:ing|s)?|coughs|laughs|claps|sighs|breathes|mumbles|清嗓(?:子|声)?|清喉咙)[.!…]*$/iu;

function isNonSpeechCue(text) {
  const normalized = text.trim().replace(/[_-]+/g, ' ').replace(/\s+/g, ' ');
  return nonSpeechCue.test(normalized) || soundAction.test(normalized);
}

function removeAnnotations(text, erase) {
  return text.replace(annotation, erase)
    .replace(asteriskAnnotation, (value, cue) => isNonSpeechCue(cue) ? erase(value) : value);
}

export function stripNonSpeech(text) {
  const cleaned = removeAnnotations(text, () => ' ')
    .replace(/[ \t]{2,}/g, ' ').replace(/\s+([,.!?，。！？])/gu, '$1').trim();
  return isNonSpeechCue(cleaned) || /^[\p{P}\p{S}\s]*$/u.test(cleaned) ? '' : cleaned;
}

export function stripPreviewNonSpeech(text) {
  return stripNonSpeech(text.replace(/(?:^|\s)\*{1,2}[^*\r\n]*$/u, ' '));
}

export function stripTimestampedAnnotations(chunks) {
  const text = chunks.map((chunk) => chunk.text).join('');
  const masked = removeAnnotations(text, (value) => ' '.repeat(value.length));
  let offset = 0;
  return chunks.map((chunk) => {
    const start = offset;
    offset += chunk.text.length;
    return { ...chunk, text: masked.slice(start, offset) };
  });
}

function hasSustainedAudio(samples) {
  const blockSize = 320;
  let audibleBlocks = 0;
  for (let offset = 0; offset + blockSize <= samples.length; offset += blockSize) {
    let energy = 0;
    for (let index = offset; index < offset + blockSize; index++) {
      energy += samples[index] * samples[index];
    }
    if (energy >= blockSize * 0.003 ** 2 && ++audibleBlocks >= 6) return true;
  }
  return false;
}

export async function loadModels(report) {
  const { env, pipeline } = await import('@huggingface/transformers');
  env.cacheDir = fileURLToPath(new URL('./model-cache/', import.meta.url));
  env.allowRemoteModels = false;
  const options = { device: 'cpu', dtype: 'q8' };
  const cores = availableParallelism();
  report('whisper');
  transcribe = await pipeline('automatic-speech-recognition', 'Xenova/whisper-base.en', {
    ...options, session_options: { intraOpNumThreads: Math.min(cores, 8) },
  });
  report('translation');
  translate = await pipeline('translation', 'Xenova/opus-mt-en-zh', {
    ...options, session_options: { intraOpNumThreads: Math.max(1, Math.min(4, Math.floor(cores / 3))) },
  });
}

async function identifySpeakers(samples) {
  if (!speakerPort || !speakerToken) return [];
  const response = await fetch(`http://127.0.0.1:${speakerPort}/speakers`, {
    method: 'POST',
    body: samples,
    headers: { 'Content-Type': 'application/octet-stream', Authorization: `Bearer ${speakerToken}` },
    signal: AbortSignal.timeout(4500),
  });
  if (!response.ok) throw new Error('Speaker service HTTP ' + response.status);
  return response.json();
}

export async function recognizeAudio(samples, distinguishSpeakers = true) {
  if (!hasSustainedAudio(samples)) return [];
  const speakersEnabled = distinguishSpeakers && speakerPort && speakerToken;
  const speakerTask = speakersEnabled ? identifySpeakers(samples).catch((error) => {
    console.error('说话人分析失败。', error);
    return [];
  }) : [];
  const [result, turns] = await Promise.all([transcribe(samples, {
    max_new_tokens: 96,
    no_repeat_ngram_size: 3,
    return_timestamps: speakersEnabled ? 'word' : false,
  }), speakerTask]);
  if (result.chunks && speakerCount(turns) > 1) result.chunks = stripTimestampedAnnotations(result.chunks);
  return splitBySpeaker(result, turns).map(({ original, speaker }) => ({
    original: stripNonSpeech(original), speaker,
  })).filter(({ original }) => original);
}

export async function translateSentence(text) {
  const [result] = await translate(text, { max_new_tokens: 160 });
  return stripNonSpeech(result.translation_text);
}

export async function caption(samples, emit = () => {}, distinguishSpeakers = true) {
  const turns = await recognizeAudio(samples, distinguishSpeakers);
  for (const turn of turns) {
    emit(turn);
    const translation = await translateSentence(turn.original);
    if (translation) emit({ translation });
  }
}
