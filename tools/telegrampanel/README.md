# telegrampanel

Telegram Panel 开放接口的命令行工具。运行时通过 Python 标准库请求面板接口。

## 运行与安装

从 `dev` 分支安装需要 Git、Python 3.8 或更高版本和 pip。首次安装时，在存放项目的目录打开终端。

如果在同一个 Python 环境中安装过旧版 `tgpanel` 包，先用 `python -m pip uninstall tgpanel` 卸载旧包。
新包同时提供 `telegrampanel` 和 `tgpanel` 两个命令，已有脚本可以沿用旧命令。

**Bash**

```bash
git clone --branch dev --depth 1 https://github.com/moeacgx/Telegram-Panel.git
cd Telegram-Panel/tools/telegrampanel
python3 -m pip install .
telegrampanel --help
```

**PowerShell**

```powershell
git clone --branch dev --depth 1 https://github.com/moeacgx/Telegram-Panel.git
cd Telegram-Panel/tools/telegrampanel
python -m pip install .
telegrampanel --help
```

已有对应版本的源码时，从仓库根目录运行 `cd tools/telegrampanel`，再执行安装命令。
也可以在此目录直接运行 `python telegrampanel.py --help`。如果提示找不到命令，检查当前 Python 环境的脚本目录是否在 `PATH` 中。

## 环境变量

| 变量 | 说明 |
| --- | --- |
| `TGPANEL_URL` | 面板根地址，如 `https://panel.example.com`（必需，如带 `/api/v1` 会自动去掉重复前缀） |
| `TGPANEL_TOKEN` | 面板 API 令牌（必需），以 `Authorization: Bearer <token>` 发送 |
| `TGPANEL_TIMEOUT` | 请求超时秒数，默认 30 |

令牌只从环境变量读取，不提供命令行参数；重定向会被拒绝跟随，避免把 Authorization 头带到其他地址；错误信息和输出中出现令牌时会被替换为 `***`。

## 分类、分组和面板管理

适用于含面板操作目录的开发版。升级命令行后配置对应权限的令牌。以下示例中分组 ID 和资源 ID 请替换为面板实际返回值。

```bash
telegrampanel channel-group-create --name 周报
telegrampanel channel-set-group --channel 35 --channel-group-id 8
telegrampanel channels-set-group --ids '[35,36]' --channel-group-id 8
telegrampanel account-category-create --name 运营
telegrampanel group-category-update --id 12 --description 讨论组
telegrampanel panel-actions --search 频道分组
telegrampanel panel-actions --action 'GET /channel-groups'
telegrampanel panel-query --action 'GET /channel-groups'
```

`panel-actions`、`panel-query` 和 `panel-execute` 需要单独的面板业务管理授权。参数中的对象和数组按 JSON 传入，也可通过 `--args` 一次提供。写操作会自动生成请求编号。若没有对应命令，运行 `telegrampanel context --json` 核对授权，并检查客户端和面板版本。回滚时撤销管理令牌，再切回原版本。

## 动态驱动

普通命令先请求 `GET /api/v1/context` 获取授权目录。`context --compact --json` 直接查询精简摘要，适合只需要账号和权限的助手。完整摘要示例如下。

```json
{
  "accounts": [{"id": 128, "nickname": "运营助手"}],
  "account_ids": [128],
  "scopes": ["accounts:read", "messages:send"],
  "tools": ["telegram_accounts", "telegram_send"],
  "operations": [
    {
      "name": "telegram_send",
      "method": "POST",
      "path": "/accounts/{account}/messages",
      "description": "发送消息",
      "scope": "messages:send",
      "inputSchema": {
        "type": "object",
        "properties": {
          "account": { "type": "integer" },
          "chat": { "type": "string" },
          "text": { "type": "string" },
          "request_id": { "type": "string" }
        },
        "required": ["account", "chat", "text", "request_id"]
      }
    }
  ]
}
```

命令由 `operations` 生成：

- 内置命令：`context`、`accounts`、`me`、`chats`、`hist`、`send`、`reply`、`new-channel`、`new-group`、`call`。
- 其余操作：去掉 `telegram_` 前缀，下划线换成短横线（如 `telegram_channel_set_group` → `channel-set-group`）。字段选项同样把下划线换成短横线（`--channel-group-id`），也可用 `--args '<JSON 对象>'` 直接传 snake_case 字段。
- 请求：统一前缀 `/api/v1`；替换 `{参数}` 路径参数后，GET 走 query，POST 走 JSON body，字段保持 snake_case。
- 写操作自动附带 `request_id`。可用 `--request-id <ID>` 指定，省略时生成 UUID。失败时 stderr 会根据错误码提示如何处理。
- 账号：`--account <稳定数字ID>` 指定；省略时如果 `account_ids` 只有一个账号则自动使用，多个账号时会列出可选 ID 并要求指定。

## 命令

```text
telegrampanel context [--compact] [--json]
telegrampanel accounts [--json]
telegrampanel me [--account <ID>] [--json]
telegrampanel chats [-u|--unread-only] [--account <ID>] [--json]
telegrampanel hist <chat> [limit] [--account <ID>] [--json]
telegrampanel send <chat> <text...> [--account <ID>] [--request-id <ID>] [--json]
telegrampanel reply <chat> <msg_id> <text...> [--account <ID>] [--request-id <ID>] [--json]
telegrampanel new-channel <title> [--at ISO时间] [--account <ID>] [--request-id <ID>] [--json]
telegrampanel call <工具名> --args '<JSON 对象>' [--account <ID>] [--request-id <ID>] [--json]
```

