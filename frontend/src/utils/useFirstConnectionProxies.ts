import { computed, onBeforeUnmount, onMounted, ref, shallowRef, watch, type Ref } from 'vue'
import { panelApi } from '@/api/panel'
import type { OutboundProxy, WgcfRuntimeStatus } from '@/api/types'
import { canShareProxy, countAvailableWgcfPool } from './proxyRows'
import { useLatestRequest } from './useLatestRequest'

/** 登录和导入只在可选择出口时同步，冻结后保留发起请求时的选择。 */
export function useFirstConnectionProxies(locked: Ref<boolean>) {
  const proxies = shallowRef<OutboundProxy[]>([])
  const warpStatus = shallowRef<WgcfRuntimeStatus | null>(null)
  const readError = ref(false)
  const { run } = useLatestRequest()
  const selectableProxies = computed(() => proxies.value.filter((proxy) => canShareProxy(proxy, warpStatus.value)))
  const availableWarpPoolCount = computed(() => countAvailableWgcfPool(proxies.value, warpStatus.value))
  const warpPoolHint = computed(() => {
    if (readError.value) return '代理状态读取失败，正在自动重试。'
    if (!warpStatus.value) return '正在读取代理状态…'
    if (!warpStatus.value.available) return warpStatus.value.reason || '轻量 WARP 暂不可用。'
    if (availableWarpPoolCount.value) return `可自动分配 ${availableWarpPoolCount.value} 个空闲 WARP。`
    if (warpStatus.value.profiles.some(profile => profile.phase === 'verifying')) {
      return '暂无空闲 WARP，出口正在重试检测，可分配数量会自动更新。'
    }
    return '暂无可自动分配的 WARP。可在代理管理中一键创建，检测通过后这里会自动更新。'
  })

  function refresh(mode: 'quiet' | 'poll' = 'poll') {
    if (locked.value || document.visibilityState !== 'visible') return
    return run(
      (signal) => Promise.allSettled([panelApi.proxies(signal, true), panelApi.wgcfStatus(signal, true)]),
      ([list, status]) => {
        if (locked.value) return
        // 同一轮一起发布，任一接口异常时不沿用过期的空闲资格。
        proxies.value = list.status === 'fulfilled' ? list.value : []
        warpStatus.value = status.status === 'fulfilled' ? status.value : null
        readError.value = list.status === 'rejected' || status.status === 'rejected'
      },
      mode,
    )
  }

  let timer: number | undefined
  const refreshNow = () => { void refresh('quiet') }
  onMounted(() => {
    refreshNow()
    timer = window.setInterval(refresh, 5000)
    document.addEventListener('visibilitychange', refreshNow)
  })
  watch(locked, (busy) => { if (!busy) refreshNow() })
  onBeforeUnmount(() => {
    window.clearInterval(timer)
    document.removeEventListener('visibilitychange', refreshNow)
  })

  return { warpStatus, selectableProxies, availableWarpPoolCount, warpPoolHint }
}
