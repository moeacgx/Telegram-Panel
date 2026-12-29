import { onBeforeUnmount, ref, watch } from 'vue'
import type { PagedResult } from '@/api/types'
import { useLatestRequest } from './useLatestRequest'

export function usePagedList<T>(
  read: (pagination: { page: number; pageSize: number }, signal: AbortSignal) => Promise<PagedResult<T>>,
  applyItems: (items: T[], keepSelection: boolean) => void,
) {
  const { loading, run } = useLatestRequest()
  const page = ref(1)
  const pageSize = ref(20)
  const total = ref(0)
  let searchTimer: number | undefined

  function load(keepSelection = false) {
    window.clearTimeout(searchTimer)
    return run(signal => read({ page: page.value, pageSize: pageSize.value }, signal), result => {
      total.value = result.total
      applyItems(result.items, keepSelection)
    })
  }

  // 修改每页条数可能同时修改页码，只按最终分页条件加载一次。
  watch([page, pageSize], () => load())

  function reloadFirst() {
    if (page.value === 1) void load()
    else page.value = 1
  }

  function debouncedLoad() {
    window.clearTimeout(searchTimer)
    searchTimer = window.setTimeout(reloadFirst, 300)
  }

  onBeforeUnmount(() => window.clearTimeout(searchTimer))
  return { loading, page, pageSize, total, load, reloadFirst, debouncedLoad }
}
