<template>
  <div>
    <el-card shadow="never" class="page-card">
      <div class="api-row">
        <h2>访问令牌</h2>
        <div class="token-actions">
          <el-button
            v-if="overview.replyPaused != null"
            :type="overview.replyPaused ? 'primary' : 'warning'" plain
            :loading="pausingId === 'all'" :disabled="busy"
            @click="setReplyPaused(!overview.replyPaused)"
          >{{ overview.replyPaused ? '恢复全部受限回复' : '暂停全部受限回复' }}</el-button>
          <el-button :icon="Refresh" :loading="loading" :disabled="busy" @click="emit('refresh')">刷新</el-button>
        </div>
      </div>
      <p class="api-lead">为每个外部程序单独授权，方便按需撤销。当前有 {{ tokens.filter(token => !token.revokedAtUtc).length }} 枚有效令牌。</p>
      <el-alert
        v-if="overview.replyPaused" class="mt-3" type="warning" show-icon :closable="false"
        title="全部受限回复已暂停。恢复全局回复后，单独暂停的令牌仍会保持暂停。"
      />
      <el-table class="mt-4" v-loading="loading" :data="tokens" stripe empty-text="还没有访问令牌，点击“创建令牌”生成一枚。">
        <el-table-column label="令牌" min-width="190">
          <template #default="{ row }">
            <div class="cell-main">{{ row.name }}</div>
            <div class="cell-sub mono">{{ row.prefix }}…</div>
          </template>
        </el-table-column>
        <el-table-column label="授权账号与消息范围" min-width="230">
          <template #default="{ row }">
            <div v-for="account in tokenAccounts(row)" :key="account.id">
              {{ accountLabel(account.id) }}
              <div v-if="account.groupIds.length" class="cell-sub">群 ID {{ account.groupIds.join('、') }}</div>
              <div v-if="account.userIds.length" class="cell-sub">私聊用户 ID {{ account.userIds.join('、') }}</div>
            </div>
            <div v-if="row.accountIds.length === 0" class="cell-sub">未授权账号</div>
          </template>
        </el-table-column>
        <el-table-column label="操作权限" min-width="220">
          <template #default="{ row }">
            <div class="scope-tags">
              <el-tag v-for="key in row.scopes" :key="key" size="small" type="info" :title="key">{{ scopeLabel(key) }}</el-tag>
            </div>
            <div v-if="row.replyPolicy" class="cell-sub policy-summary">
              每条最多 {{ row.replyPolicy.maxLength }} 字，间隔至少 {{ row.replyPolicy.minIntervalSeconds }} 秒，
              每小时最多 {{ row.replyPolicy.maxPerHour }} 条，人工接管后暂停 {{ row.replyPolicy.humanPauseMinutes }} 分钟。
              <template v-if="row.scopes.includes(messageScope.groups)">
                {{ row.replyPolicy.mentionsOnly ? '群内仅回复提及我或回复我的消息。' : '群内可回复其他来信。' }}
              </template>
            </div>
          </template>
        </el-table-column>
        <el-table-column label="状态" width="90">
          <template #default="{ row }">
            <el-tag :type="row.revokedAtUtc ? 'info' : 'success'" size="small">{{ row.revokedAtUtc ? '已撤销' : '有效' }}</el-tag>
            <div v-if="!row.revokedAtUtc && row.replyPolicy" class="cell-sub">
              {{ row.replyPolicy.paused ? '单独暂停' : overview.replyPaused ? '全局暂停' : '回复启用' }}
            </div>
          </template>
        </el-table-column>
        <el-table-column label="创建时间" min-width="170">
          <template #default="{ row }">
            <div>{{ formatTime(row.createdAtUtc) }}</div>
            <div v-if="row.revokedAtUtc" class="cell-sub">撤销于 {{ formatTime(row.revokedAtUtc) }}</div>
          </template>
        </el-table-column>
        <el-table-column label="最近调用" min-width="170">
          <template #default="{ row }">{{ formatTime(row.lastUsedAtUtc) }}</template>
        </el-table-column>
        <el-table-column label="操作" width="110" fixed="right">
          <template #default="{ row }">
            <div v-if="!row.revokedAtUtc" class="token-actions">
              <el-button
                v-if="row.replyPolicy" link type="primary" :disabled="busy"
                :loading="pausingId === row.id" @click="setReplyPaused(!row.replyPolicy.paused, row)"
              >{{ row.replyPolicy.paused ? '解除单独暂停' : '单独暂停回复' }}</el-button>
              <el-button link type="danger" :loading="revokingId === row.id" :disabled="busy" @click="revoke(row)">
                撤销
              </el-button>
            </div>
            <span v-else class="cell-sub">-</span>
          </template>
        </el-table-column>
      </el-table>
    </el-card>

    <el-dialog
      append-to-body
      v-model="createDialog.visible"
      title="创建访问令牌"
      width="min(820px, 94vw)"
      top="6vh"
      destroy-on-close
      :show-close="!createDialog.saving"
      :close-on-press-escape="!createDialog.saving"
      :close-on-click-modal="false"
    >
      <el-form label-position="top" class="token-form" :disabled="createDialog.saving">
        <el-form-item label="令牌名称" required>
          <el-input
            v-model="createDialog.form.name"
            maxlength="64"
            show-word-limit
            placeholder="用于区分不同外部程序，例如：运营助手"
            @keyup.enter="submitCreate"
          />
        </el-form-item>

        <el-form-item label="允许使用的账号" required>
          <el-select
            v-model="createDialog.form.accountIds"
            multiple
            filterable
            collapse-tags
            collapse-tags-tooltip
            :placeholder="accounts.length === 0 ? '暂无可选账号' : '选择一个或多个账号'"
            class="full"
          >
            <template #header>
              <el-checkbox
                v-model="allAccounts"
                :indeterminate="createDialog.form.accountIds.length > 0 && !allAccounts"
                :disabled="accounts.length === 0"
              >全部账号（已选 {{ createDialog.form.accountIds.length }} / {{ accounts.length }}）</el-checkbox>
            </template>
            <el-option
              v-for="account in accounts"
              :key="account.id"
              :label="accountOptionLabel(account)"
              :value="account.id"
            />
          </el-select>
          <div class="field-hint">外部程序使用账号 ID。显示编号在账号删除后可以复用。</div>
        </el-form-item>

        <el-form-item v-if="availableMessages.length" label="消息助手权限" for="">
          <el-checkbox-group v-model="messageScopes" class="scope-grid">
            <el-checkbox
              v-for="scope in availableMessages" :key="scope.key" :value="scope.key"
              :disabled="messageDisabled(scope.key, messageScopes)" class="scope-option"
            >
              <div class="scope-option-title">{{ scope.label }}</div>
              <code class="cell-sub">{{ scope.key }}</code>
            </el-checkbox>
          </el-checkbox-group>
          <div class="field-hint">
            先选读取权限，每种至少指定一个目标。发送和受限回复只能选一项，均限于所选目标。<br>
            开启后会取消面板业务管理和通用发送权限。指定私聊还会取消私聊列表和通用历史读取权限。
          </div>
        </el-form-item>

        <MessageTargetPicker
          v-if="createDialog.visible && messageScopes.length && selectedAccounts.length"
          ref="targetPicker" :accounts="selectedAccounts" :read-groups="readGroups" :read-direct="readDirect"
        />
        <div v-else-if="messageScopes.length" class="mb-3 cell-sub">请先选择允许使用的账号，再为账号指定消息目标。</div>

        <section v-if="createDialog.replyPolicy" class="reply-policy">
          <h4>受限自动回复策略</h4>
          <div class="policy-fields">
            <el-form-item v-for="field in replyFields" :key="field.key" :label="field.label" required>
              <el-input-number
                v-model="createDialog.replyPolicy[field.key]" class="full" controls-position="right"
                :min="1" :max="field.max" :precision="0" :placeholder="`1 至 ${field.max}`"
              />
            </el-form-item>
          </div>
          <el-checkbox v-if="readGroups" v-model="createDialog.replyPolicy.mentionsOnly">
            群内仅回复提及我或回复我的消息
          </el-checkbox>
          <el-checkbox v-model="createDialog.replyPolicy.paused">创建后暂停此令牌的回复</el-checkbox>
          <div v-if="overview.replyPaused" class="field-hint">全局回复已暂停，恢复前所有令牌都无法自动回复。</div>
        </section>

        <el-form-item label="常规操作权限" for="" required>
          <template #label="{ label }">
            {{ label }}
            <el-checkbox
              v-model="allScopes"
              class="scope-all"
              :indeterminate="createDialog.form.scopes.length > 1 && !allScopes"
              :disabled="selectableScopes.length <= 1"
            >全选常规权限（含机器人和字典）</el-checkbox>
          </template>
          <el-checkbox-group v-model="createDialog.form.scopes" class="scope-list">
            <section v-for="group in scopeGroups" :key="group.title">
              <h4>{{ group.title }}</h4>
              <div class="scope-grid">
                <el-checkbox
                  v-for="scope in group.items"
                  :key="scope.key"
                  :value="scope.key"
                  :disabled="scope.key === REQUIRED_SCOPE || conflictsWithMessages(scope.key, messageScopes)"
                  class="scope-option"
                >
                  <div class="scope-option-title">
                    {{ scope.label }}
                    <el-tag v-if="scope.key === REQUIRED_SCOPE" size="small" type="info">必选</el-tag>
                  </div>
                  <code class="cell-sub">{{ scope.key }}</code>
                </el-checkbox>
              </div>
            </section>
          </el-checkbox-group>
          <div class="field-hint">全选只勾选可用的常规权限，取消后保留查看账号。消息助手和面板业务管理单独授权。机器人和字典权限适用于整个面板。</div>
        </el-form-item>
        <el-form-item v-if="hasPanelAdmin" label="面板业务管理">
          <el-checkbox v-model="createDialog.panelAdmin" :disabled="!allAccounts || !!messageScopes.length">
            允许调用面板业务操作（需选中全部账号）
          </el-checkbox>
          <div class="field-hint">单独授权后可管理全部账号、频道、群组、机器人和字典，包括删除账号和转让频道。</div>
        </el-form-item>
      </el-form>

      <template #footer>
        <el-button :disabled="createDialog.saving" @click="createDialog.visible = false">取消</el-button>
        <el-button type="primary" :loading="createDialog.saving" @click="submitCreate">创建令牌</el-button>
      </template>
    </el-dialog>

    <el-dialog
      append-to-body
      v-model="createdDialog.visible"
      title="访问令牌已创建"
      width="min(620px, 94vw)"
      :close-on-click-modal="false"
      @closed="clearCreatedToken"
    >
      <el-alert
        title="完整令牌只显示这一次"
        type="warning"
        :closable="false"
        show-icon
        description="请复制并妥善保存。关闭窗口后，若令牌遗失，请撤销并重新创建。"
        class="mb-3"
      />
      <div v-if="createdDialog.name" class="created-name">令牌「{{ createdDialog.name }}」</div>
      <div class="token-row">
        <el-input
          :model-value="createdDialog.token"
          readonly
          class="token-value"
          @focus="selectTokenText"
        />
        <el-button type="primary" :icon="CopyDocument" @click="copyCreatedToken">复制令牌</el-button>
      </div>
      <template #footer>
        <el-button type="primary" @click="createdDialog.visible = false">我已保存，关闭</el-button>
      </template>
    </el-dialog>
  </div>
