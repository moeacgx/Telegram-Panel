<template>
  <section v-if="current && (readGroups || readDirect)" class="targets">
    <el-form-item label="消息目标所属账号">
      <el-select-v2
        v-if="accounts.length > 1"
        v-model="accountId" :options="accountOptions" filterable class="full"
        aria-label="切换要配置消息目标的账号"
      />
      <span v-else>{{ accounts[0].label }}</span>
      <div v-if="accounts.length > 1" class="cell-sub">切换账号可分别设置目标。移除账号会清空它的目标。</div>
    </el-form-item>

    <el-form-item v-if="readGroups" label="允许读取的群组">
      <el-select-v2
        :key="accountId" v-model="current.groupIds" :options="current.groups ?? []"
        multiple filterable clearable collapse-tags collapse-tags-tooltip :loading="current.loading"
        placeholder="按群名或面板群 ID 搜索" no-data-text="该账号暂无可选群组" class="full"
        @visible-change="loadGroups"
      />
      <div class="cell-sub">
        <template v-if="current.failed">
          群组加载失败。<el-button link type="primary" @click="loadGroups(true)">重试</el-button>
        </template>
        <template v-else>只列出当前账号已加入或创建的群。新加入的群需要重新授权。</template>
      </div>
    </el-form-item>

    <el-form-item v-if="readDirect" label="允许读取的私聊">
      <el-input
        :key="accountId" v-model="current.userIds" type="textarea" :autosize="{ minRows: 2, maxRows: 5 }"
        placeholder="填写对方的 Telegram 用户 ID，每行一个或用逗号分隔"
      />
      <div class="cell-sub">只接受数字 ID，用户名和手机号无法指定私聊。</div>
    </el-form-item>
  </section>
</template>

<script setup lang="ts">
import { computed, markRaw, ref, watch } from 'vue'
import { ElSelectV2 } from 'element-plus'
import 'element-plus/es/components/select-v2/style/css'
import { panelApi } from '@/api/panel'
import { collectMessageTargets, userIdList, type MessageSelection } from './messageAccess'

interface TargetDraft extends MessageSelection {
  groups?: { value: number; label: string }[]
  loading?: boolean
  failed?: boolean
}

const props = defineProps<{
  accounts: { id: number; label: string }[]
  readGroups: boolean
  readDirect: boolean
  initialSelections?: { id: number; groupIds: number[]; userIds: string[] }[]
}>()
const accountId = ref(props.accounts[0]?.id)
const drafts = ref<Record<number, TargetDraft>>({})
// 只在打开编辑框时回填一次，移除账号或取消读取权限后不可恢复旧授权。
for (const { id, groupIds, userIds } of props.initialSelections ?? []) {
  drafts.value[id] = { groupIds: [...groupIds], userIds: userIds.join('\n') }
}
const current = computed(() => drafts.value[accountId.value])
const accountOptions = computed(() => props.accounts.map(({ id, label }) => {
  const draft = drafts.value[id]
  const count = draft.groupIds.length + userIdList(draft.userIds).length
  return { value: id, label: `${label} · ${count} 个目标` }
}))

watch([() => props.accounts, () => props.readGroups, () => props.readDirect], ([accounts, groups, direct]) => {
  const next: Record<number, TargetDraft> = {}
  for (const { id } of accounts) {
    const draft = drafts.value[id]
    next[id] = groups && draft ? draft : { groupIds: [], userIds: draft?.userIds ?? '' }
    if (!direct) next[id].userIds = ''
  }
  drafts.value = next
  if (!next[accountId.value]) accountId.value = accounts[0]?.id
}, { immediate: true })

async function loadGroups(open: boolean) {
  // 只写入发起请求时的账号草稿。移除账号或取消群权限后，旧草稿随之失效。
  const draft = current.value
  if (!open || draft.groups || draft.loading) return
  draft.loading = true
  draft.failed = false
  try {
    const memberships = await panelApi.accountGroups(accountId.value)
    draft.groups = markRaw(memberships.map(group => ({
      value: group.id,
      label: `${group.title} · 群 ID ${group.id}${group.isCreator ? ' · 创建者' : ''}`,
    })))
  } catch {
    draft.failed = true
  } finally {
    draft.loading = false
  }
}

function collect() {
  return collectMessageTargets(drafts.value, props.readGroups, props.readDirect)
}

defineExpose({ collect })
</script>

<style scoped>
.targets {
  padding: 16px;
  margin-bottom: 18px;
  background: var(--tp-panel-2);
  border-radius: 6px;
}

.targets .el-form-item:last-child { margin-bottom: 0; }
.cell-sub { line-height: 1.6; margin-top: 4px; }
</style>
