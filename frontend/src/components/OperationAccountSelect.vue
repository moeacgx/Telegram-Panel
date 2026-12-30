<template>
  <el-select-v2 v-model="value" :options="options">
    <template #label="{ label }">
      <span v-if="value" class="tg-identity compact">
        <TelegramAvatar v-if="!hideAvatar" kind="account" :id="value" :name="selectedName || String(label)" :size="24" />
        <span class="label-text">{{ label }}</span>
      </span>
      <template v-else>{{ label }}</template>
    </template>
    <template #default="{ item }">
      <span v-if="item.value" class="tg-identity compact">
        <TelegramAvatar v-if="!hideAvatar" kind="account" :id="item.value" :name="item.name" :size="24" />
        <span class="label-text">{{ item.label }}</span>
      </span>
      <span v-else>{{ item.label }}</span>
    </template>
  </el-select-v2>
</template>

<script setup lang="ts">
import { computed } from 'vue'
import { ElSelectV2 } from 'element-plus'
import 'element-plus/es/components/select-v2/style/css'
import type { AccountIdentity } from '@/api/types'
import TelegramAvatar from './TelegramAvatar.vue'

const value = defineModel<number | null>()
const props = defineProps<{
  accounts: AccountIdentity[]
  showPhone?: boolean
  hideAvatar?: boolean
  requireUsername?: boolean
  defaultLabel?: string
  defaultDisabled?: boolean
  fixedLabel?: string
}>()
const selectedName = computed(() => avatarName(props.accounts.find(account => account.id === value.value)))
const options = computed(() => {
  if (props.fixedLabel && value.value) return [{ value: value.value, label: props.fixedLabel, name: props.fixedLabel }]
  const entries = props.accounts.map(account => ({
    value: account.id,
    name: avatarName(account),
    label: accountLabel(account),
    disabled: props.requireUsername && !account.username,
  }))
  if (props.defaultLabel) {
    entries.unshift({ value: 0, name: '', label: props.defaultLabel, disabled: props.defaultDisabled })
  }
  return entries
})

function avatarName(account?: AccountIdentity) {
  return account?.nickname || account?.username || account?.displayPhone
}

function accountLabel(account: AccountIdentity) {
  if (props.showPhone) {
    const nickname = account.nickname ? ' / ' + account.nickname : ''
    const username = account.username ? ' / @' + account.username : ''
    return '#' + account.displayNumber + ' ' + account.displayPhone + nickname + username
  }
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