</template>

<script setup lang="ts">
import { computed, reactive, ref, watch } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { CopyDocument, Refresh } from '@element-plus/icons-vue'
import { panelApi } from '@/api/panel'
import { writeClipboardText } from '@/utils/clipboard'
import { formatTime } from '@/utils/format'
import MessageTargetPicker from './api/MessageTargetPicker.vue'
import {
  conflictsWithMessages, defaultReplyPolicy, isMessageScope, messageDisabled,
  messageOptions, messageScope, replyFields, tokenAccounts,
} from './api/messageAccess'
import type {
  AccessTokenAccountOption,
  AccessTokenItem,
  AccessTokenOverview,
  AccessTokenReplyPolicy,
  AccessTokenScopeOption,
  CreateAccessTokenRequest,
} from '@/api/types'

const REQUIRED_SCOPE = 'accounts:read'

const props = defineProps<{ overview: AccessTokenOverview; loading: boolean }>()
const emit = defineEmits<{ refresh: [] }>()
const tokens = computed(() => props.overview.tokens)
const PANEL_ADMIN = 'panel:admin'
const scopes = computed(() => props.overview.scopes.filter(scope => scope.key !== PANEL_ADMIN && !isMessageScope(scope.key)))
const availableMessages = computed(() => messageOptions.filter(option => props.overview.scopes.some(scope => scope.key === option.key)))
const hasPanelAdmin = computed(() => props.overview.scopes.some(scope => scope.key === PANEL_ADMIN))
const accounts = computed(() => props.overview.accounts)
const accountLabels = computed(() => new Map(accounts.value.map(account => [account.id, accountOptionLabel(account)])))
const revokingId = ref('')
const pausingId = ref('')
const busy = computed(() => props.loading || !!revokingId.value || !!pausingId.value)
const targetPicker = ref<InstanceType<typeof MessageTargetPicker>>()

