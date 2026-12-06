# 数据格式与目录

服务器的所有持久数据都在 `KOTOBA_DATA`（默认 `./data`）和 PostgreSQL 数据卷 `pgdata` 里。本文说明各目录、数据库表的分组、导入命令和导出格式。

## 1. `data/` 目录

| 路径 | 内容 | 写入者 | 需要备份 |
|---|---|---|---|
| `downloads/` | provision 下载的压缩包（解压后删除） | provision | 否 |
| `dict/unidic-cwj-202512/` | UniDic 分词词典：`sys.dic`、`matrix.bin`、`char.bin`、`unk.dic`、`dicrc`、`rewrite.def` | provision | 否（可重新下载） |
| `dict/jmdict/` | `jmdict-eng.json`、`kanjidic2-en.json`、`kradfile.json`（jmdict-simplified 3.6.2） | provision | 否 |
| `dict/tomoshi/tomoshi-dict-open.db.zst` | Tomoshi 中文释义（zstd 压缩的 SQLite，导入时临时解压到 `cache/`） | provision | 否 |
| `dict/wiktionary/kaikki-zh-ja.jsonl` | 中文维基词典的日语词条（kaikki） | provision | 否 |
| `dict/tatoeba/*.tsv.bz2` | Tatoeba 日语句、中文句、日中链接 | provision | 否 |
| `dict/jlpt/n1.csv … n5.csv` | Waller JLPT 词表（含 JMdict ID） | provision | 否 |
| `dict/kanjium/accents.txt` | 声调 | provision | 否 |
| `dict/wordfreq/large_ja.msgpack.gz` | wordfreq 日语词频 | provision | 否 |
| `dict/grammar/N5.json … N1.json` | hanabira.org 语法点（标题、接续、英文说明、例句） | provision | 否 |
| `models/ppocr/` | PP-OCRv6 检测、识别（small/medium）、文字方向模型（ONNX + `inference.yml`） | provision | 否 |
| `models/manga-ocr/` | manga-ocr 编码器、解码器（ONNX）、`vocab.txt` | provision | 否 |
| `models/comic-detector/detector.onnx` | 漫画气泡/文字检测 | provision | 否 |
| `models/llm/*.gguf` | Qwen3-4B（`--optional` 时才下载） | provision | 否 |
| `uploads/<用户ID>/<随机ID>.<jpg\|png\|webp>` | 用户上传的图片原件 | api | **是** |
| `keys/jwt-es256.pem` | 登录令牌签名私钥（首次启动生成）。丢失后所有设备需要重新登录 | api | **是** |
| `audio/<前2位>/<sha256>.wav` | VOICEVOX 发音缓存，键 = SHA-256(声音, 文字, 读音, 声调) | api | 否（会重新生成） |
| `cache/` | 导入时的临时文件 | api（`import`） | 否 |
| `ov-cache/` | OpenVINO 编译缓存（加快 worker 启动） | worker | 否 |

所有下载项的 URL、大小、SHA-256、许可都写在 `deploy/provision/manifest.json`。`provision.sh`/`provision.ps1` 会跳过已存在且校验通过的文件，所以可以重复执行。`provision.sh` 还会建好 `uploads/`、`keys/`、`audio/`、`cache/`、`ov-cache/` 并交给容器用户 UID 1654；它在 root 容器里运行，所以下载的 `dict/`、`models/` 属于 root，容器（UID 1654）只能读。

数据库在 Docker 卷里，不在 `data/` 下；备份方法见 README 的「备份与恢复」。

## 2. 数据库

PostgreSQL 18，库名 `kotoba`。两个角色：

- `kotoba_owner`：迁移、导入、备份。
- `kotoba_app`：API 和 worker 运行时使用，受行级安全（RLS）约束，每个请求只能看到自己账号的行。

迁移脚本在 `src/Kotoba.Data/Migrations/`，API 每次启动时按顺序执行（已执行过的跳过，用 advisory lock 保证同一时间只有一个进程在迁移）。前提是配置了 owner 连接串（compose 里的 `ConnectionStrings__Owner`）；没有时只有 `migrate` 命令会迁移。`migrate` 命令不启动服务：执行迁移，并在还没有任何账号时按环境变量 `KOTOBA_BOOTSTRAP_ADMIN_USERNAME`/`KOTOBA_BOOTSTRAP_ADMIN_PASSWORD`（compose 从 `.env` 的 `KOTOBA_ADMIN_USERNAME`/`KOTOBA_ADMIN_PASSWORD` 传入）创建第一个管理员，然后退出。

