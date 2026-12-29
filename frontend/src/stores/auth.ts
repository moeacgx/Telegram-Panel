import { ref } from 'vue'
import { defineStore } from 'pinia'
import { panelApi } from '@/api/panel'
import type { AuthMe } from '@/api/types'

export const useAuthStore = defineStore('auth', () => {
  const me = ref<AuthMe | null>(null)
  const loading = ref(false)
  let pending: Promise<AuthMe> | undefined

  // 并发导航等待同一份身份结果，登录、退出后不再接收旧会话的响应。
  async function fetchMe() {
    if (pending) return pending
    const request = panelApi.me()
    pending = request
    loading.value = true
    try {
      const result = await request
      if (pending === request) me.value = result
      return result
    } finally {
      if (pending === request) {
        pending = undefined
        loading.value = false
      }
    }
  }

  async function login(username: string, password: string) {
    me.value = await panelApi.login(username, password)
    pending = undefined
    loading.value = false
  }

  async function logout() {
    await panelApi.logout()
    pending = undefined
    loading.value = false
    me.value = null
    window.location.href = '/ui/login'
  }

  return { me, loading, fetchMe, login, logout }
})
