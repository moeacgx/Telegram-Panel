import type { OpenApiOperation } from '@/api/types'

const origin = window.location.origin
const mcpUrl = `${origin}/mcp`
const apiBase = `${origin}/api/v1`
const authHeader = '  -H "Authorization: Bearer $TGPANEL_TOKEN"'
const commandSeparator = ' \\\n'

export const guides = [
  {
    id: 'mcp',
    label: 'MCP 接入',
    title: '连接 AI 助手',
    description: '让 Cursor 或 Codex 查看群里的未读提及、查找原文，或按授权执行操作。',
    addressLabel: '当前面板 MCP 地址',
    address: mcpUrl,
    addressHint: '使用 Streamable HTTP，连接状态请在客户端确认。',
    hint: '客户端读取本机环境变量，配置中只保留变量名。',
    verify: '调用 telegram_context，传入 compact=true 核对账号和权限。需要完整工具目录时省略该参数。',
    clients: [
      {
        label: 'Cursor',
        file: 'mcp.json',
        title: 'Cursor MCP 配置 · JSON',
        step: '将配置合并到 ~/.cursor/mcp.json，重新加载 Cursor。',
        code: JSON.stringify({
          mcpServers: {
            telegram: { url: mcpUrl, headers: { Authorization: 'Bearer ${env:TGPANEL_TOKEN}' } },
          },
        }, null, 2),
      },
      {
        label: 'Codex',
        file: 'config.toml',
        title: 'Codex MCP 配置 · TOML',
        step: '将配置加入 ~/.codex/config.toml，重启 Codex。',
        code: [
          '[mcp_servers.telegram]',
          `url = "${mcpUrl}"`,
          'bearer_token_env_var = "TGPANEL_TOKEN"',
        ].join('\n'),
      },
    ],
  },
  {
    id: 'http',
    label: 'HTTP API',
    title: '连接外部程序',
    description: '通过 HTTP 接口读取面板数据，或以指定账号执行操作。',
    addressLabel: 'HTTP API 根地址',
    address: apiBase,
    addressHint: '每次请求都使用 Bearer 令牌认证。',
    hint: '用同一枚令牌请求 GET /openapi.json，获取授权范围内的接口定义。',
    verify: '核对精简摘要中的账号和权限。请求完整目录时省略 compact=true。',
    clients: [
      {
        label: 'cURL',
        file: 'GET /context?compact=true',
        title: '获取授权范围 · Shell',
        step: '在终端运行示例，确认请求带有 Authorization 请求头。',
        code: [`curl -sS "${apiBase}/context?compact=true"`, authHeader].join(commandSeparator),
      },
      {
        label: 'Python',
        file: 'GET /context?compact=true',
        title: '获取授权范围 · Python',
        step: '使用 Python 3 运行示例，程序从环境变量读取令牌。',
        code: [
          'import json, os',
          'from urllib.request import Request, urlopen',
          '',
          `url = "${apiBase}/context?compact=true"`,
          'token = os.environ["TGPANEL_TOKEN"]',
          'req = Request(url, headers={',
          '    "Authorization": f"Bearer {token}"',
          '})',
          'with urlopen(req) as response:',
          '    print(json.load(response))',
        ].join('\n'),
      },
    ],
  },
  {
    id: 'cli',
    label: '命令行',
    title: '使用 telegrampanel 命令行',
    description: '在终端查看账号、整理频道，也可以将命令放进自己的运维脚本。',
    addressLabel: '面板根地址',
    address: origin,
    addressHint: '将此地址保存为环境变量 TGPANEL_URL。',
    hint: '首次安装需要 Git、Python 3.8 或更高版本和 pip。已安装的用户可从设置面板地址开始。',
    verify: '运行 telegrampanel context --compact --json，核对账号和权限。',
    clients: ['Bash', 'PowerShell'].map(label => ({
      label,
      file: label,
      title: '安装与首次调用',
      step: '克隆 dev 分支，进入 tools/telegrampanel 目录，安装命令行工具。',
      code: [
        'git clone --branch dev --depth 1 https://github.com/moeacgx/Telegram-Panel.git',
        'cd Telegram-Panel/tools/telegrampanel',
        label === 'Bash' ? 'python3 -m pip install .' : 'python -m pip install .',
        '',
        label === 'Bash' ? `export TGPANEL_URL="${origin}"` : `$env:TGPANEL_URL = "${origin}"`,
        'telegrampanel context --compact --json',
      ].join('\n'),
    })),
  },
]

export type ApiGuide = typeof guides[number]
export type GuideClient = ApiGuide['clients'][number]

