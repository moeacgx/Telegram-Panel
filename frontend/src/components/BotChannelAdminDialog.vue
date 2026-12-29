<template>
  <el-dialog
    v-model="visible"
    :title="reviewing ? '确认设置管理员' : title"
    width="min(760px, calc(100vw - 24px))"
    align-center
    :show-close="!running"
    :close-on-click-modal="!running"
    :close-on-press-escape="!running"
    @closed="emit('close')"
  >
    <div class="dialog-body">
      <div class="admin-scope">{{ channels.length === 1 ? '当前频道：' + channels[0].title : '已选 ' + channels.length + ' 个频道' }}</div>
      <el-form v-if="!reviewing" label-position="top" :disabled="running">
        <div class="fields">
          <el-form-item :label="byAccount ? '关联机器人' : '执行机器人'">
            <el-select v-model="botId" :disabled="sharedBots.length < 2" placeholder="请选择关联机器人">
              <el-option v-for="bot in sharedBots" :key="bot.id" :value="bot.id" :label="bot.username ? bot.name + '（@' + bot.username.replace(/^@/, '') + '）' : bot.name" />
            </el-select>
          </el-form-item>
          <el-form-item v-if="byAccount" label="执行账号">
          <OperationAccountSelect
            v-model="accountId" :accounts="activeAccounts" :loading="accountsLoading"
            default-label="自动选择（按频道）" filterable
          />
          </el-form-item>
          <el-form-item label="管理员预设">
            <div class="inline-field">
            <el-select v-model="presetName" placeholder="不使用预设" :loading="presetBusy || presetsLoading" clearable @change="applyPreset">
                <el-option v-for="preset in presets" :key="preset.name" :value="preset.name" :label="preset.name" />
              </el-select>
              <el-button type="danger" plain :disabled="!presetName || presetBusy" @click="deletePreset">删除预设</el-button>
            </div>
          </el-form-item>
          <el-form-item :label="byAccount ? '管理员用户名' : 'Telegram 用户 ID'" :class="{ wide: !byAccount }">
            <el-input
              v-model="targetsText" type="textarea" :rows="3"
              :placeholder="byAccount ? '每行一个 username 或 @username' : '每行一个数字用户 ID'"
              @input="presetName = ''"
            />
            <div v-if="invalidIds" class="error">请填写有效的 Telegram 数字用户 ID。</div>
          </el-form-item>
        </div>
        <div class="admin-options">
          <el-button link type="primary" @click="advanced = !advanced">
            {{ advanced ? '收起' : '保存为预设' + (byAccount ? '、管理员头衔与操作间隔' : '、查看用户 ID 获取方式') }}
          </el-button>
          <div v-if="advanced" class="fields extended">
            <el-form-item class="wide" label="预设名称">
              <div class="inline-field">
                <el-input v-model="newPresetName" placeholder="保存当前管理员名单" />
                <el-button type="primary" plain :loading="presetBusy" :disabled="!newPresetName.trim() || !targets.length || invalidIds" @click="savePreset">保存为预设</el-button>
              </div>
            </el-form-item>
            <template v-if="byAccount">
              <el-form-item label="管理员头衔"><el-input v-model="adminTitle" /></el-form-item>
              <el-form-item label="操作间隔（毫秒）"><el-input-number v-model="delayMs" :min="0" :max="30000" :step="500" /></el-form-item>
            </template>
            <div v-else class="wide muted">打开 Telegram 网页版的目标用户私聊窗口，查看地址栏末尾的数字 ID。</div>
          </div>
        </div>

        <div class="permission-status" aria-live="polite">
          <el-alert v-if="!botId" type="warning" :closable="false" :title="botHint" show-icon />
          <el-alert v-else-if="loading" type="info" :closable="false" title="正在读取可授予权限…" show-icon />
          <template v-else>
            <div class="permission-summary" :class="{ blocked: !ready }">
              <span>{{ summary }}</span>
              <el-button v-if="blocked.length && usable.length" link type="primary" @click="keepUsable">
                只保留可操作的 {{ usable.length }} 个频道
              </el-button>
              <el-button link type="primary" :icon="Refresh" @click="refreshPermissions()">{{ ready ? '重新获取' : '重试' }}</el-button>
            </div>
            <div v-if="preview && (channels.length > 1 || blocked.length)" class="channel-results">
              <div v-for="item in preview.items" :key="item.id" :class="item.error ? 'error' : 'muted'">
                {{ item.title }} · {{ item.error || item.executorName + ' · 可授予 ' + rightsFor(item).length + ' 项' }}
              </div>
            </div>
          </template>
        </div>

        <div class="rights-toolbar">
          <div>管理员权限 <span v-if="ready" class="muted">已选 {{ selected.length }} / {{ available.length }} 项</span></div>
          <div class="quick-actions">
            <el-button size="small" link type="primary" :disabled="!ready" @click="manual = null">恢复默认</el-button>
            <el-button v-if="byAccount" size="small" :disabled="!ready" @click="chooseCommon">常用权限</el-button>
            <el-button size="small" type="primary" plain :disabled="!ready" @click="manual = [...available]">全选可授予</el-button>
            <el-button size="small" :disabled="!ready" @click="manual = []">清空</el-button>
          </div>
        </div>
        <div class="rights-grid">
          <div v-for="option in options" :key="option.key">
            <el-checkbox
              :model-value="selected.includes(option.key)"
              :disabled="!available.includes(option.key) || (option.key === 'manageChat' && impliedManage)"
              @change="toggleRight(option.key, Boolean($event))"
            >{{ option.label }}</el-checkbox>
            <div v-if="option.reason" class="muted reason">{{ option.reason }}</div>
          </div>
        </div>
        <div class="rights-toolbar">
          <span class="muted">{{ excludedDefaults ? '默认权限中有 ' + excludedDefaults + ' 项不可授予，已排除' : '' }}</span>
          <el-button link type="primary" :disabled="!ready || !selected.length" :loading="saving" @click="saveDefault">保存为默认权限</el-button>
        </div>
        <div v-if="ready && !selected.length" class="muted">请至少选择一项管理员权限。</div>
      </el-form>

      <el-descriptions v-else border :column="1" class="review">
        <el-descriptions-item label="关联机器人">{{ currentBot?.name }}</el-descriptions-item>
        <el-descriptions-item label="目标频道">
          <div class="channel-results">
            <div v-for="item in usable" :key="item.id">{{ item.title }}<span v-if="byAccount"> · {{ item.executorName }}</span></div>
          </div>
        </el-descriptions-item>
        <el-descriptions-item label="新管理员"><div class="channel-results">{{ targets.join('、') }}</div></el-descriptions-item>
        <el-descriptions-item v-if="byAccount" label="管理员头衔">{{ adminTitle.trim() || 'Admin' }}</el-descriptions-item>
        <el-descriptions-item label="授予权限">
          <div class="tags"><el-tag v-for="item in selectedOptions" :key="item.key" effect="plain">{{ item.label }}</el-tag></div>
        </el-descriptions-item>
      </el-descriptions>
      <el-alert v-if="selected.includes('promoteMembers')" class="grant-warning" type="warning" title="新管理员将有权继续添加管理员。" :closable="false" show-icon />
    </div>
    <template #footer>
      <div class="footer-content">
        <span class="muted">{{ channels.length }} 个频道 × {{ targets.length }} 名用户</span>
        <div v-if="reviewing">
          <el-button :disabled="running" @click="reviewing = false">返回修改</el-button>
          <el-button type="primary" :loading="running" :disabled="!canSubmit" @click="submit">提交后台任务</el-button>
        </div>
        <div v-else>
          <el-button @click="visible = false">取消</el-button>
          <el-button type="primary" :disabled="!canSubmit" @click="reviewing = true">确认授权范围</el-button>
        </div>
      </div>
    </template>
  </el-dialog>
