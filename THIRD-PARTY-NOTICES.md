# Third-party notices

Kotoba bundles no third-party data in its source tree; the provisioning script downloads the
datasets and models below (pinned versions and SHA-256 in `deploy/provision/manifest.json`).
Adaptations Kotoba derives from ShareAlike data (Chinese senses merged into JMdict entries, level and
difficulty estimates, frequency ranks) are offered under the same licences.

## Dictionaries and language data

| Data | Rights holder | Licence | Used for |
|---|---|---|---|
| JMdict, KANJIDIC2, KRADFILE (via jmdict-simplified 3.6.2) | © Electronic Dictionary Research and Development Group (EDRDG) | CC BY-SA 4.0 — https://www.edrdg.org/edrdg/licence.html | Dictionary entries, kanji, radicals |
| Tomoshi open dictionary data v2026-11-16 | Y1Z (tomoshi-app/tomoshi-dict-data) | CC BY-SA 4.0 (kanji_strokes: CC BY-SA 3.0); JMdict-derived tables credit EDRDG | Chinese senses, Chinese kanji glosses, frequency rank |
| Wiktionary, Chinese edition (Japanese entries via kaikki.org / wiktextract) | Wiktionary contributors | CC BY-SA 4.0 / GFDL | Chinese meaning supplement |
| Tatoeba sentences and links | Tatoeba contributors | CC BY 2.0 FR | Example sentences (Japanese–Chinese) |
| JLPT vocabulary lists | Jonathan Waller (tanos.co.uk); JMdict mapping by stephenmk/yomitan-jlpt-vocab | CC BY (lists); CC BY-SA 4.0 (mapping) | JLPT levels |
| wordfreq `large_ja` (v3.1.1 data) | Robyn Speer; includes data from SUBTLEX, OpenSubtitles, Google Books Ngrams, Wikipedia and others | CC BY-SA 4.0 | Word frequency, level estimation |
| Kanjium `accents.txt` | mifunetoshiro | CC BY-SA 4.0 | Pitch accent |
| UniDic CWJ 2025-12 | NINJAL | GPL-2.0 / LGPL-2.1 / BSD-3-Clause (triple licence; Kotoba uses BSD-3-Clause) | Morphological analysis |
| hanabira.org Japanese content (grammar_json, commit 1462bb37) | hanabira.org — https://hanabira.org | CC BY 4.0 | Grammar points, their JLPT levels, explanations and examples. Kotoba adds detection rules, pattern spans and Chinese translations of the explanations made by the local LLM (marked as AI translations in the app); these adaptations are offered under CC BY 4.0 as well. |

## Models

| Model | Rights holder | Licence |
|---|---|---|
| PP-OCRv6 small/medium detection & recognition, PP-LCNet textline orientation (ONNX) | PaddlePaddle | Apache-2.0 |
| manga-ocr base (ONNX export by onnx-community; vocab from kha-white/manga-ocr-base) | Maciej Budyś (kha-white); trained on Manga109-s | Apache-2.0 |
| comic-text-and-bubble-detector | ogkalu | Apache-2.0 |
| Qwen3-4B-Instruct-2507 (GGUF by unsloth) | Alibaba Qwen team | Apache-2.0 |
| VOICEVOX engine and voices | Hiroshiba and each character's rights holder | VOICEVOX engine LGPL-3.0; each voice has its own terms of use — credit "VOICEVOX:<character>" wherever audio is played |

## Software

| Component | Licence | Notes |
|---|---|---|
| NMeCab 0.10.2 (vendored in `third_party/NMeCab`, modified) | GPL-2.0-or-later OR LGPL-2.1-or-later; used under LGPL-2.1 | Port of MeCab (Taku Kudo, NTT). Patches listed in its README. If a Kotoba image is distributed, the modified source must be offered with it. |
| ts-fsrs 6.0.1 (algorithm ported to C# in `Kotoba.Srs`; used as-is in the app) | MIT | © open-spaced-repetition |
| @open-spaced-repetition/srs-kit (scheduler semantics ported) | BSD-3-Clause | © open-spaced-repetition |
| Pillow resampling (`Resample.c`) and `L` conversion, ported in `Kotoba.Manga/PilImage.cs` | MIT-CMU (Pillow licence) | © Jeffrey A. Clark and contributors |
| manga-ocr `post_process`, jaconv `h2z` tables (ported) | Apache-2.0 / MIT | kha-white; ikegami-yukino |
| genanki package format (ported writer) | MIT | © Kerrick Staley |
| Sdcb.OpenVINO, Sdcb.OpenVINO.PaddleOCR | Apache-2.0 | sdcb |
| OpenVINO runtime | Apache-2.0 | Intel |
| OpenCvSharp4 / OpenCV | Apache-2.0 | |
| ONNX Runtime | MIT | Microsoft |
| SmartReader (and AngleSharp) | Apache-2.0 / MIT | |
| Npgsql, Npgsql.EntityFrameworkCore.PostgreSQL | PostgreSQL License | |
| Geralt (libsodium) | MIT / ISC | |
| ZstdSharp, SharpCompress | MIT | |
| .NET, ASP.NET Core, EF Core, Microsoft.Data.Sqlite (SQLite: public domain) | MIT | Microsoft |
| Expo, React Native, React, TanStack Query, zustand, react-native-svg | MIT | |
| PostgreSQL | PostgreSQL License | |
| llama.cpp | MIT | ggml-org |
| Caddy | Apache-2.0 | |
