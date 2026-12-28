<template>
  <el-select v-model="value">
    <template #label="{ label }">
      <span v-if="value" class="tg-identity compact">
        <TelegramAvatar kind="account" :id="value" :name="selectedName || String(label)" :size="24" />
        <span class="label-text">{{ label }}</span>
      </span>
      <template v-else>{{ label }}</template>
    </template>
    <slot />
    <el-option
      v-for="account in accounts"
      :key="account.id"
      :label="accountLabel(account)"
      :value="account.id"
      :disabled="requireUsername && !account.username"
    >
      <span class="tg-identity compact">
        <TelegramAvatar kind="account" :id="account.id" :name="avatarName(account)" :size="24" />
        <span class="label-text">{{ accountLabel(account) }}</span>
      </span>
    </el-option>
  </el-select>
</template>

<script setup lang="ts">
import { computed } from 'vue'
import type { OperationAccount } from '@/api/types'
import TelegramAvatar from './TelegramAvatar.vue'

const value = defineModel<number | null>()
const props = defineProps<{ accounts: OperationAccount[]; requireUsername?: boolean }>()
const selectedName = computed(() => avatarName(props.accounts.find(account => account.id === value.value)))

function avatarName(account?: OperationAccount) {
  return account?.nickname || account?.username || account?.displayPhone
}

function accountLabel(account: OperationAccount) {
  const name = account.nickname || account.displayPhone
  const username = account.username ? ' (@' + account.username + ')' : ''
  return '#' + account.displayNumber + ' ' + name + username
}
</script>

<style scoped>
.label-text {
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
</style>
