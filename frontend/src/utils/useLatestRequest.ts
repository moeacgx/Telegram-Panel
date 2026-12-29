import { onBeforeUnmount, ref } from 'vue'

export type RequestMode = 'manual' | 'quiet' | 'poll'

/** 仅用于可替换的列表读取。轮询让位给在途请求，用户操作则以最新条件为准。 */
export function useLatestRequest() {
  const loading = ref(false)
  let current: AbortController | undefined
  let disposed = false
  onBeforeUnmount(() => {
    disposed = true
    current?.abort()
  })

  async function run<T>(
    read: (signal: AbortSignal) => Promise<T>,
    apply: (value: T) => void,
    mode: RequestMode = 'manual',
  ) {
    if (disposed || (mode === 'poll' && current)) return
    current?.abort()
    const controller = new AbortController()
    current = controller
    if (mode === 'manual') loading.value = true
    try {
      const data = await read(controller.signal)
      if (!controller.signal.aborted) apply(data)
    } catch (error) {
      if (!controller.signal.aborted) throw error
    } finally {
      if (current === controller) {
        current = undefined
        loading.value = false
      }
    }
  }

  return { loading, run }
}
