# Kotoba backend stack: final decision (C# / .NET 10)

Decided 2026-12-05 from the verified research. Versions are the latest confirmed as of that date, and every one should be pinned exactly.

**结论：后端全部使用 C#（.NET 10 LTS），生产环境不保留 Python sidecar。Python 和 Node 只在开发阶段用来离线生成测试基准数据，不部署。**

## 0. TL;DR
- **Backend stack:** .NET 10 LTS (runtime 10.0.15, SDK 10.0.404, supported until 2028-11-14), ASP.NET Core minimal APIs, EF Core 10 with Npgsql 10, PostgreSQL 18.
- **Containers:** one solution builds two .NET containers.
  - `kotoba-api` holds only managed code: API, auth, FSRS, tokenizer, importers, exports and the non-ML job queues.
  - `kotoba-worker` holds the native ML code: PaddleOCR through OpenVINO, and manga-ocr through ONNX Runtime.
  - `voicevox` and `llama.cpp` stay as language-agnostic HTTP services, as already planned.
- **Python:** every Python component now has a verified C# replacement, so none stays in Python. Python sidecars exist only as predefined escape hatches (section 4), and none is built now.
- **Gates before feature work:**
  - G1: NMeCab with UniDic 202512 spike.
  - G2: container and native-library smoke test.
  - G3: OCR CPU accuracy on a Japanese test set.

## 1. Containers and runtime layout

| Service | Base image | Runs | Volumes / devices | Starting mem limit |
|---|---|---|---|---|
| `postgres` | `postgres:18` (pin 18.x; PG 19 is two weeks old and Npgsql 10 support for it is unverified) | DB and the job-queue table | `pgdata` | 2 GB |
| `kotoba-api` | `mcr.microsoft.com/dotnet/aspnet:10.0.15-noble-chiseled-extra` (pinned by exact tag) | SQL migrations on every start when an owner connection string is set (compose sets `ConnectionStrings__Owner`; as the **owner** role, under an advisory lock; no separate one-shot container), minimal APIs, auth, FSRS, tokenizer and long-unit merge, importers (`docker compose run --rm api import …`), article extraction, Anki export, queues `general`(2), `llm`(1) (TTS is a direct HTTP call to voicevox, not a queue) | `/data` (the whole data folder, read-write). provision.sh (run as root before the first start) gives `uploads/`, `keys/`, `audio/`, `cache/`, `ov-cache/` to UID 1654; `dict/` and `models/` stay root-owned, so the api can read but not change them. In serve mode the api exits with a FATAL line if keys/uploads/audio/cache are not writable | 3 GB (the ~1 GB UniDic page cache is charged here) |
| `kotoba-worker` | `mcr.microsoft.com/dotnet/runtime:10.0.15-noble` (full noble, no ASP.NET); the Intel compute runtime only in the `-gpu` variant (build arg `INTEL_GPU=1`) | OCR and manga OCR, queues `ocr`(1), `manga`(1) | `/data/models` (ro), `/data/uploads` (ro), `/data/ov-cache`; with `docker-compose.gpu.yml` also `/dev/dri` + `group_add: [render GID]` | 3 GB |
| `voicevox` | VOICEVOX engine, CPU build, pinned | TTS over HTTP | – | ~2 GB (measure) |
| `llama` | llama.cpp server, pinned | LLM over HTTP. Started through a `/bin/sh` wrapper: without the optional model it prints "No model … AI features are off" and waits idle (healthcheck passes); after the model is downloaded, `docker compose restart llama` starts llama-server | `/models` (ro) | the remainder |

Rules:
- **Why split API and worker:** native inference (OpenVINO, ONNX Runtime, OpenCV, GPU driver userspace) is isolated, so an OCR crash or OOM cannot take down login or reviews.
- **Tokenizer placement:** the worker writes OCR and manga results as jsonb and enqueues an `analyze` job on `general`. UniDic therefore lives only in kotoba-api.
- **ICU / invariant mode:**
  - Never use the plain `chiseled`, Alpine or distroless images, and never set `InvariantGlobalization`; either makes `Normalize(FormKC)` a silent no-op.
  - Both containers run a startup self-test: `"ｶﾞ".Normalize(NormalizationForm.FormKC) == "ガ"`.