export const rules = [
  '可用工具由令牌权限决定，账号操作限于已授权的账号。机器人和字典权限适用于整个面板。',
  '消息助手需单独授权账号和会话。群组使用面板群 ID，私聊使用 Telegram 用户 ID 字符串。',
  '写操作使用唯一的 request_id。网络中断后，使用相同编号和参数重试。',
  '定时创建频道或群组时，at 需包含时区。在面板任务中心查看执行结果。',
]

export function guideSteps(guide: ApiGuide, client: GuideClient) {
  return [
    '为需要使用的账号创建访问令牌，选择操作权限。',
    ...(guide.id === 'cli'
      ? [client.step, '将令牌保存到本机环境变量 TGPANEL_TOKEN，并设置面板地址 TGPANEL_URL。']
      : [`将令牌保存到本机环境变量 TGPANEL_TOKEN。${client.step}`]),
    guide.verify,
  ]
}

export function instructions(guide: ApiGuide, client: GuideClient) {
  return [
    `Telegram Panel · ${guide.label} · ${client.label}`,
    `${guide.addressLabel}  ${guide.address}`,
    ...guideSteps(guide, client).map((step, index) => `${index + 1}. ${step}`),
    '', client.file, client.code, '', guide.hint, ...rules,
  ].join('\n')
}

export interface RequestExample {
  name: string
  title: string
  args: Record<string, string | number | boolean>
  cli: string
  result: string
}

