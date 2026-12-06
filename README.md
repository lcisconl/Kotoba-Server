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
        │  HTTP（局域网；HTTPS 用你自己的反向代理）
        ▼
kotoba-api ── PostgreSQL 18（数据 + 任务队列，行级安全隔离各账号）
   │  分词（NMeCab + UniDic）、语法识别、词典、FSRS、导入导出、AI 任务调度
   ├── voicevox（语音合成，CPU）
   ├── llama（llama.cpp + Qwen3-4B，AI 释义、例句翻译、语法说明翻译、整句语法解析）
kotoba-worker（OCR：PP-OCRv6 / OpenVINO；漫画 OCR：manga-ocr / ONNX Runtime）
```

仓库结构：

| 路径 | 内容 |
|---|---|
| `src/` | C# .NET 10 后端：`Kotoba.Api`（接口，同时负责建表和导入）、`Kotoba.Worker`（OCR）、`Kotoba.Text`（分词、语法识别）、`Kotoba.Srs`（FSRS-6）、`Kotoba.Import`、`Kotoba.Data` 等 |
| `tests/`、`tools/` | 单元测试；端到端测试 `tools/smoke`、语法规则统计 `tools/grammar-lab` 等开发工具 |
| `docker/` | 两个镜像的 Dockerfile |
| `docker-compose*.yml`、`.env.example` | 部署配置（见 [Docker 配置文件](#docker-配置文件)） |
| `deploy/` | 词典和模型下载脚本（`provision/`） |
| `docs/` | 接口契约 `api.md`（服务器和 App 共同遵守）、技术选型 `backend-stack.md`、语法功能设计 `grammar-design.md`、数据格式 `data-formats.md` |
| `.github/workflows/` | CI（构建和测试）与发布（构建镜像推到 GHCR） |

## 硬件要求

按 Intel Pentium Gold 8505、16 GB 内存的 NAS 设计，只支持 x86-64（amd64）。

| 项目 | 大致需求 |
|---|---|
| 内存 | 各容器上限合计约 14 GB；平时实际占用 5–8 GB（不开 AI 时更少） |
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

- **下载发布包**：在 [Releases](https://github.com/lcisconl/Kotoba-Server/releases) 下载 `kotoba-server-vX.Y.Z.tar.gz`，放到 `/volume1/docker`。包里只有一个顶层文件夹 `kotoba-server-vX.Y.Z/`，里面有 compose 文件、下载脚本（`deploy/`）、README 和已固定为该版本的 `.env.example`。下面的命令把它直接解压成 `kotoba` 文件夹：

  ```sh
  cd /volume1/docker
  mkdir kotoba
  tar -xzf kotoba-server-vX.Y.Z.tar.gz --strip-components=1 -C kotoba
  cd kotoba
  ```

然后：

```sh
cp .env.example .env
vi .env          # 修改所有密码；KOTOBA_ADMIN_USERNAME / KOTOBA_ADMIN_PASSWORD 是第一个管理员
```

`.env` 里的 `KOTOBA_VERSION` 决定用哪个版本的镜像，建议写成具体版本号（如 `0.4.0`；发布包的 `.env.example` 里已经写好），升级时再改。这些 compose 文件需要 0.4.0 或更新的 `kotoba-api`/`kotoba-worker` 镜像；更早的版本请用那个版本 Release 里自带的 compose 文件。

### 2. 下载词典和模型（约 1.5 GB，可断点续传，SHA-256 校验）

```sh
docker run --rm -v "$PWD/data:/data" -v "$PWD/deploy/provision:/p:ro" alpine:3.21 sh /p/provision.sh /data --optional
```

`--optional` 会额外下载 AI 用的 Qwen3-4B 模型（2.5 GB）。不加就没有 AI 释义、翻译和语法中文说明，其他功能照常：`llama` 容器照样运行，只是空闲等待（日志里是 `No model … AI features are off`）。以后想用 AI，再执行一次上面带 `--optional` 的命令，然后 `docker compose restart llama`，再按第 4 步执行 `docker compose run --rm api import grammar`，给语法说明排队翻译。

这个脚本还会建好容器要写入的目录（`uploads`、`keys`、`audio`、`cache`、`ov-cache`），并把它们交给容器用户 UID 1654。`api` 和 `worker` 不以 root 运行，所以第一次启动前必须先执行这一步。

> 如果在 `.env` 里改了 `KOTOBA_DATA`，本文命令里的 `$PWD/data`、`data/` 都要换成那个目录（例如 `-v "/volume2/kotoba-data:/data"`）。

### 3. 启动

```sh
docker compose pull      # 从 GHCR 拉取镜像
docker compose up -d     # api 每次启动时自动建表/升级数据库；第一次启动时按 .env 创建管理员
docker compose ps        # 五个容器都在运行（没下载大模型时 llama 也在运行，只是空闲），api 显示 healthy
curl http://localhost:8080/api/health
```

`health` 返回各服务状态。`voicevox`、`llm` 刚启动时可能是 `false`，加载完后会变成 `true`；没下载大模型时 `llm` 一直是 `false`。

如果 `up -d` 报 `dependency failed to start: container kotoba-api-1 is unhealthy`，见[常见问题](#常见问题)。

> 如果 `docker compose pull` 提示 `unauthorized` 或 `denied`：GHCR 上的镜像默认是私有的。到 GitHub 的 Packages 页面把 `kotoba-api`、`kotoba-worker` 设为 Public；或者在 NAS 上先登录（需要有 `read:packages` 权限的 Personal Access Token）：
>
> ```sh
> echo <TOKEN> | docker login ghcr.io -u lcisconl --password-stdin
> ```

### 4. 导入词典和语法

```sh
docker compose run --rm api import all   # 导入全部词典和语法（JMdict、Tomoshi、汉字、例句、声调、语法……）
```

`run --rm` 用 api 镜像起一个临时容器，导入完自动删除，不会留在 NAS 的容器列表里。导入只需做一次（词典更新后再执行一次即可，可重复执行），在 8505 上大约 3–5 分钟。导入日志会打印等级估计模型的准确率，以及语法规则的识别率报告。

语法点的中文说明由本地大模型在后台翻译（826 条，在 8505 上大约需要几个小时，期间先显示英文原文）。如果第一次部署时没有下载大模型，之后补上模型（带 `--optional` 再执行一次第 2 步）并 `docker compose restart llama` 后，再执行一次 `docker compose run --rm api import grammar` 即可重新排队翻译。

### 5. 连接 App

- 在 [Kotoba 客户端的 Releases](https://github.com/lcisconl/Kotoba/releases) 下载 APK 安装（Android 8.0 及以上）。在登录页填服务器地址 `http://<NAS 的局域网 IP>:8080`，点「测试连接」，然后用管理员账号登录。
- 给家人开账号：「我的 → 管理后台 → 邀请码」生成邀请码，对方在登录页选「注册」填邀请码。

