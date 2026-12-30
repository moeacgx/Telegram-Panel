# 更新升级（Docker 部署）

> 更新前建议先备份：`./docker-data/telegram-panel.db` 与 `./docker-data/`（尤其是重要账号的 sessions）。

也可以在 **系统设置 → 系统维护 → 存储桶备份** 配置并保存对象存储上传 URL。更新前再次展开这一项，点击“立即备份”把数据库、配置、后台凭据和 sessions 上传到 S3/R2/OSS/COS 等存储桶。

Cloudflare R2 预签名 `PUT` URL 若返回 `Missing x-amz-content-sha256`，升级到包含该修复的版本后重试；面板会对 R2 上传自动发送 `x-amz-content-sha256: UNSIGNED-PAYLOAD`。

## 账号加群和订阅后台入口修复

v1.31.79 修复账号列表提交加群、订阅或启用 Bot 时出现
“该任务类型未开放标准创建入口”的问题，退群、退订和停用 Bot 共用此修复。
升级时同时更新后端与前端资源，无需新增数据库迁移。登录管理员账号后，在账号列表
选择账号，打开相应批量操作，填写目标并完成风控确认和执行确认；成功判据是返回后台
任务编号，并能在任务中心看到对应账号数与目标数的任务。任务创建成功不代表 Telegram
操作已成功，需继续检查任务进度与失败详情。

若仍出现原提示，先强制刷新页面，确认请求使用
`/api/panel/accounts/chat-membership/tasks`；若任务已经创建但失败，检查账号 Session、
代理与目标权限。回滚时恢复之前的完整镜像或更新包，现有任务数据无需清理，
但旧版账号操作入口会恢复该已知错误。

## 升级到 1.31.76 的持久模块任务合同

需要使用 `IModulePersistentTaskExecutionHost.DeferAsync`、`CompleteAsync` 或 `IModuleTaskLifecycleHandler.CommitUpsertAsync` 的外部模块，宿主最低版本为 `1.31.76`。升级前备份主数据库和模块数据目录；启动后确认迁移 `20260826093000_AddBatchTaskNextEligibleAt` 已应用，数据库存在 `IX_BatchTasks_ExecutionKind_Status_NextEligibleAtUtc`，任务中心可创建对应模块任务，延后任务在 `nextEligibleAtUtc` 到期前保持等待且不占执行槽。新建任务应直接返回 `pending`，若出现 `initializing_failed` 或 `updating_failed`，检查模块生命周期处理器日志后删除失败记录并重建任务。

若启动时迁移失败，保留日志并恢复升级前数据库和镜像，不要手工修改 `__EFMigrationsHistory`。需要回滚到 `1.31.75` 时，先暂停并删除依赖新合同的持久任务、备份模块库，再恢复升级前数据库快照；旧宿主不会识别这些新增执行方法。

<a id="bucket-backup-restore"></a>

## 从存储桶备份恢复

当前后台面板只提供“立即备份”，不提供运行中导入备份恢复入口。恢复必须停机执行，避免 SQLite 连接、WAL/SHM 和账号 Session 文件在运行中被覆盖。

以下示例假设 Docker 项目目录下的 `docker-data/` 挂载到容器 `/data`；如果你的部署使用自定义数据目录，请把命令中的 `docker-data` 替换为实际持久化目录。

1. 从 S3/R2/OSS/COS 下载备份 ZIP 到服务器，先确认里面至少包含 `telegram-panel.db` 和 `sessions/`：

   ```bash
   unzip -l /path/to/telegram-panel-backup.zip | sed -n '1,80p'
   ```

2. 停止面板，并在恢复前保留当前数据快照：

   ```bash
   docker compose stop telegram-panel
   ts=$(date +%Y%m%d%H%M%S)
   cp -a docker-data "docker-data.before-restore-$ts"
   mkdir -p "/tmp/telegram-panel-restore-$ts"
   unzip /path/to/telegram-panel-backup.zip -d "/tmp/telegram-panel-restore-$ts"
   ```

3. 用备份内容替换数据文件。恢复数据库时必须同时处理 WAL/SHM：先删除当前 WAL/SHM，再按备份包实际存在的文件复制，避免旧 WAL 套到新数据库上。

   ```bash
   restore="/tmp/telegram-panel-restore-$ts"

   rm -f docker-data/telegram-panel.db docker-data/telegram-panel.db-wal docker-data/telegram-panel.db-shm
   cp "$restore/telegram-panel.db" docker-data/telegram-panel.db
   [ -f "$restore/telegram-panel.db-wal" ] && cp "$restore/telegram-panel.db-wal" docker-data/telegram-panel.db-wal
   [ -f "$restore/telegram-panel.db-shm" ] && cp "$restore/telegram-panel.db-shm" docker-data/telegram-panel.db-shm

   [ -f "$restore/appsettings.local.json" ] && cp "$restore/appsettings.local.json" docker-data/appsettings.local.json
   [ -f "$restore/admin_auth.json" ] && cp "$restore/admin_auth.json" docker-data/admin_auth.json
   if [ -d "$restore/sessions" ]; then
     rm -rf docker-data/sessions
     cp -a "$restore/sessions" docker-data/sessions
   fi
   ```

