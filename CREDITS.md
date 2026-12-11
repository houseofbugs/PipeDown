# Credits & Open-Source Licenses

Full third-party license texts and attribution notices are provided in [THIRD_PARTY_NOTICES.txt](THIRD_PARTY_NOTICES.txt).

**PipeDown** is released under the **MIT License** ([LICENSE](LICENSE)) and incorporates the following open-source neural checkpoints, audio libraries, runtimes, and virtual audio drivers:

1. **VoxLock v2 (`TSE-BSRNN` 27M `INT8` Streaming Weights) & REAL-TSE / WeSep** (`Models/enroll.onnx`, `Models/chunk_int8.onnx`)
   - Upstream Project & Checkpoints: [arbazsiddiqui/voxlock](https://github.com/arbazsiddiqui/voxlock) / [HuggingFace `arbazsiddiqui/voxlock`](https://huggingface.co/arbazsiddiqui/voxlock) (Arbaz Siddiqui)
   - Baseline Architecture: **REAL-TSE** (`tfmap_context_causal_100`, Ke Zhang) / [WeSep (`wenet-e2e/wesep`)](https://github.com/wenet-e2e/wesep)
   - License: **Apache License 2.0**

2. **DeepFilterNet3 (`v0.5.6` Native 48 kHz Noise Suppression)** (`Native/df.dll`, `Models/DeepFilterNet3_onnx.tar.gz`)
   - Upstream Project: [Rikorose/DeepFilterNet](https://github.com/Rikorose/DeepFilterNet) (**Hendrik Schröter** and contributors)
   - License: Dual-licensed under **MIT License** OR **Apache License 2.0**

3. **WeSpeaker `CAM++` Speaker Verification Model** (`Models/wespeaker_campp.onnx`)
   - Upstream Project: [wenet-e2e/wespeaker](https://github.com/wenet-e2e/wespeaker) & [k2-fsa/sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx)
   - License: **Apache License 2.0**

4. **Xiph.Org RNNoise** (`Native/rnnoise.dll` — *compiled directly from official Xiph C source*)
   - Repository: [xiph/rnnoise](https://github.com/xiph/rnnoise) (**Jean-Marc Valin** / **Xiph.Org Foundation** / Mozilla / Amazon)
   - License: **BSD 3-Clause License**

5. **Microsoft ONNX Runtime** (`Microsoft.ML.OnnxRuntime`)
   - Repository: [microsoft/onnxruntime](https://github.com/microsoft/onnxruntime) (**Microsoft Corporation**)
   - License: **MIT License**

6. **VB-Audio Virtual Cable** *(Not bundled; optionally downloaded on explicit user confirmation from `https://download.vb-audio.com/`)*
   - Official Website: [https://vb-audio.com/Cable/](https://vb-audio.com/Cable/) (**Vincent Burel** / **VB-Audio Software**)