## Docker 配置文件

部署用到下面这几个文件（都在仓库根目录）。发布包里有 `docker-compose.yml`、`docker-compose.gpu.yml`、`.env.example` 和 `deploy/`；没有 `docker-compose.build.yml`（用源码构建需要克隆仓库）。

| 文件 | 作用 |
|---|---|
| `docker-compose.yml` | 全部服务，镜像来自 GHCR |
| `.env` | 从 `.env.example` 复制，填写密码、版本、端口等 |
| `docker-compose.gpu.yml` | 可选：worker 换成带 Intel 核显驱动的 `-gpu` 镜像 |
| `docker-compose.build.yml` | 可选：不从 GHCR 拉取，用源码在本机构建镜像（只在仓库里） |
| `deploy/provision/` | 词典和模型下载脚本及清单；也负责准备可写目录 |

容器和数据目录：

| 服务 | 镜像 | 说明 |
|---|---|---|
| `postgres` | `postgres:18.7` | 数据库，数据在 Docker 卷 `kotoba_pgdata` |
| `api` | `kotoba-api` | 接口，端口 `KOTOBA_HTTP_PORT`（默认 8080）；每次启动先升级数据库；导入也用它（`run --rm api import …`） |
| `worker` | `kotoba-worker` | OCR 和漫画 OCR |
| `voicevox` | `voicevox/voicevox_engine` | 语音合成（CPU） |
| `llama` | `ghcr.io/ggml-org/llama.cpp` | 本地大模型（Qwen3-4B）；没下载模型时空闲等待，AI 功能关闭 |