const scopeGroups = computed(() => {
  const sections: Record<string, string> = {
    accounts: '账号', dashboard: '账号', chats: '私聊', messages: '私聊',
    channels: '频道', groups: '群组',
    account_categories: '账号', channel_groups: '频道', group_categories: '群组',
  }
  const grouped = new Map<string, AccessTokenScopeOption[]>()
  for (const scope of scopes.value) {
    const title = sections[scope.key.split(':')[0]] ?? '机器人和字典 · 适用于整个面板'
    const items = grouped.get(title) ?? []
    items.push(scope)
    grouped.set(title, items)
  }
  return Array.from(grouped, ([title, items]) => ({ title, items }))
})

const createDialog = reactive({
  visible: false,
  saving: false,
  panelAdmin: false,
  messageScopes: [] as string[],
  replyPolicy: undefined as AccessTokenReplyPolicy | undefined,
  form: {
    name: '',
    accountIds: [] as number[],
    scopes: [REQUIRED_SCOPE] as string[],
  },
})

const selectedAccounts = computed(() => createDialog.form.accountIds.map(id => ({ id, label: accountLabel(id) })))
watch(accountLabels, labels => {
  if (createDialog.visible) createDialog.form.accountIds = createDialog.form.accountIds.filter(id => labels.has(id))
})