</template>

<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import axios from 'axios'
import { ElMessage, ElMessageBox } from 'element-plus'
import { Refresh } from '@element-plus/icons-vue'
import { extractApiErrorMessage } from '@/api/client'
import { panelApi } from '@/api/panel'
import type {
  BotChannelAdminPermission, BotChannelAdminPreview, BotChannelListItem, BotManagementItem,
  NumberPreset, OperationAccount, TextPreset,
} from '@/api/types'
import OperationAccountSelect from '@/components/OperationAccountSelect.vue'
import type { useLazyOptions } from '@/utils/useLazyOptions'
import {
  accountRights, accountRightsMask, botRights, botRightsPayload, canGrant, sharedChannelBots,
  type AdminRight, type AdminRightKey,
} from '@/utils/botChannelAdmin'

const props = defineProps<{
  mode: 'account' | 'bot'
  channels: BotChannelListItem[]
  preferredBotId: number
  bots: BotManagementItem[]
  accounts: OperationAccount[]
  accountsLoading: boolean
  presetOptions: ReturnType<typeof useLazyOptions<TextPreset | NumberPreset>>
}>()
const emit = defineEmits<{ close: [] }>()
const visible = ref(true)
const byAccount = props.mode === 'account'
const channels = ref([...props.channels])
const channelIds = computed(() => channels.value.map(row => row.id))
const sharedBots = computed(() => sharedChannelBots(channels.value, props.bots))
const preferred = sharedBots.value.find(bot => bot.id === props.preferredBotId)
const botId = ref(preferred?.id ?? (sharedBots.value.length === 1 ? sharedBots.value[0].id : undefined))
const currentBot = computed(() => sharedBots.value.find(bot => bot.id === botId.value))
const title = computed(() => (channels.value.length > 1 ? '批量' : '') + (byAccount ? '设置管理员（账号执行）' : '设置管理员（机器人/ID）'))
const botHint = computed(() => {
  if (sharedBots.value.length) return '请选择本次使用的机器人，再读取权限。'
  return channels.value.length === 1 ? '当前频道没有已启用的关联机器人。' : '所选频道没有共同的可用机器人，请调整频道选择。'
})
const activeAccounts = computed(() => props.accounts.filter(account => account.isActive))
const accountId = ref(0)
const adminTitle = ref('Admin')
const delayMs = ref(1500)
const { items: presets, loading: presetsLoading, ensureLoaded, refresh: refreshPresets } = props.presetOptions
const presetName = ref('')
const newPresetName = ref('')
const presetBusy = ref(false)
const advanced = ref(false)
const targetsText = ref('')
const targets = computed(() => {
  const values = targetsText.value.split(/[\s,;，；]+/).map(value => byAccount ? value.replace(/^@/, '').toLowerCase() : value)
  return [...new Set(values.filter(Boolean))]
})
const invalidIds = computed(() => !byAccount && targets.value.some(id => !/^[1-9]\d*$/.test(id) || !Number.isSafeInteger(Number(id))))
const reviewing = ref(false)
const running = ref(false)
const saving = ref(false)
const loading = ref(false)
const failure = ref('')
const preview = ref<BotChannelAdminPreview | null>(null)
const defaults = ref<AdminRightKey[] | null>(null)
const manual = ref<AdminRightKey[] | null>(null)
const rights: readonly AdminRight[] = byAccount ? accountRights : botRights
const blocked = computed(() => preview.value?.items.filter(item => item.error) ?? [])
const usable = computed(() => preview.value?.items.filter(item => !item.error) ?? [])
const ready = computed(() => !loading.value && usable.value.length === channels.value.length)
const available = computed<AdminRightKey[]>(() => {
  if (!ready.value) return []
  return rights.filter(right => usable.value.every(item => canGrant(item, right))).map(right => right.key)
})
const selected = computed(() => {
  const requested = manual.value ?? defaults.value ?? []
  const keys = available.value.filter(key => requested.includes(key))
  if (!byAccount && keys.length && !keys.includes('manageChat')) keys.unshift('manageChat')
  return keys
})
const impliedManage = computed(() => !byAccount && selected.value.some(key => key !== 'manageChat'))
const excludedDefaults = computed(() => ready.value ? defaults.value?.filter(key => !available.value.includes(key)).length : 0)
const canSubmit = computed(() => ready.value && selected.value.length > 0 && targets.value.length > 0
  && !invalidIds.value && !saving.value && !running.value)
