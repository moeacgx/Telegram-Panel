<template>
  <OperationAccountSelect
    v-model="accountId"
    :accounts="accounts"
    :loading="loading"
    show-phone
    hide-avatar
    filterable
    clearable
    @visible-change="loadAccounts"
  />
</template>

<script setup lang="ts">
import { ref, shallowRef } from 'vue'
import { panelApi } from '@/api/panel'
import type { AccountIdentity } from '@/api/types'
import OperationAccountSelect from './OperationAccountSelect.vue'

const accountId = defineModel<number | null>()
const accounts = shallowRef<AccountIdentity[]>([])
const loading = ref(false)

// 包括已停用的账号，加载选项时只读本地资料，避免头像请求触发旧会话连接。
async function loadAccounts(visible: boolean) {
  if (!visible || loading.value) return
  loading.value = true
  try {
    accounts.value = await panelApi.loginAccountOptions()
  } finally {
    loading.value = false
  }
}
</script>
