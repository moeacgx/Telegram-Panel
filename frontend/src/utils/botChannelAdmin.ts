import type { BotAdminRightsPayload, BotChannelAdminPermission, BotChannelListItem, BotManagementItem } from '@/api/types'

export function sharedChannelBots(rows: BotChannelListItem[], bots: BotManagementItem[]) {
  const enabled = new Set(bots.filter(bot => bot.isActive).map(bot => bot.id))
  return rows[0].boundBots.filter(bot => enabled.has(bot.id)
    && rows.every(row => row.boundBots.some(binding => binding.id === bot.id)))
}

// 账号任务使用 AdminRights 位掩码，机器人任务使用 Bot API 开关。管理频道没有对应的账号权限位。
export const adminRights = [
  { key: 'manageChat', label: '管理频道', bit: 0 },
  { key: 'changeInfo', label: '修改信息', bit: 1 },
  { key: 'postMessages', label: '发布消息', bit: 2 },
  { key: 'editMessages', label: '编辑消息', bit: 4 },
  { key: 'deleteMessages', label: '删除消息', bit: 8 },
  { key: 'inviteUsers', label: '邀请用户', bit: 32 },
  { key: 'restrictMembers', label: '封禁成员', bit: 16 },
  { key: 'pinMessages', label: '置顶消息', bit: 64 },
  { key: 'manageCall', label: '语音 / 直播', bit: 128 },
  { key: 'promoteMembers', label: '添加管理员', bit: 256 },
  { key: 'anonymous', label: '匿名', bit: 512 },
  { key: 'manageTopics', label: '管理话题', bit: 1024 },
] as const

export type AdminRight = typeof adminRights[number]
export type AdminRightKey = AdminRight['key']
export const accountRights = adminRights.filter(right => right.key !== 'manageChat')
export const botRights = adminRights.filter((right): right is Extract<AdminRight, { key: keyof BotAdminRightsPayload }> =>
  right.key !== 'manageCall' && right.key !== 'anonymous' && right.key !== 'manageTopics')

export function canGrant(item: BotChannelAdminPermission, right: AdminRight) {
  return right.key === 'manageChat' ? item.canManageChat : Boolean(item.rights & right.bit)
}

export function accountRightsMask(keys: AdminRightKey[]) {
  return accountRights.reduce((mask, right) => keys.includes(right.key) ? mask | right.bit : mask, 0)
}

export function botRightsPayload(keys: AdminRightKey[]): BotAdminRightsPayload {
  return {
    manageChat: keys.length > 0,
    changeInfo: keys.includes('changeInfo'),
    postMessages: keys.includes('postMessages'),
    editMessages: keys.includes('editMessages'),
    deleteMessages: keys.includes('deleteMessages'),
    inviteUsers: keys.includes('inviteUsers'),
    restrictMembers: keys.includes('restrictMembers'),
    pinMessages: keys.includes('pinMessages'),
    promoteMembers: keys.includes('promoteMembers'),
  }
}
