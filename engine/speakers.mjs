import { fileURLToPath } from 'node:url';

const sampleRate = 16000;
const embeddingFile = fileURLToPath(new URL('./speaker-models/speaker-embedding.onnx', import.meta.url));
const segmentationFile = fileURLToPath(new URL('./speaker-models/speaker-segmentation.onnx', import.meta.url));

export class SpeakerTracker {
  static async load() {
    const { default: sherpa } = await import('sherpa-onnx-node');
    const embedding = { model: embeddingFile, numThreads: 1 };
    return new SpeakerTracker(new sherpa.OfflineSpeakerDiarization({
      segmentation: { pyannote: { model: segmentationFile, windowShiftRatio: 0.1 }, numThreads: 1 },
      embedding,
      clustering: { numClusters: -1, threshold: 0.48 },
      minDurationOn: 0.3,
      minDurationOff: 0.24,
    }), new sherpa.SpeakerEmbeddingExtractor(embedding));
  }

  constructor(diarizer, extractor) {
    this.diarizer = diarizer;
    this.extractor = extractor;
    this.profiles = [];
    this.nextId = 1;
  }

  track(samples) {
    if (samples.length < sampleRate * 0.55) return [];
    const duration = samples.length / sampleRate;
    const turns = this.diarizer.process(samples)
      .map(({ start, end, speaker }) => ({
        start: Math.max(0, start), end: Math.min(duration, end), cluster: speaker,
      }))
      .filter(({ start, end }) => end - start >= 0.25)
      .sort((first, second) => first.start - second.start || first.end - second.end);

    const regionsByCluster = new Map([...new Set(turns.map(({ cluster }) => cluster))]
      .map((cluster) => [cluster, exclusiveRegions(turns, cluster)]));
    for (const turn of turns) {
      const clean = regionsByCluster.get(turn.cluster).map(({ start, end }) => ({
        start: Math.max(start, turn.start), end: Math.min(end, turn.end),
      })).filter(({ start, end }) => end > start);
      const embedding = this.embed(samples, clean);
      const used = new Set(turns.filter((other) => other.speaker && other.cluster !== turn.cluster &&
        other.start < turn.end && other.end > turn.start).map(({ speaker }) => speaker));
      turn.speaker = embedding ? this.identify(embedding, used) : null;
    }
    for (const [cluster, regions] of regionsByCluster) {
      const members = turns.filter((turn) => turn.cluster === cluster);
      const known = members.filter(({ speaker }) => speaker !== null);
      if (!known.length) {
        const embedding = this.embed(samples, regions);
        const speaker = embedding ? this.identify(embedding, new Set()) : null;
        for (const turn of members) turn.speaker = speaker;
        continue;
      }
      for (const turn of members) {
        if (turn.speaker !== null) continue;
        const closest = known.reduce((best, entry) =>
          Math.abs(entry.start - turn.start) < Math.abs(best.start - turn.start) ? entry : best);
        turn.speaker = closest.speaker;
      }
    }
    return turns;
  }

  embed(samples, regions) {
    const spans = regions.map(({ start, end }) => samples.subarray(
      Math.round(start * sampleRate), Math.round(end * sampleRate),
    ));
    const length = spans.reduce((total, span) => total + span.length, 0);
    if (length < sampleRate * 0.65) return null;
    const joined = new Float32Array(length);
    let offset = 0;
    for (const span of spans) {
      joined.set(span, offset);
      offset += span.length;
    }
    const stream = this.extractor.createStream();
    stream.acceptWaveform({ samples: joined, sampleRate });
    stream.inputFinished();
    return this.extractor.isReady(stream) ? normalize(this.extractor.compute(stream)) : null;
  }

  identify(embedding, used) {
    let best = null;
    let score = 0.57;
    for (const profile of this.profiles) {
      if (used.has(profile.id)) continue;
      const similarity = cosine(profile.embedding, embedding);
      if (similarity > score) {
        best = profile;
        score = similarity;
      }
    }
    if (best) {
      const combined = best.embedding.map((value, index) => 0.82 * value + 0.18 * embedding[index]);
      best.embedding = normalize(combined) ?? best.embedding;
      return best.id;
    }
    const id = this.nextId++;
    this.profiles.push({ id, embedding });
    return id;
  }
}

function exclusiveRegions(turns, cluster) {
  const boundaries = [...new Set(turns.flatMap(({ start, end }) => [start, end]))].sort((a, b) => a - b);
  const spans = [];
  for (let index = 1; index < boundaries.length; index++) {
    const start = boundaries[index - 1];
    const end = boundaries[index];
    const active = turns.filter((turn) => turn.start < end && turn.end > start);
    if (active.length === 1 && active[0].cluster === cluster) spans.push({ start, end });
  }
  return spans;
}

function normalize(vector) {
  const norm = Math.sqrt(cosine(vector, vector));
  return norm > 0 && Number.isFinite(norm) ? Float32Array.from(vector, (value) => value / norm) : null;
}

function cosine(first, second) {
  let sum = 0;
  for (let index = 0; index < first.length; index++) sum += first[index] * second[index];
  return sum;
}

export function splitBySpeaker(result, turns) {
  const leader = turns.reduce((longest, turn) =>
    !longest || turn.end - turn.start > longest.end - longest.start ? turn : longest, null);
  if (!result.chunks?.length || speakerCount(turns) < 2) {
    return [{ original: result.text, speaker: leader?.speaker ?? null }];
  }
  const groups = [];
  for (const chunk of result.chunks) {
    if (!chunk.text.trim()) continue;
    const [start, end] = chunk.timestamp ?? [];
    let best = leader;
    if (Number.isFinite(start)) {
      const finish = Number.isFinite(end) ? Math.max(end, start + 0.01) : start + 0.15;
      let score = -Infinity;
      for (const turn of turns) {
        const overlap = Math.min(finish, turn.end) - Math.max(start, turn.start);
        if (overlap > score) { best = turn; score = overlap; }
      }
    }
    const identity = speakerKey(best);
    if (groups.at(-1)?.identity !== identity) {
      groups.push({ original: '', identity, speaker: best.speaker });
    }
    groups.at(-1).original += chunk.text;
  }
  return groups;
}

function speakerKey(turn) {
  return turn.speaker ?? `cluster:${turn.cluster}`;
}

export function speakerCount(turns) {
  return new Set(turns.map(speakerKey)).size;
}
