# 管理接口速查

## Open API v1

适用于 1.31.90 之后包含此功能的开发版。管理员在 [API 管理中创建令牌](../getting-started/faq.md)，外部调用统一使用
`Authorization: Bearer <访问令牌>`。通过 HTTPS 连接实际面板，反向代理需转发 `/api/v1/`、`/mcp` 和授权头。
后台 Cookie 接口沿用 `/api/panel`，旧模块继续使用各自的 `X-API-Key`。

### 查询可用操作

包含接入页改版的开发版（基于 v1.31.91）在管理员接口 `GET /api/panel/access-tokens` 的响应中增加
`operations` 数组，供 **API 管理 → 工具目录** 使用。此接口要求后台登录，响应使用 `Cache-Control: no-store`。
每项包含 `name`、`method`、`path`、`scope`、`description` 和 `inputSchema`。参数类型及说明来自
`inputSchema.properties`，必填字段见 `inputSchema.required`。路径相对 `/api/v1`，空权限名表示持有有效令牌即可调用。
若返回 403，检查后台认证和登录状态。前后端需配套升级或回滚。

管理员通过 `POST /api/panel/access-tokens` 创建令牌，提交 `name`、`accountIds` 和 `scopes`。
至少选择一个账号，`scopes` 必须包含 `accounts:read`。后续新增账号和权限需要重新授权。
基于 v1.32.2 的三用途弹窗沿用原有创建和编辑接口，令牌用途只在前端选择。

- **完整管理权限** 提交当前全部可选账号 ID、全部常规权限、`panel:admin` 和 `panelAdmin=true`，排除消息助手权限。
- **自定义常规权限** 提交选定的账号和常规权限。全选常规权限包含机器人和字典。选中全部账号后可单独启用面板业务管理，同时提交管理权限码和布尔标记。
- **消息助手（白名单值守）** 提交监听权限、对应的 `messageTargets` 和兼容的附加权限，`panelAdmin=false`。仅读取时省略发送权限，另外两种方式分别追加 `messages:target:send` 或 `messages:reply`。仅受限自动回复提交 `replyPolicy`。

自 v1.32.1 起，创建时可附加 `expiresAtUtc`，例如 `"2030-01-01T00:00:00Z"`。指定时必须为未来的 UTC 时间，省略或 `null` 表示长期有效。
概览内每枚令牌返回 `revision`、`expiresAtUtc` 和 `revocationReason`。`lastBindingChange` 为最近一次自动移除部分账号的原因，未发生时为空。先看 `revokedAtUtc` 判断是否撤销，再比较到期时间。旧撤销记录可能缺少原因。

管理员通过 `POST /api/panel/access-tokens/{id}/edit` 提交概览中的 `revision` 和完整的创建参数，携带登录 Cookie 和 `X-TelegramPanel-CSRF`。
省略 `expiresAtUtc` 保留原期限，显式传 `null` 恢复长期有效。账号、操作权限、管理权限、消息目标及回复策略按本次表单整体替换。
成功返回 `{"success":true}`，原密钥继续生效。已过期令牌可续期，已撤销令牌须重新创建。
无效权限或日期返回 400，令牌不存在或已撤销返回 404，编辑冲突或原账号身份变化返回 409。刷新概览后核对授权再保存。
到期后 HTTP 和 MCP 均返回 401。授权版本变化后重查旧写回执会返回 409 `authorization_changed`，请在面板核对原操作的结果。

`GET /api/v1/context`、MCP 的 `telegram_context` 和 `telegrampanel context` 返回同一份授权摘要。
支持账号昵称的开发版在 `account_ids`、`scopes`、`tools` 和 `operations` 之外增加 `accounts`，
例如 `[{"id":128,"nickname":"运营助手"}]`。具备 `accounts:read` 时按 `account_ids` 的顺序返回授权账号。
昵称为空时显示 `@用户名`，缺少用户名时显示「未命名账号」。操作账号时使用 `id`。

操作目录列出方法、相对路径、所需权限与输入参数，`GET /api/v1/openapi.json` 返回按当前权限过滤的 OpenAPI 3.1 定义。
MCP 客户端向 `/mcp` 发送 JSON-RPC 2.0 请求，先初始化，再调用 `tools/list` 或 `tools/call`。
每次请求都需带令牌。[安装命令行工具](../getting-started/faq.md) 后，`telegrampanel` 从相同目录获取命令。
使用 `TGPANEL_URL` 指定面板根地址，`TGPANEL_TOKEN` 指定访问令牌。下表路径省略 `/api/v1`。

| HTTP | MCP | 命令行示例 |
| --- | --- | --- |
| GET /context | telegram_context | `telegrampanel context` |
| GET /accounts | telegram_accounts | `telegrampanel accounts --json` |
| GET /accounts/{account} | telegram_me | `telegrampanel me --account 128` |
| GET /accounts/{account}/chats | telegram_chats | `telegrampanel chats -u --account 128` |
| GET /accounts/{account}/chats/{chat}/messages | telegram_history | `telegrampanel hist @demo_user 10 --account 128` |
| POST /accounts/{account}/messages | telegram_send | `telegrampanel send @demo_user 你好 --account 128` |
| POST /accounts/{account}/channels | telegram_new_channel | `telegrampanel new-channel 周报 --account 128 --at 2030-01-01T09:00:00+08:00` |
| POST /accounts/{account}/groups | telegram_new_group | `telegrampanel new-group 讨论组 --account 128` |
| GET /accounts/{account}/channels | telegram_channels | `telegrampanel channels --account 128 --role creator` |
| GET /accounts/{account}/groups | telegram_groups | `telegrampanel groups --account 128` |
| POST /channels/{channel}/messages | telegram_channel_post | `telegrampanel channel-post --account 128 --channel 35 --text 今日更新` |
| POST /groups/{group}/messages | telegram_group_send | `telegrampanel group-send --account 128 --group 36 --text 大家好` |

`account` 填面板账号的整数 `id`。`display_number` 是可复用的显示编号。`chat` 填明确的个人用户名或当前账号已有私聊会话的用户 ID 字符串。
会话列表支持 `query`、`unread_only` 和 `limit`，历史消息支持 `limit`，范围均为 1 至 100。
私聊文本长度为 1 至 4096 个字符，可传正整数 `reply_to` 回复指定消息。历史中的媒体以类型表示。

### 指定会话的消息助手

适用于基于 v1.31.91 的消息助手开发版。先确认账号已登录并同步群组。已有令牌继续使用原权限。
`GET /context?compact=true` 和 `telegram_context` 的 `compact=true` 只返回 `accounts`、`account_ids` 和 `scopes`。
完整摘要另含 `tools`、`operations` 和 `message_targets`。每个目标含面板账号 `account` 和群组主键 `group` 或私聊用户 `user_id`。
Telegram 用户 ID 用十进制字符串传输。每个群和私聊分别绑定到执行账号，后来加入的会话需另行授权。

管理员登录后通过带防伪凭据的 `POST /api/panel/access-tokens` 创建令牌。以下示例允许账号 128 查询群 36，并按规则回复该群来信。

```json
{
  "name": "售后群助手",
  "accountIds": [128],
  "scopes": ["accounts:read", "groups:messages:read", "messages:reply"],
  "messageTargets": [{"accountId":128,"groupId":36}],
  "replyPolicy": {
    "maxLength": 500, "minIntervalSeconds": 60, "maxPerHour": 20,
    "humanPauseMinutes": 30, "mentionsOnly": true, "paused": false
  }
}
```

- `groups:messages:read` 需要至少一个授权群。只读群资料的 `groups:read` 单独控制群资料接口。
- `messages:direct:read` 需要至少一个私聊目标，例如 `{"accountId":128,"userId":"12345"}`。限已有普通用户私聊，与 `messages:read`、`chats:read` 互斥。
- 每个目标都需要对应读取权限。按需额外授予 `messages:target:send` 或 `messages:reply`，两者互斥。
- 消息助手权限与 `panel:admin`、`messages:send`、`groups:send`、`channels:post` 互斥。账号至少需要 `accounts:read`。

下表路径相对 `/api/v1/accounts/{account}`。HTTP 的路径参数放在 URL 中，MCP 将它们和其他参数一起放入 `arguments`。

| 方法和路径 | MCP 工具 | 用途 |
| --- | --- | --- |
| GET /group-mentions | `telegram_group_mentions` | 按时间倒序汇总未读提及和回复，可用 `group` 限定一个群 |
| GET /groups/{group}/messages/{message_id}/context | `telegram_group_message_context` | 群消息原文与前后文 |
| GET /groups/{group}/messages/search | `telegram_group_messages_search` | 单群搜索 |
| GET /direct/{user_id}/messages/{message_id}/context | `telegram_direct_message_context` | 私聊原文与前后文 |
| GET /direct/{user_id}/messages/search | `telegram_direct_messages_search` | 单个私聊搜索 |
| GET /groups/{group}/messages/wait-new | `telegram_messages_wait_new` | 按进度读取群内新来信 |
| GET /direct/{user_id}/messages/wait-new | `telegram_direct_messages_wait_new` | 按进度读取私聊新来信 |
| POST /messages/preview | `telegram_message_preview` | 检查指定目标与草稿 |
| POST /messages/send-target | `telegram_message_send_target` | 指定目标发送 |
| POST /messages/reply-preview | `telegram_reply_preview` | 受限回复试运行 |
| POST /messages/reply | `telegram_guarded_reply` | 正式回复来信 |

#### 查询、翻页与断线补读

未读提醒和搜索可传 `since`、`until`、`limit`（默认 50，1 至 100）、`cursor`。搜索还支持 `query` 和 `sender_id`。
时间须带时区，起点包含、终点排除，例如 `2026-10-01T09:00:00+08:00`。URL 中的加号编码为 `%2B`。
上下文的 `around` 为前后各取几条，默认 5，范围 0 至 20。结果按时间正序排列，`target_message_id` 标出原文，0 条前后文时只返回原文。
原文已删除或无法核实时返回 `message_not_found`。读取保留 Telegram 未读状态。

`messages` 中每条消息含账号、目标、`message_id`、UTC 时间 `date`、`text`、`outgoing`、`sender_user_id`、`sender_name`、
`reply_to_message_id`、`media_type` 和 `reason`。群消息另有 `group_name`。同一条提醒只出现一次，回复自己的消息优先标记为 `reply`，提及为 `mention`。
多个群部分失败时，`partial=true` 且 `errors` 逐群列出原因。处理成功的结果后用 `next_cursor` 续查，失败群保留进度。
查询翻页需沿用原条件，`next_cursor=null` 表示结束。单群失败或全部失败返回错误。

增量查询需要 `subscription`（1 至 128 个字符）。首次省略 `since` 从当前末尾开始，指定它则按时间从早到晚补读。
`timeout` 默认 15 秒，范围 0 至 20 秒，0 表示立即返回。`limit` 默认 100，范围 1 至 100。等待超时看 `timed_out`，积压看 `has_more`。
处理完一页后，按令牌、账号、会话和订阅保存 `next_cursor`。即使本页为空，也要保存服务端返回的进度。
下次同时传原 `subscription` 和 `cursor`。处理失败时重用上一游标，按会话和消息 ID 去重。
遇到 `invalid_cursor` 先核对授权和查询条件，换令牌或丢失密钥后从最后确认的时间重新补读。可恢复范围以 Telegram 当前可见历史为准。
若上次见过的进度消息已不可见，`history_gap` 给出 `anchor_message_id` 和这批首条来信 `first_returned_message_id`（无来信时为 null）。
此时应核对该段历史。普通群和私聊的消息编号可以交错，单纯跳号会继续正常读取。

#### 预览、发送与暂停

四个 POST 均提交 `request_id`、`text` 和二选一的 `group` 或 `user_id`。指定发送可选 `reply_to`，受限回复必填原消息 ID。
预览返回账号、目标、引用原文、拟发文本以及 `allowed`、`rule` 和 `message`。预览每次重新计算，发送额度、已答记录和写回执仅由正式操作占用。
正式请求再次检查目标、登录风险、授权和原文。确认登录风险后可传 `confirm_risk=true`。发送成功返回 `message_id`。

只有 `messages:reply` 使用 `replyPolicy`。上例为默认值，依次限制长度（1 至 4096）、同令牌发送间隔（1 至 86400 秒）、
每小时次数（1 至 1000）、人工发言后暂停时间（1 至 1440 分钟）、群内仅回复提及或回复自己的来信、单枚暂停。
私聊要求最新消息来自对方，允许引用该会话中较早的来信。两种发送方式都按引用的原消息防重，包括使用不同令牌的请求。
已有回复返回 `already_replied`，结果待核对返回 `outcome_unknown`。
人工介入时返回 `human_takeover`，等待冷却结束后重新预览。面板只执行外部程序提交的草稿。
达到令牌的回复频率上限时，预览的 `rule` 和正式请求的 `error` 都会给出 `reply_rate_limited`。
等 `retry_after` 指示的秒数后重新预览。确定上次已被拒绝时，使用新的 `request_id` 提交下一次操作。