这五个容器都是常驻的，没有一次性容器，NAS 的 Docker 界面里应该全部显示为运行中（没下载大模型时 `llama` 也是运行中，只是空闲）。

`data/`（`KOTOBA_DATA`）里：`dict/`、`models/`（下载的词典和模型，由第 2 步以 root 写入，容器只能读）、`uploads/`（上传的图片）、`keys/`（登录令牌签名密钥）、`audio/`（发音缓存）、`cache/`、`ov-cache/`。`api` 挂载整个 `data/`；`worker` 处理用户上传的图片，只挂载 `models/`、`uploads/`（只读）和 `ov-cache/`，拿不到签名密钥，数据库也只用受行级安全限制的账号。`api` 和 `worker` 以 UID 1654 运行（不是 root）。数据库、任务队列和推理服务只在容器内部（`backend` 网络没有外网），只有 `api` 对外开放端口。

### docker-compose.yml

```yaml
# Kotoba server on a home NAS. See README.md (部署) for the step-by-step guide.
# Images come from GHCR (built by .github/workflows/release.yml for every release tag).
#   docker compose pull && docker compose up -d                  # postgres, api, worker, voicevox, llama
#   docker compose run --rm api import all                       # import dictionaries and grammar
#   docker compose -f docker-compose.yml -f docker-compose.gpu.yml up -d     # worker on the Intel iGPU
#   docker compose -f docker-compose.yml -f docker-compose.build.yml up -d --build   # build from this checkout
# HTTPS is up to you: put your own reverse proxy in front of KOTOBA_HTTP_PORT.
name: kotoba

x-app-db: &app-db
  ConnectionStrings__App: "Host=postgres;Port=5432;Database=kotoba;Username=kotoba_app;Password=${KOTOBA_APP_DB_PASSWORD:?set in .env};Pooling=true;No Reset On Close=false;Multiplexing=false;GSS Encryption Mode=Disable"

services:
  postgres:
    image: postgres:18.7
    restart: unless-stopped
    environment:
      POSTGRES_USER: kotoba_owner
      POSTGRES_PASSWORD: ${KOTOBA_OWNER_DB_PASSWORD:?set in .env}
      POSTGRES_DB: kotoba
    volumes:
      - pgdata:/var/lib/postgresql
    healthcheck:
      test: ["CMD-SHELL", "pg_isready -U kotoba_owner -d kotoba"]
      interval: 10s
      timeout: 5s
      retries: 10
    mem_limit: 2g
    networks: [backend]

  # Applies database migrations on every start (owner role), then serves the app as the
  # row-level-security role. Creates the first administrator while there is no user yet.
  api:
    image: ghcr.io/lcisconl/kotoba-api:${KOTOBA_VERSION:-latest}
    restart: unless-stopped
    environment:
      <<: *app-db
      ConnectionStrings__Owner: "Host=postgres;Port=5432;Database=kotoba;Username=kotoba_owner;Password=${KOTOBA_OWNER_DB_PASSWORD};GSS Encryption Mode=Disable"
      Kotoba__AppRolePassword: ${KOTOBA_APP_DB_PASSWORD}
      KOTOBA_BOOTSTRAP_ADMIN_USERNAME: ${KOTOBA_ADMIN_USERNAME:-}
      KOTOBA_BOOTSTRAP_ADMIN_PASSWORD: ${KOTOBA_ADMIN_PASSWORD:-}
    ports:
      - "${KOTOBA_HTTP_PORT:-8080}:8080"
    volumes:
      - ${KOTOBA_DATA:-./data}:/data
    depends_on:
      postgres: { condition: service_healthy }
    mem_limit: 3g
    cpus: 4
    networks: [backend, default]

  # OCR of uploaded images. Gets the app role only and no signing keys: it parses untrusted files.
  worker:
    image: ghcr.io/lcisconl/kotoba-worker:${KOTOBA_VERSION:-latest}
    restart: unless-stopped
    environment:
      <<: *app-db
    volumes:
      - ${KOTOBA_DATA:-./data}/models:/data/models:ro
      - ${KOTOBA_DATA:-./data}/uploads:/data/uploads:ro
      - ${KOTOBA_DATA:-./data}/ov-cache:/data/ov-cache
    depends_on:
      api: { condition: service_healthy }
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
    # Without the optional model (provision.sh --optional) it waits idle instead of restarting in a
    # loop, and the AI features stay off. After downloading the model: docker compose restart llama
    entrypoint: ["/bin/sh", "-c"]
    command:
      - |
        m=/models/Qwen3-4B-Instruct-2507-Q4_K_M.gguf
        if [ -f "$$m" ]; then exec /app/llama-server -m "$$m" --host 0.0.0.0 --port 8080 -c 4096 -t 4 --parallel 1; fi
        echo "No model at $$m: AI features are off. Download it (provision.sh --optional), then: docker compose restart llama"
        trap 'exit 0' TERM INT
        while :; do sleep 86400 & wait $$!; done
    healthcheck:
      test: ["CMD-SHELL", "[ ! -f /models/Qwen3-4B-Instruct-2507-Q4_K_M.gguf ] || curl -fs http://localhost:8080/health"]
    volumes:
      - ${KOTOBA_DATA:-./data}/models/llm:/models:ro
    mem_limit: 4g
    cpus: 4
    networks: [backend]

volumes:
  pgdata:

networks:
  # Database, inference services and the worker have no route to the internet or the LAN; only the
  # api is also on the default network (its port, and fetching articles by URL).
  backend:
    internal: true
```