- **Health checks:** chiseled has no shell, so use `HEALTHCHECK ["dotnet","/app/Kotoba.Api.dll","--healthcheck"]`, an app mode that GETs `/healthz` and exits.
  - `/healthz` is static and only answers once startup (migrations, first administrator) is done, so the worker's `depends_on: api: service_healthy` waits for migrations. It says nothing about the dictionary or the other services. `/api/health` reports the database, voicevox, llama and the OCR worker (`db`, `voicevox`, `llm`, `ocr`); a missing dictionary only shows up as a 503 `dictionary_missing` when text is analysed.
  - It also passes while a CLI command (`import`, `migrate`, `create-admin`) runs as the container's PID 1, as with `docker compose run --rm api import …`, so such a container is not shown as unhealthy. A command started with `docker exec` next to the server is not counted.
  - The api Dockerfile starts with `# syntax=docker/dockerfile:1.7`, so BuildKit uses a Dockerfile frontend that knows `HEALTHCHECK --start-interval` even on an older engine (engines before Docker 25 ignore the option at run time).
- **Network and model downloads:**
  - Only kotoba-api is published; all other services sit on an internal network.
  - A provisioning script fetches models and dictionaries and checks SHA-256 pins. Nothing downloads at runtime, so no Sdcb `Models.Online` package is referenced.
- **CPU sharing (1 P-core + 4 E-cores, 6 threads):**
  - A Postgres advisory lock `heavy_inference` is taken by OCR, manga and LLM-batch jobs, so only one heavy job runs at a time across containers.
  - ORT and OpenVINO are capped at 3 threads; ORT uses `session.intra_op.allow_spinning=0`.
  - Compose `cpus:` limits act as a backstop.
  - Direct HTTP calls to llama.cpp and VOICEVOX go through `SemaphoreSlim(1)`.

Solution layout:
```
src/Kotoba.Api      src/Kotoba.Worker   src/Kotoba.Data (DbContext, RLS interceptor, job queue)
src/Kotoba.Text     (NMeCab wrapper, long-unit merger, KanaUtil, wordfreq)
src/Kotoba.Srs      (FSRS-6 port of ts-fsrs 6.0.1)
src/Kotoba.Ocr      (IOcrEngine)   src/Kotoba.Manga (IMangaOcr)
src/Kotoba.Import   (JMdict/Yomitan/Tatoeba/wordfreq importers, article extraction, Anki export)
third_party/NMeCab  (vendored LibNMeCab 0.10.2 source, LGPL-2.1, patched)
tools/golden-manga  (Python, dev only)   tools/fsrs-fixtures (Node, dev only)
tests/*             (xUnit; tests/Kotoba.Srs.Oracle targets net11.0)
```

## 2. Components

### 2.1 Japanese tokenizer (replaces SudachiPy + SudachiDict-full)
- **Approach:** NMeCab, **vendored as source** from LibNMeCab 0.10.2 and patched, with a singleton `MeCabUniDic22Tagger` over NINJAL UniDic CWJ. Long units are emulated in C# by greedy merging validated against JMdict.
- **Packages:** none; it is vendored source, and the LGPL headers stay. Do not use the LibNMeCab NuGet binary (it needs the patches), MeCab.DotNet, Lucene.Net Kuromoji, Sudachi.NET or DotNetG2P.MeCab.
- **Required patches:**
  1. In `Viterbi.DoViterbi`, advance the UTF-8 cursor 4 bytes on a high surrogate and 0 on the low surrogate. Today `GetByteCount(begin,1)` runs per UTF-16 unit, so after any 𠮟, 𩸽 or emoji the cursor drifts +2 bytes and every later token in the same Parse call is misaligned.
  2. Replace the whole-input UTF-8 `stackalloc` with `ArrayPool<byte>`, taking the MeCab.NET fork's fix. Without it, long input overflows the stack.
  3. Also always split input at sentence boundaries into chunks of ≤ ~1,000 chars before `Parse`.
- **Files:**
  - Primary: `https://clrd.ninjal.ac.jp/unidic_archive/2512/unidic-cwj-202512.zip` (664 MB, the lightweight zip). Keep `sys.dic`, `matrix.bin`, `char.bin`, `unk.dic` and `dicrc` in `/data/dict/unidic-cwj-202512/`, never baked into the image. The api mounts the whole data folder read-write, so the dictionary is protected by ownership instead of a `:ro` mount: provision.sh runs as root and leaves `dict/` root-owned, and the api (UID 1654) can only read it. Use the BSD option of UniDic's triple licence.
  - Fallback: `unidic-cwj-3.1.1` (530 MB).
  - JMdict, from the planned importer, is needed by the merger.