| 分组 | 表 | 说明 |
|---|---|---|
| 账号 | `users`、`invites`、`auth_sessions`、`retired_refresh_tokens`、`user_settings`、`usage_counters` | 账号、邀请码、登录会话（刷新令牌轮换）、个人设置、每日 OCR 次数 |
| 学习数据（RLS） | `sources`、`words`、`examples`、`cards`、`review_logs` | 文章/图片、生词本、例句、FSRS 卡片、复习记录。删除是软删除（`deleted_at`），以便同步到离线设备 |
| 词典（全局，只读） | `dict_entries`、`dict_headwords`、`wikt_entries`、`kanji`、`jlpt_words`、`word_freq`、`pitch_accents`、`tatoeba_pairs`、`tatoeba_index` | 由 `import` 整表替换 |
| 语法（全局） | `grammar_points` | 语法点目录：等级、标题、接续、英文说明、AI 中文译文（`zh`/`zh_status`）、例句和语法片段位置、识别规则（`rules`）、规则状态（auto/manual/failed/duplicate）、显示方式（highlight/panel/hidden/off）。按 `slug`（"N4:Verb ておく (〜te oku)"）更新，重新导入时 id 不变；数据里消失的语法点标记为 `retired`，不删除 |
| 语法学习数据（RLS） | `user_grammar`、`grammar_examples` | 我的语法库（状态、笔记）和我遇到的原句（含语法片段位置）。语法卡片也在 `cards` 里：`user_grammar_id` 有值、`word_id` 为空，卡型 `grammar_usage`/`grammar_cloze` |
| AI 缓存（全局） | `ai_glosses`、`sentence_translations`、`sentence_explanations` | 本地大模型生成的释义、例句翻译、整句语法解析；按内容去重，所有账号共享 |
| 任务 | `jobs`、`worker_heartbeats` | 后台任务队列（OCR、漫画 OCR、AI），worker 心跳 |
| 元数据 | `schema_migrations`、`app_meta` | 已执行的迁移版本；`level_model`（等级估计模型系数）、`dictionary_imported_at`（导入时间和各表行数）、`grammar_imported_at`（语法导入时间；API 据此重新加载识别规则） |

## 3. 导入命令

```sh
docker compose run --rm api import all                 # 全部
docker compose run --rm api import jmdict wiktionary   # 只导入其中几项
```

可选项：`wordfreq`、`kanji`、`jmdict`、`wiktionary`、`pitch`、`tatoeba`、`grammar`。

- `jmdict` 会合并 Tomoshi 中文释义和 JLPT 等级，然后训练等级估计模型，并在日志里打印准确率。
- `tatoeba` 需要分词，所以总是最后执行。
- 每张表在一个事务里清空后重新写入，失败会回滚，旧数据保持不变。写入期间（每张表最多十几秒）查词请求会等待，所以最好在没人使用时导入。
- 导入完成后，API 会在一分钟内自动重新加载词条索引（用于合并复合词），不需要重启。

在 Pentium 8505 级别的 CPU 上，词典导入约 1–2 分钟，语法再加 2–3 分钟。

### 语法导入（`import grammar`）

1. 读取 `dict/grammar/N*.json`，为每个语法点自动生成识别规则：从标题里的日文片段出发，在它自己的例句中定位，并按 UniDic 的基本形、词性和活用形泛化（详见 `docs/grammar-design.md`）。每条规则必须能匹配自己的例句（全部或只差一句），否则不用于识别。
2. 用 `src/Kotoba.Import/grammar-rules.overrides.json` 里的手写规则替换自动规则（随程序发布）。
3. 在 Tatoeba 的约 26 万个日语句子上统计每条规则的命中率：每千句超过 40 次的只在句子面板列出、不画下划线；超过 100 次的（は、を、〜ている 等）只在语法库里显示。完全相同的规则只保留最简单等级的那一个用于识别。
4. 写入 `grammar_points`，并给缺少中文说明的语法点排队本地大模型翻译任务（最低优先级）。导入日志会打印各等级的识别率报告。

文章在读取时会检查保存的语法结果是否来自当前规则，不是就自动重新识别，所以更新规则后不需要重新导入文章。

## 4. 导出格式

### CSV（`GET /api/export/csv`）

- UTF-8 带 BOM，Excel 能直接以 UTF-8 打开；行尾为 CRLF。
- 列：`lemma, reading, pos, level, meaning, example, translation, tags`。
- 含逗号、引号或换行的字段用双引号包住，内部引号写成 `""`。
- 以 `= + - @` 开头的字段前面加 `'`，防止被表格软件当作公式执行。
- `tags` 以空格分隔。

### Anki 牌组（`GET /api/export/anki`，`.apkg`）

- 旧版 `collection.anki2` 格式（schema 11），与 genanki 生成的相同，Anki 2.1 及以上都能导入。
- 牌组名「Kotoba 生词本」。牌组 ID 和笔记类型 ID 固定，所以再次导入会更新已有笔记，不会重复。
- 笔记类型「Kotoba」：字段 `Word, Reading, Meaning, Example, Translation`，两种卡片：
  - 「认读（日→中）」：正面显示单词。
  - 「回忆（中→日）」：正面显示释义。
- 笔记 GUID = genanki `guid_for(词ID)`。
- 标签中的空格替换为 `_`。
- 不包含复习进度：Anki 会把它们当作新卡。
- 只导出单词，不包括语法库。

## 5. App 本地数据

App 用 `expo-sqlite` 保存一份离线副本（单词、例句、卡片、我的语法库及其语法点说明和例句、待上传的复习记录），通过 `/api/sync` 与服务器双向同步：

- 复习记录按客户端生成的 ID 去重。
- 服务器重放 FSRS，以服务器结果为准。

退出登录会清空本地副本。接口细节见 `docs/api.md`。