### .env.example

```sh
# Copy to .env and change every password. Never commit .env.

# Server images on GHCR (ghcr.io/lcisconl/kotoba-api, kotoba-worker). Pin a release, e.g. 0.4.0 (these
# compose files need 0.4.0 or newer); "latest" follows the newest release. Update (see the README):
# get the new compose files, change this, then docker compose pull && docker compose up -d --remove-orphans
KOTOBA_VERSION=latest

# Database passwords (owner = migrations and imports, used by the api; app = what the api and
# worker use for requests and jobs, row-level security applies). The database keeps the owner
# password it was first created with: changing it here later stops the api with a FATAL error.
KOTOBA_OWNER_DB_PASSWORD=change-me-owner
KOTOBA_APP_DB_PASSWORD=change-me-app

# First administrator, created when the api starts and no user exists yet
KOTOBA_ADMIN_USERNAME=admin
KOTOBA_ADMIN_PASSWORD=change-me-admin

# Where dictionaries, models, uploads, keys and the audio cache live on the NAS. If you change it,
# use this folder instead of $PWD/data (data/) in the README's provision.sh and chown commands.
KOTOBA_DATA=./data

# Port the app connects to (http://<NAS-IP>:8080)
KOTOBA_HTTP_PORT=8080

# Only with docker-compose.gpu.yml: group id of /dev/dri/renderD128 (stat -c %g /dev/dri/renderD128)
KOTOBA_RENDER_GID=
```

### docker-compose.gpu.yml