const options = computed(() => rights.map(right => ({ ...right, reason: reasonFor(right) })))
const selectedOptions = computed(() => options.value.filter(right => selected.value.includes(right.key)))
const summary = computed(() => {
  if (failure.value) return failure.value
  if (blocked.value.length) return blocked.value.length + ' 个频道暂时无法授权'
  if (!ready.value) return '正在读取可授予权限…'
  if (channels.value.length > 1) return channels.value.length + ' 个频道共同可授予 ' + available.value.length + ' 项权限'
  return usable.value[0].executorName + ' · 可授予 ' + available.value.length + ' 项权限'
})

function rightsFor(item: BotChannelAdminPermission) {
  return rights.filter(right => canGrant(item, right))
}

function reasonFor(right: AdminRight) {
  if (!ready.value) return ''
  if (right.key === 'pinMessages') return '频道置顶随编辑消息授权'
  if (right.key === 'manageTopics' || right.key === 'anonymous') return '广播频道不支持此项'
  if (right.key === 'inviteUsers' && preview.value?.hasBotTarget) return '名单中包含机器人，无法授予此项'
  if (right.key === 'manageChat' && impliedManage.value) return '由其他权限自动包含'
  const missing = usable.value.filter(item => !canGrant(item, right))
  if (!missing.length) return right.key === 'promoteMembers' ? '允许对方再添加管理员' : ''
  if (missing.length === channels.value.length) return byAccount ? '执行账号无此权限' : '机器人无此权限'
  return missing[0].title + (missing.length > 1 ? '等 ' + missing.length + ' 个频道' : '') + '不可授予'
}