- **Field policy:**
  - JMdict key: `OrthBase` + `KanaBase`, with katakana converted to hiragana.
  - Secondary key: `Lemma` (strip the `-xxx` suffix) + `LForm`.
  - Never use `Pron` or `PronBase` as a reading.
  - Unknown words have empty `Lemma`, `OrthBase` and `KanaBase`; fall back to the surface.
  - Offsets (UTF-16, valid after patch 1): start = `EPos - Length`, end = `EPos`.
  - 形状詞 and the cType values (五段-x行, 下一段-x行, カ行変格, サ行変格) come straight from UniDic.
- **Long-unit merge:**
  - Load JMdict keb and reb headwords into a HashSet.
  - Candidate spans start only at runs of 名詞, 接頭辞, 接尾辞, 形状詞 or 数詞+助数詞, and at 動詞連用形 followed by another 動詞.
  - Try spans longest-first, capped at 6 tokens or 12 chars.
  - Key = concat(Orth[i..j-1]) + OrthBase[j], so inflected compounds still match.
  - Never merge across 助詞, 助動詞 or 記号.
  - Store both layers: the short units, plus merged spans with their offsets and the JMdict id.
- **Runs in:** kotoba-api only.
- **Residual risk:**
  - 202512 has never been tested with NMeCab; the evidence that it loads is indirect.
  - The engine is unmaintained, so any bug is ours to fix.
  - The ~982 MiB memory-mapped matrix competes for page cache.
  - JMdict merging will diverge from Sudachi C-mode, both over- and under-merging.
  - If the image is ever distributed, LGPL obligations apply.
- **Fallback order:**
  1. Native libmecab2 0.996 (Ubuntu noble apt) through ~100 lines of P/Invoke. This forces kotoba-api onto the full `aspnet:10.0` image.
  2. Lindera 7.3 lindera-c through P/Invoke; needs a Rust build stage.
  3. A SudachiPy sidecar, only if C-mode becomes mandatory.

### 2.2 OCR for photos and screenshots (replaces PaddleOCR in Python)
- **Approach:** Sdcb.OpenVINO.PaddleOCR in-process behind `IOcrEngine`, using **PP-OCRv6** rather than v5. It runs **on CPU by default**; the iGPU is opt-in only after it passes the accuracy gate.
- **Packages:**
  - `Sdcb.OpenVINO.PaddleOCR 0.8.1`
  - `Sdcb.OpenVINO 0.8.1`
  - `Sdcb.OpenVINO.runtime.ubuntu.24.04-x64 2026.2.0`
  - `OpenCvSharp4 4.14.0.20261127` + `OpenCvSharp4.official.runtime.linux-x64.slim 4.14.0.20261127`. Sdcb was compiled against 4.11; if 4.14 breaks it, pin 4.11.0.20250507 and its matching linux-x64 runtime.
  - A/B candidate: `Sdcb.SimdPaddleOCR 2.2.0` (pure managed, CPU).
  - Do **not** use `Sdcb.OpenVINO.PaddleOCR.Models.Online`, RapidOcrNet (it rotates vertical crops in the wrong direction) or Sdcb.PaddleOCR (CPU only, v5).
- **Files:**
  - From Hugging Face, each repo giving `inference.onnx` + `inference.yml`: `PaddlePaddle/PP-OCRv6_small_det_onnx`, `PaddlePaddle/PP-OCRv6_small_rec_onnx` and `PaddlePaddle/PP-LCNet_x1_0_textline_ori_onnx`.
  - `PaddlePaddle/PP-OCRv6_medium_rec_onnx` for the A/B test.
  - Never use the `tiny` models; their dictionary has no kana.
  - Load with `DetectionModel.FromDirectory(dir, ModelVersion.V6)`, `RecognizationModel.FromV6Directory(dir)` and `ClassificationModel.FromDirectory(dir, ModelVersion.V6)`.
- **Required settings:**
  - Set `Detector.MaxSize` to 2048–4000. The default of 960 shrinks a 1170×2532 screenshot to about 38%.
  - Start with the PaddleX pipeline thresholds 0.3/0.6/1.5. Benchmark the model defaults 0.2/0.45/1.4 and unclip 1.6.
  - Keep inference threads ≤ 3, and serialize OCR through the `ocr` queue.
  - Each line's quad comes from `RotatedRect.Points()`.
  - Rebuild right-to-left column order for vertical text yourself; results come sorted by Y, then X.
  - Do not recognise vertical columns from the library's crop (the column turned 90°): the small rec model drops most punctuation, 「ー」 and many small kana (≈15% CER on `tools/ocr-testset --pages`). `UprightStack` cuts each column into character cells and lays them out upright as a horizontal strip, turning vertical-only forms (、。 position, ー, brackets, small kana) back into horizontal ones; recognise lines in batches of similar aspect ratio (padding a short line to a long one's width causes phantom characters).
