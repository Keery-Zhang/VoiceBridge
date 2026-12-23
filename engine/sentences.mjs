import { needsContinuation, reviewJoin, startsIndependentClause } from './sentence-tools/review.mjs';

const sentenceEnd = /[.!?]+["”’']*(?=\s|$)/g;
const abbreviation = /(?:\b(?:Mr|Mrs|Ms|Dr|Prof|Sr|Jr|St|e\.g|i\.e|vs|No|Fig|Inc|Ltd)|\b[A-Z](?:\.[A-Z])*)\.$/u;
const sentenceStart = /^(?:["“'‘]\s*)?(?:I\b|We\b|You\b|They\b|He\b|She\b|It\b|That\b|This\b|These\b|Those\b|There\b|(?:The|A|An)\s|(?:However|Meanwhile|Next|Finally|Nevertheless|Anyway|Therefore)\b)/u;
const closingPeriod = /(?<!\.)\.(["”’']*)$/u;
const reviewWindowMs = 5600;

function firstBoundary(text) {
  for (const match of text.matchAll(sentenceEnd)) {
    if (match[0].startsWith('.') && abbreviation.test(text.slice(0, match.index + 1))) continue;
    return match.index + match[0].length;
  }
  return -1;
}

function withoutClosingPeriod(text) {
  return text.replace(closingPeriod, '$1');
}

function firstClause(text) {
  const end = firstBoundary(text);
  return end === -1 ? text : text.slice(0, end);
}

function reviewPrefix(previous, text) {
  const prefix = firstClause(text);
  const review = reviewJoin(previous, prefix);
  return review && { previous: review.previous, next: review.next + text.slice(prefix.length) };
}

function trimRepeatedPrefix(previous, next) {
  const normalize = (word) => word.toLowerCase().replace(/[^\p{L}\p{N}']/gu, '');
  const tail = previous.split(/\s+/).slice(-4).map(normalize);
  const head = [...next.matchAll(/\S+/g)].slice(0, 4);
  for (let length = Math.min(head.length, tail.length); length > 0; length--) {
    const repeated = tail.slice(-length);
    if (length === 1 && repeated[0].length < 4) continue;
    if (repeated.every((word, index) => word === normalize(head[index][0]))) {
      return next.slice(head[length - 1].index + head[length - 1][0].length).trimStart();
    }
  }
  return next;
}

export class SentenceStream {
  constructor(publish, translate) {
    this.publish = publish;
    this.translate = translate;
    this.line = 0;
    this.pending = null;
    this.previewEntry = null;
    this.previewText = '';
    this.lastFinal = null;
    this.jobs = [];
    this.translating = false;
  }

  push(turns, { boundary = 'pause', overlap = false } = {}) {
    for (let index = 0; index < turns.length; index++) {
      const turn = turns[index];
      const previousSpeaker = this.pending?.speaker ?? this.lastFinal?.speaker;
      const sameSpeaker = previousSpeaker == null || turn.speaker == null || previousSpeaker === turn.speaker;
      let text = turn.original.trim();
      if (index === 0 && overlap && sameSpeaker) {
        text = trimRepeatedPrefix(this.pending?.original ?? this.lastFinal?.original ?? '', text);
      }
      if (!text) continue;
      let join = this.pending?.provisional && sameSpeaker ? reviewPrefix(this.pending.original, text) : null;
      if (!sameSpeaker) this.finish();
      else if (this.pending?.provisional && !join) {
        const startsNewSentence = startsIndependentClause(firstClause(text)) ||
          (sentenceStart.test(text) && !needsContinuation(this.pending.original));
        if (startsNewSentence) this.finish();
      }
      if (!this.pending && sameSpeaker && this.lastFinal &&
          performance.now() - this.lastFinal.finishedAt <= reviewWindowMs) {
        join = reviewPrefix(this.lastFinal.original, text);
        if (join) this.reopenLast();
      }
      if (this.pending) {
        this.pending.provisional = false;
        this.pending.speaker ??= turn.speaker;
        this.pending.original = join ? join.previous + ' ' + join.next : this.pending.original + ' ' + text;
      } else this.pending = this.begin(text, turn.speaker);

      const lastTurn = index === turns.length - 1;
      const softPeriod = lastTurn && (boundary === 'limit' || needsContinuation(this.pending.original));
      const provisional = softPeriod && closingPeriod.test(this.pending.original) &&
        !abbreviation.test(this.pending.original);
      if (provisional) this.pending.original = withoutClosingPeriod(this.pending.original);

      let end;
      while (this.pending && (end = firstBoundary(this.pending.original)) !== -1) {
        const remainder = this.pending.original.slice(end).trimStart();
        const original = this.pending.original.slice(0, end);
        const continuation = remainder && reviewPrefix(original, remainder);
        if (continuation) {
          this.pending.original = continuation.previous + ' ' + continuation.next;
          continue;
        }
        const speaker = this.pending.speaker;
        this.pending.original = original;
        this.finish(false);
        if (remainder) this.pending = this.begin(remainder, speaker);
      }
      if (this.pending) {
        this.pending.provisional = provisional;
        this.publishOriginal(this.pending);
      }
    }
  }

  begin(original, speaker) {
    if (this.previewEntry && !this.previewEntry.original) {
      this.previewEntry.original = original;
      this.previewEntry.speaker = speaker;
      return this.previewEntry;
    }
    return { line: ++this.line, original, speaker, provisional: false, revision: 0 };
  }

  preview(text, overlap) {
    const base = this.pending?.original ?? '';
    const fragment = overlap ? trimRepeatedPrefix(base || this.lastFinal?.original || '', text) : text;
    if (!fragment) return;
    const display = base ? `${base} ${fragment}` : fragment.replace(/^\p{L}/u, (letter) => letter.toUpperCase());
    if (display === this.previewText) return;
    this.previewEntry ??= this.pending ?? this.begin('', null);
    this.previewText = display;
    this.previewEntry.publishedOriginal = undefined;
    this.publish({ line: this.previewEntry.line, original: display, speaker: this.previewEntry.speaker });
  }

  clearPreview() {
    if (!this.previewEntry) return;
    const entry = this.previewEntry;
    this.previewEntry = null;
    this.previewText = '';
    if (entry.original) this.publishOriginal(entry);
    else this.publish({ line: entry.line, remove: true });
  }

  publishOriginal(entry) {
    if (entry.original === entry.publishedOriginal && entry.speaker === entry.publishedSpeaker) return;
    entry.publishedOriginal = entry.original;
    entry.publishedSpeaker = entry.speaker;
    this.publish({ line: entry.line, original: entry.original, speaker: entry.speaker });
  }

  finish(restorePeriod = true) {
    if (!this.pending) return;
    const entry = this.pending;
    this.pending = null;
    if (entry.provisional && restorePeriod && !needsContinuation(entry.original)) {
      entry.original += '.';
    }
    this.publishOriginal(entry);
    entry.finishedAt = performance.now();
    this.lastFinal = entry;
    this.jobs.push({ entry, original: entry.original, revision: entry.revision });
    if (!this.translating) {
      this.translating = true;
      setImmediate(() => this.drainTranslations());
    }
  }

  reopenLast() {
    this.clearPreview();
    const entry = this.lastFinal;
    this.lastFinal = null;
    entry.revision++;
    if (entry.hadTranslation) {
      this.publish({ line: entry.line, clearTranslation: true });
      entry.hadTranslation = false;
    }
    this.pending = entry;
  }

  reset() {
    this.clearPreview();
    this.finish();
    this.lastFinal = null;
  }

  async drainTranslations() {
    while (this.jobs.length) {
      const { entry, original, revision } = this.jobs.shift();
      if (revision !== entry.revision) continue;
      try {
        const translation = await this.translate(original);
        if (revision === entry.revision && translation) {
          entry.hadTranslation = true;
          this.publish({ line: entry.line, translation });
        }
      } catch (error) { console.error('本地翻译失败。', error); }
    }
    this.translating = false;
  }
}