function toggleRight(key: AdminRightKey, checked: boolean) {
  manual.value = checked ? [...selected.value, key] : selected.value.filter(item => item !== key)
}

function chooseCommon() {
  manual.value = ['changeInfo', 'postMessages', 'editMessages', 'deleteMessages', 'restrictMembers', 'inviteUsers']
}

async function loadDefaults(): Promise<AdminRightKey[]> {
  if (byAccount) {
    const result = await panelApi.channelAdminDefaults()
    return accountRights.filter(right => (result.rights & right.bit) !== 0).map(right => right.key)
  }
  const result = await panelApi.botChannelAdminDefaults()
  return botRights.filter(right => result[right.key]).map(right => right.key)
}

let lookup: AbortController | undefined
let lookupTimer: number | undefined

function cancelLookup() {
  lookup?.abort()
  window.clearTimeout(lookupTimer)
}

// 先撤销旧结果，再异步获取。快速切换执行人时，过期响应不能恢复原来的勾选范围。
function refreshPermissions(delay = false) {
  cancelLookup()
  preview.value = null
  failure.value = ''
  reviewing.value = false
  loading.value = Boolean(botId.value)
  if (!botId.value) return
  const controller = new AbortController()
  lookup = controller
  const request = {
    botId: botId.value,
    ids: channelIds.value,
    mode: props.mode,
    selectedAccountId: accountId.value,
    usernames: byAccount ? targets.value : undefined,
  }
  async function read() {
    try {
      const [result, saved] = await Promise.all([
        panelApi.botChannelAdminPermissions(request, controller.signal),
        defaults.value ?? loadDefaults(),
      ])
      if (controller.signal.aborted) return
      defaults.value = saved
      if (result.items.length !== request.ids.length || result.items.some((item, i) => item.id !== request.ids[i])) {
        failure.value = '返回的频道范围有变化，请重新获取权限'
        return
      }
      preview.value = result
    } catch (error) {
      if (controller.signal.aborted) return
      const message = axios.isAxiosError(error) ? extractApiErrorMessage(error.response?.data) : ''
      failure.value = message || '无法读取管理员权限，请检查机器人和执行账号后重试'
    } finally {
      if (!controller.signal.aborted) loading.value = false
    }
  }
  if (delay) lookupTimer = window.setTimeout(read, 800)
  else void read()
}

watch([botId, accountId, channelIds], () => {
  manual.value = null
  refreshPermissions()
}, { immediate: true })
if (byAccount) {
  watch(() => targets.value.join(','), () => {
    // 名单只影响邀请权限。执行人本来就不能授予时，编辑名单无需再查询整批频道。
    if (preview.value && !preview.value.hasBotTarget && !available.value.includes('inviteUsers')) return
    refreshPermissions(true)
  })
}
onBeforeUnmount(cancelLookup)

function keepUsable() {
  const ids = new Set(usable.value.map(item => item.id))
  channels.value = channels.value.filter(row => ids.has(row.id))
}

async function saveDefault() {
  const keys = selected.value
  saving.value = true
  try {
    if (byAccount) await panelApi.saveChannelAdminDefaults(accountRightsMask(keys))
    else await panelApi.saveBotChannelAdminDefaults(botRightsPayload(keys))
    defaults.value = keys
    ElMessage.success('已保存默认权限')
  } finally {
    saving.value = false
  }
}

function applyPreset(name: string) {
  const preset = presets.value.find(item => item.name === name)
  if (preset) targetsText.value = preset.values.map(value => byAccount ? '@' + String(value).replace(/^@/, '') : value).join('\n')
}

onMounted(ensureLoaded)

async function savePreset() {
  const name = newPresetName.value.trim()
  presetBusy.value = true
  try {
    if (byAccount) await panelApi.saveChannelAdminPreset(name, targets.value)
    else await panelApi.saveBotAdminPreset(name, targets.value.map(Number))
    await refreshPresets()
    presetName.value = name
    newPresetName.value = ''
    ElMessage.success('已保存预设')
  } finally {
    presetBusy.value = false
  }
}