```yaml
# Intel iGPU for OCR (OpenVINO "GPU"): the worker image variant with the Intel compute runtime.
# Only after comparing accuracy and speed with the CPU on your NAS (README → 用核显跑 OCR).
# Set KOTOBA_RENDER_GID in .env to the group id of /dev/dri/renderD128 (stat -c %g /dev/dri/renderD128):
# the worker runs as UID 1654 and reaches the GPU through that group.
#   docker compose -f docker-compose.yml -f docker-compose.gpu.yml up -d
services:
  worker:
    image: ghcr.io/lcisconl/kotoba-worker:${KOTOBA_VERSION:-latest}-gpu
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
# GPU worker: also add -f docker-compose.gpu.yml, and build with KOTOBA_INTEL_GPU=1 in the environment
# (or in .env) so the worker image gets the Intel compute runtime.
# The built images get the same names as the GHCR ones, so the other commands stay the same.
services:
  api:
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
2. 拿到新版本的 compose 文件和下载脚本：
   - 克隆部署：`git pull`。
   - 发布包部署：下载新的 `kotoba-server-vX.Y.Z.tar.gz`，在它所在的文件夹里执行下面的命令，解压到你的部署文件夹（放 `.env` 和 `docker-compose.yml` 的那个；按第 1 步安装的就是 `/volume1/docker/kotoba`）。包里的配置文件只有 `.env.example`，没有 `.env` 和 `data/`，所以你的配置和数据不会被覆盖；compose 文件、下载脚本和 README 会换成新版本：

     ```sh
     tar -xzf kotoba-server-vX.Y.Z.tar.gz --strip-components=1 -C /volume1/docker/kotoba
     ```

3. 把 `.env` 里的 `KOTOBA_VERSION` 改成新版本号（`.env` 不会被自动修改）。
4. 在部署文件夹里执行：

```sh
docker compose pull
docker compose up -d --remove-orphans    # api 启动时自动升级数据库
```

`--remove-orphans` 会删除 compose 文件里已经没有的容器。

如果 Release 说明里提到词典、语法规则或下载清单有变化，再执行（改过 `KOTOBA_DATA` 的话把 `$PWD/data` 换成那个目录）：

```sh
docker run --rm -v "$PWD/data:/data" -v "$PWD/deploy/provision:/p:ro" alpine:3.21 sh /p/provision.sh /data --optional
docker compose run --rm api import all     # 或只导入变化的部分，如 import grammar
```

已经保存的文章会在下次打开时自动按新规则重新识别语法，不需要重新导入文章。

### 从 0.3.x 及更早版本升级到 0.4.0

0.4.0 去掉了一次性容器、自动备份和自带的 HTTPS，只剩五个常驻容器。上面的第 2 步**必须做**：旧的 compose 文件里还有 `migrate`、`init-perms`、`backup` 等服务，只改 `KOTOBA_VERSION` 不够。

- 按旧版 README 解压发布包的，部署文件夹可能是 `/volume1/docker/kotoba/kotoba-server-v0.3.0` 这样的子文件夹（看 `.env` 在哪里）。第 2 步 `-C` 后面要写这个文件夹，之后的命令也都在这个文件夹里执行。

- **升级前先设好备份**：`backup` 容器没有了，不再自动备份。先按[备份与恢复](#备份与恢复)设好手动或定时的 `pg_dump`，最好顺手导出一份。`data/backups/` 里的旧备份会保留。
- **升级前先准备好 HTTPS**（用过 `--profile https` 的才需要）：不再自带 Caddy。先配好自己的反向代理（见 [HTTPS](#https)），或者把 App 里的服务器地址改成 `http://<NAS 的局域网 IP>:8080`。
- 然后按上面的步骤更新。`docker compose up -d --remove-orphans` 会删除旧的 `migrate`、`init-perms`、`backup`、`caddy` 容器。剩下的可以手动清理：

  ```sh
  docker network rm kotoba_frontend     # 旧网络（docker network ls 里还有的话）
  docker volume rm kotoba_caddy-data    # Caddy 的证书（用过 HTTPS 才有）
  rm -f deploy/Caddyfile                # 发布包部署才会留下；git pull 会自动删掉
  ```