管理员向 `/api/panel/access-tokens/{id}/reply-pause` 或 `/api/panel/access-tokens/reply-pause` 发送 POST，正文为 `{"paused":true}`，
分别暂停这枚令牌或全局受限回复。传 `false` 恢复对应开关。通过令牌概览的 `replyPaused` 和各令牌 `replyPolicy.paused` 核对，两处都关闭暂停才能正式回复。

新工具的成功响应可查看 OpenAPI 的响应定义或 MCP 的 `outputSchema`。错误看 `error`、`message` 和 `retryable`。
Telegram 限流返回 HTTP 429、`flood_wait`，已知时附 `retry_after` 秒。MCP 在 `structuredContent` 中返回相同字段。
收到 `outcome_unknown` 时保留原参数和请求编号核对回执。回滚前先暂停助手并撤销相关令牌，保留令牌文件、回复台账、回执与数据保护密钥，配套切回服务端、面板和命令行版本。

### 账号和资源管理

`GET /accounts` 支持 `page`、`page_size`（默认 50，最多 200）、`category_id`、`search` 和 `only_waste`。
按账号选择目标后，可用 `GET /accounts/{account}/channels` 或 `GET /accounts/{account}/groups` 获取资源的面板 `id`。
两种列表均支持 `search`、分页和 `role`（`all`、`creator`、`admin`、`member`）。

| 用途 | 路径和参数 |
| --- | --- |
| 分类和分组 | GET `/account-categories`、`/channel-groups`、`/group-categories`，按授权账号过滤 |
| 状态与同步 | POST `/accounts/{account}/refresh-status` 或 `/accounts/{account}/sync` |
| 加群或订阅频道 | POST `/accounts/{account}/join`，`target` 填用户名或 t.me 邀请链接。加入成功后可调用同步接口更新面板列表 |
| 账号资料 | POST `/accounts/{account}/profile`，指定 `nickname`、`username` 或 `bio` |
| 账号本地属性 | 在 `/accounts/{account}` 后追加 `/active`、`/category` 或 `/remark`，分别 POST `is_active`、`category_id` 或 `remark` |
| 频道和群组 | GET `/channels/{channel}` 或 `/groups/{group}`，POST 到同一路径，至少提供 `title`、`about`、`is_public` 之一。仅当 `is_public=true` 时必须同时传 `username` |
| 读取或设置管理员 | 在频道或群组详情路径后追加 `/admins`，GET 查询，POST 设置 |
| 其他管理动作 | 在详情路径后追加 `/export-link`、`/kick`、`/leave` 或 `/disband` 后 POST，依次导出邀请链接、移除成员、退出或解散 |

查询管理员和对频道或群组执行写操作时，须同时指定执行账号 `account`。该账号需要具备相应角色，解散仅限创建者。
修改资料时仅向 Telegram 提交指定的字段。例如只传 `about` 时只修改简介。多字段按标题、简介、公开状态依次生效，
中途失败时先核对已应用的字段。设为私密请传 `is_public=false` 并省略 `username`。

设置管理员时传目标 `username`。频道默认权限为 127，目标为 Bot 时默认 95，超级群默认 121。超级群禁止频道发帖和编辑权限位 2、4，
权限位 1024 仅适用于启用话题的超级群。普通群请省略 `rights` 和 `admin_title`，踢出成员时只支持 `permanent_ban=false`。
授权后返回的 `rights` 和 `admin_title` 取自 Telegram 回读结果。普通群或无法核实权限时两个字段均为 `null`。

频道发帖和群组发消息分别需要 `channels:post` 和 `groups:send`。登录时长不足时，部分敏感操作会返回
`account_risk_confirm_required`。核对后，可对支持 `confirm_risk` 的操作使用新请求编号和 `confirm_risk=true` 提交。

### 频道分组、群组分类和账号分类

适用于包含面板操作目录的开发版（基于 v1.31.91）。下表三类资源均支持 POST 到集合路径创建、POST 到 `/{id}` 修改、POST 到 `/{id}/delete` 删除。工具名加后缀 `_create`、`_update`、`_delete`，例如 `telegram_channel_group_create`。添加或编辑需要 `:write`，删除需要 `:delete`。

| 集合路径 | MCP 工具名前缀 | 权限前缀 |
| --- | --- | --- |
| `/channel-groups` | `telegram_channel_group` | `channel_groups` |
| `/account-categories` | `telegram_account_category` | `account_categories` |
| `/group-categories` | `telegram_group_category` | `group_categories` |

创建时必传 `name`（1 至 100 个字符），可选 `description`（最多 500 个字符）。账号分类还可指定 `color` 和 `exclude_from_operations`。修改时只提交需要变更的字段。删除后资源归入未分类。持有管理权限时可以查到空分类，分类内存在未授权资源时禁止整体修改或删除。

| MCP 工具 | POST 路径 | 分类参数 | 权限 |
| --- | --- | --- | --- |
| `telegram_channel_set_group` | `/channels/{channel}/group` | `channel_group_id` | `channels:group` |
| `telegram_channels_set_group` | `/channels/batch/group` | `channel_group_id` | `channels:group` |
| `telegram_group_set_category` | `/groups/{group}/category` | `category_id` | `groups:category` |
| `telegram_groups_set_category` | `/groups/batch/category` | `category_id` | `groups:category` |
| `telegram_account_set_category` | `/accounts/{account}/category` | `category_id` | `accounts:category` |
| `telegram_accounts_set_category` | `/accounts/batch/category` | `category_id` | `accounts:batch_category` |

分类参数传 0 解除关联。批量接口另传 `ids`，值为 1 至 500 个面板 ID 组成的数组。例如 `{"ids":[35,36],"channel_group_id":8,"request_id":"move-01"}`。任一 ID 不可用时整批取消。

### 面板业务操作

管理令牌在后台创建，要求 `panelAdmin=true`、`scopes` 包含 `panel:admin` 和 `accounts:read`，并显式选择当前全部账号。授权覆盖账号、频道、群组、机器人、Bot 频道和字典，包括账号删除和频道转让。面板新建账号后返回 `403 panel_accounts_changed`，需重新授权。后台身份管理、访问令牌签发、系统验证码消息、云邮箱令牌生成和账号会话导出留在面板内。

代理、设备、系统设置、备份、模块、面板重启和任务管理只在后台操作。升级后旧令牌中对应的权限从可用目录移除。账号登录和导入沿用面板的全局代理与默认设备配置，需先在后台启用全局代理。

1. `GET /panel/actions?search=频道分组` 或 `telegram_panel_actions` 传 `search` 搜索。传 `action` 可查看该项的 `route`、`query`、`body` 和 `form`。管理员概览提供完整的 `panelActions` 数组。
2. `GET /panel/query` 或 `telegram_panel_query` 用于目录标记的查询。HTTP 查询字符串中的 `route` 和 `query` 分别传 URL 编码的 JSON 对象。MCP 直接传对象。
3. `POST /panel/execute` 或 `telegram_panel_execute` 用于写入和邀请链接导出。`action` 填含方法和花括号的完整模板，路径值单独放入 `route`。`body` 沿用面板字段名。响应的 `status` 是原面板状态码，`data` 包含业务结果，批量操作还应核对各项成功状态。

例如要创建“周报”频道分组，给 `telegram_panel_execute` 传以下参数，HTTP POST 使用相同正文。

```json
{"action":"POST /channel-groups","body":{"name":"周报"},"request_id":"weekly-group-01"}
```

目录中的 `body_required` 表示需要提交请求体。编辑账号时省略备注或两步验证密码将保留原值。

需要表单时，普通字段放 `body`，上传文件按字段名传数组，如 `{"files":{"photo":[{"name":"cover.jpg","base64":"..."}]}}`。管理令牌 JSON 请求上限为 16 MiB，含 Base64 和协议正文。普通令牌上限 256 KiB。扫码登录返回的链接只在首次响应中提供，使用登录编号查询进度。

### 统计、机器人和字典

`GET /dashboard` 汇总授权账号的状态和资源数量。以下业务权限适用于整个面板，可逐项勾选，也包含在权限全选范围内。

- `GET /bots` 查看机器人，POST `/bots/{id}/active` 和 `/bots/{id}/profile` 管理启停、名称和用户名。
- `GET /dictionaries`、`/dictionaries/{id}` 查看字典及内容。POST `/dictionaries/text` 创建或完整替换文本字典，`values` 每行一项。POST `/dictionaries/{id}/enabled`、`/reset-queue` 和 `/delete` 对应启停、重置队列和删除，后两者同样使用字典 ID 前缀。删除需单独授权。

账号会话、登录验证码、机器人令牌和代理密码由面板保管。已安装模块提供的自定义接口仍使用模块声明的调用方式。

### 写入、重试和定时创建

GET 的非路径参数放在查询字符串。POST 使用 JSON 请求体，路径参数仅出现在路径中。
MCP 在 `arguments` 中一并传入路径参数与正文参数。每个写操作必填 `request_id`，使用 1 至 128 个英文字母、数字或 `_.:-`。
CLI 会自动生成 UUID，也可以用 `--request-id` 指定。示例中的接收人、账号、时间和请求编号需按实际情况替换。

```bash
curl -sS "$TGPANEL_URL/api/v1/accounts" -H "Authorization: Bearer $TGPANEL_TOKEN"

curl -sS "$TGPANEL_URL/api/v1/accounts/128/messages" \
  -H "Authorization: Bearer $TGPANEL_TOKEN" -H 'Content-Type: application/json' \
  -d '{"chat":"@demo_user","text":"你好","request_id":"welcome-01"}'

curl -sS "$TGPANEL_URL/api/v1/accounts/128/channels" \
  -H "Authorization: Bearer $TGPANEL_TOKEN" -H 'Content-Type: application/json' \
  -d '{"title":"每周动态","at":"2030-01-01T09:00:00+08:00","request_id":"weekly-01"}'
```

同一枚令牌可跨入口重试。例如在 MCP 中重试上面的发送请求，沿用原参数和请求编号。

```json
{
  "jsonrpc": "2.0",
  "id": 2,
  "method": "tools/call",
  "params": {
    "name": "telegram_send",
    "arguments": {"account": 128, "chat": "@demo_user", "text": "你好", "request_id": "welcome-01"}
  }
}
```

私信成功返回 `message_id`。创建单个私密频道或群组返回 HTTP 202 和字符串 `task_id`。
`at` 是带时区的未来时间，省略时立即入队，执行时间取决于任务轮询和并发额度。可选 `about` 设置简介。
创建需要面板批量任务执行器开启，账号有效、可参与操作且通过登录时长检查。
HTTP 202 表示已受理。凭 `task_id` 到面板任务中心查看执行结果或取消待执行的创建操作。

返回 400 时检查参数和时区，401 检查令牌，403 核对账号范围和操作权限，404 检查资源归属。
自 v1.32.1 起，账号被删除、缺少 Telegram 用户 ID 或身份变化时，面板自动移除对应账号、消息目标和已无目标的消息权限，推进 `revision`，并取消该令牌下对应账号待执行的创建任务。原密钥可继续访问其余账号，调用被移除的账号返回 403。全部绑定失效或旧令牌没有身份记录时才自动撤销整枚令牌，返回 401。通过 `GET /api/v1/context` 或 `telegram_context` 核对最新范围。
遇到 409 查看 `error`。`request_id_conflict` 表示编号对应的参数有变化，`outcome_unknown` 表示仍在执行或上次中断，请先核对结果。
编号和结果保留至少 7 天，期间相同请求会返回原结果。网络中断后用原编号和参数重试，避免重复发送。MCP 工具失败时 `isError=true`。
已记录的业务错误也会复用原结果。修改参数或确认风控提示后，用新编号提交新请求。

回滚前先在任务中心核对执行中任务并撤销令牌，保留数据目录再切回旧版前后端。旧版无法执行 `open_api_create` 类型的任务。
已发送消息和已建资源会保留在 Telegram。

## SPA 页面和资源（v1.31.88 起）

部署必须同时包含 SPA 入口和对应资源。匿名及首次改密会话均可读取已有
`/ui/assets/*` JS/CSS：GET/HEAD 返回 200、正确资源 MIME，缓存为
`public, max-age=31536000, immutable`。`/ui/dashboard`、`/ui/admin/password`
等页面入口返回 HTML 并禁止缓存。匿名请求缺失资源返回禁止缓存的 404，不能用 HTML
兜底冒充资源成功。首次改密会话的缺失资源 HEAD 仍遵循原安全限制。
业务接口继续要求认证及完成首次改密。验收、失败排查及回滚见
[后台认证安全](../developer/admin-auth-security.md)。

当前开发版按 `Accept-Encoding` 为 `/ui/assets/` 下的 JS 和 CSS 协商 Brotli 或 gzip。
资源命中时可核对 `Content-Encoding`、`Vary: Accept-Encoding` 和文件指纹。HTML 入口和管理接口各自遵循原有的缓存与认证规则。

## 后台认证加固（v1.31.87 起）

`GET /api/panel/auth/csrf` 返回 `{ "token": "..." }` 并设置防伪 Cookie，响应禁止缓存。
客户端必须保留 Cookie，在 `POST /api/panel/auth/login`、`POST /api/panel/settings/password`、
`POST /api/panel/settings/username` 携带 `X-TelegramPanel-CSRF` 请求头。
登录成功或用户名变化后必须重新获取当前身份令牌，不要自动重放失败的写请求。
服务端 `/login` 表单内置隐藏防伪字段，不接受缺失或错误令牌的提交。

