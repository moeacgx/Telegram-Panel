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
    description: '让 Cursor 或 Codex 读取授权账号、发送私聊，或按计划创建频道。',
    addressLabel: '当前面板 MCP 地址',
    address: mcpUrl,
    addressHint: '使用 Streamable HTTP，连接状态请在客户端确认。',
    hint: '客户端读取本机环境变量，配置中只保留变量名。',
    verify: '在客户端调用 telegram_context，核对授权账号和可用工具。',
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
    verify: '检查响应中的 account_ids 和 operations，确认账号和操作权限。',
    clients: [
      {
        label: 'cURL',
        file: 'GET /context',
        title: '获取授权范围 · Shell',
        step: '在终端运行示例，确认请求带有 Authorization 请求头。',
        code: [`curl -sS "${apiBase}/context"`, authHeader].join(commandSeparator),
      },
      {
        label: 'Python',
        file: 'GET /context',
        title: '获取授权范围 · Python',
        step: '使用 Python 3 运行示例，程序从环境变量读取令牌。',
        code: [
          'import json, os',
          'from urllib.request import Request, urlopen',
          '',
          `url = "${apiBase}/context"`,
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
    verify: '运行 telegrampanel accounts --json，核对返回的账号列表。',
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
        'telegrampanel context --json',
        'telegrampanel accounts --json',
      ].join('\n'),
    })),
  },
]

export type ApiGuide = typeof guides[number]
export type GuideClient = ApiGuide['clients'][number]

export const rules = [
  '可用工具由令牌权限决定，账号操作限于已授权的账号。机器人和字典权限适用于整个面板。',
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
  args: Record<string, string | number>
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

export function requestCode(example: RequestExample, op: OpenApiOperation, format: string) {
  if (format === 'cli') return example.cli
  if (format === 'mcp') {
    return JSON.stringify({
      jsonrpc: '2.0', id: 2, method: 'tools/call',
      params: { name: op.name, arguments: example.args },
    }, null, 2)
  }
  // HTTP 路径参数不重复放入 JSON 正文。MCP 则使用完整参数集。
  const body = { ...example.args }
  const path = op.path.replace(/\{(\w+)\}/g, (_, key: string) => {
    delete body[key]
    return encodeURIComponent(example.args[key])
  })
  const lines = [`curl -sS "${apiBase}${path}"`, authHeader]
  if (op.method === 'POST') {
    lines.push('  -H "Content-Type: application/json"', `  -d '${JSON.stringify(body, null, 2)}'`)
  }
  return lines.join(commandSeparator)
}