- **iGPU (opt-in):**
  - Compile with an explicit `DeviceOptions("GPU")` inside try/catch, falling back to CPU. Never use AUTO.
  - Always set `DetectionStaticSize` and `RecognitionStaticWidth` yourself, with the rec width ≥ 960. On `"GPU"` the library otherwise silently applies 1024×1024 and 512.
  - Set `EXECUTION_MODE_HINT=ACCURACY` and `CACHE_DIR=/data/ov-cache`.
  - Image: `ocl-icd-libopencl1` plus, in the `-gpu` worker variant only (build arg `INTEL_GPU=1`), Intel's compute runtime, either from `ppa:kobuk-team/intel-graphics` or as pinned GitHub debs (compute-runtime 26.44.40734.8 + IGC 2.43.9). Do not use noble's archive driver (23.43).
  - Enable it only if it matches CPU accuracy and is faster.
- **Runs in:** kotoba-worker.
- **Residual risk:**
  - Single maintainer, and no code push since 2026-06-16.
  - Locked to OpenVINO 2026.2 (the loader only accepts the `2620` suffix).
  - Open GPU-accuracy issue #51.
  - v6 vertical-text quality is undocumented.
  - The 48-EU UHD may be no faster than the CPU.
  - Ubuntu GPU userspace on the UGOS host kernel is untested.

### 2.3 Manga OCR (replaces manga-ocr in Python and its detector)
- **Approach:** a C# port behind `IMangaOcr`. An RT-DETR text and bubble detector finds blocks; each crop goes through the manga-ocr ViT encoder and BERT decoder with greedy decoding, on **ONNX Runtime CPU**.
- **Packages:**
  - `Microsoft.ML.OnnxRuntime 1.32.0` (glibc linux-x64 only). Images are decoded with OpenCvSharp, which the worker already has; no ImageSharp or SkiaSharp.
  - **Do not** add `Intel.ML.OnnxRuntime.EP.OpenVINO` to the worker. It bundles OpenVINO 2026.4 natives with the same plugin file names (`libopenvino_intel_gpu_plugin.so` etc.) as Sdcb's 2026.2 runtime.
  - If manga OCR ever needs the iGPU, load the same ONNX files through Sdcb.OpenVINO instead (OpenVINO reads ONNX).
- **Files (all SHA-256 pinned):**
  - `onnx-community/manga-ocr-base-ONNX` at revision `f9023406`: `onnx/encoder_model.onnx` and `onnx/decoder_model.onnx`, fp32. The int8 variants are opt-in later.
  - `kha-white/manga-ocr-base` at `aa6573bd`: `vocab.txt` (LF line endings, 24,072 bytes).
  - `ogkalu/comic-text-and-bubble-detector`: `detector.onnx` (168 MB, the reference), plus `detector_int8.onnx` and `detector-v4-s_int8.onnx` for benchmarking.
- **Preprocessing:** port PIL's 'L' conversion and fixed-point bilinear `Resample.c`, using OverTranslate's `PillowImage` (MIT, with attribution). Then copy to 3 channels, resize to 224×224, compute x/255, then (x−0.5)/0.5, in NCHW layout.
- **Decoding:**
  - Run the encoder once per crop, then loop the decoder: start at id 2, stop at id 3, cap at 160–300 tokens, with a repetition guard.
  - Skip ids 0–4. Ids 5–14 are `<unused*>` tokens.
  - Port `post_process` exactly, including `jaconv.h2z` tables for kana, ASCII and digits. Do not substitute NFKC.
- **Detection:**
  - Squash the page to 640×640 and scale by /255. Inputs are `images` + `orig_target_sizes`; outputs are `labels`, `boxes` and `scores`.
  - Keep boxes with score ≥ 0.3 and de-duplicate at 0.7 overlap.
  - Sort in right-to-left, top-to-bottom reading order, grouping by bubble boxes.
  - Split very tall or wide blocks mokuro-style, by aspect ratio.
- **ORT settings:** create sessions once; IntraOp 3, InterOp 1, `allow_spinning=0`.
- **Runs in:** kotoba-worker, `manga` queue with concurrency 1.
- **Residual risk:**
  - Greedy decoding is not the reference beam-4. The difference is likely small but unproven on the stock model.
  - CPU latency on the 8505 is unmeasured: estimate 0.5–1.5 s per block and 1–4 s per page for fp32 detection.
  - int8 accuracy is unmeasured.
  - The ONNX exports come from third-party repos (pinned).
  - MVP effort is 4–7 days.