- `.env` 里这些变量已经不用，可以删掉：`KOTOBA_REGISTRY`、`KOTOBA_DOMAIN`、`KOTOBA_CORS_ORIGIN`、`KOTOBA_OCR_DEVICE`、`KOTOBA_INTEL_GPU`（只有用 `docker-compose.build.yml` 构建 GPU 镜像时才用）、`TZ`。
- 镜像地址固定为 `ghcr.io/lcisconl/…`。以前用 `KOTOBA_REGISTRY` 走镜像站的，现在要在 Docker 守护进程里解决（例如给 Docker 设代理；注意 `registry-mirrors` 只对 Docker Hub 有效）。

## HTTPS

compose 只提供 HTTP（`KOTOBA_HTTP_PORT`，默认 8080），局域网里直接用即可。需要 HTTPS 或从外网访问时，用 NAS 自带的反向代理或你自己的 Caddy、Nginx 等，转发到 `http://<NAS 的 IP>:8080`。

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

- 数据库在 Docker 卷 `kotoba_pgdata` 里，运行中直接复制卷里的文件不可靠，请用 `pg_dump` 导出：

  ```sh
  cd /volume1/docker/kotoba
  docker compose exec -T postgres pg_dump -U kotoba_owner -d kotoba -Fc > kotoba.dump.tmp && mv kotoba.dump.tmp kotoba-$(date +%Y%m%d).dump
  ls -1t kotoba-*.dump | tail -n +15 | xargs -r rm -f    # 只保留最近 14 份
  ```

  先写到临时文件，导出成功才改名，所以中途失败不会留下不完整的备份。可以把这三行存成脚本，用 NAS 的计划任务每天执行；如果直接写进 crontab，每个 `%` 都要写成 `\%`（`$(date +\%Y\%m\%d)`），否则 cron 会把 `%` 当成换行。导出的 `.dump` 文件、上传的图片（`data/uploads/`）和登录令牌签名密钥（`data/keys/`）请纳入 NAS 的备份计划。
- 恢复（在部署文件夹里执行；0.3.x 及更早版本自动备份的文件在 `data/backups/`，恢复方法一样）：

  ```sh
  docker compose stop api worker
  docker compose exec -T postgres pg_restore -U kotoba_owner -d kotoba --clean --if-exists < kotoba-XXXXXXXX.dump
  docker compose start api worker
  ```

## 常见问题

