# Manga OCR

Manga OCR by kha-white. Apache License 2.0, see Apache-2.0.txt.
Original model and vocabulary https://huggingface.co/kha-white/manga-ocr-base
Quantized ONNX conversion https://huggingface.co/onnx-community/manga-ocr-base-ONNX/tree/f9023406bb2f6b17df67bc4a327c56ecd20611f0
The two quantized files are unmodified. vocab.txt is renamed manga-vocab.txt.
Ether uses its own ONNX Runtime decoding implementation.

- encoder_model_quantized.onnx SHA256 ddd1af56963093795705fa38da6ce7e6567d1658e7c7359db7e13fcd37dbf279
- decoder_model_quantized.onnx SHA256 2e7177d2b0a59f1c612b694ed70c13971bee765cc2b2bc7bc9376e4753652f27
- manga-vocab.txt SHA256 344fbb6b8bf18c57839e924e2c9365434697e0227fac00b88bb4899b78aa594d