### 2.4 Spaced repetition (replaces py-fsrs)
- **Approach:** an in-house `Kotoba.Srs` library (net10.0, doubles only): a fixed-pipeline **FSRS-6** port of **ts-fsrs v6.0.1**, about 800–1,200 lines.
  - Files to port: `packages/fsrs/src/models/fsrs-6/*`, `help.ts`, the learning-steps, scheduled-days, maximum-interval, monotonic-interval and desired-retention middlewares, and from srs-kit `scheduler/base.ts`, `chrono/presets/date/chrono.ts`, `primitives/state.ts` and the stats middleware.
  - Fuzz is off.
  - The server is authoritative: it replays each card's append-only log by `reviewedAt` with a stable tie-breaker. Client results are provisional and overwritten on sync.
- **Must reproduce exactly:**
  - `JsRound(x) = Math.Floor(x + 0.5)` everywhere. Never use `MidpointRounding.AwayFromZero`, because negative values reach `roundTo`.
  - `roundTo(x, 8)` at the same points as ts-fsrs.
  - Elapsed days = UTC calendar-date difference from `lastReviewAt ?? dueAt`; 0 for New cards; negative values are rejected.
  - Millisecond date arithmetic with JS truncation.
  - Middleware order: desired-retention → fuzz (a no-op) → stats → scheduled-days → learning-steps → max-interval → monotonic.
  - Clip w17/w18 according to the relearning-step count.
  - Learning-step Hard = 5.5 min.
- **Packages:** none in production. The test oracle is `PenCsharpener.FsrsSharp 6.0.0`, referenced from a **net11.0** test project; CI needs the .NET 11 SDK, and production stays on net10. Do not use Fsrs.Sharp, FSRS.Core, FsrsSharp or OpenRecite: they follow py-fsrs semantics, carry old weights or are copyleft.
- **Client and contract changes (required):**
  - In the app repo's `package.json`, change `"ts-fsrs": "^6.0.1"` to `"6.0.1"`.
  - Always call `await DefaultScheduler({ version:'FSRS-6', enableFuzz:false, enableShortTerm:true, learningSteps:['1m','10m'], relearningSteps:['10m'], desiredRetention:0.9, maximumInterval:36500 })`. A bare `DefaultScheduler()` gives FSRS-7.
  - Update `docs/api.md` and the app repo's `src/api/types.ts` to the v6 card fields: `cardId, dueAt, lastReviewAt, stability, difficulty, state, scheduleStatus, learningStep, scheduledDays, reps, lapses`. Drop the stored `elapsedDays`.
  - Store `model='FSRS-6'` and a weights hash per user or deck.
- **Files:** none; the 21 default FSRS-6 weights live in code. THIRD-PARTY-NOTICES must credit ts-fsrs (MIT) and srs-kit (BSD-3-Clause).
- **Runs in:** kotoba-api.
- **Residual risk:**
  - The port must be re-synced by hand on every ts-fsrs upgrade.
  - 1-ulp libm differences between Hermes, V8 and glibc are possible; roundTo and server authority mitigate them.
  - Days roll over at UTC midnight, which is 09:00 JST. This is accepted for parity with ts-fsrs.
  - There is no .NET optimizer, so use default weights. Personalized weights later would need an fsrs-rs sidecar.

### 2.5 Database and data access
- **Packages:** `Npgsql.EntityFrameworkCore.PostgreSQL 10.0.4` (brings EF Core ≥10.0.15 <11 and Npgsql ≥10.0.4), plus `Microsoft.EntityFrameworkCore.Design 10.0.15` at build time only. Stay on 10.0.x; 11.x is net11-only.
- **Connection string:** `Pooling=true;No Reset On Close=false;Multiplexing=false;GSS Encryption Mode=Disable`, with `Keepalive=30` on the LISTEN connection.
- **Mapping:**
  - `string[]` maps to `text[]`. Declare `HasIndex(...).HasMethod("gin")` in the model, otherwise Npgsql 10 emits `= ANY` instead of `@>`. Verify the SQL with `ToQueryString`.
  - Structured jsonb uses `ComplexProperty(...).ToJson()`.
  - Raw OCR output uses `JsonDocument`.
  - `jsonb_path_ops` GIN indexes are hand-written in migrations.
- **RLS:**
  - The app role is not the table owner and has no BYPASSRLS. Tables get `ENABLE` plus `FORCE ROW LEVEL SECURITY`.
  - Policies read `NULLIF(current_setting('app.user_id', true), '')::uuid`.
  - One stateless `DbConnectionInterceptor` runs `set_config('app.user_id', @uid, false)` in `ConnectionOpened` and `ConnectionOpenedAsync`. The user comes from `IHttpContextAccessor` or AsyncLocal, never from `OnConfiguring`.
  - Grant the app role access to new tables with `ALTER DEFAULT PRIVILEGES`.
  - Auth tables and `jobs` have no RLS. Job handlers set the user context from `jobs.user_id`.
  - Migrations run as the owner role.