4. 启动并验收：

   ```bash
   docker compose start telegram-panel
   docker compose logs --tail=80 telegram-panel
   ```

   成功判据：容器正常启动，`/api/panel/auth/me` 可访问，后台能登录，账号列表存在，抽查账号 Session 可读取。若恢复后异常，停止容器，把 `docker-data.before-restore-$ts` 改回 `docker-data` 后再启动，即可回到恢复前状态。

备份 ZIP 包含账号 Session 和后台凭据。下载、解压和临时目录都应只允许管理员访问；恢复完成后按需删除服务器上的 ZIP 和 `/tmp/telegram-panel-restore-*` 临时目录。
## 设备指纹与 Telegram API 验收

适用于包含 `20261230000000_AddAccountDeviceProfileSnapshot` 迁移的版本。升级前备份同一时间点的数据库、`appsettings.local.json` 和 Session 目录。首次启动时沿用原配置和原会话目录，待设备参数保存完成后再调整路径或默认模板。

启动时会在 `Accounts` 新增可空的 `DeviceProfileSnapshot` 列。系统在常驻连接启动前，按旧版连接规则为已有账号保存具体设备参数。旧版只记录了模板或 `random`，首次固化以升级时能还原的正式连接为准。历史上已经混用不同平台的账号也保留当时的设备值。

首次固化后，打开「系统设置 → Telegram API 池」，为显示「待补选」的自建 API 选择申请时的平台并保存。旧单 API 会一并带入。未标注的项目及 Web、其他平台暂停分配新账号。若原来指定了固定模板，需在「设备指纹」改选「跟随 API 申请平台」才能让不同平台一起参与分配。

升级到四套官方 API 的版本后，原先停用官方 API 的用户会看到四项全关，其余用户默认四项全开。若只想继续使用官方 Android，请关闭其他三项。保存后在「设备指纹」核对可用 API，macOS 应优先匹配原生项，停用所有原生项后才显示可用的 Desktop。降级时恢复升级前的 `appsettings.local.json`，旧版会把总开关直接用于 Android。

打开「账号详情」记录机型、系统、应用版本、系统语言和应用语言。重启后再次查看，五项值应一致。新账号选择桌面 API 时应获得桌面设备，选择 iOS API 时应获得 iOS 设备。已有账号重新扫码前先选对应账号，手机号登录会自动匹配。

若日志提示旧会话路径无效，修复对应账号的路径后重启。若账号缺少原 API 且无法与旧单 API 匹配，请先恢复原单 API 配置再重启。面板会重新处理待固化的账号。若迁移失败或已有快照损坏，保留启动日志，停止服务，恢复升级前配套的数据库、配置和 Session 备份，再启动原版本。保留迁移历史。

## 更新策略

Docker 部署支持通过项目根目录 `.env` 的 `TP_UPDATE_MODE` 切换更新方式：

- `auto`（默认）：镜像版本和面板二进制版本都可用，启动时优先使用版本更高且已确认成功的程序；如果旧自更新包没有 `version.txt` 而镜像有版本号，则归档旧包并使用镜像；
- `image`：只运行 Docker 镜像内的 `/app`，适合统一由 CI/CD、Watchtower 或人工 `docker compose pull` 发布；
- `binary`：优先运行面板一键更新落地到 `/data/app-current` 的二进制，适合不想因镜像更新覆盖临时版本的场景。

修改 `.env` 后必须重建容器使入口策略生效：

```bash
TP_UPDATE_MODE=image
docker compose up -d --force-recreate
```

更新策略只决定程序来源，不会自动替用户执行 Docker 编排。镜像模式的实际发布仍使用 `TP_IMAGE`、`docker compose pull` 和 `docker compose up -d`。

`auto` 会在启动时读取 `/app/version.txt` 和 `/data/app-current/version.txt`。旧版更新包可能没有后一个文件；此时只要镜像有版本号，就会把旧目录移动到 `/data/app-obsolete-*` 后启动 `/app`。如果镜像和持久化目录都没有版本文件，才按已确认标记维持旧兼容行为。

> **重要：** 如果当前账号列表已经在旧版一键更新后变空，先不要再次点击“一键更新”。
> `v1.31.31` 及更早版本的旧更新器可能在切换目录前删除原有 `app-previous`，
> 而有效旧库可能就在其中。请先停止容器并同时备份宿主机 `docker-data` 与容器内 `/app`：