const allAccounts = computed({
  get: () => accounts.value.length > 0 && createDialog.form.accountIds.length === accounts.value.length,
  set(checked: boolean) {
    createDialog.form.accountIds = checked ? accounts.value.map(account => account.id) : []
  },
})

watch(allAccounts, checked => {
  if (!checked) createDialog.panelAdmin = false
})

const messageScopes = computed({
  get: () => createDialog.messageScopes,
  set(keys: string[]) {
    // 取消最后一项读取权限时，同时撤掉依赖目标的发送或回复权限。
    const selected = keys.filter(key => !messageDisabled(key, keys))
    createDialog.messageScopes = selected
    if (selected.length) {
      createDialog.panelAdmin = false
      createDialog.form.scopes = createDialog.form.scopes.filter(key => !conflictsWithMessages(key, selected))
    }
    createDialog.replyPolicy = selected.includes(messageScope.reply)
      ? createDialog.replyPolicy ?? defaultReplyPolicy()
      : undefined
  },
})
const readGroups = computed(() => messageScopes.value.includes(messageScope.groups))
const readDirect = computed(() => messageScopes.value.includes(messageScope.direct))
const selectableScopes = computed(() => scopes.value.filter(scope => !conflictsWithMessages(scope.key, messageScopes.value)))
const allScopes = computed({
  get: () => selectableScopes.value.length > 1 && selectableScopes.value.every(scope => createDialog.form.scopes.includes(scope.key)),
  set(checked: boolean) {
    createDialog.form.scopes = checked ? selectableScopes.value.map(scope => scope.key) : [REQUIRED_SCOPE]
  },
})

