import type { ColumnVisibilityOption } from './columnVisibility'

export interface ListColumn extends ColumnVisibilityOption {
  width: number
  priority: number
}

export function fitListColumns(columns: ListColumn[], width: number) {
  const compact = width < 600
  const selectionWidth = compact ? 32 : 40
  const actionWidth = compact ? 64 : 88
  const expandWidth = compact ? 26 : 32
  const available = Math.max(0, Math.floor(width) - selectionWidth - actionWidth)
  const total = columns.reduce((sum, column) => sum + column.width, 0)
  if (total <= available || columns.length <= 1) {
    return {
      compact, selectionWidth, actionWidth, expandWidth,
      visible: columns.map(column => ({ ...column, width: Math.min(column.width, available) })),
      folded: [],
    }
  }

  // 优先保留身份和状态，渲染时仍按原有列顺序排列。仅折叠时才预留展开箭头的位置。
  const [primary, ...others] = [...columns].sort((a, b) => a.priority - b.priority)
  const remaining = Math.max(0, available - expandWidth)
  const priorityWidth = 74
  const keepStatus = compact && others[0].priority === 1 && remaining >= 90 + priorityWidth
  const primaryWidth = Math.min(primary.width, compact ? 112 : 180, keepStatus ? remaining - priorityWidth : remaining)
  let space = remaining - primaryWidth
  const widths = new Map([[primary.key, primaryWidth]])
  for (const column of others) {
    const size = compact && column.priority === 1 ? Math.min(priorityWidth, column.width) : column.width
    if (size <= space) {
      widths.set(column.key, size)
      space -= size
    }
  }
  return {
    compact, selectionWidth, actionWidth, expandWidth,
    visible: columns.filter(column => widths.has(column.key)).map(column => ({ ...column, width: widths.get(column.key)! })),
    folded: columns.filter(column => !widths.has(column.key)),
  }
}
