import type { AccountListItem } from '@/api/types'

const transientTelegramStatusMarkers = [
  '连接失败',
  '无法连接',
  '连接异常',
  '代理失效',
  '代理异常',
  '网络异常',
  '请求超时',
  '刷新失败',
]

const inconclusiveTelegramStatusMarkers = [
  '创建频道探测失败',
  '无法获取账号资料',
  '已取消',
  '触发限流',
  'Telegram API 配置无效',
  '账号触发 Telegram 风控',
]

export function isTransientTelegramStatus(summary?: string | null) {
  const normalized = (summary || '').trim()
  return normalized.length > 0
    && transientTelegramStatusMarkers.some((marker) => normalized.includes(marker))
}

/** 账号列表与导入页共用诊断标签。旧记录和未知错误需要重新检测。 */
export function telegramStatusDisplay(row: AccountListItem): {
  text: string
  type: 'info' | 'warning' | 'success' | 'danger'
} {
  const summary = row.telegramStatusSummary?.trim()
  if (!summary) return { text: '未检测', type: 'info' }
  if (isTransientTelegramStatus(summary)) return { text: '连接异常', type: 'warning' }
  if (inconclusiveTelegramStatusMarkers.some(marker => summary.includes(marker))) {
    return { text: '检测异常', type: 'warning' }
  }
  if (row.telegramStatusOk === false && row.telegramStatusCheckedAtUtc
    && (!row.lastLoginAt || Date.parse(row.lastLoginAt) <= Date.parse(row.telegramStatusCheckedAtUtc))) {
    if (summary === '账号被封禁（Telegram 已确认）') return { text: '已封禁', type: 'danger' }
    if (summary === '账号已注销（Telegram 已确认）') return { text: '已注销', type: 'danger' }
  }
  if (summary.startsWith('需要两步验证')) return { text: '需两步验证', type: 'warning' }
  if (summary.startsWith('Session ') || summary === '未恢复登录') return { text: '会话异常', type: 'warning' }
  if (summary.startsWith('账号受限')) return { text: '账号受限', type: 'warning' }
  if (summary.startsWith('账号被冻结')) return { text: '接口冻结', type: 'warning' }
  if (row.telegramStatusOk && summary === '正常') return { text: '正常', type: 'success' }
  return { text: '待复查', type: 'warning' }
}

/** 只看当前路由的检测结果。普通超时不能证明代理失效，换绑后也不能沿用旧代理的报错。 */
export function failedAccountProxy(row: AccountListItem) {
  const proxy = row.proxy ?? (row.useGlobalProxy ? row.globalProxyStatus : null)
  if (!row.isActive || !proxy) return null

  // 封禁、Session 失效、限流等已有明确原因的状态优先展示。
  const summary = row.telegramStatusSummary?.trim()
  if (summary && summary !== '正常' && !isTransientTelegramStatus(summary)) return null
  if (proxy.isEnabled === false) return proxy
  // MTProxy 不支持 HTTP 出口检测，探测失败不能作为断线依据。
  if (proxy.protocol === 'mtproto') return null
  return ['fail', 'failed', 'error'].includes(proxy.testStatus?.trim().toLowerCase()) ? proxy : null
}