const createdDialog = reactive({
  visible: false,
  name: '',
  token: '',
})

function scopeLabel(key: string): string {
  return messageOptions.find(option => option.key === key)?.label
    || props.overview.scopes.find(item => item.key === key)?.label || key
}

function accountOptionLabel(account: AccessTokenAccountOption): string {
  return `${account.name} · 编号 #${account.displayNumber} · ID ${account.id}`
}

function accountLabel(id: number): string {
  return accountLabels.value.get(id) ?? `ID ${id}`
}

function openCreate() {
  createDialog.panelAdmin = false
  messageScopes.value = []
  createDialog.form.name = ''
  createDialog.form.accountIds = []
  createDialog.form.scopes = [REQUIRED_SCOPE]
  createDialog.visible = true
}

async function submitCreate() {
  if (createDialog.saving) return
  const name = createDialog.form.name.trim()
  if (!name) {
    ElMessage.warning('请输入令牌名称')
    return
  }
  const accountIds = Array.from(new Set(createDialog.form.accountIds))
  if (accountIds.length === 0) {
    ElMessage.warning('请至少选择一个允许使用的账号')
    return
  }
  const selectedScopes = new Set([REQUIRED_SCOPE, ...createDialog.form.scopes, ...messageScopes.value])
  const panelAdmin = createDialog.panelAdmin && allAccounts.value && !messageScopes.value.length
  if (panelAdmin) selectedScopes.add(PANEL_ADMIN)
  const payload: CreateAccessTokenRequest = { name, accountIds, scopes: Array.from(selectedScopes), panelAdmin }
  if (messageScopes.value.length) {
    const targets = targetPicker.value?.collect()
    if (!targets || typeof targets === 'string') {
      ElMessage.warning(targets || '请先指定消息目标')
      return
    }
    payload.messageTargets = targets
  }
  const policy = createDialog.replyPolicy
  if (policy) {
    for (const { key, label, max } of replyFields) {
      if (!Number.isInteger(policy[key]) || policy[key] < 1 || policy[key] > max) {
        ElMessage.warning(`${label}需为 1 至 ${max} 的整数`)
        return
      }
    }
    payload.replyPolicy = { ...policy }
  }

  createDialog.saving = true
  try {
    const result = await panelApi.createAccessToken(payload)
    createDialog.visible = false
    createdDialog.name = name
    createdDialog.token = result.token
    createdDialog.visible = true
    ElMessage.success('访问令牌已创建')
    emit('refresh')
  } catch {
    // 全局响应拦截器已显示服务端返回的 message，保留对话框以便修改后重试。
  } finally {
    createDialog.saving = false
  }
}

function selectTokenText(event: FocusEvent) {
  const target = event.target as HTMLInputElement | null
  target?.select()
}

function clearCreatedToken() {
  createdDialog.token = ''
  createdDialog.name = ''
}

async function copyCreatedToken() {
  if (!createdDialog.token) return
  try {
    await writeClipboardText(createdDialog.token)
    ElMessage.success('令牌已复制')
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : '复制失败，请手动选择令牌文本复制')
  }
}

