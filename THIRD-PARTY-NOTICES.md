# Third-party components

VoiceBridge's source license does not replace the terms applicable to downloaded dependencies.
The Windows manifest pins the source and checksum for each dependency. Package archives retain
their bundled license files. Model weights and native dependencies are excluded from the source tree.

| Component | Source and license references |
|---|---|
| .NET Desktop Runtime | [Microsoft download metadata](https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json), [MIT and third-party notices](https://github.com/dotnet/runtime) |
| Node.js | [Node.js v24.15.0](https://nodejs.org/dist/v24.15.0/), [Node.js notices](https://github.com/nodejs/node/blob/v24.15.0/LICENSE) |
| NAudio | [NAudio MIT license](https://github.com/naudio/NAudio/blob/main/license.txt) |
| Transformers.js and ONNX Runtime | [Transformers.js Apache-2.0](https://github.com/huggingface/transformers.js/blob/main/LICENSE), [ONNX Runtime MIT and binary notices](https://github.com/microsoft/onnxruntime) |
| Whisper English ONNX | [Xenova conversion](https://huggingface.co/Xenova/whisper-base.en), [OpenAI Whisper MIT](https://github.com/openai/whisper#license) |
| OPUS-MT translation | [Xenova conversion](https://huggingface.co/Xenova/opus-mt-en-zh), [Helsinki-NLP Apache-2.0 base model](https://huggingface.co/Helsinki-NLP/opus-mt-en-zh) |
| Sherpa-ONNX and streaming Zipformer | [Sherpa-ONNX Apache-2.0](https://github.com/k2-fsa/sherpa-onnx/blob/master/LICENSE), [Zipformer conversion](https://huggingface.co/csukuangfj/sherpa-onnx-streaming-zipformer-en-2023-06-26) |
| Pyannote segmentation and CAM++ embeddings | [Sherpa-ONNX Pyannote distribution and MIT notice](https://github.com/k2-fsa/sherpa-onnx/releases/tag/speaker-segmentation-models), [3D-Speaker Apache-2.0](https://github.com/modelscope/3D-Speaker/blob/main/LICENSE) |
| Wink POS Tagger | [Wink POS Tagger MIT](https://github.com/winkjs/wink-pos-tagger) |

Do not mirror the model or native archives before verifying redistribution terms and any additional notices for the precise versions. The launcher downloads the locked upstream assets.
