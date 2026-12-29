import { ref, shallowRef } from 'vue'

/** 弹窗首次打开时读取选项，同一页面复用。保存或删除后主动刷新。 */
export function useLazyOptions<T>(read: () => Promise<T[]>) {
  const items = shallowRef<T[]>([])
  const loading = ref(false)
  let request: Promise<T[]> | undefined

  async function refresh() {
    loading.value = true
    const pending = read()
    request = pending
    try {
      const result = await pending
      if (request === pending) items.value = result
    } catch (error) {
      if (request === pending) request = undefined
      throw error
    } finally {
      if (!request || request === pending) loading.value = false
    }
  }

  function ensureLoaded() {
    if (!request) void refresh().catch(() => undefined)
  }

  return { items, loading, ensureLoaded, refresh }
}