async function setReplyPaused(paused: boolean, row?: AccessTokenItem) {
  if (busy.value) return
  pausingId.value = row?.id ?? 'all'
  try {
    const result = row
      ? await panelApi.setAccessTokenReplyPaused(row.id, paused)
      : await panelApi.setGlobalReplyPaused(paused)
    if (result.success === false) {
      ElMessage.error(result.message || '更新受限回复状态失败')
      return
    }
    const subject = row ? `「${row.name}」的受限回复` : '全部受限回复'
    ElMessage.success(subject + (paused ? '已暂停' : '已解除暂停'))
    emit('refresh')
  } catch {
    // 全局响应拦截器显示错误，暂停状态以服务端概览为准。
  } finally {
    pausingId.value = ''
  }
}

async function revoke(row: AccessTokenItem) {
  try {
    await ElMessageBox.confirm(
      `撤销「${row.name}」后，该令牌通过 API、MCP 和 CLI 的访问会立即失效，未执行的定时任务也会取消。此操作不可恢复。`,
      '撤销访问令牌',
      {
        type: 'warning',
        confirmButtonText: '确认撤销',
        cancelButtonText: '取消',
        confirmButtonClass: 'el-button--danger',
      },
    )
  } catch {
    return
  }

  revokingId.value = row.id
  try {
    await panelApi.revokeAccessToken(row.id)
    ElMessage.success('令牌已撤销')
    emit('refresh')
  } catch {
    // 全局响应拦截器已显示服务端返回的 message。
  } finally {
    revokingId.value = ''
  }
}

defineExpose({ openCreate })
</script>

<style scoped>
.mono {
  font-family: 'IBM Plex Mono', Consolas, monospace;
}

.token-actions, .scope-tags {
  display: flex;
  flex-wrap: wrap;
  gap: 4px;
}

.token-actions .el-button { margin: 0; }
.policy-summary { margin-top: 6px; line-height: 1.6; }
.token-form { max-height: 68vh; overflow-y: auto; padding-right: 8px; }
.reply-policy { margin-bottom: 18px; }
.reply-policy .el-checkbox { height: auto; margin-bottom: 6px; white-space: normal; }
.policy-fields { display: grid; grid-template-columns: repeat(auto-fit, minmax(155px, 1fr)); gap: 0 12px; }

.field-hint {
  margin-top: 4px;
  color: var(--tp-muted);
  font-size: 12px;
  line-height: 1.6;
}

.scope-all {
  margin-left: 12px;
  height: auto;
  vertical-align: middle;
}

.scope-list {
  width: 100%;
}

.scope-list h4, .reply-policy h4 {
  margin: 10px 0 6px;
  font-size: 14px;
}

.scope-grid {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 8px;
  width: 100%;
}

.scope-option {
  height: auto;
  margin-right: 0;
  padding: 10px;
  border: 1px solid var(--tp-border);
  border-radius: 4px;
  align-items: flex-start;
  white-space: normal;
}

.scope-option :deep(.el-checkbox__input) {
  margin-top: 2px;
}

.scope-option :deep(.el-checkbox__label) {
  min-width: 0;
  overflow-wrap: anywhere;
  white-space: normal;
  line-height: 1.5;
}

.scope-option-title {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 6px;
}

.created-name {
  margin-bottom: 8px;
  font-weight: 600;
  word-break: break-all;
}

.token-row {
  display: flex;
  gap: 8px;
  align-items: center;
}

.token-value {
  flex: 1;
  min-width: 0;
}

.token-value :deep(.el-input__inner) {
  font-family: 'IBM Plex Mono', Consolas, monospace;
}

@media (max-width: 640px) {
  .scope-grid {
    grid-template-columns: minmax(0, 1fr);
  }

  .token-row {
    flex-direction: column;
    align-items: stretch;
  }
}
</style>
