import type { AccessTokenItem, AccessTokenMessageTarget, AccessTokenReplyPolicy } from '@/api/types'

export const messageScope = {
  groups: 'groups:messages:read',
  direct: 'messages:direct:read',
  send: 'messages:target:send',
  reply: 'messages:reply',
}

export const messageOptions = [
  { key: messageScope.groups, label: '读取指定群的消息' },
  { key: messageScope.direct, label: '读取指定私聊的消息' },
  { key: messageScope.send, label: '向指定目标发送' },
  { key: messageScope.reply, label: '受限自动回复' },
]

export function isMessageScope(key: string) {
  return messageOptions.some(option => option.key === key)
}

export function messageDisabled(key: string, selected: string[]) {
  if (key !== messageScope.send && key !== messageScope.reply) return false
  if (!selected.includes(messageScope.groups) && !selected.includes(messageScope.direct)) return true
  return selected.includes(key === messageScope.send ? messageScope.reply : messageScope.send)
}

export function conflictsWithMessages(key: string, selected: string[]) {
  if (!selected.length) return false
  if (['panel:admin', 'messages:send', 'groups:send', 'channels:post'].includes(key)) return true
  return selected.includes(messageScope.direct) && ['messages:read', 'chats:read'].includes(key)
}

export const replyFields = [
  { key: 'maxLength', label: '每条最多字数', max: 4096 },
  { key: 'minIntervalSeconds', label: '最短间隔（秒）', max: 86400 },
  { key: 'maxPerHour', label: '每小时最多条数', max: 1000 },
  { key: 'humanPauseMinutes', label: '人工接管后暂停（分钟）', max: 1440 },
] as const

export function defaultReplyPolicy(): AccessTokenReplyPolicy {
  return {
    maxLength: 500, minIntervalSeconds: 60, maxPerHour: 20, humanPauseMinutes: 30,
    mentionsOnly: true, paused: false,
  }
}

export interface MessageSelection {
  groupIds: number[]
  userIds: string
}

export function userIdList(input: string) {
  return [...new Set(input.split(/[\n,，]/).map(id => id.trim()).filter(Boolean))]
}

// Telegram 用户 ID 始终以十进制字符串处理，避免经过 JavaScript 数字时丢失精度。
function validUserId(id: string) {
  return /^[1-9]\d{0,18}$/.test(id) && (id.length < 19 || id <= '9223372036854775807')
}

export function collectMessageTargets(
  selections: Record<number, MessageSelection>,
  readGroups: boolean,
  readDirect: boolean,
): AccessTokenMessageTarget[] | string {
  const targets: AccessTokenMessageTarget[] = []
  for (const [key, selection] of Object.entries(selections)) {
    const accountId = Number(key)
    if (readGroups) {
      for (const groupId of selection.groupIds) targets.push({ accountId, groupId })
    }
    if (readDirect) {
      for (const userId of userIdList(selection.userIds)) {
        if (!validUserId(userId)) return `请检查账号 ID ${accountId} 的私聊目标，Telegram 用户 ID 应为正整数`
        targets.push({ accountId, userId })
      }
    }
  }
  if (readGroups && !targets.some(target => target.groupId)) return '请至少选择一个允许读取的群组'
  if (readDirect && !targets.some(target => target.userId)) return '请至少填写一个允许读取的私聊用户 ID'
  return targets
}

export function tokenAccounts(token: AccessTokenItem) {
  const accounts = new Map(token.accountIds.map(id => [id, { id, groupIds: [] as number[], userIds: [] as string[] }]))
  for (const target of token.messageTargets ?? []) {
    const account = accounts.get(target.accountId)
    if (target.groupId != null) account?.groupIds.push(target.groupId)
    else account?.userIds.push(target.userId)
  }
  return [...accounts.values()]
}