async function deletePreset() {
  const name = presetName.value
  await ElMessageBox.confirm('确定删除预设“' + name + '”吗？', '删除预设', {
    type: 'warning', confirmButtonText: '删除', cancelButtonText: '取消',
  })
  presetBusy.value = true
  try {
    if (byAccount) await panelApi.deleteChannelAdminPreset(name)
    else await panelApi.deleteBotAdminPreset(name)
    await refreshPresets()
    presetName.value = ''
    ElMessage.success('已删除预设')
  } finally {
    presetBusy.value = false
  }
}

async function submit() {
  if (!canSubmit.value || !botId.value) return
  running.value = true
  const scope = { botId: botId.value, ids: channelIds.value }
  try {
    const task = byAccount
      ? await panelApi.createBotAdminsByAccountTask({
          ...scope,
          selectedAccountId: accountId.value,
          executors: Object.fromEntries(usable.value.map(item => [item.id, item.executorId!])),
          usernames: targets.value,
          rights: accountRightsMask(selected.value),
          adminTitle: adminTitle.value.trim() || 'Admin',
          delayMs: delayMs.value,
        })
      : await panelApi.createBotAdminsByBotTask({
          ...scope,
          userIds: targets.value.map(Number),
          rights: botRightsPayload(selected.value),
        })
    visible.value = false
    ElMessage.success('已提交后台任务 #' + task.id)
  } catch (error) {
    if (axios.isAxiosError(error) && error.response?.status === 409) refreshPermissions()
    else reviewing.value = false
  } finally {
    running.value = false
  }
}
</script>

<style scoped>
.dialog-body {
  max-height: min(68vh, 780px);
  overflow-y: auto;
  padding: 2px 6px 2px 1px;
}

.admin-scope {
  margin-bottom: 14px;
  font-weight: 500;
  overflow-wrap: anywhere;
}

.fields, .rights-grid {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  column-gap: 16px;
}

.fields :deep(.el-form-item) { margin-bottom: 12px; }
.fields :deep(.el-select) { width: 100%; }
.wide { grid-column: 1 / -1; }
.extended { margin-top: 12px; }
.admin-options { margin-bottom: 15px; }
.inline-field, .rights-toolbar, .quick-actions, .permission-summary, .footer-content, .tags {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 8px;
}

.inline-field {
  flex-wrap: nowrap;
  width: 100%;
  min-width: 0;
}

.inline-field :deep(.el-select), .inline-field :deep(.el-input) { min-width: 0; }
.rights-toolbar, .footer-content, .permission-summary { justify-content: space-between; }
.permission-summary {
  background: var(--el-color-success-light-9);
  color: var(--el-color-success-dark-2);
  padding: 8px 12px;
  border-radius: var(--el-border-radius-base);
  overflow-wrap: anywhere;
}

.permission-summary.blocked {
  background: var(--el-color-warning-light-9);
  color: var(--el-color-warning-dark-2);
}

.quick-actions :deep(.el-button + .el-button), .permission-summary :deep(.el-button + .el-button) { margin-left: 0; }
.channel-results { overflow: auto; max-height: 120px; overflow-wrap: anywhere; }
.permission-status .channel-results { margin-top: 6px; font-size: 13px; line-height: 1.7; }
.error { color: var(--el-color-danger); }
.muted { font-size: 13px; color: var(--el-text-color-secondary); }
.rights-toolbar { margin: 12px 0; }
.rights-grid {
  grid-template-columns: repeat(3, minmax(0, 1fr));
  row-gap: 6px;
  padding: 10px 0;
  border-block: 1px solid var(--el-border-color-lighter);
}

.rights-grid :deep(.el-checkbox) { height: 26px; margin-right: 0; }
.reason { padding-left: 22px; font-size: 12px; line-height: 1.5; overflow-wrap: anywhere; }
.review { overflow-wrap: anywhere; }
.review :deep(.el-descriptions__label) { width: 114px; }
.grant-warning { margin-top: 10px; }

@media (max-width: 600px) {
  .fields { grid-template-columns: minmax(0, 1fr); }
  .rights-grid { grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 8px; }
  .review :deep(.el-descriptions__label) { width: 86px; }
  .footer-content { justify-content: flex-end; }
}
</style>
