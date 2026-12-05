# Kotoba Server

[Kotoba](https://github.com/lcisconl/Kotoba) 的服务器：给中文母语者用的日语阅读 + 生词本 + 语法库 + 间隔复习工具。服务器装在家里的 NAS 上，**所有识别与推理都在本地完成**（分词、OCR、漫画 OCR、语法识别、语音合成、AI 释义），不调用任何第三方平台 API；支持多账号（邀请码注册）。

- 客户端（Android 原生：Rust 核心 + Jetpack Compose）：<https://github.com/lcisconl/Kotoba>
- 服务器镜像（GHCR）：`ghcr.io/lcisconl/kotoba-api`、`ghcr.io/lcisconl/kotoba-worker`，每打一个发布标签自动构建（见[发布新版本](#发布新版本cicd)）

功能：

- 导入：粘贴文章、网页链接、拍照/相册图片（普通印刷体或漫画）。
- 长篇作品：整本小说或游戏剧本（上传 .txt 文件，最大 12 MB，自动识别 UTF-8 / 带 BOM 的 UTF-16 / Shift_JIS；或直接提交文本。两种方式全文都最多 200 万字）导入为「作品」，按章节标题自动分章，长章再切成约 4000 字的小节，后台任务逐节分析；记录每部作品读到哪一节（接口见 [`docs/api.md`](docs/api.md) 的 Works）。
- 阅读：自动分词、注音、按「未学 / 学习中 / 已掌握」着色；点词看中文释义（Tomoshi、维基词典，词典没有时才用本地 AI）、汉字、例句、发音；一键加入词库，所在句子自动成为例句（AI 翻译）。
- 语法：自动识别文章里的语法点（hanabira.org 的 826 个 N5–N1 语法点，约 89% 可自动识别）。打开「语法」标记后用虚线标出，点开看解释、例句并加入语法库；句子面板里还能用本地 AI 解析整句语法。
- 难度：每个词有 JLPT 等级（N5–N1，Waller 词表；其他词按词频和汉字估计，标「约」），每个语法点有 N5–N1 等级；每篇文章有覆盖率、等级分布和建议水平（显示为「词汇 N4 · 语法 N3」，总体取两者中较难的）。
- 复习：FSRS-6 间隔复习（单词：认读 / 回忆 / 听力；语法：例句→用法、填空），手机离线也能复习，联网后同步；单词和语法的每日新卡上限分开设置。可导出 CSV 和 Anki 牌组。

## 架构

```
App（Android 原生客户端）
        │  HTTP（局域网）或 HTTPS（Caddy，可选）
        ▼
kotoba-api ── PostgreSQL 18（数据 + 任务队列，行级安全隔离各账号）
   │  分词（NMeCab + UniDic）、语法识别、词典、FSRS、导入导出、AI 任务调度
   ├── voicevox（语音合成，CPU）
   ├── llama（llama.cpp + Qwen3-4B，AI 释义、例句翻译、语法说明翻译、整句语法解析）
kotoba-worker（OCR：PP-OCRv6 / OpenVINO；漫画 OCR：manga-ocr / ONNX Runtime）
backup（每天 pg_dump，保留 14 份）
```

仓库结构：

| 路径 | 内容 |
|---|---|
| `src/` | C# .NET 10 后端：`Kotoba.Api`（接口，同时负责建表和导入）、`Kotoba.Worker`（OCR）、`Kotoba.Text`（分词、语法识别）、`Kotoba.Srs`（FSRS-6）、`Kotoba.Import`、`Kotoba.Data` 等 |
| `tests/`、`tools/` | 单元测试；端到端测试 `tools/smoke`、语法规则统计 `tools/grammar-lab` 等开发工具 |
| `docker/` | 两个镜像的 Dockerfile |
| `docker-compose*.yml`、`.env.example` | 部署配置（见 [Docker 配置文件](#docker-配置文件)） |
| `deploy/` | 词典和模型下载脚本（`provision/`）、Caddy 配置 |
| `docs/` | 接口契约 `api.md`（服务器和 App 共同遵守）、技术选型 `backend-stack.md`、语法功能设计 `grammar-design.md`、数据格式 `data-formats.md` |
| `.github/workflows/` | CI（构建和测试）与发布（构建镜像推到 GHCR） |

## 硬件要求

按 Intel Pentium Gold 8505、16 GB 内存的 NAS 设计，只支持 x86-64（amd64）。

| 项目 | 大致需求 |
|---|---|
| 内存 | 各容器上限合计约 15 GB；平时实际占用 5–8 GB（不开 AI 时更少） |
| 磁盘 | 词典和模型约 1.5 GB，大模型 2.5 GB，镜像约 5 GB，加上数据库和图片 |
| 速度参考（开发机实测，CPU） | 照片 OCR 约 0.3 s/张；漫画约 1 s/页；分词约 19 万字/秒；8505 上会慢一些 |

## 在 NAS 上部署（以绿联 UGOS Pro 为例）

以下命令都在 NAS 的 SSH 里执行（UGOS：控制面板 → 终端机 → 开启 SSH；Docker 应用需已安装）。服务器使用 GHCR 上已经构建好的镜像，NAS 上不需要编译。

### 1. 准备部署文件

任选一种：

- **克隆仓库**（以后用 `git pull` 更新配置）：

  ```sh
  cd /volume1/docker
  git clone https://github.com/lcisconl/Kotoba-Server.git kotoba
  cd kotoba
  ```

- **下载发布包**：在 [Releases](https://github.com/lcisconl/Kotoba-Server/releases) 下载 `kotoba-server-vX.Y.Z.tar.gz`，解压到 `/volume1/docker/kotoba`。包里有 compose 文件、下载脚本，`.env.example` 已固定为该版本。

然后：

```sh
cp .env.example .env
vi .env          # 修改所有密码；KOTOBA_ADMIN_USERNAME / KOTOBA_ADMIN_PASSWORD 是第一个管理员
```

`.env` 里的 `KOTOBA_VERSION` 决定用哪个版本的镜像，建议写成具体版本号（如 `0.1.0`），升级时再改。

### 2. 下载词典和模型（约 1.5 GB，可断点续传，SHA-256 校验）

```sh
docker run --rm -v "$PWD/data:/data" -v "$PWD/deploy/provision:/p:ro" alpine:3.21 sh /p/provision.sh /data --optional
```

`--optional` 会额外下载 AI 用的 Qwen3-4B 模型（2.5 GB）。不加就没有 AI 释义、翻译和语法中文说明，其他功能照常。

### 3. 拉取镜像、建表、导入词典和语法

```sh
docker compose pull                          # 从 GHCR 拉取镜像
docker compose run --rm migrate              # 建表，并按 .env 创建第一个管理员
docker compose run --rm migrate import all   # 导入全部词典和语法（JMdict、Tomoshi、汉字、例句、声调、语法……）
```

导入只需做一次（词典更新后再执行一次即可，可重复执行），在 8505 上大约 3–5 分钟。导入日志会打印等级估计模型的准确率，以及语法规则的识别率报告。

语法点的中文说明由本地大模型在后台翻译（826 条，在 8505 上大约需要几个小时，期间先显示英文原文）。如果第一次部署时没有下载大模型，之后补上模型并重启 `llama` 后，再执行一次 `docker compose run --rm migrate import grammar` 即可重新排队翻译。

> 如果 `docker compose pull` 提示 `unauthorized` 或 `denied`：GHCR 上的镜像默认是私有的。到 GitHub 的 Packages 页面把 `kotoba-api`、`kotoba-worker` 设为 Public；或者在 NAS 上先登录（需要有 `read:packages` 权限的 Personal Access Token）：
>
> ```sh
> echo <TOKEN> | docker login ghcr.io -u lcisconl --password-stdin
> ```

### 4. 启动

```sh
docker compose up -d
docker compose ps        # api 显示 healthy 即可
curl http://localhost:8080/api/health
```

`health` 返回各服务状态。`voicevox`、`llm` 刚启动时可能是 `false`，加载完后会变成 `true`。

### 5. 连接 App

- 在 [Kotoba 客户端的 Releases](https://github.com/lcisconl/Kotoba/releases) 下载 APK 安装（Android 8.0 及以上）。在登录页填服务器地址 `http://<NAS 的局域网 IP>:8080`，点「测试连接」，然后用管理员账号登录。
- 给家人开账号：「我的 → 管理后台 → 邀请码」生成邀请码，对方在登录页选「注册」填邀请码。

## Docker 配置文件

部署只需要下面这几个文件（都在仓库根目录，发布包里也有）。

| 文件 | 作用 |
|---|---|
| `docker-compose.yml` | 全部服务，镜像来自 GHCR |
| `.env` | 从 `.env.example` 复制，填写密码、版本、端口等 |
| `docker-compose.gpu.yml` | 可选：worker 换成带 Intel 核显驱动的 `-gpu` 镜像 |
| `docker-compose.build.yml` | 可选：不从 GHCR 拉取，用源码在本机构建镜像 |
| `deploy/Caddyfile` | 可选：HTTPS 反向代理（`--profile https`） |
| `deploy/provision/` | 词典和模型下载脚本及清单 |

容器和数据目录：

| 服务 | 镜像 | 说明 |
|---|---|---|
| `postgres` | `postgres:18.7` | 数据库，数据在 Docker 卷 `kotoba_pgdata` |
| `init-perms` | `alpine:3.21` | 每次启动把 `data/` 下的可写目录交给容器用户（UID 1654） |
| `migrate` | `kotoba-api` | 一次性：建表/升级；也用来导入（`run --rm migrate import …`） |
| `api` | `kotoba-api` | 接口，端口 `KOTOBA_HTTP_PORT`（默认 8080） |
| `worker` | `kotoba-worker` | OCR 和漫画 OCR |
| `voicevox` | `voicevox/voicevox_engine` | 语音合成（CPU） |
| `llama` | `ghcr.io/ggml-org/llama.cpp` | 本地大模型（Qwen3-4B） |
| `backup` | `postgres:18.7` | 每天备份数据库到 `data/backups/` |
| `caddy` | `caddy` | 可选 HTTPS（profile `https`） |

`data/`（`KOTOBA_DATA`）里：`dict/`、`models/`（下载的词典和模型，只读挂载）、`uploads/`（上传的图片）、`keys/`（登录令牌签名密钥）、`audio/`（发音缓存）、`cache/`、`ov-cache/`、`backups/`。数据库、任务队列和网络只在容器内部（`backend` 网络没有外网），只有 `api`（和可选的 `caddy`）对外开放端口。

### docker-compose.yml

```yaml
# Kotoba server on a home NAS. See README.md (部署) for the step-by-step guide.
# Images come from GHCR (built by .github/workflows/release.yml for every release tag).
#   docker compose pull && docker compose up -d                  # postgres, migrate, api, worker, voicevox, llama, backup
#   docker compose --profile https up -d                         # + Caddy HTTPS reverse proxy
#   docker compose -f docker-compose.yml -f docker-compose.gpu.yml up -d     # worker on the Intel iGPU
#   docker compose -f docker-compose.yml -f docker-compose.build.yml up -d --build   # build from this checkout
name: kotoba

x-app-env: &app-env
  ConnectionStrings__App: "Host=postgres;Port=5432;Database=kotoba;Username=kotoba_app;Password=${KOTOBA_APP_DB_PASSWORD:?set in .env};Pooling=true;No Reset On Close=false;Multiplexing=false;GSS Encryption Mode=Disable"
  TZ: ${TZ:-Asia/Tokyo}

services:
  postgres:
    image: postgres:18.7
    restart: unless-stopped
    environment:
      POSTGRES_USER: kotoba_owner
      POSTGRES_PASSWORD: ${KOTOBA_OWNER_DB_PASSWORD:?set in .env}
      POSTGRES_DB: kotoba
      TZ: ${TZ:-Asia/Tokyo}
    volumes:
      - pgdata:/var/lib/postgresql
    healthcheck:
      test: ["CMD-SHELL", "pg_isready -U kotoba_owner -d kotoba"]
      interval: 10s
      timeout: 5s
      retries: 10
    mem_limit: 2g
    networks: [backend]

  # Makes the data folders writable by the app user (UID 1654) — runs once per start.
  init-perms:
    image: alpine:3.21
    command: ["sh", "-c", "mkdir -p /data/uploads /data/keys /data/audio /data/cache /data/ov-cache /data/backups && chown -R 1654:1654 /data/uploads /data/keys /data/audio /data/cache /data/ov-cache"]
    volumes:
      - ${KOTOBA_DATA:-./data}:/data
    restart: "no"
    network_mode: none

  # One-shot: schema migrations (as the owner role). Also used for imports:
  #   docker compose run --rm migrate import all
  migrate:
    image: ${KOTOBA_REGISTRY:-ghcr.io/lcisconl}/kotoba-api:${KOTOBA_VERSION:-latest}
    command: ["migrate"]
    environment:
      <<: *app-env
      ConnectionStrings__Owner: "Host=postgres;Port=5432;Database=kotoba;Username=kotoba_owner;Password=${KOTOBA_OWNER_DB_PASSWORD};GSS Encryption Mode=Disable"
      Kotoba__AppRolePassword: ${KOTOBA_APP_DB_PASSWORD}
      KOTOBA_BOOTSTRAP_ADMIN_USERNAME: ${KOTOBA_ADMIN_USERNAME:-}
      KOTOBA_BOOTSTRAP_ADMIN_PASSWORD: ${KOTOBA_ADMIN_PASSWORD:-}
    volumes:
      - ${KOTOBA_DATA:-./data}/dict:/data/dict:ro
      - ${KOTOBA_DATA:-./data}/cache:/data/cache
      - ${KOTOBA_DATA:-./data}/keys:/data/keys
    depends_on:
      postgres: { condition: service_healthy }
      init-perms: { condition: service_completed_successfully }
    restart: "no"
    networks: [backend]

  api:
    image: ${KOTOBA_REGISTRY:-ghcr.io/lcisconl}/kotoba-api:${KOTOBA_VERSION:-latest}
    restart: unless-stopped
    environment:
      <<: *app-env
      Kotoba__VoicevoxUrl: http://voicevox:50021
      Kotoba__LlmUrl: http://llama:8080
      Kotoba__CorsOrigins__0: ${KOTOBA_CORS_ORIGIN:-}
    ports:
      - "${KOTOBA_HTTP_PORT:-8080}:8080"
    volumes:
      - ${KOTOBA_DATA:-./data}/dict:/data/dict:ro
      - ${KOTOBA_DATA:-./data}/uploads:/data/uploads
      - ${KOTOBA_DATA:-./data}/keys:/data/keys
      - ${KOTOBA_DATA:-./data}/audio:/data/audio
      - ${KOTOBA_DATA:-./data}/cache:/data/cache
    depends_on:
      migrate: { condition: service_completed_successfully }
    mem_limit: 3g
    cpus: 4
    networks: [backend, frontend]

  worker:
    image: ${KOTOBA_REGISTRY:-ghcr.io/lcisconl}/kotoba-worker:${KOTOBA_VERSION:-latest}
    restart: unless-stopped
    environment:
      <<: *app-env
      Ocr__Device: ${KOTOBA_OCR_DEVICE:-CPU}
      Ocr__Threads: "3"
    volumes:
      - ${KOTOBA_DATA:-./data}/models:/data/models:ro
      - ${KOTOBA_DATA:-./data}/uploads:/data/uploads
      - ${KOTOBA_DATA:-./data}/ov-cache:/data/ov-cache
    depends_on:
      migrate: { condition: service_completed_successfully }
    mem_limit: 3g
    cpus: 3
    networks: [backend]

  voicevox:
    image: voicevox/voicevox_engine:cpu-ubuntu24.04-0.26.2
    restart: unless-stopped
    mem_limit: 2g
    cpus: 2
    networks: [backend]

  llama:
    image: ghcr.io/ggml-org/llama.cpp:server-v1.1.1
    restart: unless-stopped
    command:
      - "-m"
      - "/models/Qwen3-4B-Instruct-2507-Q4_K_M.gguf"
      - "--host"
      - "0.0.0.0"
      - "--port"
      - "8080"
      - "-c"
      - "4096"
      - "-t"
      - "4"
      - "--parallel"
      - "1"
    volumes:
      - ${KOTOBA_DATA:-./data}/models/llm:/models:ro
    mem_limit: 4g
    cpus: 4
    networks: [backend]

  # Daily pg_dump into data/backups (14 kept).
  backup:
    image: postgres:18.7
    restart: unless-stopped
    environment:
      PGPASSWORD: ${KOTOBA_OWNER_DB_PASSWORD}
      TZ: ${TZ:-Asia/Tokyo}
    entrypoint: ["sh", "-c"]
    command:
      - |
        while true; do
          f=/backups/kotoba-$$(date +%Y%m%d-%H%M).dump
          pg_dump -h postgres -U kotoba_owner -d kotoba -Fc -f "$$f" && echo "backup $$f"
          ls -1t /backups/kotoba-*.dump 2>/dev/null | tail -n +15 | xargs -r rm -f
          sleep 86400
        done
    volumes:
      - ${KOTOBA_DATA:-./data}/backups:/backups
    depends_on:
      postgres: { condition: service_healthy }
    networks: [backend]

  caddy:
    image: caddy:2.11.9-alpine
    profiles: [https]
    restart: unless-stopped
    ports:
      - "443:443"
      - "80:80"
    environment:
      KOTOBA_DOMAIN: ${KOTOBA_DOMAIN:-kotoba.local}
    volumes:
      - ./deploy/Caddyfile:/etc/caddy/Caddyfile:ro
      - caddy-data:/data
    depends_on: [api]
    networks: [frontend]

volumes:
  pgdata:
  caddy-data:

networks:
  # Database, inference services and the worker have no route to the internet or the LAN.
  backend:
    internal: true
  frontend: {}
```

### .env.example

```sh
# Copy to .env and change every password. Never commit .env.

# Server images on GHCR (ghcr.io/lcisconl/kotoba-api, kotoba-worker). Pin a release, e.g. 0.1.0;
# "latest" follows the newest release. Update: change it, then docker compose pull && docker compose up -d
KOTOBA_VERSION=latest
KOTOBA_REGISTRY=ghcr.io/lcisconl

# Database passwords (owner = migrations/import only; app = the API and worker, row-level security applies)
KOTOBA_OWNER_DB_PASSWORD=change-me-owner
KOTOBA_APP_DB_PASSWORD=change-me-app

# First administrator, created on the first migrate when no user exists yet
KOTOBA_ADMIN_USERNAME=admin
KOTOBA_ADMIN_PASSWORD=change-me-admin

# Where dictionaries, models, uploads, keys, audio cache and backups live on the NAS
KOTOBA_DATA=./data

# Port the app connects to (http://<NAS-IP>:8080)
KOTOBA_HTTP_PORT=8080

# Only for a browser client served from another origin (the Android app is not affected); empty = allow any origin
KOTOBA_CORS_ORIGIN=

# OCR device: CPU (default). For the Intel iGPU use docker-compose.gpu.yml (it sets GPU itself).
KOTOBA_OCR_DEVICE=CPU
KOTOBA_RENDER_GID=
# Only when building from source (docker-compose.build.yml): 1 = worker with the Intel compute runtime
KOTOBA_INTEL_GPU=0

# HTTPS (docker compose --profile https up -d): your domain name for Caddy
KOTOBA_DOMAIN=kotoba.local

TZ=Asia/Tokyo
```

### docker-compose.gpu.yml

```yaml
# Intel iGPU for OCR (OpenVINO "GPU"): the worker image variant with the Intel compute runtime.
# Only after comparing accuracy and speed with the CPU on your NAS (README → 用核显跑 OCR).
# Set KOTOBA_RENDER_GID to the group id of /dev/dri/renderD128 (stat -c %g /dev/dri/renderD128).
#   docker compose -f docker-compose.yml -f docker-compose.gpu.yml up -d
services:
  worker:
    image: ${KOTOBA_REGISTRY:-ghcr.io/lcisconl}/kotoba-worker:${KOTOBA_VERSION:-latest}-gpu
    devices:
      - /dev/dri:/dev/dri
    group_add:
      - "${KOTOBA_RENDER_GID:?set KOTOBA_RENDER_GID in .env}"
    environment:
      Ocr__Device: GPU
```

### docker-compose.build.yml

```yaml
# Build the images from this checkout instead of pulling them from GHCR:
#   docker compose -f docker-compose.yml -f docker-compose.build.yml build
#   docker compose -f docker-compose.yml -f docker-compose.build.yml up -d
# GPU worker: add -f docker-compose.gpu.yml and set KOTOBA_INTEL_GPU=1 in .env.
# The built images get the same names as the GHCR ones, so the other commands stay the same.
services:
  migrate:
    build: { context: ., dockerfile: docker/api.Dockerfile }
  worker:
    build:
      context: .
      dockerfile: docker/worker.Dockerfile
      args: { INTEL_GPU: "${KOTOBA_INTEL_GPU:-0}" }
```

## 发布新版本（CI/CD）

- **CI**（`.github/workflows/ci.yml`）：每次推送到 `main` 和每个 Pull Request 都会构建、跑单元测试（FSRS 黄金样例等），并检查 compose 文件。
- **发布**（`.github/workflows/release.yml`）：推送 `v` 开头的版本标签就会
  1. 构建并跑测试；
  2. 构建三个镜像并推到 GHCR；
  3. 在 GitHub 上创建同名 Release，附上部署包 `kotoba-server-vX.Y.Z.tar.gz`（`.env.example` 已固定为该版本）。

```sh
git tag v0.1.0
git push origin v0.1.0
```

| 镜像 | 标签 |
|---|---|
| `ghcr.io/lcisconl/kotoba-api` | `0.1.0`、`0.1`、`latest` |
| `ghcr.io/lcisconl/kotoba-worker` | `0.1.0`、`0.1`、`latest` |
| `ghcr.io/lcisconl/kotoba-worker` | `0.1.0-gpu`、`0.1-gpu`、`latest-gpu`（Intel 核显版） |

`v0.2.0-rc.1` 这样带 `-` 的标签算预发布：只推精确版本号的镜像，不更新 `latest` 和 `0.2`，Release 标为 Pre-release。

工作流用仓库自带的 `GITHUB_TOKEN` 推送镜像，不需要额外配置密钥。第一次发布后，GHCR 上的包默认是私有的，可以在 GitHub 的 Packages 页面改成 Public（NAS 拉取时就不用登录），并确认包已经关联到本仓库。镜像只构建 `linux/amd64`。

## 更新

1. 看新版本的 Release 说明。
2. 把 `.env` 里的 `KOTOBA_VERSION` 改成新版本号（克隆部署的话先 `git pull`，拿到新的 compose 文件和下载清单）。
3. 执行：

```sh
docker compose pull
docker compose run --rm migrate      # 数据库升级（没有新迁移时什么也不做）
docker compose up -d
```

如果 Release 说明里提到词典、语法规则或下载清单有变化，再执行：

```sh
docker run --rm -v "$PWD/data:/data" -v "$PWD/deploy/provision:/p:ro" alpine:3.21 sh /p/provision.sh /data --optional
docker compose run --rm migrate import all     # 或只导入变化的部分，如 import grammar
```

已经保存的文章会在下次打开时自动按新规则重新识别语法，不需要重新导入文章。

## 可选：HTTPS

在 `.env` 设置 `KOTOBA_DOMAIN`，然后：

```sh
docker compose --profile https up -d
```

- 公网域名：Caddy 会自动申请 Let's Encrypt 证书。
- 只在局域网用（如 `kotoba.local`）：使用 Caddy 自签 CA，手机需要信任该证书。不需要 HTTPS 时直接用 8080 即可。

## 可选：用核显跑 OCR

默认 OCR 跑在 CPU 上，已经够快。想试核显：

1. 确认 `/dev/dri/renderD128` 存在，并记下它的组 ID：`stat -c %g /dev/dri/renderD128`。在 `.env` 设置 `KOTOBA_RENDER_GID=<组ID>`。
2. 用 GPU 覆盖文件启动 worker（会拉取 `kotoba-worker:<版本>-gpu` 镜像）：

   ```sh
   docker compose -f docker-compose.yml -f docker-compose.gpu.yml pull worker
   docker compose -f docker-compose.yml -f docker-compose.gpu.yml up -d worker
   ```

3. 上传几张照片，对比识别结果和速度。如果比 CPU 差或不更快，去掉 `-f docker-compose.gpu.yml` 再 `up -d worker` 恢复 CPU。

用了 GPU 之后，以后每条 `docker compose` 命令都要带上这两个 `-f`（或者在 `.env` 里设置 `COMPOSE_FILE=docker-compose.yml:docker-compose.gpu.yml`）。

## 备份与恢复

- `backup` 容器每天把数据库导出到 `data/backups/`，保留 14 份。上传的图片在 `data/uploads/`，登录令牌签名密钥在 `data/keys/`，这三个目录请纳入 NAS 的备份计划。
- 恢复：

  ```sh
  docker compose stop api worker
  docker compose exec -T postgres pg_restore -U kotoba_owner -d kotoba --clean --if-exists < data/backups/kotoba-XXXX.dump
  docker compose start api worker
  ```

## 常见问题

| 现象 | 处理 |
|---|---|
| `docker compose pull` 报 `unauthorized` / `denied` | GHCR 包是私有的：设为 Public，或先 `docker login ghcr.io`（见部署第 3 步） |
| `manifest unknown` | `.env` 里的 `KOTOBA_VERSION` 写错了，或该版本的发布工作流还没跑完（看仓库的 Actions 页面） |
| App 提示无法连接服务器 | 检查 IP、端口 8080 是否被 NAS 防火墙放行；手机和 NAS 在同一局域网 |
| `api` 不健康，日志说分词词典未安装 | 重新执行部署第 2 步，确认 `data/dict/unidic-cwj-202512/sys.dic` 存在 |
| 图片一直「识别中」 | `docker compose logs worker`；确认 `data/models/ppocr` 已下载、worker 在运行（`/api/health` 的 `ocr` 为 true） |
| 没有发音 | `voicevox` 容器启动需要一两分钟；`docker compose logs voicevox` |
| AI 释义一直「生成中」 | 确认已用 `--optional` 下载模型、`llama` 容器在运行；失败的任务会在「管理后台 → 任务」显示 |
| 语法没有下划线 | 在阅读页右上角点「语法」图标打开（也可以在「设置」里设为默认打开）；确认导入过 `import grammar`（`/api/grammar` 有数据） |
| 语法说明只有英文 | 中文由本地大模型后台翻译，需要 `llama` 在运行；没有大模型时一直显示英文，功能不受影响 |
| 权限错误（keys/uploads 无法写入） | `init-perms` 会在启动时把目录交给 UID 1654；手动：`sudo chown -R 1654:1654 data/uploads data/keys data/audio data/cache` |

## 开发

需要 .NET 10 SDK（版本见 `global.json`）、Docker、Node.js（端到端测试）。

- **源码构建镜像**：`docker compose -f docker-compose.yml -f docker-compose.build.yml build`，之后的命令都带上这两个 `-f`。本机测试时可以在 `.env` 里设 `KOTOBA_REGISTRY=kotoba`、`KOTOBA_VERSION=local`，避免和 GHCR 的镜像名混在一起。
- **不用容器运行**：
  - 先起一个 PostgreSQL 18。
  - 把 `src/Kotoba.Api/appsettings.Development.example.json` 和 `src/Kotoba.Worker/appsettings.Development.example.json` 各复制成 `appsettings.Development.json`，改好连接串。
  - 在仓库根目录执行：
    - `dotnet run --project src/Kotoba.Api -- migrate`
    - `… -- import all`
    - 然后 `dotnet run --project src/Kotoba.Api` 和 `dotnet run --project src/Kotoba.Worker`。
  - 数据目录默认是仓库下的 `data/`（用 `deploy/provision/provision.ps1` 或 `provision.sh` 下载）。
- **测试**：
  - `dotnet test --project tests/Kotoba.Srs.Tests`（FSRS-6 与 ts-fsrs 6.0.1 的 17 919 条黄金样例）。
  - `dotnet test --project tests/Kotoba.Text.Tests`（分词与语法识别；需要已下载的词典，环境变量 `KOTOBA_DATA` 指向数据目录，没有时自动跳过）。
  - 端到端：`node tools/smoke/smoke.mjs http://127.0.0.1:8080 <管理员> <密码>`（需要已导入的数据库）。
- **语法规则**：`tools/grammar-lab` 编译全部语法点并输出每条规则的识别情况和误报率；手写规则在 `src/Kotoba.Import/grammar-rules.overrides.json`。详见 `docs/grammar-design.md`。
- **接口契约**：`docs/api.md` 是服务器和 App 共同遵守的唯一依据，改接口时先改它。

## 许可与致谢

数据和模型的许可与署名见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。重要的是：

- CC BY-SA：JMdict / KANJIDIC2 / KRADFILE（© EDRDG）、Tomoshi、维基词典、wordfreq、Kanjium。
- CC BY 2.0 FR：Tatoeba。
- CC BY 4.0：语法数据来自 hanabira.org。
- 语音由 VOICEVOX 合成，使用时请遵守各角色的使用条款，并标注「VOICEVOX:角色名」。
- 镜像中包含修改过的 NMeCab（LGPL-2.1），源码在 `third_party/NMeCab`。