- `400 INVALID_CSRF_TOKEN`：刷新页面或重新读取令牌后，由用户重新提交。
- `429 LOGIN_RATE_LIMITED`：按 `Retry-After` 秒数等待，表单与 JSON 两入口共享额度。
- `403 PASSWORD_CHANGE_REQUIRED`：先访问 `/ui/admin/password` 修改初始密码。

首次设置期间后台业务 API、后台模块和旧 Blazor 通道被拦截；健康检查和独立鉴权的外部 API/Webhook 保留各自合同。
仅改用户名仍保持必须改密，改密码会撤销其他会话。新密码至少 12 位且与旧密码不同。
此合同面向后台 Cookie 登录，外部 API Key 不通过上述后台登录入口。

Vue 后台使用 `/api/panel` 下的管理接口。开启后台登录时，除登录等少数端点外都需要
管理员 Cookie；这些接口不是面向公网的稳定开放 API。完整行为以
`PanelAdminApiEndpoints.cs` 和各功能 Endpoint 文件为准。

## 模块仓库与批量版本清理

从包含外置改动的宿主 1.31.77 起，`POST /api/kick` 由公开的 `demo.kick-api` 模块提供，
未安装并启用时没有该端点。仍使用 `X-API-Key` 和原 `ExternalApi:Apis` 中 `Type=kick` 配置；
`ExternalApi:Enabled=false` 时返回 404。成功提交返回 202，执行由后台任务完成。
管理页面为 `/ext/demo.kick-api/kick`，模块管理 API 保持 `/api/panel/extensions/kick-api`。
迁移、权限、测试与回滚见[在线模块仓库维护](../developer/module-repositories.md)。

适用：包含在线仓库功能的版本；所有接口沿用管理员鉴权。前置条件、目录合同、故障排查和回滚见
[在线模块仓库维护](../developer/module-repositories.md)。

- `GET /api/panel/module-repositories`：仓库列表，只返回 `hasToken`，不返回令牌。
- 页面上的官方仓库、Fork 和维护说明入口为外部链接，不调用仓库写入接口；Fork 完成后仍须手动添加仓库配置。
- `POST /api/panel/module-repositories`：新增；请求 `name/kind/location/ref/token/clearToken`。
  `kind` 为 `github`（`location=owner/repo`）或 `https`（完整 index.json 地址）；`ref` 默认 `main`。
- `PUT /api/panel/module-repositories/{id}`：更新；令牌留空保留，`clearToken=true` 清除，改变目标清除旧令牌。
- `DELETE /api/panel/module-repositories/{id}`：删除来源和令牌，不卸载已安装模块。
- `GET /api/panel/module-repositories/{id}/index`：连接并校验目录，返回 `schemaVersion/modules`。
- `POST /api/panel/module-repositories/{id}/install`：请求 `moduleId/version/sha256/activateAndEnable/autoRestart`；
  服务器重新取目录并下载校验，返回 `success/message/moduleId/version`。安装成功但启用失败会明确写入 `message`。
- `GET /api/panel/modules/prune-preview`：返回 `[{id,versions,keptVersions}]`。
- `POST /api/panel/modules/prune-all`：请求 `{autoRestart}`；返回 `success/removedVersions/results`，
  `results` 每项含 `id/version/success/message`。部分失败用 `success=false` 表示，HTTP 200 不代表全部成功。

清理永久删除旧包及旧安装目录，保护当前/最后可用/运行版本。成功判据是逐项结果和刷新后的版本清单；
空清理不重启，部分成功最多一次重启。仓库验证失败返回不含凭据的错误信息。

## Telegram 头像（基于 v1.31.91 的开发版）

`GET /api/panel/avatars/{kind}/{id}` 使用面板管理接口的认证规则。`id` 为面板本地正整数主键。

| kind | id 所属资源 |
| --- | --- |
| `account` | 账号 |
| `channel` | 频道 |
| `group` | 基础群或超级群 |
| `bot` | 机器人 |
| `bot-channel` | Bot 管理的聊天 |

频道、群组和 Bot 频道可以带 `userId` 查询管理员小图。先通过对应的 `admins` 接口获取名单，
再传名单中的 Telegram 用户 ID。名单的服务端有效期为 15 分钟，重新查询名单后按新版本读取管理员头像。
`v` 仅用于前端更新图片地址。频道、群组和 Bot 频道的首个可用来源取不到图片时，服务端会继续尝试其他有效绑定。

成功返回 `200 image/jpeg`，包含 `Cache-Control: private, no-cache` 和按图片内容生成的 `ETag`。
当前开发版接受 `If-None-Match`，身份、来源和图片版本核对通过后可返回无正文的 `304`。无头像、缺少可用来源或
暂时无法下载且没有旧图时返回 `204`，调用方显示名称首字。非正数 ID 返回 `404`。
排查时先核对资源类型、主键和访问权限。回滚时配套恢复旧前端和服务端。

账号导入响应的 `results[].accountId` 表示成功关联到的本地账号，未匹配时为空。
`GET /api/panel/accounts/{id}/groups` 的每个群组增加 `telegramId`，供任务模块将群组映射到本地 `id`。

## 登录与账号

当前开发版的 `GET /api/panel/accounts/login/options` 用于扫码登录的两步验证下拉框。按本地 ID 降序
返回全部已存账号的 `id`、`displayNumber`、`displayPhone`、`nickname` 和 `username`，包含已停用和
排除出业务操作的账号。用户选中后使用账号详情接口读取对应凭据。列表仅限面板登录态访问。

`POST /api/panel/accounts/chat-membership/risk-check` 按 `accountIds` 去重后的顺序返回风险和可用账号。
旧记录没有登录时间时，用导入时间估算，再回退到最后同步时间。`GET /downloads/accounts.zip?ids=1,2`
使用面板本地账号 ID，只读取所选账号。省略 `ids` 保留原有的全部导出语义。

- `POST /api/panel/auth/login`：后台登录
- `GET /api/panel/auth/me`：当前后台登录状态
- `POST /api/panel/settings/username`：修改后台用户名
- `GET /api/panel/accounts`：账号列表
- `POST /api/panel/accounts/two-factor/password/reset`：申请重置或到期后手动完成重置，请求体为 `{ "accountIds": [12] }`。批量结果按账号区分等待重置、可设置新密码和申请失败。
- `POST /api/panel/accounts/two-factor/password`：设置或修改二级密码。成功后清除对应账号的重置提醒，与 `saveNewPasswordToDb` 的取值无关。
- `GET /api/panel/accounts/{id}`：账号详情
- `POST /api/panel/accounts/import/zip`：导入 Telethon 或 TData 压缩包
- `POST /api/panel/accounts/import/session-files`：导入 Session 文件
- `POST /api/panel/accounts/import/string-session`：导入 StringSession
- `POST /api/panel/accounts/login/start`：开始手机号登录
- `POST /api/panel/accounts/login/qr/start`：开始二维码登录
- `POST /api/panel/accounts/login/code`：提交手机号验证码
- `POST /api/panel/accounts/login/password`：提交 2FA 密码
- `DELETE /api/panel/accounts/{id}`：删除账号
- `POST /api/panel/accounts/{id}/telegram-status`：刷新单个账号 Telegram 状态
- `POST /api/panel/accounts/telegram-status`：批量刷新账号 Telegram 状态
- `POST /api/panel/accounts/cleanup-waste`：复查并清理 Telegram 已确认封禁或注销的账号
- `POST /api/panel/accounts/batch/category`：由账号列表页发起的批量修改账号分类操作；`categoryId=null` 表示改为未分类，只影响请求里的 `accountIds`，不会覆盖分类的全部成员。自 v1.31.78 起，账号分类页只维护分类并显示账号数量，不再提供此操作入口；接口、鉴权和数据合同保持不变。
- `POST /api/panel/accounts/batch/recovery-email`：批量换绑 2FA 找回邮箱，可选同时换绑登录邮箱。单个账号可能等待 Telegram 发信和 Cloud Mail 收码；前端会按账号逐个调用该接口并聚合结果，外部自动化调用大量账号时也应拆成单账号或小批次请求，避免长连接被浏览器、Nginx 或网关超时中断。
- `GET /api/panel/accounts/{id}/login-email`：查询 Telegram 当前登录邮箱状态，结合本地已确认记录返回邮箱展示与核验结果，字段和失败语义见下文。
- `POST /api/panel/accounts/{id}/login-email`：请求 `{email}`，向目标地址发送验证码；发送成功仅保存待确认地址，不改写已确认的当前邮箱。
- `POST /api/panel/accounts/{id}/login-email/confirm`：请求 `{code}`；Telegram 确认成功后保存完整邮箱与官方掩码，结束待确认状态。
- `GET /api/panel/accounts/{id}/devices`：读取账号在线设备；返回的 `hash` 始终是十进制字符串，避免 JavaScript 处理 Telegram 64 位授权哈希时丢失精度。
- `POST /api/panel/accounts/{id}/devices/{hash}/kick`：踢出指定非当前设备；`hash` 使用上述字符串原样放入 URL。
- `POST /api/panel/accounts/{id}/devices/kick-all`：踢出所有其他设备并保留当前授权。

### 二级密码重置状态

当前开发版的 `GET /api/panel/accounts` 在每条账号记录中返回 `twoFactorResetUntilUtc`（可空的 ISO 8601 UTC 时间）和 `twoFactorResetReady`（布尔值）。
截止时间存在时，客户端按本地时间显示倒计时或提示手动完成重置。仅当 `twoFactorResetReady=true` 时显示可设置新密码。重新申请的冷却时间仅出现在失败消息中。升级前的账号默认截止时间为空、可设置标记为假。

### 图片上传格式限制

自 v1.31.79 起，任务头像 `POST /api/panel/tasks/assets/avatar` 和图片字典上传使用
宿主图片处理器时按文件内容拒绝 TIFF/BigTIFF，改名为 `.jpg` 或声明 `image/jpeg` 也不会放行。
接口返回 HTTP 400、`success=false` 与中文转换提示，不持久化该图片文件。
管理员鉴权和原 multipart 字段不变；JPEG、PNG、WebP 继续转换为 JPEG 保存，并保留原方向纠正。
其他头像和 Telegram 图片预览调用同一处理器，其已有错误响应结构不变。

成功判据为 TIFF 返回明确错误、PNG 等正常图片仍可保存；失败时核对真实编码和部署版本，
不要通过修改文件扩展名重试。无需迁移；回滚应用会恢复 TIFF 解码，同时重新暴露对应风险。
这是格式级缓解，不表示依赖的全部安全风险已解决。

### 手机号登录的人机验证失败

适用于 v1.31.79 及后续版本，前置条件是管理员鉴权、有效 Telegram API 配置及显式登录代理选择。
`POST /api/panel/accounts/login/start` 收到 Telegram 的 `RECAPTCHA_CHECK_*` 时，沿用登录失败合同：
HTTP `400`，`success=false`、`nextStep=null`、`account=null`，`message` 返回中文人机验证说明。
客户端不得把此响应当作验证码已发送或可继续输入验证码，也不得自动循环重发。

响应与登录相关宿主日志不包含原始挑战串；临时客户端和登录代理资源继续走既有失败清理流程。
接口没有新增挑战提交字段或自动解题能力。用户需在官方 Telegram 客户端中按提示正常完成验证；
最终登录是否放行由 Telegram 决定。验收和问题排查见[常见问题](../getting-started/faq.md)。
此改动不改变 DTO、数据库或配置；回滚应用仅恢复旧错误提示与日志行为。

<a id="change-phone"></a>

### 单账号手动更换手机号

适用于包含此功能的开发版。四个接口均需面板管理员登录、账号 Session 有效，路径中的 `{id}` 为账号内部 ID。
新会话登录后 24 小时内可能收到 `FRESH_CHANGE_PHONE_FORBIDDEN`。请求使用 JSON。

| POST 路径 | 请求体 | 成功响应 |
| --- | --- | --- |
| `/api/panel/accounts/{id}/change-phone/send-code` | `{"phone":"+86 13800138000"}` | 目标号码、收码方式及重发等待时间，见下例 |
| `/api/panel/accounts/{id}/change-phone/resend` | `{}` | 使用本次目标号码重发，返回新的渠道和倒计时 |
| `/api/panel/accounts/{id}/change-phone/confirm` | `{"code":"01234"}` | `{"success":true,"changed":true,"phone":"8613800138000","displayPhone":"+86 13800138000","message":"手机号已更换"}`（主要字段） |
| `/api/panel/accounts/{id}/change-phone/cancel` | `{}` | `{"success":true,"message":"已取消换号验证"}`，重复取消也成功 |

发码和重发的待确认响应示例

```json
{
  "success": true,
  "changed": false,
  "phone": "8613800138000",
  "displayPhone": "+86 13800138000",
  "codeDeliverySummary": "短信",
  "nextCodeDeliverySummary": "语音电话",
  "timeoutSeconds": 60
}
```

