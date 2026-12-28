import { onUnmounted, ref } from 'vue'

export function useChannelCooldown() {
  const remaining = ref(0)
  let timer: number | undefined

  function reset() {
    window.clearInterval(timer)
    remaining.value = 0
  }

  function start(seconds: number) {
    reset()
    if (!Number.isFinite(seconds) || seconds <= 0) return
    const until = Date.now() + seconds * 1000
    remaining.value = seconds
    timer = window.setInterval(() => {
      remaining.value = Math.max(0, Math.ceil((until - Date.now()) / 1000))
      if (!remaining.value) reset()
    }, 1000)
  }

  onUnmounted(reset)
  return { remaining, start, reset }
}