export const examples: RequestExample[] = [
  {
    name: 'telegram_accounts', title: '查看授权账号', args: {},
    cli: 'telegrampanel accounts --json',
    result: '从返回的账号列表选择稳定的 id，后续请求使用该值。',
  },
  {
    name: 'telegram_group_mentions', title: '查看群提及和回复',
    args: { account: 128, limit: 20 },
    cli: 'telegrampanel group-mentions --account 128 --limit 20 --json',
    result: '汇总该账号已授权群中的未读提及和回复。可以传 group 指定一个群。用返回的群和消息 ID 查看前后文。',
  },
  {
    name: 'telegram_group_message_context', title: '查看群消息前后文',
    args: { account: 128, group: 36, message_id: 4242, around: 2 },
    cli: 'telegrampanel group-message-context --account 128 --group 36 --message-id 4242 --around 2 --json',
    result: '将 group 和 message_id 替换为提醒中的面板群 ID 和原消息 ID。around 指定前后各取几条，设为 0 只取原文。',
  },
  {
    name: 'telegram_group_messages_search', title: '搜索群消息',
    args: { account: 128, group: 36, query: '安装包', sender_id: '12345', limit: 20 },
    cli: 'telegrampanel group-messages-search --account 128 --group 36 --query 安装包 --sender-id 12345 --limit 20 --json',
    result: '在授权群里按关键词和发件人搜索。可用带时区的 since 和 until 限定起止时间，用返回的 next_cursor 续页。',
  },
  {
    name: 'telegram_direct_messages_search', title: '搜索指定私聊',
    args: { account: 128, user_id: '12345', query: '安装包', limit: 20 },
    cli: 'telegrampanel direct-messages-search --account 128 --user-id 12345 --query 安装包 --limit 20 --json',
    result: 'user_id 填写授权私聊对象的 Telegram 用户 ID。返回的消息 ID 可用于读取原文和前后文。',
  },
  {
    name: 'telegram_direct_message_context', title: '查看私聊原文',
    args: { account: 128, user_id: '12345', message_id: 4242, around: 0 },
    cli: 'telegrampanel direct-message-context --account 128 --user-id 12345 --message-id 4242 --around 0 --json',
    result: '读取指定私聊中的原消息。需要前后文时，将 around 设为每侧要读取的条数。',
  },
  {
    name: 'telegram_messages_wait_new', title: '续读群消息',
    args: { account: 128, group: 36, subscription: 'support', limit: 100, timeout: 15 },
    cli: 'telegrampanel messages-wait-new --account 128 --group 36 --subscription support --limit 100 --timeout 15 --json',
    result: '等待一个授权群的新消息。首次可用 since 指定起点。每页默认 100 条，等待时间最长 20 秒。',
  },
  {
    name: 'telegram_direct_messages_wait_new', title: '续读指定私聊',
    args: { account: 128, user_id: '12345', subscription: 'support', limit: 100, timeout: 15 },
    cli: 'telegrampanel direct-messages-wait-new --account 128 --user-id 12345 --subscription support --limit 100 --timeout 15 --json',
    result: '等待一个授权私聊的新消息。首次可用 since 指定起点。每页默认 100 条，等待时间最长 20 秒。',
  },
  {
    name: 'telegram_message_preview', title: '预览指定目标发送',
    args: { account: 128, user_id: '12345', text: '收到，我来核对。', request_id: 'target-preview-01' },
    cli: 'telegrampanel message-preview --account 128 --user-id 12345 --text "收到，我来核对。" --json',
    result: '只预览发件账号、目标和内容。发到群里时用 group 替换 user_id，两者只能填一个。可用 reply_to 引用原消息。',
  },
  {
    name: 'telegram_message_send_target', title: '向指定目标发送',
    args: { account: 128, user_id: '12345', text: '收到，我来核对。', request_id: 'target-send-01' },
    cli: 'telegrampanel message-send-target --account 128 --user-id 12345 --text "收到，我来核对。" --json',
    result: '会实际发送消息。请先预览并确认账号与目标。每次新发送使用新的 request_id，命令行会自动生成。',
  },
  {
    name: 'telegram_reply_preview', title: '预览受限回复',
    args: { account: 128, group: 36, reply_to: 4242, text: '收到，我来核对。', request_id: 'reply-preview-01' },
    cli: 'telegrampanel reply-preview --account 128 --group 36 --reply-to 4242 --text "收到，我来核对。" --json',
    result: '用 reply_to 指定来信 ID。检查原文和草稿，若 allowed 为 false，查看 rule 和 message。回复私聊时用 user_id 替换 group。',
  },
  {
    name: 'telegram_guarded_reply', title: '发送受限回复',
    args: { account: 128, group: 36, reply_to: 4242, text: '收到，我来核对。', request_id: 'guarded-reply-01' },
    cli: 'telegrampanel guarded-reply --account 128 --group 36 --reply-to 4242 --text "收到，我来核对。" --json',
    result: '会实际回复指定来信。请先预览，发送时会再次检查授权和回复策略。每次新回复使用新的 request_id，命令行会自动生成。',
  },
  {
    name: 'telegram_context', title: '查看精简授权摘要', args: { compact: true },
    cli: 'telegrampanel context --compact --json',
    result: '查看授权账号和权限。省略 compact 参数可同时获取完整工具目录。',
  },
  {
    name: 'telegram_send', title: '发送私聊',
    args: { account: 128, chat: '@demo_user', text: '你好', request_id: 'welcome-01' },
    cli: 'telegrampanel send @demo_user 你好 --account 128 --request-id welcome-01',
    result: '成功后返回 message_id。请把账号、接收人和请求编号替换为实际值。',
  },
  {
    name: 'telegram_new_channel', title: '定时创建频道',
    args: { account: 128, title: '每周动态', at: '2030-01-01T09:00:00+08:00', request_id: 'weekly-01' },
    cli: [
      'telegrampanel new-channel 每周动态 --account 128',
      '  --at 2030-01-01T09:00:00+08:00',
      '  --request-id weekly-01',
    ].join(commandSeparator),
    result: '请替换账号、带时区的未来时间和请求编号。提交后返回 task_id，可在面板任务中心跟踪。',
  },
  {
    name: 'telegram_channel_group_create', title: '创建频道分组', args: { name: '周报', request_id: 'group-01' },
    cli: 'telegrampanel channel-group-create --name 周报 --request-id group-01',
    result: '返回新分组的 ID，可用于把指定频道移入分组。',
  },
]

export function requestCode(example: RequestExample, op: OpenApiOperation, format: string, resume = false) {
  if (format === 'cli') return resume ? example.cli + ' --cursor CURSOR' : example.cli
  const args = { ...example.args }
  if (resume) args.cursor = 'CURSOR'
  if (format === 'mcp') {
    return JSON.stringify({
      jsonrpc: '2.0', id: 2, method: 'tools/call',
      params: { name: op.name, arguments: args },
    }, null, 2)
  }
  // 路径参数只替换一次，剩余参数按请求方式放入查询串或 JSON 正文。
  const path = op.path.replace(/\{(\w+)\}/g, (_, key: string) => {
    delete args[key]
    return encodeURIComponent(String(example.args[key]))
  })
  const url = new URL(apiBase + path)
  if (op.method === 'GET') {
    for (const [key, value] of Object.entries(args)) url.searchParams.set(key, String(value))
  }
  const lines = [`curl -sS "${url}"`, authHeader]
  if (op.method === 'POST') {
    lines.push('  -H "Content-Type: application/json"', `  -d '${JSON.stringify(args, null, 2)}'`)
  }
  return lines.join(commandSeparator)
}