号码含国际区号，规范化后为 7 至 15 位数字，首位非零。当前号码或面板已有号码会在发码前被拒绝。
`changed=false` 时 `phone` 是待验证的号码，`nextCodeDeliverySummary` 可以为空。
`timeoutSeconds` 是重发等待秒数。换号验证在当前进程内保留 15 分钟，重发成功后重新计时。
发码或重发也可能直接返回 `changed=true`，此时按确认成功处理，刷新列表即可。

业务失败返回 HTTP 400、`success=false` 和中文 `message`。验证码错误可重新输入，过期或服务重启后需重新发码。
取消时服务端清除待确认状态并尝试撤销验证码。换号成功后需再次验证才能换回，见[操作和排查](../getting-started/installation.md#change-phone)。

### 登录邮箱持久化与核验

适用版本：v1.31.78 及后续版本，需要管理员鉴权与数据库迁移
`20261009000000_AddAccountLoginEmails`（新增 `AccountLoginEmails` 表）。
`GET /api/panel/accounts/{id}/login-email` 保留 `success/error/hasLoginEmail/loginEmailPattern`，
新增可为空的 `loginEmail` 和 `verificationStatus`：

- `verified`：本地有经验证码确认的完整地址，本次官方掩码核验一致，可以展示 `loginEmail`。
- `unverified`：存在完整地址，但本次官方查询失败、官方掩码为空或缺少确认时的核验基线；必须同时展示未核验状态，查询失败时接口通过 `error` 返回原因。
- `unavailable`：没有可供展示的本地完整地址，使用当前官方掩码或无邮箱状态；若 `success=false`，只能显示查询失败，不能推断无邮箱。

`loginEmailPattern` 始终表示 Telegram 返回的官方邮箱掩码；星号不能用于还原完整邮箱。
完整地址来自本面板曾经完成验证码确认并持久化的记录，不能把待确认目标地址当作当前邮箱。

详情查询以官方状态核验本地记录：掩码一致时显示本地完整地址；只有掩码明显不匹配或官方明确
无邮箱时，旧记录才失效，分别回退官方掩码或无邮箱状态。查询失败与无邮箱不同：历史完整地址保留但标记为
未核验，客户端不得根据历史值宣称当前云端状态已确认。旧账号没有完整地址记录时，只能显示官方掩码。
确认成功但首次 `GetPassword` 失败或没有有效掩码时，完整地址仍会保存，状态为 `unverified`；
后续查询不得凭新掩码自动补建确认时的基线。官方表示有邮箱但掩码为空时同样保留地址并返回未核验。
掩码一致性检查不能区分恰好使用相同掩码的不同邮箱，不等于重新获取了完整云端地址。
手动、批量和 `auto_change_login_email` 计划任务通过 Core 共享更换与确认流程写入同一份记录。

验收时检查发送、确认、再次查询及重启后的展示，并覆盖掩码不一致、无邮箱、查询失败和旧账号无缓存。
失败先检查数据库迁移、Session、出口与验证码确认结果；回滚前备份数据库，旧程序会忽略新增记录，
不得手动删除新增表或迁移历史。完整约束见[账号详情密码与登录邮箱合同](../developer/documentation.md)。

### 账号加群、订阅和 Bot 后台任务

自 v1.31.79 起，管理员通过
`POST /api/panel/accounts/chat-membership/tasks` 提交账号列表中的后台操作。
请求包含 `accountIds`（数据库主键数组）、`operation`（`join` 或 `leave`）、
`links`（目标数组）、可选 `treatNoBotSuffixAsBot` 和 `delayMs`。
服务端过滤非正账号编号并去重，目标按换行、空格和英文逗号拆分后忽略大小写去重；
操作间隔默认 2000 毫秒，限制为 0～60000 毫秒。无账号、无目标或操作类型无效返回 400，
不会写入任务。成功返回普通 `BatchTaskDto`，其 `taskType=user_join_subscribe`、
`ownerModuleId=builtin.tasks`、`executionKind=batch`、`status=pending`，
`total` 为规范化后的账号数乘目标数；执行结果在任务中心查看。

该接口沿用面板管理员鉴权，不接受调用方指定所有者、任务类型或运行态。
账号页面仍先执行风控检查和用户确认；`POST /api/panel/tasks` 保持标准创建目录限制，
不会因该专用入口而开放 `user_join_subscribe`。若仍提示“未开放标准创建入口”，
检查浏览器是否加载旧版前端以及请求是否仍指向 `/tasks`。无需数据库迁移；
回滚时前后端一起恢复旧版，已创建任务配置仍可读取，但旧版入口会恢复原错误。

### 账号编号

自 v1.31.57 起，账号列表、账号详情、任务账号候选和风控确认中的账号 DTO 都返回
`displayNumber`。这是面向用户展示和手工填写任务账号范围的账号编号；`id` 仍是内部数据库
主键，只用于接口路径、权限校验和持久化关联。删除账号后，新账号可以复用空出的
`displayNumber`，因此外部系统不得把它当作长期不可变主键。成功判据是
`GET /api/panel/accounts` 与 `GET /api/panel/accounts/{id}` 同时返回正整数
`displayNumber`，前端任务表单在“账号来源”切到“账号编号填写”后可用 `#编号` 选择账号；该前端入口与“账号分类选择”二选一，不再把编号和分类合并执行。手工输入支持每行一个，也支持英文逗号 `,`、中文逗号 `，`、顿号 `、` 或分号分隔。回滚到旧版前无需清理数据，但旧前端不会展示该字段。


前端会为登录和导入请求明确携带 `proxyStrategy`；自定义调用也必须显式传入。省略策略、
策略无效或所选代理不可用时，服务端会在连接 Telegram 前拒绝请求，不会回退直连。不要
绕过这些入口自行先直连创建 Session。


### 账号在线模式

适用于提供账号在线模式的版本，沿用面板管理员鉴权和写请求防伪校验。

- `GET /api/panel/settings` 的 `accountOnlineMode` 返回当前模式，未配置时返回 `onDemand`。
- `POST /api/panel/settings/account-online-mode` 接受 `{"mode":"resident"}` 或 `{"mode":"onDemand"}`。
  成功返回 `200` 和 `OperationResultDto`，未知或空模式返回 `400`。保存后重新读取设置确认生效。
  写入成功表示配置已保存，具体账号的上报结果受会话、网络与 Telegram 限流影响。
- 回退时提交 `{"mode":"onDemand"}`。自动同步和账号状态复查继续使用各自的接口。

在提供账号在线模式的版本中，`GET /api/panel/settings` 返回的 `sync.autoSyncEnabled` 和 `telegramStatus.enabled` 均默认为 `true`。
通过 `POST /api/panel/settings/sync` 和 `POST /api/panel/settings/telegram-status` 分别提交对应配置对象，显式保存的 `false` 在重启后继续生效。

### Telegram API 配置池设置

适用于管理员登录后能看到四套内置 API 的版本。写请求沿用面板防伪校验。`GET /api/panel/settings` 的 `telegram.officialApiProfiles` 按 Android、Desktop、macOS、iOS 顺序返回，每项包含 `key`、`platform`、`name`、字符串 `apiId`、`enabled` 和 `weight`。`key` 与平台同名。官方 Hash 仅保存在后端。`officialApiEnabled` 表示至少一套启用，旧字段 `officialApiId`、`officialApiName` 仍指 Android。`effectiveApiId`、`effectiveApiName` 和 `effectiveApiSource` 描述首个可用项，四套内置项的来源均为 `built_in_official`。没有可用项时 `hasUsableApi=false`。

`POST /api/panel/settings/telegram-api` 由系统设置页调用，并写入 `appsettings.local.json`：

```json
{
  "apiId": "",
  "apiHash": "",
  "officialApiEnabled": true,
  "officialApiProfiles": [
    { "key": "android", "enabled": true, "weight": 1 },
    { "key": "desktop", "enabled": true, "weight": 2 },
    { "key": "macos", "enabled": true, "weight": 1 },
    { "key": "ios", "enabled": false, "weight": 1 }
  ],
  "profiles": [
    { "name": "桌面端", "apiId": "123456", "apiHash": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "platform": "desktop", "enabled": true, "weight": 1 },
    { "name": "手机端", "apiId": "234567", "apiHash": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "platform": "ios", "enabled": true, "weight": 1 }
  ]
}
```

提交 `officialApiProfiles` 时仅按 `key` 更新列出的项，未列出的项沿用原值，列表优先于总开关。名称、平台和凭据均由服务端确定，权重限制到 1 至 1000。未知或重复键返回 `400`。仅提交 `officialApiEnabled` 时统一启停四套并保留各自权重。两者均省略时保留原官方配置。成功返回 `200`、`success=true`、`message`、`officialApiEnabled` 和保存后的 `officialApiProfiles`。只修改开关时可省略旧单项 `apiId` 和 `apiHash`，同时传空字符串可清空旧单项。

读取设置时，`telegram.availableApiCount` 是全池按凭据去重后的可分配数量。`telegram.matchesOfficial` 和 `telegram.profiles[].matchesOfficial` 分别表示旧单项和各自建项的 ID、Hash 是否与内置项完全一致。重复凭据只取首个可分配项的权重。

`profiles` 省略时保留当前 API 配置池；传空数组表示清空配置池。系统设置不再提供单独“默认 API”选择，启用中的内置官方 API 固定排在池子最顶上，保存时旧版 `apiId/apiHash` 会被前端带入配置池并清空旧字段。服务端会校验每个 ApiHash 为 32 位十六进制字符串，名称不可重复，`weight` 规范到 `1-1000`。新账号登录和不自带 API 的导入入口按兼容平台筛选后轮询；权重大于 1 时该配置会在轮询序列中出现对应次数。已有账号继续使用数据库中保存的 `ApiId/ApiHash`。

### Telegram API 与设备画像

适用于包含 `20261230000000_AddAccountDeviceProfileSnapshot` 迁移的版本。后台请求需要管理员登录。`POST /api/panel/settings/telegram-api` 管理 API 池，`GET /api/panel/settings/device-profiles` 返回 `items`、`defaultKey`、`localConfigPath`、`effectiveApiId` 和 `hasUsableApi`。

四套官方 API 版本还返回 `items[].matchingApis`，每项包含 `name` 和字符串 `apiId`。目录使用与新账号指定模板相同的筛选规则，查询不消耗轮询次数。macOS 优先匹配 `macos`，仅当没有原生候选时回退 `desktop`。空数组表示暂无匹配项，请核对模板的 `family`、系统版本和已启用 API 的申请平台。保存后重新查询应看到相应变化。恢复配置时重新提交原开关和权重，降级时恢复升级前的配置文件。

- `GET /api/panel/settings` 中的 `telegram.knownApiPlatforms` 按 API ID 返回只读平台映射。`telegram.profiles[].platform` 和旧单项 `telegram.apiPlatform` 使用 `desktop`、`android`、`ios`、`macos`、`unknown`、`web` 或 `other`。后三种状态跳过新账号轮询。`hasUsableApi` 表示存在可分配项。
- `POST /api/panel/settings/telegram-api` 接受上述 `profiles[].platform` 和旧单项 `apiPlatform`。已知 API 以固定平台为准。旧请求省略平台时按相同 ID、Hash 保留原值，传 `unknown` 可明确标为待补选。非法平台及同一自建 API 的冲突声明返回 `400`。省略 `defaultDeviceProfileKey` 时保留现有默认选择。
- `PUT /api/panel/settings/device-profiles` 接受 `{"defaultDeviceProfileKey":"auto"}`、`random` 或已启用的画像键。缺失、未知或停用的值返回 `400`。成功返回 `200` 和 `success=true`，默认选择只影响新绑定。
- `GET /api/panel/accounts/{id}` 返回来源 `deviceProfileKey` 和只读 `deviceProfile`，后者含 `deviceModel`、`systemVersion`、`appVersion`、`systemLangCode`、`langCode`。快照损坏时 `deviceProfile` 为空，`deviceProfileError` 提供原因。更新账号时省略设备字段。`PUT` 兼容相同键和 `null`，尝试更换或清空已绑定的键返回 `400`。
- `POST /api/panel/accounts/login/start` 按手机号匹配原账号。`POST /api/panel/accounts/login/qr/start` 在重登时传 `accountId`，取自 `GET /api/panel/accounts/login/options` 的 `id`。新账号省略该值。重生成时保留原 `loginId`、账号和出口。授权与目标不一致时返回业务失败，保留原账号会话。
- 登录、新账号导入可传 `deviceProfileKey`，留空使用当时的默认画像。`auto` 按 API 申请平台匹配设备，`random` 在该平台内随机选择一次。显式指定模板时仅选择兼容 API。`POST /api/panel/accounts/import/zip`、`POST /api/panel/accounts/import/session-files` 使用 multipart 字段，`POST /api/panel/accounts/import/string-session` 使用 JSON。后两者可用 `accountId` 指定已有账号。指定时仅支持一个 Session 文件。已有账号优先沿用保存的参数。新账号导入自带 API 的包前须有已知平台或本地同凭据的平台声明，包内设备冲突会返回导入失败。

验收时对比登录前后的账号详情，五项参数应相同。出现业务失败时核对所选内部 ID、导出包 API 和原账号身份。升级和回滚见[更新指南](../getting-started/update.md)。

`POST /api/panel/settings/username` 的以下合同适用于 v1.31.42 及以上版本。调用方必须
已经通过管理员 Cookie 认证，请求 JSON 必须提供 `currentPassword` 和 `newUsername`。
新用户名要求 4-32 位，只包含字母、数字、下划线、短横线或点，且不能使用 `admin`、
`administrator` 或 `root`。成功时返回 `200`、`success=true`，当前登录 Cookie 会切换到
新用户名；输入不合法时返回 `400` 和可直接展示的 `message`，不会修改凭据文件。

若修改失败，先按 `message` 检查当前密码、长度、字符范围和保留名称，再修正后重试。
需要回滚时用相同接口提交原用户名，并以当前密码完成确认；成功判据是重新读取
`GET /api/panel/auth/me` 时返回原用户名。凭据文件损坏或无法写入时应先停止修改并检查
持久化目录权限，不要直接删除 `/data/admin_auth.json`。

### 在线设备动态代理恢复（v1.31.43 及以上）

`GET /api/panel/accounts/{id}/devices` 要求管理员已登录，且账号 Session 有效、账号当前选择的
直连/全局/已有代理路由可用。读取在线设备遇到超时、连接关闭或动态代理出口失效等瞬时故障时，
服务端会清理该账号的缓存客户端，重新解析当前代理并重试一次；不会为账号创建独立 WARP 容器。
Telegram 的限流、权限和 Session 等业务错误不会重试，避免扩大限流。

成功时返回 `200` 和设备数组；数组中的 `hash` 是十进制字符串，`lastActiveAtUtc` 是 Telegram 返回的服务端时间，刷新页面会重新请求 Telegram，但该字段的更新粒度由 Telegram 决定。设备踢出接口返回 `success=false` 时，前端必须展示失败原因，不得把 HTTP 200 当作业务成功。
设备踢出成功后，页面先移除已确认的设备，再延迟刷新一次设备列表，以覆盖 Telegram 授权列表的短暂传播延迟。
自动恢复后仍失败时返回 `502`，响应包含可直接展示的中文 `message` 和 `code=TELEGRAM_DEVICE_QUERY_FAILED`。此时先在代理管理中检测账号当前出口，再检查 Session 是否仍有效；不需要通过“切换代理再应用”手工清理客户端。
成功判据是代理出口短暂变化后再次打开“在线设备”仍返回 `200`，日志至多记录一次客户端重建。

在线设备响应会同时返回 `apiFamily`、`apiDisplayName`、`apiDescription` 和 `deviceDisplayName`，前端不得只根据 `ApiId` 自行猜测未知状态。`ApiId=2040` 是官方 Telegram Desktop API，属于正常官方桌面端会话；异常排查应结合 `appName/platform/deviceModel/ip` 和最近活跃时间判断。
如需回滚，恢复到 v1.31.65；本改动不包含数据库迁移，设备哈希响应从数字改为字符串，调用方需按字符串传回踢出接口。

### 账号状态恢复与安全清理（v1.31.46 及以上）

基于 v1.31.91 的开发版中，`GET /api/panel/accounts` 的直接绑定摘要 `proxy` 增加可空的
`lastTestedAtUtc`。继承已启用的全局已有代理时，`proxy` 仍为空，`globalProxyStatus` 提供
`id`、`protocol`、`isEnabled`、`testStatus` 和 `lastTestedAtUtc`。直连和手填全局代理没有该快照。
列表读取只返回已保存的检测结果。排查「代理失效」时按当前代理编号核对 `testStatus` 与检测时间，
Telegram 检测结果和废号筛选仍使用账号自身字段。旧客户端可忽略新增字段。

状态刷新端点遇到动态代理连接关闭、IO 错误、请求超时或非调用方触发的取消时，会清理账号缓存
客户端、重新解析当前代理并重试一次。调用方主动取消以及 Telegram RPC、权限、限流和 Session
错误不会重试。单账号端点仍返回 `TelegramStatusDto`，批量端点仍逐项返回结果，响应结构不变。

基于 v1.31.91 的开发版在面板账号列表增加可空的 `lastLoginAt`。`GET /api/panel/accounts?onlyWaste=true`、
开放接口的 `only_waste=true` 和仪表盘的 `invalidAccountCount`（开放接口为 `invalid_account_count`）
只计入上次登录后检测确认封禁或注销的账号。历史旧摘要需重新检测。开放接口仍限定在令牌授权的账号内。

`POST /api/panel/accounts/cleanup-waste` 对 `scope=selected|filtered|all` 的每个账号重新检测，
只有本次得到明确封禁或注销结果且持久化核对成功才会清理。`probeCreateChannel=true` 额外检查创建频道能力。
连接失败、超时、探测失败、限流、受限、冻结、两步验证或会话问题都计入 `skipped`。
跳过项沿用 `success=true`、`summary=跳过`，`error` 说明保留原因。实际删除数量读取 `deleted`。
复查遇到临时故障时，账号记录、代理绑定和 Session 文件应全部保留。先检查代理出口，再刷新状态。
回滚时同步恢复前后端，无需数据库迁移。

### Zip 逐账号批量代理

`POST /api/panel/accounts/import/zip` 使用 `multipart/form-data`。普通导入支持
`proxyStrategy=direct|global|existing|warp_pool|warp_per_account`；`existing` 还必须提供
`proxyId`。

v1.31.82 起，`warp_pool` 只自动分配带 `managedWgcfProfile` 的空闲轻量出口：必须已启用、
`ready`、监听正常、检测成功，且没有账号或全局引用。每个出口仅分配给一个账号，并在首次
连接期间持有独占租约；旧 `kind=warp` 记录不是候选。该策略无需 `proxyId`，不会创建新出口，
没有候选或候选被占用时在连接 Telegram 前失败，不回退直连。

`warp_per_account` 从 v1.31.81 起在每个账号首次 Telegram 验证前创建一个轻量 WARP，并在账号成功入库后把
新 `ProxyId` 绑定到账号。Zip 和 Session 文件导入单次最多 10 个账号，StringSession 固定 1 个；
请求必须明确提交 `acceptWarpTerms=true`，可提供本次操作 UUID `warpRequestId`。超过上限、
运行器不可用或注册材料生成失败时，请求会在首次 Telegram 连接前失败。v1.32.0 对已经生成的
出口持续复测和原位重连，直到验证通过或调用方取消。登录、导入、逐账号绑定都沿用同一个在途请求，
客户端应支持取消并避免重复提交。中断连接时服务端按请求取消处理，停止尚未绑定的临时出口，
保留代理记录和注册材料。批量请求取消后可通过账号列表核对已完成的项。
Zip 和 TData 导入会以压缩包内账号的规范化相对路径生成每个账号的稳定请求标识；多选 Session 导入
会以批次内文件序号和文件名生成标识。不同目录中的同名 `account.json`、同名 TData 目录或同名
Session 文件仍会分别创建并绑定独立 WARP。`warpRequestId` 只标识本次批量操作，不会让批次内账号共享
出口。成功判据是每个成功导入账号都有独立 `ProxyId`；单项失败仍返回该项错误，且不会绑定到已被其它
账号或全局配置占用的出口。该修复不需要数据库迁移；回滚到旧版可能再次触发同名项占用错误，已有
账号绑定不受影响。

Zip 专属的一对一代理模式使用以下字段：

```text
file: accounts.zip
proxyStrategy: proxy_per_account
proxyText: http://user-a:password-a@proxy-a.example.com:8080
           socks5://user-b:password-b@proxy-b.example.com:1080
```

- `proxy_per_account` 只允许用于 `/accounts/import/zip`，Session 文件、StringSession、
  手机号登录和二维码登录不接受该策略。
- `proxyText` 每个有效行仅支持一个 HTTP 或 SOCKS5 地址；空行和以 `#` 开头的注释行
  不计数，重复行不去重并继续占用独立槽位。
- 单次最多匹配 100 个账号，`proxyText` 最长 100000 个字符。
- Telethon 候选按规范化的 Zip 相对 `.json` 路径稳定排序；纯 TData 候选按规范化的
  `tdata` 相对目录路径稳定排序。路径分隔符统一为 `/`，第 N 个候选固定使用第 N 个
  有效代理行。
- 账号候选数必须与有效代理行数完全一致。服务端会先解析全部代理并检测全部出口，全部
  成功后才在一个持久化阶段新增或复用代理记录，再冻结连接参数并开始第一个 Telegram
  请求。
- 任一格式、数量、凭据冲突或出口检测预检失败会返回 `400`；该请求新增代理数为 0、
  Telegram 连接数为 0，并且不会尝试面板直连。
- 全部代理持久化后，每个账号仍独立导入。某个账号的 Session 或 TData 后续失败时，其
  已持久化代理不会回滚；没有其他账号使用时会留在代理列表中并显示为未使用。

逐账号代理结果在通用导入响应的 `results` 项中增加以下审计字段：

```json
{
  "success": true,
  "phone": "8613111111111",
  "sourceKey": "8613111111111/8613111111111.json",
  "proxyLine": 1,
  "proxyId": 17,
  "proxyName": "http://proxy-a.example.com:8080",
  "proxyEgressIp": "203.0.113.10"
}
```

`sourceKey` 是 Zip 内的规范化相对路径，`proxyLine` 是 `proxyText` 中从 1 开始计算的
原始物理行号。`proxyName` 不含认证信息；响应和错误不会返回 `proxyText` 原文、代理
用户名、密码或 Secret。

## 代理与出口

- `GET /api/panel/network/egress`：检测面板服务自身出口
- `GET /api/panel/settings/global-proxy`：读取账号全局代理配置；密码与 Secret 仅返回是否已设置
- `POST /api/panel/settings/global-proxy`：启用、修改或关闭账号全局代理并清理客户端缓存
- `GET /api/panel/proxies`：代理列表
- `GET /api/panel/proxies?usage=used|unused&categoryId={id}`：按使用状态或分类筛选代理
- `GET /api/panel/proxies/{id}/accounts?page=1&pageSize=50`：分页查看该代理的专属绑定账号
- `GET/POST/PUT/DELETE /api/panel/proxy-categories[/{id}]`：查询和管理代理分类
- `POST /api/panel/proxies/batch/category`：批量设置代理分类
- `POST /api/panel/proxies/batch/delete`：逐项删除所选代理并返回成功、失败数及每项原因
- `POST /api/panel/proxies`：新增普通代理或 Resin
- `PUT /api/panel/proxies/{id}`：修改代理
- `POST /api/panel/proxies/{id}/test`：检测代理出口
- `POST /api/panel/proxies/warp`：v1.31.81 起创建轻量 WARP，固定 SOCKS5；返回 202 档案状态
- `POST /api/panel/accounts/{id}/proxy`：切换单个账号路由
- `POST /api/panel/accounts/batch/proxy`：批量切换账号路由
- `GET /api/panel/accounts/{id}/proxy/egress`：检测账号实际出口

`POST /api/panel/accounts/batch/proxy` 支持 `strategy=direct|global|existing|warp_per_account|proxy_per_account`。`proxy_per_account` 仅用于批量切换已存在账号代理，必须提供 `proxyText`，每个有效行一个 HTTP 或 SOCKS5 代理，空行和 `#` 注释不计数，数量必须与 `accountIds` 去重后的数量完全一致。服务端会先解析并检测全部代理出口，全部成功后新增或复用代理记录，再按 `accountIds` 顺序逐账号绑定；任一格式、数量、凭据冲突或出口检测失败会返回 `400`，不会修改账号路由。失败排查先看响应 `items[].error` 或全局错误；回滚方式是重新用原代理、全局代理或直连策略批量切换账号。

`POST /api/panel/settings/global-proxy` 使用 `sourceMode=manual|existing`。`existing` 模式
必须提供 `proxyId`，服务端只保存引用并在运行时解析代理；不会把 WARP 或 Resin 的连接
凭据复制到全局配置。

v1.31.82 起，`GET /api/panel/proxies/{id}/accounts` 在面板认证后可用，仅查询
`ProxyId == id` 的专属绑定账号，不包含仅继承全局代理的账号。返回
`{ items, total, page, pageSize }`，按账号内部 `id` 升序分页；`page` 默认 1、最小 1，
`pageSize` 默认 50、限制在 1～200，超出范围会被钳制。超出最后一页返回空 `items`，
但 `total` 保留当前总数。代理不存在返回 `404` 和中文 `message`。
每项仅包含 `id`、`displayNumber`、`remark`、`nickname`、`phoneLastFour`、`proxyId`、
`useGlobalProxy`；手机号不足四位时 `phoneLastFour` 为空，不返回完整手机号、Session、
API Hash 或二级密码。此端点只读，不触发账号连接或改变路由。

代理页的解绑、全局代理切换和换绑复用 `POST /api/panel/accounts/{id}/proxy`，分别使用
`strategy=direct|global|existing`，并提交列表快照中的 `expectedProxyId` 和
`expectedUseGlobalProxy`；换绑指定代理时同时传入目标 `proxyId`，必须一次提交完成，
不能先解绑再绑定。返回 `409` 时说明绑定已变化，应刷新列表后重新选择，不能覆盖新绑定。
验收以专属账号正确分页、敏感字段未返回、解绑后刷新列表移除该账号为准；若列表与页面
使用数不同，先区分全局继承人数与专属绑定人数。回滚旧版本会移除该查看端点和快捷操作，
已完成的路由切换需重新绑定原代理恢复。

v1.31.82 已撤除旧 `GET /proxies/warp/status`、`POST /proxies/{id}/warp/refresh` 与
`POST /proxies/warp/refresh-all`，旧客户端必须改用下文轻量档案 API。历史 `kind=warp`
记录不再允许用于新绑定或实际账号/全局路由；残留引用在连接前失败，不降级直连。
v1.31.83 起，内置轻量出口允许显式已有代理绑定、批量绑定和全局代理共享；登录及导入的
`existing`、`global` 同样支持。出口需已就绪且无未完成首连占用，提交时服务端重新核验；
`warp_pool` 的空闲独占规则保持不变。

## 频道、群组和 Bot

- `GET /api/panel/channels` / `GET /api/panel/groups`：列表和筛选
- `GET /api/panel/channels/{id}` / `GET /api/panel/groups/{id}`：详情
- `PUT /api/panel/channels/{id}`：修改频道资料、公开状态、分组、转发权限或头像
- `POST /api/panel/channels` / `POST /api/panel/groups`：创建
- `POST /api/panel/groups/{id}/admins/{userId}/kick`：从群组详情移除非创建者管理员并踢出成员
- `GET /api/panel/bots`：Bot 列表
- `GET /api/panel/bot-channels`：Bot 频道列表
- `POST /api/panel/bot-channels/batch/status`：使用指定的 `botId` 检测 `ids` 对应的本地频道记录

当前开发版的频道与群组列表项、详情中的 `channel` 和 `group` 对象返回 `botApiChatId`（可空整数）。
它是 Telegram Bot API 的 `chat_id`。频道和超级群按 `-1000000000000 - telegramId` 换算，普通群取原始 ID 的负值，原始 ID 为 0 时返回空值。
面板路由使用本地 `id`，原始 Telegram 编号通过 `telegramId` 读取。

当前开发版的 Bot 频道列表和详情中的频道记录返回 `directLink` 和 `publicLinkLost`。
前者是公开直链或已有成员可用的数字直链，无法生成时为空。后者表示已观察到公开用户名消失。
`status=2` 筛选需复核的记录（`channelStatusOk=false`），包括公开链接丢失和旧版检测失败。
状态为 `true` 表示最近一次有效检测正常，`null` 表示未检测。

检测接口要求机器人已启用且绑定相应频道。`successCount` 统计正常项，`failedCount` 和 `failures`
包括公开链接丢失及本次查询无法确认的项目。查询失败时保留原状态、检测时间和直链，
可根据 `failures[].error` 排查限流、网络或权限问题后重试。详见[检测规则与回退](../developer/documentation.md#bot-channel-check)。

当前开发版的 `GET /api/panel/chat-assignment-options?kind=channel&accountId=1` 返回可绑定资源数组。
`kind` 可选 `channel` 或 `group`，无效类型返回 `400`。正整数 `accountId` 限定关联账号，省略或传 `0` 表示全部。
每项包含 `id`、`title`、`username`、`syncedAt`、`creatorAccountId`、`creatorDisplayPhone`、`categoryId` 和 `categoryName`。
绑定接口的 `scopeIds` 和 `selectedIds` 都使用本地记录 ID。

当前开发版的 `POST /api/panel/channels/sync` 和 `POST /api/panel/groups/sync` 共用账号同步结果。
传入正整数 `accountId` 时，读取 `failures[].error` 获取限流等失败原因。若会话不可用，
`skippedAccounts` 返回跳过数，`message` 说明原因。未指定账号时提交后台任务，凭 `taskId` 查看进度。
重复提交全量同步会返回已有任务的 ID。任务暂停时需要在任务中心恢复。

批量复制和导出邀请链接使用 `GET /downloads/channels/invites.txt` 或 `GET /downloads/groups/invites.txt`。
查询参数 `ids` 是逗号分隔的 **Telegram ID**，按首次出现顺序去重，留空表示导出全部。`accountId` 可指定执行账号。
响应为 UTF-8 文本，正文依次列出 Telegram ID、标题和链接或失败原因。`X-Invite-Succeeded` 和 `X-Invite-Skipped`
分别表示成功和跳过的数量。限流项记录为失败，后续项目标为未执行。需要登录面板并具备相应 Telegram 权限。

`GET /downloads/bots/{botId}/invites.txt` 的 `ids` 使用逗号分隔的 Bot API 聊天 ID，保留负号。
仅导出指定机器人已绑定的记录。省略 `ids` 时按最近同步顺序导出该机器人的频道。
公开链接使用已保存的用户名，私密频道需机器人具备创建邀请链接的权限。遇到 Bot API 限流后，
后续需要远端创建的链接显示未执行，已知的公开链接仍会写入文件。

当前开发版（基于 v1.31.91）的 Bot 频道管理员接口使用面板登录态。调用前确认机器人已启用并绑定所选频道。

- `POST /api/panel/bot-channels/tasks/admin-permissions` 仅供面板预览管理员任务的可授予权限。提交 `botId`、面板频道记录 `ids`、`mode`（`account` 或 `bot`）和 `selectedAccountId`（0 表示自动）。账号模式可附 `usernames` 核对目标类型。返回 `hasBotTarget` 和按请求顺序去重的 `items`，每项包括 `id`、`title`、`executorId`、`executorName`、`rights`、`canManageChat` 和 `error`。机器人模式的 `executorId` 为空。逐项失败时查看 `error`，排查绑定和授权后重新获取。
- `POST /api/panel/bot-channels/tasks/admins-by-account` 提交 `botId`、`ids`、`selectedAccountId`、`usernames` 和整数 `rights`。面板同时传 `executors` 对象，以频道记录 ID 为键、预览返回的执行账号 ID 为值。可选 `adminTitle` 和 `delayMs` 沿用原格式。
- `POST /api/panel/bot-channels/tasks/admins-by-bot` 提交 `botId`、`ids`、正整数数组 `userIds` 和布尔对象 `rights`。机器人选项为 `manageChat`、`changeInfo`、`postMessages`、`editMessages`、`deleteMessages`、`inviteUsers`、`restrictMembers`、`pinMessages` 和 `promoteMembers`。广播频道的 `pinMessages` 须为 `false`。

预览结果和账号任务的权限位为修改信息 1、发布消息 2、编辑消息 4、删除消息 8、封禁成员 16、邀请用户 32、语音或直播 128、添加管理员 256。机器人模式仅使用支持的权限位，并通过 `canManageChat` 单独表示管理频道。
创建成功返回任务记录，在任务中心检查实际结果。空权限返回 `400`，重新核对时发现频道不可用、权限越界或执行账号变化则返回 `409`，请重新读取并确认。升级及回退应配套更新前后端，详见[授权规则与回退](../developer/documentation.md#bot-channel-admin-permissions)。

当前开发版中，频道和 Bot 频道批量邀请的任务详情在 `config.FailureLines` 显示邀请对象和失败阶段。
`Failures[].ExecutorAccountId` 是系统内发起邀请的账号 ID，`Username` 是向 Telegram 查询的目标用户名。
执行账号连接超时时，提示包含当时绑定的代理编号或全局代理、直连提示。旧任务的会话加载错误
在读取详情时按已记录的执行账号重新生成显示行，保留原始 `Failures` 和数据库记录。

当前开发版的账号频道编辑接口接受表单或 JSON。标题必填，公开频道须提供用户名。
`about` 缺省或为 `null` 时保留原简介，空字符串表示清空。保存成功返回 `200` 和频道记录。
账号与 Bot 频道的编辑、读取管理员、导出链接，以及账号频道的退出和解散接口，
失败时通过 `success=false` 和 `message` 说明原因。权限不足等业务错误返回 `400`，
本地写入冲突返回 `409`，连接异常或超时可返回 `502` 或 `504`。
遇到 `500` 时可用消息中的请求编号查服务日志。

当前开发版的频道列表使用 `PATCH /api/panel/channels/{id}/profile` 逐条提交已确认的数据。
需面板登录态和有权限的执行账号，路径 `id` 为面板频道记录 ID。每次 JSON 请求只处理一个 `operation`。

| operation | 请求字段 |
| --- | --- |
| `username` | `original` 为原用户名，私密时为 `null`。`value` 为预览后的用户名，5–32 位，字母开头，字母或数字结尾，中间允许下划线 |
| `private` | `original` 为原公开用户名，清除后原链接失效 |
| `title`、`about` | `original` 为原字段值，`value` 为新的非空文本。需要清空简介时使用单条编辑 |
| `avatar` | `dictionaryId`、`itemId` 为启用的图片字典和条目 ID，服务器按两者读取文件 |

成功返回 `200` 和 `success=true`。原值与库中记录不符返回 `409`，远端链接变化或不可用返回 `400`。
对上述接口和单条频道、群组编辑，Telegram 返回 `FLOOD_WAIT` 时，服务端返回 `429`、`success=false` 和中文 `message`，
能获取等待秒数时附 `Retry-After` 响应头。等待后核对并重新提交未成功项。

自当前开发版起，群组详情的管理员表可对非创建者执行
`POST /api/panel/groups/{id}/admins/{userId}/kick`。端点不接受用户名、访问哈希或永久封禁
参数；服务端会重新读取 Telegram 的实时管理员列表并自动选择群组创建者或本系统管理员执行，
因此不会把管理员的 `access_hash` 返回给浏览器。目标是创建者、执行账号本人、已不再是管理员，
或执行账号缺少“添加管理员”和“封禁用户”权限时，接口返回 `400` 和可展示的中文 `message`。

成功时返回 `200`、`success=true`，操作固定为先撤销管理员权限、再施加短时限制以完成非永久
踢出。若 Telegram 在撤销后拒绝踢出，接口返回 `409`、`success=false`，`message` 会明确说明
“已撤销管理员权限，但尚未踢出成员”；调用方必须刷新管理员列表，不能把该结果重试为完整操作。
前置条件是群组和执行账号已同步且 Session 有效。排障依次检查管理员权限、目标是否已变化、
Telegram 限流和 Session/代理状态。该功能不引入数据库迁移，但会同步匹配到的本系统账号群组关联：
目标已离群时删除关联，仅完成降权时保留成员关联并清除创建者、管理员标记；不会为外部管理员新建
账号记录。回滚到旧版本只会移除行内入口和专用端点，不会恢复已撤销的管理员权限、已踢出的成员或
已同步的关联状态。

`POST /api/panel/accounts/batch/profile` 的 `mode=bio` 支持与昵称/用户名相同的文本模板：`{time}` 和已启用文本字典变量会在每个账号执行前解析。模板和字典文本中的字面 `\\n` 或 `/n` 会转为真实换行；留空仍表示清空 Bio。成功判据是 Bio 在 Telegram 资料中按换行展示，模板变量解析失败时单项返回失败原因；回滚到旧版前应把 Bio 改回固定文本或提前写入真实换行。

## 数据字典和任务表单的按需读取

以下接口适用于当前开发版，要求管理员登录，仅供后台页面使用。原有 `GET /api/panel/data-dictionaries` 仍提供完整字典列表。

- `GET /api/panel/data-dictionaries/summaries` 返回元数据、`enabledItemCount` 和 `nextIndex`。`availableOnly=true` 时只返回已启用且有启用词条的字典。
- `GET /api/panel/data-dictionaries/{id}` 返回包含 `items` 的单个字典。字典不存在时返回 `404`。预览读取保留队列位置，实际任务按字典配置取值。
- `GET /api/panel/tasks/form-defaults` 返回 `aiDefaultModel`、`aiPresetModels` 和 `cloudMailDomain`。任务表单按所选类型读取所需的账号、分类和字典选项。

保存字典时，元数据和条目在同一次数据库保存中生效。失败后重新打开编辑框核对原内容。若上述新路径返回 `404`，
请先核对面板前后端版本及字典 ID。回滚时成套恢复上一版应用，数据库沿用原结构。

## 任务和模块

- `GET /api/panel/tasks`：任务列表
- `GET /api/panel/tasks/{id}`：任务详情，包含完整 `config`
- `POST /api/panel/tasks`：创建任务
- `POST /api/panel/tasks/{id}/pause`：暂停
- `POST /api/panel/tasks/{id}/resume`：恢复
- `POST /api/panel/tasks/{id}/cancel`：取消
- `POST /api/panel/tasks/{id}/rerun`：由服务端重跑构建器创建新任务，原任务不变
- `DELETE /api/panel/tasks/{id}`：删除
- `GET /api/panel/modules`：模块列表
- `POST /api/panel/modules/install`：安装模块包
- `/api/panel/extensions/{module-slug}`：模块自定义后台管理接口约定
- `GET /api/panel/extensions/fragment-username-checker`：Fragment 用户名监控静态页面初始化数据；可带 `taskId` 读取可编辑任务配置。
- `POST /api/panel/extensions/fragment-username-checker/tasks`：创建或保存 Fragment 用户名监控任务；请求包含 `usernames`、`targetGroupIds`、`checkIntervalSeconds`、`queryDelayMs`、`durationHours`，编辑时额外传 `taskId`。

### 私信任务原生表单（宿主 v1.31.76）

任务中心的 `direct_message.live` 和 `direct_message.batch` 使用宿主原生表单，
主流程不加载模块 iframe；字段、默认值、边界和普通复制/编辑行为见
[模块任务配置合同](../developer/modules.md#v13176)。
调用方必须先完成后台登录，并确保提供任务定义的私信模块已安装、启用且返回
`canCreate=true`。选项接口或账号群组接口失败时表单标记 `canSubmit=false`，保存请求不会发出。

当前宿主不支持私信类型的 Cron 创建、计划编辑、计划复制或立即执行；任务中心会禁用这些
入口。需要调整已有计划时先停用计划，再使用普通任务编辑。

- `GET /api/panel/extensions/direct-messaging/options`：返回私信表单的账号分类、可用发送账号和
  文本/图片字典选项。账号保留 `id`、`telegramUserId`、`label`、`categoryId`，并提供
  `displayNumber`、`nickname`、`username`、`displayPhone`、`categoryName`、`isActive`；只返回
  `isActive=true`，不按 `TelegramStatusOk` 过滤。批量界面将文本词典显示为“用户名词典”。
- `GET /api/panel/extensions/direct-messaging/accounts/{id}/groups`：按监听账号读取可选群组；切换账号后应重新请求，失败时不得提交旧列表。
- `POST /api/panel/extensions/direct-messaging/assets`：上传图片，使用 `multipart/form-data` 的 `file` 字段；成功响应至少包含 `assetId` 和 `fileName`，表单将 `assetId` 写入 `content.messageRules` 对应规则。

提交配置时 `senderCategory` 必须是分类名称字符串，不能是分类 ID 或数字字符串；宿主会将
下拉框内部 ID 映射为名称，无法映射时禁止提交。批量配置使用 `manualUsernames` 和
`dictionaryKey`，内容字段使用 `content.action`、`messageRules`、`forward`、`todo`，图片规则写入
`imageAssetId`。模块生命周期解析或字段校验失败统一返回 4xx，并包含字段名和“配置校验失败”。

私信原生表单的“不去重”开关不增加接口字段：开启时仍按现有合同提交 `dedupeDays=0`，并原样保留
`dedupeScope`；读取到 `dedupeDays=0` 时开关自动开启。关闭后恢复最后一次正数去重天数，未记录时为
`3`；`cooldownSeconds` 和 `rolling24h` 继续生效。

去重判断和历史账本均由 `pro.direct-messaging` 模块执行，宿主前端只负责承载配置并提交任务。
新建任务默认 `dedupeScope=Task`（仅当前任务去重）；需要跨任务共享去重窗口时显式选择
`dedupeScope=Global`。已有任务的配置保持原值。

模块 `1.0.2` 执行时会按目标隔离失败：账号与目标/来源组合失败会自动换发送账号，全部组合失败或
目标永久无效时只终结当前目标并继续；`uncertain` 不会自动换号重发当前目标，但不会阻断同轮其他
目标。批量任务仅在普通目标处理完后进入人工裁决，整个发送池永久不可用时才暂停整项任务。

未安装或停用模块时，任务定义不会显示创建入口；先安装兼容版本并确认
`canCreate=true`。接口持续失败时检查管理员 Cookie、模块日志和响应错误，必要时停用
私信任务定义并回滚到上一稳定宿主版本（`LastGoodVersion`）；已有任务应先暂停，避免
在不完整配置下运行。

- `fragment_username_monitor` 可直接通过 `POST /api/panel/tasks` 或 `PATCH /api/panel/tasks/{id}` 保存配置，前端表单写入的配置键为 `Usernames`、`TargetGroupIds`、`CheckIntervalSeconds`、`QueryDelayMs`、`DurationHours`；保存时会清空 `StartedAtUtc`、`AssignedUsernames`、`LastCheckTime`、`Error`、`Canceled` 等运行态字段。适用条件是宿主前端包含 Fragment 任务中心表单，且已安装提供该任务定义的 Fragment 模块 1.2.9+。

`GET /api/panel/tasks` 和 `GET /api/panel/tasks/{id}` 的 `BatchTaskDto` 包含可空 `name`。普通一次性任务可为空，前端使用“任务类型 #ID”兜底；计划任务触发或手动“立即执行”创建的批量任务会复制计划任务名称，历史任务应优先展示 `name`，并保留任务类型作为辅助说明。自 v1.31.57 起，`POST /api/panel/tasks` 和 `PATCH /api/panel/tasks/{id}` 支持可选 `name`，服务端会去除首尾空白并限制最多 100 个字符；即时任务传空或省略时继续使用兜底显示，编辑任务时省略 `name` 会保留原名称，传空字符串会清空名称。该字段通过 `BatchTasks.Name` 持久化；回滚到旧版需先忽略或删除该列。

自 `1.31.76` 起，任务 DTO 还包含 `ownerModuleId`、`executionKind`、`runtimePhase`、`runtimeMessage`、`heartbeatAtUtc`、`requiresAttention` 和可空的 `nextEligibleAtUtc`。后者仅表示持久任务被延后后的下次可领取 UTC 时间，到期领取、暂停、恢复或取消后恢复为空。`POST /api/panel/tasks` 只接受任务目录中 `canCreate=true` 的类型，并由宿主写入所有者和执行通道；外部类型的模块页面不能伪造这些字段。创建/重跑只在内部 `initializing` 提交成功后返回 `pending`，编辑只允许从 `paused` 进入内部 `updating`，因此调度器不会读取未提交的模块配置；提交失败会返回错误并保留不可执行的失败记录或恢复编辑前快照。`pausing` 表示旧实例尚未退出。常驻任务会被拒绝创建或更新为 Cron 计划。成功判据是外部创建返回真实模块 ID 和 `pending` 状态，延后任务返回未来的 `nextEligibleAtUtc`，提醒状态出现在任务列表，服务端重跑获得新的任务 ID。失败时检查定义的安全 `CreateRoute`、执行器/生命周期处理器唯一性与模块校验错误；回滚前先删除常驻任务。

任务定义 DTO 的 `canSchedule` 只对宿主内置 `batch` 类型为 `true`。当前开发版不允许外部模块任务和 `persistent` 任务创建、更新或立即执行 Cron 计划，避免计划记录缺少模块所有权后被错误处理器领取；已有不合法计划会被后台自动暂停。

任务中心“复制”入口对已知 `taskType` 通用：复制执行中/历史 `BatchTask` 会读取 `GET /api/panel/tasks/{id}`，复制 `ScheduledTask` 会读取 `GET /api/panel/scheduled-tasks/{id}`，再用原 `taskType` 和清理运行态后的配置打开“新建任务”弹窗。内置专用表单会按配置回填；模块任务即使有独立 `CreateRoute`，复制时也走通用 JSON 配置区，确认后仍通过 `POST /api/panel/tasks` 或 `POST /api/panel/scheduled-tasks` 创建新记录。复制不会修改原任务，也不会绕过后端 JSON 校验。

自 v1.31.59 起，任务中心的“编辑计划任务”弹窗在窄屏设备上使用 `min(760px, calc(100vw - 24px))` 宽度，并将表单标签切换为顶部布局；Cron、状态、专用任务配置和保存按钮不会依赖横向滚动。成功判据是在手机宽度打开计划任务编辑时，弹窗不超出视口、字段按单列排列且“保存计划任务”可见；回滚到旧版只会恢复固定 760px 弹窗，不涉及接口或数据库迁移。
自 v1.31.70 起，计划任务保存、恢复、后台补算和每次自动触发后会对 `NextRunAtUtc` 加入 `ScheduledTasks:RandomDelaySeconds` 范围内的随机延迟，默认 300 秒，且不会越过下一次 Cron 窗口。`GET /api/panel/scheduled-tasks` 和 `GET /api/panel/scheduled-tasks/{id}` 返回的是已经持久化的错峰后时间；`POST /api/panel/scheduled-tasks/{id}/run-now` 只立即创建本次执行记录，后续计划仍按 Cron 加随机延迟重算。
当前开发版中，任务列表和计划列表只返回摘要，单个任务详情提供完整配置。批量邀请遇到 `FLOOD_WAIT` 后
结束本次执行，保留已处理数、失败数和已记录的失败原因。账号同步按账号提交频道和群组资料，
读取中断或写入失败时保留该账号上次成功同步的两类资料。

自当前开发版起，后台 `account_auto_sync` 任务在 `config.failures` 返回最多 50 条同步失败项，字段为 `accountId`、`phone` 和 `error`。任务详情前端也兼容早期 `AccountId`、`Phone`、`Error` 命名，调用方读取历史任务时应同样兼容两种形式。前置条件是某个账号实际同步失败；成功判据是 `GET /api/panel/tasks/{id}` 的原始 `config` 和任务中心都能显示同一账号编号、手机号及原因。若内容回退为占位值，检查持久化 JSON 的命名策略及前端字段读取；本变更无需迁移，回滚仅会让旧前端失去 PascalCase 历史项的显示兼容。
自 v1.31.44 起，`channel_group_private_create` 任务会在 `config.recent_failures`
返回最近 20 条失败明细。字段包括 `time_utc`、`account_id`、`target_type`、
`target` 和 `reason`。自 v1.31.48 起，`user_chat_active` 会在
`config.recent_failures` 返回最多 100 条账号活跃失败明细，字段包括 `time_utc`、
`account_id`、`account`、`target` 和 `reason`；自 v1.31.54 起，`user_chat_active`
目标支持群组、频道和 Bot 私聊（`@xxxbot`、`t.me/xxxbot?start=...`、
`tg://resolve?domain=xxxbot`）。目标列表的某一项可以是单个文本字典变量（例如 `{groups}`），执行器会把该字典的全部启用文本项展开成实际目标；字典项内部可用换行、空格或逗号分隔多个目标。目标字典不能使用 `{time}` 或图片字典，未知、停用或空文本字典会导致创建/启动失败。

自 v1.31.55 起，`user_chat_active.config.message_rules` 是消息选择的主合同。它是对象数组，
每项包含可选的 `text` 和 `image_dictionary_token`：`text` 保留内部换行，可用于多段消息；
`image_dictionary_token` 必须是单个已启用图片字典变量，例如 `{active_images}`。一条规则可以
只含文字、只含图片，或同时包含图片和说明文字；`message_mode=random|queue` 针对整条规则选择，
不会再把段落中的每一行拆成独立消息。前置条件是引用的文本/图片字典已启用且至少有一个可用项。

兼容字段 `dictionary` 和 `image_dictionary_token` 仍会读写：旧配置会在加载时转换为等价规则；
`dictionary` 保存所有非空规则文字，只有全部规则共享同一个非空图片字典时才回写全局
`image_dictionary_token`。成功判据是保存后任务详情包含 `message_rules`，重新编辑仍保留段落换行和
每条图片字典，实际执行按规则随机或循环。图片字典无效时创建页或任务启动会返回模板校验错误。

自当前开发版起，`user_chat_active` 创建/编辑表单的账号来源在“账号分类选择”和“账号编号填写”之间
二选一。前端提交分类来源时只写入 `category_ids`，提交编号来源时只写入 `account_numbers`；后端仍按现有
校验返回“请选择账号分类”或“请填写账号编号”。成功判据是创建页切换来源后只显示对应输入框，历史配置重新编辑时
按已保存的编号或分类恢复来源。回滚到旧版前无需迁移数据，但同时写入两类来源的旧配置在新版编辑时会优先按
账号编号来源展示。

自 v1.31.91 起，`user_chat_active` 的 Bot 私聊发送合同增加首次启动步骤：目标为 `@xxxbot`、
`t.me/xxxbot`、带 `?start=...` 的深链或 `tg://resolve` 时，执行器先检查该账号与 Bot 的私聊历史。
历史为空才调用 `/start` 或 `messages.startBot`，启动参数沿用目标链接；历史已有消息则不重复启动。
不可重试的历史读取失败、启动失败或 Telegram 屏蔽错误会写入 `recent_failures` 并跳过该账号/Bot 本轮及后续正文发送；
瞬时历史读取错误不会缓存，发送重试会重新读取，恢复后可继续正文发送。
群组、频道及普通聊天目标不受影响。该检查复用 Telegram 会话历史和任务运行态，不新增 API 字段或数据库迁移。
验收时应检查 Telegram Bot 私聊记录：首次无历史时先出现一次 `/start`（深链则使用 `messages.startBot`），
随后出现配置正文；后续任务不重复启动。任务详情的 `recent_failures.reason` 用于查看失败原因，不能据此推断启动成功。
连接超时或调用取消后，底层 Telegram 请求结果可能仍不确定；共享门闩仅协调当前进程内并发，同一次调用的
重试复用 `random_id`，仍无法保证跨独立调用或进程重启的绝对“恰好一次”。此类情况由下一次任务执行重新查询 Telegram 历史。
不可重试的历史错误会在当前执行中缓存。手动拉黑不会自动解除；解除后在下一次任务执行时重新按 Telegram 历史判断，
仍被拒绝时保留明确失败原因。回滚到 v1.31.90 或更早版本无需迁移，
但旧版本不会执行首次启动检查。
回滚到 v1.31.54 或更早版本时，旧字段仍可继续发送文字；每条规则使用不同图片字典的配置无法被旧版
完整表达，回滚前应改为全部规则共用一个图片字典或纯文字规则。

自 v1.31.56 起，`user_chat_active.config` 增加 `message_action_mode`、`reply_to_message_url`、`reply_to_message_id`、`forward_source_urls`、`forward_mode` 和 `skip_if_last_message_from_self`。`message_action_mode` 默认为 `send_generated_text`，继续使用 `message_rules` 发送；前端只展示 `reply_to_message_url`，通过 Telegram 消息链接解析回复消息 ID。`reply_to_message_id` 保留为原始 API 兼容字段，自动化调用可继续大于 0 传入，但与 `reply_to_message_url` 同时存在时必须指向同一条消息。`message_action_mode=forward_url` 时，`forward_source_urls` 必须至少包含一个 Telegram 消息链接，`forward_mode=with_attribution|hide_attribution` 控制原生转发是否保留来源引用；此时前端不展示内容模式，默认按随机来源选择保存，原始 API 仍可用 `message_mode=queue` 改为队列选择。此模式不执行模板渲染、图片字典或 AI 验证。`skip_if_last_message_from_self=true` 时，发送或转发前会读取目标最新普通消息；若它仍由当前执行账号发出，本轮记为已处理但不发送，以避免同账号连续刷屏。成功判据是任务详情配置摘要显示“发送动作”和“去重发送”，且转发模式不再显示内容模式；`recent_failures` 为空或只记录真实 Telegram 访问/权限错误。开启去重但无法读取目标最新消息时，本轮会失败并记录原因。回滚到 v1.31.55 或更早版本前，应把任务重新保存为 `send_generated_text` 并关闭去重，否则旧版不会理解转发来源和去重字段。

自当前开发版起，`user_chat_active.config.forward_source_urls` 的单项也可以是单个文本字典变量（例如 `{forward_sources}`）。执行器启动时会把该字典全部启用内容展开为 Telegram 消息链接，字典内容可用换行、空格或逗号分隔多个来源链接；未知、停用、空文本字典或展开后不是有效 Telegram 消息链接都会启动失败，不会静默跳过。`account_mode=queue` 会维护 `account_queue_cursor`，有限任务多次运行时会从上次使用后的下一个账号继续轮询；回滚到旧版前无需迁移，但旧版会忽略该游标并从第一个账号重新开始。

`user_join_subscribe` 会在 `config.failures` 返回最多 200 条失败明细，字段包括 `accountId`、
`target` 和 `reason`，并会对 Telegram 瞬时连接错误执行一次客户端重建重试。
`user_join_subscribe.config.DelayMs` 和即时 `/accounts/chat-membership` 的 `delayMs` 允许 `0-60000` 毫秒，服务端会按该范围夹取；系统设置里的默认批量操作间隔为 `1000-60000` 毫秒。Plain Bot 链接（例如 `https://t.me/SpamBot`、`@examplebot`）没有 `start` 参数时会向 Bot 私聊发送普通 `/start`，不会再调用必须携带 `start_param` 的 deep-link 接口；带 `?start=abc` 时仍走 Telegram deep-link 启动接口。
成功判据是任务的 `failed` 大于零时，详情接口和任务中心均能看到对应失败账号、目标和原因；
该字段为空表示没有失败或运行的是尚未支持失败明细的旧版本。

失败原因来自当次执行，最长 500 字符。接口调用方不得把其中内容当作稳定错误码；需要自动化
判断时应优先匹配 Telegram/RPC 的明确错误标识。回滚到 v1.31.53 或更早版本不会解析 Bot 私聊活跃目标，
也不会继续写入新增重试后的失败描述。

`auto_change_login_email` 任务使用 `config.items` 返回最近账号级结果，字段包括 `time_utc`、
`account_id`、`phone`、`email`、`target_domain`、`previous_login_email_pattern`、
`previous_login_email_domain`、`result`、`message`、`matched_message_id` 和
`matched_message_date_utc`。任务配置可使用 `domains` 保存邮箱域名池；运行时会读取账号当前登录邮箱掩码，
如果域名池里存在多个域名并能识别原域名，会优先随机选择一个不同于原域名的域名生成 `手机号数字@目标域名`。
`result` 只表示该账号在本轮任务中的处理结果：`success` 表示已发送并在开启自动确认时完成登录邮箱验证码确认，`skipped` 表示因 Cloud Mail 配置、目标邮箱或通知匹配条件不足而未操作，`failed` 表示 Telegram/Cloud Mail 调用失败或收码确认失败。默认不会删除、停用或禁用账号；除非配置 `force=true`，否则没有匹配 777000 登录邮箱重置通知的账号不会被换绑。

需要给外部系统调用时，优先使用模块的 `MapEndpoints` 明确设计鉴权、限流和响应模型，
不要直接把管理 Cookie 接口暴露到公网。

## 轻量 WARP 管理 API（v1.31.83）

档案响应的 `poolEligible` 表示当前可被空闲池领取：排除尚未交付的临时档案、停止意图、
已有占用或账号绑定，且要求运行及联网检测就绪。这只是瞬时快照，领取时仍原子校验，
不能作为客户端自行复用出口的授权。`shareEligible` 则用于显式共享绑定或全局选择：已有正式
账号或全局引用不影响共享资格，未完成首连或失败清理的 claim 不可共享，运行状态仍需就绪。
v1.32.0 起，已有 `FirstBoundAtUtc` 的专属出口解除全部绑定且通过检测后，可以重新进入空闲池。
`isGlobal` 表示启用的全局引用，`usageCount` 包含全局继承使用情况；`accountCount` 和绑定账号
查询端点仅表示显式 `ProxyId` 绑定，不能用它们判定是否没有全局使用。

v1.31.82 的旧 Razor 登录/导入兼容页也使用相同的资格快照；运行器不可用、档案读取失败、
代理 ID 不匹配或存在启用的全局引用时，不计入页面空闲池。本次修复不改变公开 API 合同。

以下接口均位于已登录的 `/api/panel` 下，不接受或返回 WARP 私钥、注册
Token、SOCKS 密码或上游原始输出。

- `GET /proxies/wgcf`：返回环境是否可用及档案数组。档案包含 `profile`、`phase`、
  `registered`、`generated`、`desired`、`runtime`、`proxyId`、`accountCount`、检测状态和
  脱敏错误。v1.32.0 还返回最近检测时间 `lastTestedAtUtc` 和延迟 `lastLatencyMs`，
  检测失败时延迟为空。`phase=verifying` 表示已生成档案、正在复检或重连，
  此时 `poolEligible` 与 `shareEligible` 都是 `false`。可分配时需要 `phase=ready`、
  `runtime=listening`、`testStatus=ok`、有效的 `egressIp` 和相应的领取资格。
- `POST /proxies/wgcf`：请求体为 `{ requestId, name, acceptTerms }`。`requestId` 为 UUID，
  `acceptTerms` 必须为 `true`；`name` 可为空，服务会按 requestId 生成稳定的“轻量 WARP-XXXXXXXX”
  名称。返回已持久化的档案状态，后续以 GET 读取创建进度。同一 requestId 幂等。
- `POST /proxies/wgcf/batch`（v1.32.0 起）接收 `{ requestIds, name, acceptTerms }`。
  `requestIds` 为 1～100 个互不重复的非零 UUID 组成的数组，长度就是创建数量，`acceptTerms` 必须为 `true`。
  空名称按各自 UUID 自动生成。多项非空名称追加 `-01` 起的序号，100 项时从 `-001` 起，含序号最多 80 个字符。
  成功返回 200 和与请求顺序一致的档案数组，按档案轮询进度。无效参数返回 400，名称冲突、归属冲突、
  运行器不可用或总数将超过 100 时返回 409。校验失败整批不入队。网络中断或写入异常时按原顺序、
  原名称和原编号重试，只会补齐未写入的项，已经入队的项返回最新状态。
- `POST /proxies/wgcf/{profile}/resume`、`start`、`stop`、`test`：恢复失败档案、切换期望
  启停或执行出口检测。停止被账号、启用的全局配置或临时 claim 引用的出口返回冲突，调用方需先解除占用。
- `DELETE /proxies/wgcf/{profile}`：返回 `OperationResultDto`。检查账号、全局配置和 claim 后，
  请求停止并等待停止回执确认，再删除本地代理和档案材料。不保证注销 Cloudflare 远端注册；
  停止或清理失败保留可重试状态，调用方必须检查操作结果，不能仅根据 HTTP 成功判定已删除。

常规代理 DTO 包含可空 `managedWgcfProfile`。带该字段的代理仍不能用常规代理编辑接口改变
运行参数，启停和删除需经过上述受管生命周期检查。已有代理编号的受管出口支持批量分类；
页面批量删除将轻量项交给受管删除路径逐项处理，失败项保留并返回原因，其它可删除项继续执行。历史 `kind=warp` 记录也可进入普通删除路径；仍被账号或全局代理引用的记录返回失败原因并保留，前端不会再将其永久设为不可选。
尚未生成代理编号的档案使用相同专用删除端点，可逐项批量调用，不参与分类。

当前开发版的 `POST /proxies/batch/test` 接收 `{"proxyIds":[8,12]}`，按去重后的有效代理编号
顺序返回 `{ success, failed, items }`，每项包含 `proxyId`、`success`、`summary` 和 `error`。
单次最多 500 个编号，空选择返回 400。单项已停用、不存在、首连占用或检测异常时，其余项目继续。
内置 WARP 的批量检测和 `POST /proxies/{id}/test` 都复用档案检测入口，要求出口正在监听且
阶段为 `ready` 或 `verifying`。按编号单项检测遇到档案占用时返回 409。手动检测通过可结束验证，
页面在每批提交前跳过已知不可检测项。

统一代理列表由 `GET /proxies` 和 `GET /proxies/wgcf` 合并，以
`managedWgcfProfile` / `profile` 关联。未落库的创建中或失败档案仍需显示；同一档案
不能因已有 `proxyId` 而重复成两行。页面合表不改变 API 的运行态来源；显式共享资格与自动空闲池资格必须分别处理。

当前开发版启用[后台巡检](configuration.md#proxy-egress-maintenance)后，内置 WARP 会自动更新
`GET /proxies` 的 `lastTestedAtUtc`、`testStatus` 和 `egressIp`。档案的 `error` 优先显示生命周期
错误，其次显示最近一次检测失败原因。重连后需复测成功才恢复 `ok`。列表读取本身只查询状态。
备用出口首次试拨失败后，档案返回 `phase=verifying`、`testStatus=unknown` 和空的 `egressIp`，
领取和共享资格均为 `false`。此时常规代理记录保留上一次检测结果，以档案的资格判断能否使用。
单项、批量和后台复检都要通过该出口连接 Telegram 才能解除待确认状态。空闲出口连续 3 轮
全量巡检重连失败后，档案返回 `phase=stopped`、`desired=false`，`error` 说明自动停止原因。
调用档案的 `start` 接口可重新启动并验证。

运行中的正式账号若从专属 WARP 切换到备用出口，账号的 `proxyId` 及两行 `accountCount` 会随之变化。
已打开的绑定弹窗仍须提交原路由快照，并在冲突时重新获取当前绑定。

账号登录（手机和二维码）、导入（表单或 StringSession）及单/批账号代理绑定的
`warp_per_account` 新增 `acceptWarpTerms` 与可选 `warpRequestId`，前者必须显式为 `true`。
v1.32.0 的手动登录页选择该策略时自动携带标志，导入和账号代理绑定仍要求勾选。
`warpRequestId` 省略时由服务端生成；提供时必须为非零 UUID，空字符串、空白和非法值返回 400。
登录清理失败会保留会话占用供后台重试；取消或重置返回明确失败，不能视为出口已停止。
旧 `POST /proxies/warp` 请求改为 `{name, requestId, acceptWarpTerms, protocol:"socks5"}`，
返回档案而非代理 DTO，通过 `GET /proxies/wgcf` 等待完成。旧容器状态与维护接口已撤除。
首次连接期间的出口不可由其它流程绑定、恢复或启停；内部归属 token 不接受公开提交。

## 代理重命名（v1.31.86）

`PUT /api/panel/proxies/{id}/name`，沿用管理员鉴权，请求体为 `{"name":"新名称"}`。
名称去除首尾空白后必须是 1–80 个字符。成功返回 `{"success":true,"message":"代理名称已更新"}`；
名称无效返回 400，代理不存在返回 404。适用于已落库代理，包括普通、Resin、外部 WireGuard、
受管轻量 WARP 以及旧代理记录；未落库档案没有可用编号，不能调用。

接口只修改显示名称与更新时间，不改变运行器、连接参数、凭据、分类或账号/全局引用。
操作可重复提交同一名称；请求超时先重新查询代理列表核对结果。轻量运行态同时以数据库名称显示，
重启或恢复后保持新名称。升级无需迁移数据，回滚保留数据卷；旧版未提供该接口。
