import { reactive } from 'vue'

export type AvatarKind = 'account' | 'bot' | 'channel' | 'group' | 'bot-channel'

// 详情、列表和下拉选项共用版本。单项编辑只刷新对应对象，整批同步按类型刷新。
const revisions = reactive(new Map<string, number>())

export function refreshAvatar(kind: AvatarKind, id?: number) {
  const key = id ? kind + ':' + id : kind
  revisions.set(key, (revisions.get(key) || 0) + 1)
}

export function avatarUrl(kind: AvatarKind, id?: number | null, userId?: number | null, version?: string | number | null) {
  if (!id || id <= 0 || (userId != null && userId <= 0)) return ''
  const key = kind + ':' + id
  const query = new URLSearchParams()
  if (userId) query.set('userId', String(userId))
  query.set('v', [version, revisions.get(kind), revisions.get(key)].join('.'))
  return '/api/panel/avatars/' + kind + '/' + id + '?' + query
}
