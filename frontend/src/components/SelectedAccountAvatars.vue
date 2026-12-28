<template>
  <div v-if="accounts.length" class="selected-accounts">
    <span v-for="account in accounts.slice(0, 6)" :key="account.id" class="tg-identity compact">
      <TelegramAvatar kind="account" :id="account.id" :name="account.nickname || account.username || account.displayPhone" :size="24" />
      <span class="account-name">#{{ account.displayNumber }} {{ account.nickname || account.username || account.displayPhone }}</span>
    </span>
    <span v-if="accounts.length > 6">另有 {{ accounts.length - 6 }} 个账号</span>
  </div>
</template>

<script setup lang="ts">
import type { OperationAccount } from '@/api/types'
import TelegramAvatar from './TelegramAvatar.vue'

defineProps<{ accounts: OperationAccount[] }>()
</script>

<style scoped>
.selected-accounts {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px 14px;
  margin-top: 6px;
  font-size: 13px;
}

.account-name {
  max-width: 160px;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
</style>