| 现象 | 处理 |
|---|---|
| `docker compose pull` 报 `unauthorized` / `denied` | GHCR 包是私有的：设为 Public，或先 `docker login ghcr.io`（见部署第 3 步） |
| `manifest unknown` | `.env` 里的 `KOTOBA_VERSION` 写错了，或该版本的发布工作流还没跑完（看仓库的 Actions 页面） |
| App 提示无法连接服务器 | 检查 IP、端口 8080 是否被 NAS 防火墙放行；手机和 NAS 在同一局域网 |
| `docker compose up -d` 报 `dependency failed to start: container kotoba-api-1 is unhealthy`（或 `… exited (1)`），或 `api` 反复重启 | 看 `docker compose logs api` 里的 `FATAL` 行。常见的两种：`cannot write to /data/…`（数据目录不可写，见下面「`FATAL: cannot write`」一行）；`password authentication failed for user "kotoba_owner"`（`.env` 的 `KOTOBA_OWNER_DB_PASSWORD` 必须和数据库第一次创建时用的密码一致，之后改 `.env` 不会改数据库里的密码，请改回原来的） |
| 在 App 里分析文章失败，提示「分词词典未安装」（503） | 重新执行部署第 2 步，确认 `data/dict/unidic-cwj-202512/sys.dic` 存在，然后 `docker compose restart api` |
| 图片一直「识别中」 | `docker compose logs worker`；确认 `data/models/ppocr` 已下载、worker 在运行（`/api/health` 的 `ocr` 为 true） |
| 没有发音 | `voicevox` 容器启动需要一两分钟；`docker compose logs voicevox` |
| AI 释义一直「生成中」 | 没有大模型时 `llama` 容器也在运行，但只是空闲：`docker compose logs llama` 里有 `No model` 就说明模型没装好。用 `--optional` 执行部署第 2 步下载模型，然后 `docker compose restart llama`（`/api/health` 的 `llm` 变成 true）；失败的任务会在「管理后台 → 任务」显示 |
| 语法没有下划线 | 在阅读页右上角点「语法」图标打开（也可以在「设置」里设为默认打开）；确认导入过 `import grammar`（`/api/grammar` 有数据） |
| 语法说明只有英文 | 中文由本地大模型后台翻译，需要已下载大模型（见上一行）；没有大模型时一直显示英文，功能不受影响。补上模型并重启 `llama` 后，执行 `docker compose run --rm api import grammar` 重新排队翻译 |
| `api` 反复重启，日志 `FATAL: cannot write to /data/…` | 可写目录不属于 UID 1654：重新执行部署第 2 步（脚本会处理），或手动 `sudo chown -R 1654:1654 data/uploads data/keys data/audio data/cache data/ov-cache`（改过 `KOTOBA_DATA` 的话换成那个目录下的这几个文件夹） |
| NAS 界面里还有 `migrate`、`init-perms`、`backup`（或 `caddy`）容器 | 旧版本留下的：先换成新的 compose 文件（见[更新](#更新)第 2 步；旧文件里还有这些服务，`--remove-orphans` 不会删），再执行 `docker compose up -d --remove-orphans` |

## 开发

需要 .NET 10 SDK（版本见 `global.json`）、Docker、Node.js（端到端测试）。

- **源码构建镜像**：`docker compose -f docker-compose.yml -f docker-compose.build.yml build`，之后的命令都带上这两个 `-f`。本机测试时可以在 `.env` 里设 `KOTOBA_VERSION=local`，避免和 GHCR 上的版本混在一起。
- **不用容器运行**：
  - 先起一个 PostgreSQL 18。
  - 把 `src/Kotoba.Api/appsettings.Development.example.json` 和 `src/Kotoba.Worker/appsettings.Development.example.json` 各复制成 `appsettings.Development.json`，改好连接串。
  - 在仓库根目录执行：
    - `dotnet run --project src/Kotoba.Api -- import all`（配置了 `ConnectionStrings:Owner` 时，每种模式启动时都会先升级数据库；只升级用 `-- migrate`，它还会在还没有任何账号时，按环境变量 `KOTOBA_BOOTSTRAP_ADMIN_USERNAME`/`KOTOBA_BOOTSTRAP_ADMIN_PASSWORD` 创建第一个管理员；也可以用 `-- create-admin --username <名字> --password <密码>`）
    - 然后 `dotnet run --project src/Kotoba.Api` 和 `dotnet run --project src/Kotoba.Worker`。
  - 数据目录默认是仓库下的 `data/`（用 `deploy/provision/provision.ps1` 或 `provision.sh` 下载）。
  - Linux 上如果按部署第 2 步用 root 容器跑了 `provision.sh`，`uploads`、`keys`、`audio`、`cache`、`ov-cache` 会归 UID 1654 所有，用自己的用户 `dotnet run` 时 API 会因为目录不可写而退出。用 `sudo chown -R "$(id -u):$(id -g)" data` 改回来，或者一开始就以自己的用户直接执行 `sh deploy/provision/provision.sh data`（需要本机有 curl、jq、unzip；它提示无法交给 UID 1654，忽略即可）。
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