- **Residual risk:** the session-GUC pattern breaks behind PgBouncer in transaction mode or with multiplexing. If either is introduced, switch to a per-request transaction with `set_config(..., true)`. Raw `DbConnection` or Dapper calls bypass the interceptor, which fails closed.

### 2.6 Auth and passwords
- **Packages:**
  - `Microsoft.AspNetCore.Authentication.JwtBearer 10.0.15`; `JsonWebTokenHandler` comes in transitively and is used for issuing tokens.
  - `Geralt 4.5.0` (libsodium 1.0.22). Its Argon2id `ComputeHash`, `VerifyHash` and `NeedsRehash` produce the standard `$argon2id$v=19$...` string.
  - The rate limiter is in-box.
- **Tokens:**
  - ES256 access JWTs of about 10 minutes, signed with a key from `/data/keys` (owned by UID 1654).
  - Validate iss, aud and exp, and set `MapInboundClaims=false`.
  - Refresh tokens are opaque 32-byte values stored as SHA-256 hashes, rotated per device. Reuse of an old token revokes the whole token family.
  - Endpoints: `/auth/login`, `/auth/refresh`, `/auth/logout`, all rate-limited.
- **Password hashing:**
  - Argon2id starting at t=3, m=64 MiB, p=1; benchmark on the 8505 for 100–250 ms.
  - NFC-normalize the password, then pass UTF-8 bytes.
  - `TrimEnd('\0')` before storing.
  - Wrap hashing in `SemaphoreSlim(2)`.
- **Accepted risk:** Microsoft advises against issuing tokens from a username/password request. That is accepted for a closed, single-household system; record it as an accepted risk. Move to OpenIddict 7.10.x only if third-party clients appear. The fallback hash library is Sodium.Core 1.4.1, which verifies the same strings. Avoid Konscious and Isopoh.

### 2.7 Background jobs
- **Approach:** a hand-rolled Postgres queue with no package.
  - Table: `jobs(id, queue, priority, run_at, status, attempts, max_attempts, locked_by, locked_until, payload jsonb, last_error, user_id)`.
  - Dequeue with `ORDER BY priority DESC, run_at, id LIMIT 1 FOR UPDATE SKIP LOCKED`.
  - Leases with heartbeat, plus crash recovery.
  - Retries with exponential backoff, and a dead-letter status.
  - A NOTIFY trigger wakes a dedicated listener (`WaitAsync`), with 5–10 s polling as a fallback.
  - One `BackgroundService` per queue, with the concurrency given in section 1.
  - Handlers are idempotent, and jobs are enqueued in the same transaction as the domain writes.
- **Rejected:**
  - Hangfire: it fetches queues in alphabetical order, Npgsql 10 compatibility is unverified, its real default WorkerCount is 20, and throttling is a paid feature.
  - Wolverine: heavyweight, and 7.0 is still a release candidate.
  - Redis: an extra container, and prioritized fetching is paid.
  - TickerQ: licence unclear.
  - Quartz.NET 4.9.2: only if cron scheduling grows.

### 2.8 Misc

**Article extraction: SmartReader 0.11.1 (brings AngleSharp ≥1.5.2)**
- Fetch pages with your own `HttpClient`: timeout, size cap, redirect cap, and an SSRF block on private and link-local addresses.
- Then call `Reader.ParseArticle(string uri, string html)`.
- Never use the overloads that fetch for you, and never `GetImagesAsync`.
- Japanese weakness, confirmed in the source: 、 is not counted as a comma, the conditional-cleaning check counts only ASCII commas, and CharThreshold is 500.
- Mitigations:
  - Lower `CharThreshold`.
  - Write AngleSharp CSS-selector extractors for the top sites (NHK Easy etc.).
  - Add a "suspiciously short" heuristic.

**Anki .apkg: in-house port of genanki's writer, using `Microsoft.Data.Sqlite 10.0.15` + `ZipArchive`**
- `collection.anki2` with `col.ver = 11`, a `media` JSON map, and media files stored as numbered entries.
- Stable, hardcoded model and deck IDs.
- GUID = genanki `guid_for(kotobaWordId)`, so re-exports update existing notes; `csum = 0`.
- Do not use AnkiIO: it forces SQLitePCLRaw 3.x.
- Risk: a future Anki release could drop import of this legacy format.

