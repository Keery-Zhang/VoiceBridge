import { fileURLToPath } from 'node:url';
import sherpa from 'sherpa-onnx-node';

function modelFile(name) {
  return fileURLToPath(new URL(`./streaming-model/${name}`, import.meta.url));
}

export function createOnlinePreview() {
  const recognizer = new sherpa.OnlineRecognizer({
    featConfig: { sampleRate: 16000, featureDim: 80 },
    modelConfig: {
      transducer: {
        encoder: modelFile('encoder.onnx'),
        decoder: modelFile('decoder.onnx'),
        joiner: modelFile('joiner.onnx'),
      },
      tokens: modelFile('tokens.txt'),
      numThreads: 1,
      provider: 'cpu',
    },
    decodingMethod: 'greedy_search',
    enableEndpoint: false,
  });
  let current;
  return (key, offset, samples) => {
    if (current?.key !== key || current.offset !== offset) {
      current = { key, offset, stream: recognizer.createStream() };
    }
    current.offset += samples.length;
    current.stream.acceptWaveform({ sampleRate: 16000, samples });
    while (recognizer.isReady(current.stream)) recognizer.decode(current.stream);
    const text = recognizer.getResult(current.stream).text.trim();
    // Hold the last group until the decoder starts another word. It can still be a subword.
    const words = text.split(/\s+/).filter(Boolean);
    words.pop();
    return words.join(' ').toLowerCase().replace(/\bi(?=\b|')/g, 'I');
  };
}
