class CaptionCapture extends AudioWorkletProcessor {
  constructor() {
    super();
    this.limit = Math.round(3.4 * sampleRate);
    this.overlap = Math.round(0.35 * sampleRate);
    this.segment = new Float32Array(this.limit + 128);
    this.length = 0;
    this.silence = 0;
    this.preRoll = [];
    this.voiced = 0;
    this.sequence = 0;
    this.previewOffset = 0;
    this.hasOverlap = false;
    this.finished = false;
    this.port.onmessage = () => {
      this.finished = true;
      this.flush();
      this.port.postMessage({ type: 'finished' });
    };
  }

  append(samples) {
    this.segment.set(samples, this.length);
    this.length += samples.length;
  }

  flush(reachedLimit = false) {
    const emit = this.voiced >= 0.15 * sampleRate;
    if (emit) {
      const audio = this.segment.slice(0, this.length).buffer;
      this.port.postMessage({
        type: 'audio', audio, sequence: ++this.sequence, reachedLimit, hasOverlap: this.hasOverlap,
      }, [audio]);
    }
    if (emit && reachedLimit) {
      this.segment.copyWithin(0, this.length - this.overlap, this.length);
      this.length = this.overlap;
      this.hasOverlap = true;
    } else {
      this.length = 0;
      this.hasOverlap = false;
    }
    this.voiced = this.silence = this.previewOffset = 0;
  }

  process(inputs) {
    if (this.finished) return false;
    const input = inputs[0][0];
    if (!input) return true;
    let energy = 0;
    for (const sample of input) energy += sample * sample;
    const audible = energy / input.length >= 0.004 ** 2;
    if (this.length === 0) {
      if (!audible) {
        this.preRoll.push(new Float32Array(input));
        if (this.preRoll.length > 25) this.preRoll.shift();
        return true;
      }
      for (const block of this.preRoll) this.append(block);
      this.preRoll.length = 0;
    }
    this.append(input);
    this.silence = audible ? 0 : this.silence + input.length;
    if (audible) this.voiced += input.length;
    if (this.length - this.previewOffset >= 0.2 * sampleRate) {
      const audio = this.segment.slice(this.previewOffset, this.length).buffer;
      this.port.postMessage({
        type: 'preview', audio, sequence: this.sequence + 1, offset: this.previewOffset, hasOverlap: this.hasOverlap,
      }, [audio]);
      this.previewOffset = this.length;
    }
    if (this.length >= 0.65 * sampleRate && this.silence >= 0.3 * sampleRate) this.flush();
    if (this.length >= this.limit) this.flush(this.silence < 0.1 * sampleRate);
    return true;
  }
}

registerProcessor('caption-capture', CaptionCapture);