**wordfreq: `MessagePack 3.1.12`, or a 40-line custom reader**
- Do not use 4.0.0 (one day old, breaking changes) or 3.1.4–3.1.8 (vulnerability flags).
- File: `wordfreq/data/large_ja.msgpack.gz` (1.2 MB) from the rspeer/wordfreq repo at v3.1.1.
- Zipf = 9 − i/100. Load it into Postgres at import time.
- Keys are NFKC-normalized MeCab-IPADIC surface forms. Look up the surface first, then OrthBase. For merged spans, combine part frequencies as 1/Σ(1/f).
- Licensing: CC BY-SA 4.0 attribution, plus the SUBTLEX, OpenSubtitles and Google Books credits. ShareAlike applies if the values ship to the client. The data is frozen at about 2021.

**Data plumbing (all in-box unless named)**
- JSON: System.Text.Json. `DeserializeAsyncEnumerable` for root arrays, and `topLevelValues` for NDJSON. `Utf8JsonReader` with a refill loop for nested arrays. Strip the BOM.
- zstd: `ZstdSharp.Port 0.9.1`. The in-box ZstandardStream exists only from .NET 11.
- bzip2 and tar.bz2: `SharpCompress 0.50.12`, pinned exactly.
- gzip, tar and zip: in-box.
- SQLite dictionaries: `Microsoft.Data.Sqlite 10.0.15`. Keep the whole solution on SQLitePCLRaw 2.1.x.

**Kana: in-house `KanaUtil`**
- NFKC first, to handle half-width input.
- Shift ±0x60 between U+3041–3094 and U+30A1–30F4; map ゝゞ↔ヽヾ.
- Leave ヵ, ヶ, ー, ・ and ヷ–ヺ unchanged.
- WanaKanaShaapu 2.0.2 only if romaji or IME-style input becomes a requirement.

**Images: OpenCvSharp, worker only**
- The client converts HEIC to JPEG and normalizes EXIF orientation before upload; no server stack was verified to decode HEIC.

## 3. Python sidecar decision
**No Python container in production.** Python is not clearly better, and the C# route is not unproven, in any area:

