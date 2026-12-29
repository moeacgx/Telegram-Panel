import type { AccountListItem } from '@/api/types'

const transientTelegramStatusMarkers = [
  '连接失败',
  '无法连接',
  '连接异常',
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

export function isInconclusiveTelegramStatus(summary?: string | null) {
  const normalized = (summary || '').trim()
  return isTransientTelegramStatus(normalized)
    || inconclusiveTelegramStatusMarkers.some((marker) => normalized.includes(marker))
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