```bash
docker compose stop telegram-panel
cp -a docker-data "docker-data.backup-$(date +%s)"
docker cp telegram-panel:/app "./container-app.backup-$(date +%s)"
docker compose start telegram-panel
```

> `v1.31.32` 会恢复仍然存在的有效旧库，但无法重新生成已被旧更新器或人工操作删除的文件。

## 方式一：面板内一键更新（推荐先用）

入口：`左上角版本号 -> 版本信息弹窗 -> 一键更新并重启`

说明：

- 该方式基于 GitHub Release 更新包（`linux-x64/linux-arm64 zip`）
- 会自动匹配架构并部署到 `/data/app-current`
- 适合快速更新业务版本（无需手动执行命令）
- 数据库、后台凭据和 Session 默认统一保存到 `/data`，不会随程序目录轮换
- 从旧版本升级时，如果 `/data` 中目标库没有业务数据，首次启动会从 `/app`、`app-previous*` 或同一持久目录优先选择仍含账号的有效旧库；多个同类快照按数据库和 WAL 的最近写入时间选择，恢复前会备份目标，且不会删除来源
- 首次迁移完成后会在持久目录分别写入数据库、后台凭据和 Session 的 `.storage-*-migration-v1*.complete` 标记；后续启动不再从旧程序目录回灌已迁移的数据，避免用户已删除的数据被旧快照重新恢复
- 旧快照被占用、无权限或发生临时 IO 错误时会终止本次启动且不写完成标记，不会静默退回更旧快照；解除占用或权限问题后重新启动即可重试
- 新版本只有在服务真正启动成功后才会被确认；未确认便退出时会自动归档失败版本并回退 `app-previous`，首次更新无备份时回退镜像内 `/app`

### 更新后账号或登录凭据异常

如果更新后账号列表为空，先不要重新登录或覆盖任何文件，检查持久化目录：

```bash
docker exec telegram-panel sh -lc 'ls -l /data/telegram-panel.db /data/telegram_panel.db /data/admin_auth.json 2>/dev/null; find /data/sessions -maxdepth 1 -type f | head'
```

当前版本会在启动日志中打印实际使用的数据库、凭据和 Session 路径。若自定义部署把这些路径指向 `/app` 或 `/data/app-current`，一键更新会主动阻止，需先改到挂载卷（通常是 `/data`）再重试。

## 方式二：更新 Docker 镜像（建议定期执行）

在项目目录下执行：

```bash
docker compose pull
docker compose up -d
```

适用场景：

- 更新基础镜像层（运行时/系统依赖/安全补丁）
- `.env` 的 `TP_IMAGE` 改为新 tag 后切换到指定镜像版本

## 常见现象：镜像更新了，页面还是旧版

先检查当前程序实际运行目录：

```bash
docker exec telegram-panel sh -lc 'readlink /proc/1/cwd'
```

如果输出是 `/data/app-current`，说明当前在运行「面板一键更新」落地的版本，而不是镜像内 `/app` 版本。

若使用 `auto` 仍显示旧版本，先查看入口日志和版本文件：

```bash
docker logs --tail 120 telegram-panel | grep telegram-panel-entrypoint
docker exec telegram-panel sh -lc 'cat /app/version.txt 2>/dev/null; printf "\n-- current --\n"; cat /data/app-current/version.txt 2>/dev/null || true'
```

镜像有版本号而 `app-current/version.txt` 不存在时，重启容器应归档旧目录并使用 `/app`；部署脚本会通过 `/api/panel/auth/me` 校验这一结果。

### 切回“手动镜像更新”模式（推荐）

```bash
cd /home/docker/Telegram-Panel

docker compose down
mv docker-data/app-current docker-data/app-current.bak-$(date +%s)

docker compose pull
docker compose up -d --force-recreate
```

再次确认：

```bash
docker exec telegram-panel sh -lc 'readlink /proc/1/cwd'
```

应输出 `/app`。

## 远程镜像 与 本地构建：如何切换

### A. 远程镜像 -> 本地构建镜像

1. 把 `.env` 里的镜像改为本地标签（示例）：

```bash
TP_IMAGE=telegram-panel:local
```

2. 在项目根目录构建本地镜像：

```bash
docker build -t telegram-panel:local .
```

3. 以本地镜像重建容器（避免拉取远端）：

```bash
docker compose up -d --pull never --force-recreate
```

### B. 本地构建镜像 -> 远程镜像（latest/dev-latest/tag）

1. 把 `.env` 里的 `TP_IMAGE` 改回 GHCR 镜像，例如：

```bash
TP_IMAGE=ghcr.io/moeacgx/telegram-panel:dev-latest
```

2. 拉取并重建：

```bash
docker compose pull
docker compose up -d --force-recreate
```

### C. 校验当前容器到底跑的是哪个镜像

