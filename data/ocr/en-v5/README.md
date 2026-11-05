# PP-OCRv5 English recognition model

This directory contains the official PaddlePaddle `en_PP-OCRv5_mobile_rec` recognition model used by ManualStudio for small English text, digits, dates and times. It is bundled for local, offline inference; it does not install PaddleOCR or any other package.

## Source and provenance

- Model repository: `PaddlePaddle/en_PP-OCRv5_mobile_rec`
- Pinned model revision: `267c36e24c331595590fe7bd72bde2436fd286f2`
- Repository URL: <https://huggingface.co/PaddlePaddle/en_PP-OCRv5_mobile_rec>
- Exact file lengths and SHA-256 hashes: [`source.json`](source.json)
- Upstream project: <https://github.com/PaddlePaddle/PaddleOCR>
- License: Apache License 2.0; the upstream PaddleOCR license text is included as [`LICENSE`](LICENSE).
- License source: <https://github.com/PaddlePaddle/PaddleOCR/blob/main/LICENSE>
- Included license SHA-256: `3840C5C0C61C294264D2DD77B8777BE6DDD90121EF4E0E64ABCD22EDEA581D6E`

## Scope

The model supplements the Chinese PP-OCRv5 recognizer when a cropped region primarily contains Latin letters or digits. Recognition remains probabilistic: image scale, font, compression, borders and contrast can all change the result. ManualStudio must retain the observed readings for review and must not treat this model as guaranteeing 100% accuracy.

The runtime loader is responsible for selecting compatible Paddle inference settings. These model files are data only.
