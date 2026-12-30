import { computed, onBeforeUnmount, shallowRef } from 'vue'

/** 一对一出口的重试由服务端负责，页面只发一次请求，取消时通知服务端收尾。 */
export function useWarpRequest() {
  const current = shallowRef<AbortController>()
  const waitingForWarp = computed(() => !!current.value)

  function cancelWarpRequest() {
    current.value?.abort()
  }

  async function runWarpRequest<T>(strategy: string, send: (signal?: AbortSignal) => Promise<T>) {
    if (strategy !== 'warp_per_account') return send()
    const controller = new AbortController()
    current.value = controller
    try {
      const result = await send(controller.signal)
      if (!controller.signal.aborted) return result
    } catch (error) {
      if (!controller.signal.aborted) throw error
    } finally {
      current.value = undefined
    }
  }

  onBeforeUnmount(cancelWarpRequest)
  return { waitingForWarp, cancelWarpRequest, runWarpRequest }
}