```bash
docker inspect telegram-panel --format '{{.Config.Image}}'
docker exec telegram-panel sh -lc 'readlink /proc/1/cwd'
```

## 从源码部署的用户（可选）

如果你不是用 GHCR 远程镜像，而是本地构建镜像部署，可使用：

```bash
git pull --rebase
docker compose up -d --build
```

## 更新出错：`git pull` 提示本地修改会被覆盖

典型报错：

```
error: Your local changes to the following files would be overwritten by merge:
        docker-compose.yml
Please commit your changes or stash them before you merge.
Aborting
```

原因：你本地改过 `docker-compose.yml`，导致更新时 Git 不允许直接覆盖（仅源码更新路径会遇到）。

推荐做法：尽量不要直接改 `docker-compose.yml`：

- Webhook 等部署差异：用 `.env`（参考 `.env.example`）
- 功能开关/参数：用面板「系统设置」保存到 `./docker-data/appsettings.local.json`（见 [配置与数据目录](../reference/configuration.md)）

处理方式（二选一）：

1) 放弃本地修改（最快、推荐）

```bash
git restore docker-compose.yml
git pull --rebase
docker compose up -d
```

2) 保留本地修改（自己承担后续合并成本）

```bash
git stash push -m "local docker-compose" -- docker-compose.yml
git pull --rebase
git stash pop
docker compose up -d
```

如果 `git stash pop` 出现冲突，按提示手动合并 `docker-compose.yml` 后再继续。

## 页面空白但入口返回 200

适用于 v1.31.87 故障排查及 v1.31.88 修复验收：先在浏览器开发者工具的网络面板检查入口实际引用的
`/ui/assets/` JS/CSS。若全部 404，而 `/api/panel/auth/me` 正常，不能判为数据丢失，
也不要删除数据库或管理员凭据。v1.31.87 存在 SPA 静态服务与路由顺序冲突，
需要包含修复的应用版本；清浏览器缓存不能修复服务端持续返回的 404。

包含修复的源码提供以下只读检查，要求容器运行且仓库工作目录内存在对应脚本：

```bash
timeout 60s docker exec -i telegram-panel python3 - http://127.0.0.1:5000 < tools/check-spa-assets.py
```

成功判据：入口正常、所有引用 JS/CSS 的 GET/HEAD 为 200、MIME 正确、缺失资源为 404；
随后浏览器应显示登录页，正常登录后能看到仪表盘。检查失败时保留版本、镜像和资源路径，
核对发布目录及中间件顺序。回滚只切换已验收应用镜像，保留 `docker-data` 与凭据；
不要回滚到同样存在此故障的版本。认证回滚风险见
[后台认证安全](../developer/admin-auth-security.md)。

## 旧 WARP 记录无法勾选删除

旧版容器 WARP 会显示为“旧出口待迁移”，不再支持连接、编辑或运行维护；如果账号已经切换到轻量 WARP，
可在代理列表直接勾选旧记录并批量删除。仍被账号或全局代理引用的旧记录会保留，并显示后端返回的占用原因；
先切换这些引用，再重试删除。不要通过删除数据库或手动删除 WARP 文件清理记录。

## Release 更新内容

GitHub Release 会自动生成完整变更记录，并在 Release 正文保留“本次版本主要更新”“部署与更新”“应用内更新资产”等固定段落。面板左上角版本弹窗会读取最新 Release Notes 并展示；如果页面没有显示更新内容，先点击“立即检查”，再打开对应 GitHub Release 页面确认正文是否为空。

Release 标题只显示版本号，正文沿用 v1.31.90 的分类与 emoji 格式。成功判据是 Release 页面有实际更新内容、部署说明及资产列表，面板版本弹窗能看到“Release Notes”。

包含围栏修复的生成流程会保留更新说明代码示例里的重复行、缩进和空行。例如展示 Markdown 写法时，四反引号包围的三反引号示例应完整显示。若示例缺行，先核对 GitHub Release 原文，并将版本号及缺失内容交维护者检查；维护者应使用修复后的生成器从原摘要重新生成、逐字核对，必要时恢复修订前的正文备份，无需重新安装面板或修改运行数据。

统一生成流程合入后的版本由 `tools/release_notes.py` 生成正文，也支持读取发布合并提交中的更新摘要。如果内容缺失或格式不同，维护者应核对 Release 工作流的 `Generate Chinese release notes`、`Verify published release notes` 步骤与 `release-notes` 构建产物，并确认发布后是否另行编辑过正文。当前工作流不使用 `generate_release_notes: true` 或 `.github/release.yml` 生成正文。

历史发布页可按[开发发布流程](../developer/release-process.md)单独整理；v1.31.90 的现有正文保持不变。修订说明前需保存原始标题与正文，失败时恢复该备份即可，不移动 tag、不替换安装包，也不影响运行时数据。