- **Tokenizer:** the C# route gives every required field (lemma, readings, UniDic POS including 形状詞, cType, offsets). The only gap is native long units. JMdict-validated merging targets what Kotoba actually uses units for, which is dictionary lookup.
- **OCR:** Python PaddleOCR has no Intel iGPU advantage (Paddle's GPU path is CUDA). Sdcb runs the same official ONNX models.
- **Manga:** the model contracts are verified by three independent ports. A Python sidecar would only buy exact beam-4 parity. The cost is a 1–3 GB torch image, and upstream churn: transformers 5.x already made "torchless" need torch through ViTImageProcessor.
- **FSRS:** Python would be *wrong*, because py-fsrs behaves differently from ts-fsrs (elapsed days, Hard steps, rounding).
- **Article extraction:** trafilatura is probably better on Japanese pages. SmartReader plus a few site-specific extractors is adequate for a learner app.

Python and Node stay as dev and CI tools only:
- `tools/golden-manga`: pinned `manga-ocr==0.1.16`, `transformers==4.57.*`. It records both greedy and beam-4 references, and can optionally re-export the ONNX models with Optimum.
- `tools/fsrs-fixtures`: Node with `ts-fsrs@6.0.1`.

Predefined escape hatches. None is built unless its trigger fires:
1. **Manga:** if the C# port still fails the golden tests or the latency target after about 5 working days, run manga-ocr-torchless (pinned transformers <5) as a sidecar behind the same `IMangaOcr` contract.
2. **Tokenizer:** if G1 fails *and* libmecab P/Invoke also fails, or if Sudachi C-mode is later declared mandatory, add a SudachiPy 0.7.x + SudachiDict-full 20261015 (V1) sidecar.
3. **Articles:** if more than about 30% of target URLs are still unusable after tuning and custom extractors, add a trafilatura sidecar.

## 4. Hands-on verification checklist

**G1: tokenizer gate (~1 day; blocks 2.1)**
1. Patched NMeCab loads unidic-cwj-202512 (dic version 102, 29 features). If it does not, fall back to 3.1.1.
2. Check the expected fields:
   - 食べ in 食べられなかった: OrthBase 食べる, KanaBase タベル, cType 下一段-バ行.
   - 来 in 来た: Kana キ, KanaBase クル, cType カ行変格.
   - Also check して, 静かな (形状詞), the Lemma of する, and the Lemma suffix on a katakana loanword.
3. Run an emoji (U+1F600) + 食べる, 𠮟る, and a 50k-char article. Confirm correct surfaces and offsets with no crash, and confirm start = EPos − Length with leading spaces.
4. Measure RSS plus page cache, cold start and chars/s on the 8505 under a 3 GB container limit.
5. Judge long-unit merge quality on about 20 article and manga samples (over- and under-merge rate).

**G2: container and native smoke test (~0.5 day)**
6. kotoba-api on chiseled-extra: libsodium (Geralt) and e_sqlite3 load, NMeCab memory-maps from the root-owned `dict/` (read-only for UID 1654), the NFKC self-test passes, `--healthcheck` works, and the folders provision.sh gives to UID 1654 are writable.
7. kotoba-worker: `libopenvino.so.2620`, `libOpenCvSharpExtern` (4.14 slim with Sdcb 0.8.1, else 4.11) and `libonnxruntime.so` all load in one process. The `dotnet publish -r linux-x64` output has no duplicate native file names (libtbb etc.), and ldd is clean.
8. Npgsql 10 works against postgres:18 with `GSS Encryption Mode=Disable`.

**G3: OCR (1–2 days)**
9. Build a Japanese test set: horizontal photos, phone screenshots, vertical text, furigana. Measure CER and latency for:
   - v6 small vs medium rec;
   - thresholds 0.3/0.6/1.5 vs 0.2/0.45/1.4, and unclip 1.4/1.5/1.6;
   - MaxSize 960 vs 2560 vs 4000.
   Also run Sdcb.SimdPaddleOCR on CPU as an A/B.
10. Check vertical right-to-left reading-order reconstruction on real vertical pages.
11. iGPU (optional):
    - `/dev/dri/renderD128` exists on UGOS; record its render GID.
    - `clinfo` works, and `OVCore.AvailableDevices` lists GPU.
    - GPU vs CPU CER with explicit static shapes and ACCURACY mode; `.cl_cache` files appear; measure the speedup.
    - Diagnose any issue-#51-style errors by running CPU with the GPU static shapes.
12. Check whether `Cv2.ImDecode` honours EXIF orientation on real phone JPEGs.

**Manga**
13. Golden tests on manga-ocr's 12 test images plus 50–100 of our own crops: exact match against the greedy reference, and a CER threshold against the beam-4 reference.
14. Detector variants: the real I/O shapes of `detector_int8` and `detector-v4-s_int8`, recall on about 30 pages, and per-page latency. Recognizer fp32 vs int8: CER and per-block latency.

**FSRS**
15. ts-fsrs 6.0.1 `DefaultScheduler` bundles and runs under Expo 58 / RN 0.88 / Hermes on real iOS and Android devices.
16. The upstream vectors and ported specs pass. Then run the Node golden fixtures, covering sub-day, cross-UTC-midnight, overdue, odd step lists and equal timestamps:
    - state, learningStep, scheduledDays and dueAt (ms) match exactly;
    - S and D match within 1e-8;
    - the run happens inside the linux-x64 container;
    - the results are diffed against the PenCsharpener oracle.

**DB and auth**
17. After a pool reset, `current_setting('app.user_id', true)` reads `''` and the NULLIF policy works. Cross-user reads are denied, including on the job path. The non-owner role cannot bypass RLS.
18. Array `Contains` emits `@>` with the GIN index declared in the model, and `EXPLAIN` shows the index in use.
19. Argon2id takes 100–250 ms on the 8505, and memory stays acceptable under 5 concurrent logins.

**Misc and system**
20. SmartReader on about 30 target URLs (NHK Easy, news, blogs): check body completeness and decide which sites need custom extractors.
21. The exported .apkg imports into current Anki desktop and AnkiDroid, a re-export updates existing notes, and media plays.
22. wordfreq hit rate for UniDic tokens, surface vs OrthBase, on sample text.
23. Load test: OCR, manga, llama.cpp and VOICEVOX running together within 16 GB. The advisory lock serializes heavy jobs, and interactive API latency stays acceptable.

## 5. Licensing and notices (THIRD-PARTY-NOTICES)
- **NMeCab:** LGPL-2.1, vendored and modified. Fine for a private server; if the image is ever published, the modified source must be offered.
- **UniDic:** use the BSD option.
- **Apache-2.0:** PaddleOCR models, manga-ocr (trained on Manga109-s, so credit it), the ogkalu detector, SmartReader.
- **CC BY-SA 4.0:** wordfreq data.
- **MIT:** ts-fsrs, OverTranslate's `PillowImage`.
- **BSD-3-Clause:** srs-kit.