参数约定：`account` 为整数；`chat`、`title` 为字符串；`limit` 为正整数；`unread_only` 为布尔（`-u` / `--unread-only` / `--no-unread-only`）；`at` 可选，必须是带时区的 ISO 8601 时间（如 `2030-01-01T12:00:00+08:00`）。

`send` / `reply` 的 `<text...>` 多段文本以空格连接；文本以 `-` 开头时请用 `--` 分隔选项与文本。`reply` 调用 `telegram_send` 并传入 `reply_to=<msg_id>`。

## 示例

```bash
export TGPANEL_URL=http://127.0.0.1:8080
export TGPANEL_TOKEN=your-token

telegrampanel context --json
telegrampanel accounts --json
telegrampanel chats -u --account 128 --json
telegrampanel hist @demo_user 20 --account 128 --json
telegrampanel send @demo_user "hello world" --request-id send-20261228-001 --json
telegrampanel reply @demo_user 42 "收到" --account 128 --json
telegrampanel new-channel "测试频道" --at 2030-01-01T12:00:00+08:00 --account 128
telegrampanel channels --account 128 --role creator
telegrampanel channel-post --account 128 --channel 35 --text "本周动态"
telegrampanel group-send --account 128 --group 36 --text "大家好"
telegrampanel call telegram_send --args '{"account":128,"chat":"@demo_user","text":"hello"}' --json
telegrampanel send --help
```

定时创建频道或群组返回 `task_id`，执行结果在面板任务中心查看。CLI 与 API、MCP 共享业务目录。代理、设备、系统设置、备份、模块、重启和任务管理仅在后台操作。

## 指定群和私聊的消息助手

适用于基于 v1.31.91 的消息助手开发版。先在面板为执行账号单独授权目标群或已有私聊。
用 `context --json` 核对 `message_targets`，群使用面板主键，私聊使用 Telegram 数字用户 ID。示例 ID 需替换成授权范围内的实际值。

```bash
telegrampanel context --compact --json
telegrampanel group-mentions --account 128 --limit 10 --json
telegrampanel group-message-context --account 128 --group 36 --message-id 4242 --around 2 --json
telegrampanel group-messages-search --account 128 --group 36 --query 安装包 --sender-id 12345 --since 2026-10-01T09:00:00+08:00 --json
telegrampanel direct-messages-search --account 128 --user-id 12345 --query 订单 --json
telegrampanel direct-message-context --account 128 --user-id 12345 --message-id 42 --around 0 --json
```

未读汇总部分失败时，先处理成功结果，检查 `errors` 和 `next_cursor`。翻页时保留搜索条件并追加 `--cursor`。
要持续接收来信，为每个会话指定固定的 `--subscription`。首次带 `--since` 补读历史，省略它从当前末尾开始。

```bash
telegrampanel messages-wait-new --account 128 --group 36 --subscription support --timeout 0 --json
telegrampanel messages-wait-new --account 128 --group 36 --subscription support --cursor '<上页的 next_cursor>' --json
telegrampanel direct-messages-wait-new --account 128 --user-id 12345 --subscription inbox --timeout 15 --json
```

每页处理成功后再保存 `next_cursor`。若 `has_more=true`，继续取下一页。若 `timed_out=true`，沿用返回的进度再次等待。
若 `history_gap` 有值，上页的定位消息已不可见，先核对从 `anchor_message_id` 到 `first_returned_message_id` 的记录。
`TGPANEL_TIMEOUT` 应大于 `--timeout` 并留出查询 Telegram 的时间。遇到 `invalid_cursor` 时核对令牌、账号、目标和订阅。

指定发送和受限回复用各自的令牌。以下命令仅预览，检查 `allowed`、`rule`、`target`、`original` 和 `text`。

```bash
telegrampanel message-preview --account 128 --user-id 12345 --text '已收到' --json
telegrampanel reply-preview --account 128 --group 36 --reply-to 4242 --text '请查看群公告' --json
```

确认发送时，将 `message-preview` 改为 `message-send-target`，或将 `reply-preview` 改为 `guarded-reply`，附上便于重试的 `--request-id`。
前者需要 `messages:target:send`，后者需要 `messages:reply`，且必须指定 `--reply-to`。普通私聊的 `reply` 仍使用 `messages:send`。
成功后核对 `message_id`。回滚时先暂停助手、撤销新令牌，再恢复配套版本的服务端与命令行工具。

## 输出与退出码

- 成功结果写 stdout；默认是缩进的 JSON，加 `--json` 输出 JSON。
- 错误写 stderr。`--json` 模式返回 `error`、服务端错误码 `error_code`、HTTP 状态 `status` 和请求编号 `request_id`。服务端给出 `retryable`、`retry_after`（秒）或 `rule` 时一并返回。受限回复的预览被规则拦截时，读取成功响应中的 `allowed=false` 和 `rule`。
- 退出码：`0` 成功；`1` 接口/HTTP/内部错误；`2` 用法或配置错误；`3` 网络失败；`130` 用户中断。
- 网络中断、HTTP 5xx 或 `outcome_unknown` 时先核对结果。再次查询须保留原参数和 `--request-id <编号>`。
- 收到 `request_id_conflict` 先核对原请求。修正参数或补充 `confirm_risk=true` 后使用新编号，可省略 `--request-id` 让 CLI 自动生成。
