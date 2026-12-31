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
      <p class="api-lead">为每个外部程序单独授权，方便按需撤销。当前有 {{ activeCount }} 枚有效令牌。</p>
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
            <div v-if="row.lastBindingChange" class="cell-sub">最近自动移除的授权：{{ row.lastBindingChange }}</div>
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
        <el-table-column label="状态" width="106">
          <template #default="{ row }">
            <el-tag v-if="row.revokedAtUtc" type="info" size="small">已撤销</el-tag>
            <el-tag v-else-if="expired(row)" type="warning" size="small">已过期</el-tag>
            <el-tag v-else type="success" size="small">有效</el-tag>
            <div v-if="!row.revokedAtUtc && !expired(row) && row.replyPolicy" class="cell-sub">
              {{ row.replyPolicy.paused ? '单独暂停' : overview.replyPaused ? '全局暂停' : '回复启用' }}
            </div>
          </template>
        </el-table-column>
        <el-table-column label="创建时间与有效期" min-width="206">
          <template #default="{ row }">
            <div>{{ formatTime(row.createdAtUtc) }}</div>
            <div v-if="row.revokedAtUtc" class="cell-sub">
              撤销于 {{ formatTime(row.revokedAtUtc) }}<br>
              {{ row.revocationReason || '旧记录未保存撤销原因' }}
            </div>
            <div v-else class="cell-sub">{{ row.expiresAtUtc ? '到期于 ' + formatTime(row.expiresAtUtc) : '长期有效' }}</div>
          </template>
        </el-table-column>
        <el-table-column label="最近调用" min-width="170">
          <template #default="{ row }">{{ formatTime(row.lastUsedAtUtc) }}</template>
        </el-table-column>
        <el-table-column label="操作" width="126" fixed="right">
          <template #default="{ row }">
            <div v-if="!row.revokedAtUtc" class="token-actions">
              <el-button link type="primary" :disabled="busy" @click="openCreate(row)">{{ expired(row) ? '编辑并续期' : '编辑' }}</el-button>
              <el-button
                v-if="row.replyPolicy && !expired(row)" link type="primary" :disabled="busy"
                :loading="pausingId === row.id" @click="setReplyPaused(!row.replyPolicy.paused, row)"
              >{{ row.replyPolicy.paused ? '解除单独暂停' : '单独暂停回复' }}</el-button>
              <el-button link type="danger" :loading="revokingId === row.id" :disabled="busy" @click="revoke(row)">
                撤销
              </el-button>
            </div>
            <el-button v-else link type="primary" :disabled="busy" @click="openCreate(row)">重新授权</el-button>
          </template>
        </el-table-column>
      </el-table>
    </el-card>

    <el-dialog
      append-to-body
      v-model="createDialog.visible"
      :title="editing ? '编辑访问令牌' : createDialog.source ? '重新授权' : '创建访问令牌'"
      width="min(820px, 94vw)"
      top="6vh"
      destroy-on-close
      :show-close="!createDialog.saving"
      :close-on-press-escape="!createDialog.saving"
      :close-on-click-modal="false"
    >
      <el-form label-position="top" class="token-form" :disabled="createDialog.saving">
        <el-alert v-if="createDialog.source" class="mb-3" type="info" :closable="false" show-icon
          :title="editing ? '保存后原令牌继续使用，新权限和有效期立即生效。' : '请重新选择授权账号和消息目标。保存后生成新令牌，原令牌保持撤销。'"
        />
        <el-form-item label="令牌名称" required>
          <el-input
            v-model="createDialog.form.name"
            maxlength="64"
            show-word-limit
            placeholder="用于区分不同外部程序，例如：运营助手"
            @keyup.enter="submitCreate"
          />
        </el-form-item>

        <el-form-item label="有效期">
          <el-radio-group v-model="createDialog.permanent">
            <el-radio :value="true">长期有效</el-radio>
            <el-radio :value="false">指定到期时间</el-radio>
          </el-radio-group>
          <div v-if="!createDialog.permanent" class="full">
            <el-date-picker v-model="createDialog.expires" type="datetime" :clearable="false"
              placeholder="选择到期日期和时间" aria-label="到期时间" />
            <div class="field-hint">按浏览器本地时间选择。到期后停止访问，可编辑续期。</div>
          </div>
        </el-form-item>

        <el-form-item label="令牌用途" required>
          <el-radio-group v-model="createDialog.mode" class="purpose-options" aria-label="令牌用途">
            <el-radio value="full" border :disabled="!!fullUnavailable">完整管理权限（自用推荐）</el-radio>
            <el-radio value="custom" border>自定义常规权限</el-radio>
            <el-radio value="assistant" border :disabled="!listenOptions.length">消息助手（白名单值守）</el-radio>
          </el-radio-group>
          <div v-if="fullUnavailable" class="field-hint">完整管理权限不可用，{{ fullUnavailable }}。</div>
          <div v-if="!listenOptions.length" class="field-hint">当前面板未提供消息监听权限。</div>
        </el-form-item>

        <template v-if="createDialog.mode === 'full'">
          <el-alert type="warning" :closable="false" show-icon
            :title="`包含全部账号（${accounts.length} 个）、全部常规读写权限及面板业务管理（含删除账号、转让频道等）。`"
          />
          <el-checkbox v-if="createDialog.source?.revokedAtUtc" v-model="allAccounts">重新选择当前全部账号</el-checkbox>
          <el-collapse class="mt-3">
            <el-collapse-item title="查看包含的权限" name="permissions">
              <div class="scope-tags">
                <el-tag v-for="scope in scopes" :key="scope.key" :title="scope.key" type="info">{{ scope.label }}</el-tag>
                <el-tag :title="PANEL_ADMIN" type="warning">面板业务管理</el-tag>
              </div>
            </el-collapse-item>
          </el-collapse>
        </template>

        <el-form-item v-else :label="assistant ? '1. 允许使用的账号' : '允许使用的账号'" required>
          <div v-if="previousSelections.length && !createDialog.form.accountIds.length" class="previous-grants full">
            <div v-for="account in previousSelections" :key="account.id">
              {{ accountLabel(account.id) }}
              <span v-if="assistant && account.groupIds.length"> · 群 ID {{ account.groupIds.join('、') }}</span>
              <span v-if="assistant && account.userIds.length"> · 私聊用户 ID {{ account.userIds.join('、') }}</span>
            </div>
            <el-button link type="primary" :disabled="!canReselect" @click="reselectPrevious">
              {{ assistant ? '重新选择以上账号和目标' : '重新选择以上账号' }}
            </el-button>
          </div>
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
          <div class="field-hint">账号被删除、缺少 Telegram 用户 ID 或身份变化时，自动移除该账号的授权。全部账号失效后才自动撤销令牌。</div>
        </el-form-item>

        <template v-if="assistant">
          <el-form-item label="2. 监听范围" required>
            <el-checkbox-group v-model="listenScopes">
              <el-checkbox v-for="scope in listenOptions" :key="scope.key" :value="scope.key" :title="scope.key">
                {{ scope.label }}
              </el-checkbox>
            </el-checkbox-group>
            <div class="field-hint full">
              每种监听范围至少指定一个目标。发送和回复仅限指定目标。
              <span v-if="readDirect">监听指定私聊会取消查看全部私聊列表和历史的权限。</span>
            </div>
          </el-form-item>
        </template>
        <!-- 切换用途时仅隐藏目标草稿，账号移除和监听取消仍由选择器同步处理。 -->
        <div v-show="assistant">
          <MessageTargetPicker
            v-if="createDialog.visible && listenScopes.length && selectedAccounts.length" :initial-selections="initialSelections"
            ref="targetPicker" :accounts="selectedAccounts" :read-groups="readGroups" :read-direct="readDirect"
          />
        </div>
        <template v-if="assistant">
          <el-form-item label="3. 发送 / 回复方式" required>
            <el-radio-group v-model="createDialog.delivery" aria-label="发送或回复方式">
              <el-radio value="read">仅读取，不发送</el-radio>
              <el-radio v-for="scope in deliveryOptions" :key="scope.key" :value="scope.key" :title="scope.key"
                :disabled="!listenScopes.length">{{ scope.label }}</el-radio>
            </el-radio-group>
          </el-form-item>
          <section v-if="createDialog.delivery === messageScope.reply" class="reply-policy">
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
            <el-checkbox v-model="createDialog.replyPolicy.paused">暂停此令牌的回复</el-checkbox>
            <div v-if="overview.replyPaused" class="field-hint">全局回复已暂停，恢复前所有令牌都无法自动回复。</div>
          </section>

          <el-collapse>
            <el-collapse-item name="extra">
              <template #title>
                附加常规权限（可选）
                <el-tag v-if="createDialog.extraScopes.length" class="ml-2" size="small">已选 {{ createDialog.extraScopes.length }} 项</el-tag>
              </template>
              <div class="field-hint">默认包含查看账号。机器人和字典权限适用于整个面板。</div>
              <el-checkbox-group v-model="createDialog.extraScopes" class="scope-grid">
                <el-checkbox v-for="scope in extraOptions" :key="scope.key" :value="scope.key" :title="scope.key" class="scope-option">
                  {{ scope.label }}
                </el-checkbox>
              </el-checkbox-group>
            </el-collapse-item>
          </el-collapse>
        </template>

        <el-form-item v-if="createDialog.mode === 'custom'" label="常规操作权限" for="" required>
          <template #label="{ label }">
            {{ label }}
            <el-checkbox v-model="allScopes" class="scope-all"
              :indeterminate="createDialog.form.scopes.length > 1 && !allScopes"
              :disabled="scopes.length <= 1"
            >全选常规权限</el-checkbox>
          </template>
          <el-checkbox-group v-model="createDialog.form.scopes" class="scope-list">
            <section v-for="group in scopeGroups" :key="group.title">
              <h4>{{ group.title }}</h4>
              <div class="scope-grid">
                <el-checkbox v-for="scope in group.items" :key="scope.key" :value="scope.key" :title="scope.key"
                  :disabled="scope.key === REQUIRED_SCOPE" class="scope-option">
                  {{ scope.label }}
                  <el-tag v-if="scope.key === REQUIRED_SCOPE" size="small" type="info">必选</el-tag>
                </el-checkbox>
              </div>
            </section>
          </el-checkbox-group>
        </el-form-item>
        <template v-if="createDialog.mode === 'custom'">
          <el-form-item v-if="hasPanelAdmin && allAccounts">
            <el-checkbox v-model="createDialog.panelAdmin" :title="PANEL_ADMIN">同时允许面板业务管理</el-checkbox>
            <div class="field-hint full">可管理全部账号、频道、群组、机器人和字典，包括删除账号和转让频道。</div>
          </el-form-item>
          <div v-else-if="createDialog.panelAdmin" class="field-hint">
            {{ adminWarning }}
            <el-button link type="primary" @click="createDialog.panelAdmin = false">取消原管理授权</el-button>
          </div>
        </template>
      </el-form>

      <template #footer>
        <el-button :disabled="createDialog.saving" @click="createDialog.visible = false">取消</el-button>
        <el-button type="primary" :loading="createDialog.saving" @click="submitCreate">{{ editing ? '保存修改' : '创建令牌' }}</el-button>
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
import { ElDatePicker, ElMessage, ElMessageBox } from 'element-plus'
import 'element-plus/es/components/date-picker/style/css'
import { CopyDocument, Refresh } from '@element-plus/icons-vue'
import { panelApi } from '@/api/panel'
import { writeClipboardText } from '@/utils/clipboard'
import { formatTime } from '@/utils/format'
import MessageTargetPicker from './api/MessageTargetPicker.vue'
import {
  conflictsWithMessages, defaultReplyPolicy, isMessageScope,
  messageOptions, messageScope, replyFields, tokenAccounts,
} from './api/messageAccess'
import type {
  AccessTokenAccountOption,
  AccessTokenItem,
  AccessTokenOverview,
  AccessTokenScopeOption,
  CreateAccessTokenRequest,
} from '@/api/types'

const REQUIRED_SCOPE = 'accounts:read'

const props = defineProps<{ overview: AccessTokenOverview; loading: boolean }>()
const emit = defineEmits<{ refresh: [] }>()
const tokens = computed(() => props.overview.tokens ?? [])
const now = ref(Date.now())
function expired(token: AccessTokenItem) {
  return !!token.expiresAtUtc && Date.parse(token.expiresAtUtc) <= now.value
}
const activeCount = computed(() => tokens.value.filter(t => !t.revokedAtUtc && !expired(t)).length)
// 只在下一个到期时间更新列表，切换页面或刷新概览时取消旧定时器。
watch([tokens, now], ([rows], _, onCleanup) => {
  const current = Date.now()
  const upcoming = rows.filter(t => !t.revokedAtUtc && t.expiresAtUtc).map(t => Date.parse(t.expiresAtUtc!))
    .filter(time => time > now.value)
  if (!upcoming.length) return
  const delay = Math.min(...upcoming) - current
  const timer = setTimeout(() => { now.value = Date.now() }, Math.min(Math.max(delay, 1), 2_147_483_647))
  onCleanup(() => clearTimeout(timer))
}, { immediate: true })
const PANEL_ADMIN = 'panel:admin'
const scopes = computed(() => props.overview.scopes.filter(scope => scope.key !== PANEL_ADMIN && !isMessageScope(scope.key)))
const availableMessages = computed(() => messageOptions.filter(option => props.overview.scopes.some(scope => scope.key === option.key)))
const listenOptions = computed(() => availableMessages.value.filter(({ key }) => isListenScope(key)))
const deliveryOptions = computed(() => availableMessages.value.filter(({ key }) => !isListenScope(key)))
const hasPanelAdmin = computed(() => props.overview.scopes.some(scope => scope.key === PANEL_ADMIN))
const accounts = computed(() => props.overview.accounts)
const fullUnavailable = computed(() => {
  if (!hasPanelAdmin.value) return '当前面板未提供业务管理权限'
  if (!accounts.value.length) return '暂无可选账号，请先登录并同步账号'
  return ''
})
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
  source: undefined as AccessTokenItem | undefined,
  permanent: true,
  expires: null as Date | null,
  mode: 'custom' as 'full' | 'custom' | 'assistant',
  panelAdmin: false,
  listenScopes: [] as string[],
  delivery: 'read',
  extraScopes: [] as string[],
  replyPolicy: defaultReplyPolicy(),
  form: {
    name: '',
    accountIds: [] as number[],
    scopes: [REQUIRED_SCOPE] as string[],
  },
})

const editing = computed(() => !!createDialog.source && !createDialog.source.revokedAtUtc)
const assistant = computed(() => createDialog.mode === 'assistant')
const initialSelections = ref<ReturnType<typeof tokenAccounts>>([])
const previousSelections = computed(() => createDialog.source?.revokedAtUtc ? tokenAccounts(createDialog.source) : [])
const canReselect = computed(() => previousSelections.value.every(account => accountLabels.value.has(account.id)))
function reselectPrevious() {
  createDialog.form.accountIds = previousSelections.value.map(account => account.id)
  if (assistant.value) initialSelections.value = previousSelections.value
}

const selectedAccounts = computed(() => createDialog.form.accountIds.map(id => ({ id, label: accountLabel(id) })))
watch(accountLabels, labels => {
  if (createDialog.visible) createDialog.form.accountIds = createDialog.form.accountIds.filter(id => labels.has(id))
})

function coversAllAccounts(ids: number[]) {
  const selected = new Set(ids)
  return selected.size > 0 && selected.size === accounts.value.length
    && accounts.value.every(account => selected.has(account.id))
}

const allAccounts = computed({
  get: () => coversAllAccounts(createDialog.form.accountIds),
  set(checked: boolean) {
    createDialog.form.accountIds = checked ? accounts.value.map(account => account.id) : []
  },
})

watch(allAccounts, checked => {
  // 已有管理授权必须明确取消，避免重新选择账号的中间状态导致降权。
  if (!checked && !createDialog.source?.scopes.includes(PANEL_ADMIN)) createDialog.panelAdmin = false
}, { flush: 'sync' })

const adminWarning = computed(() => fullUnavailable.value || '原令牌包含面板业务管理，请选中全部账号或取消原管理授权。')
const allScopes = computed({
  get: () => scopes.value.every(scope => createDialog.form.scopes.includes(scope.key)),
  set(checked: boolean) {
    createDialog.form.scopes = checked ? scopes.value.map(scope => scope.key) : [REQUIRED_SCOPE]
  },
})

function isListenScope(key: string) {
  return key === messageScope.groups || key === messageScope.direct
}

const listenScopes = computed({
  get: () => createDialog.listenScopes,
  set(keys: string[]) {
    createDialog.listenScopes = keys
    if (!keys.length) createDialog.delivery = 'read'
    createDialog.extraScopes = createDialog.extraScopes.filter(key => !conflictsWithMessages(key, readDirect.value))
  },
})
const readGroups = computed(() => createDialog.listenScopes.includes(messageScope.groups))
const readDirect = computed(() => createDialog.listenScopes.includes(messageScope.direct))
const extraOptions = computed(() => scopes.value.filter(({ key }) =>
  key !== REQUIRED_SCOPE && !conflictsWithMessages(key, readDirect.value)))

// 选择器卸载后丢弃初始快照，重新勾选账号或监听范围时从空白开始。
watch([selectedAccounts, listenScopes], ([selected, listening]) => {
  if (!selected.length || !listening.length) initialSelections.value = []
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
  return accountLabels.value.get(id) ?? `ID ${id}（已移除或缺少用户 ID）`
}

function openCreate(row?: AccessTokenItem) {
  createDialog.source = row
  createDialog.form.name = row?.name ?? ''
  const keys = row?.scopes ?? [REQUIRED_SCOPE]
  const regular = keys.filter(key => key !== PANEL_ADMIN && !isMessageScope(key))
  createDialog.form.accountIds = row && editing.value ? [...row.accountIds] : []
  createDialog.form.scopes = regular
  createDialog.panelAdmin = keys.includes(PANEL_ADMIN)
  if (keys.some(isMessageScope)) {
    createDialog.mode = 'assistant'
  } else if (row && createDialog.panelAdmin && !fullUnavailable.value && coversAllAccounts(row.accountIds) && allScopes.value) {
    createDialog.mode = 'full'
  } else {
    createDialog.mode = 'custom'
  }
  initialSelections.value = row && editing.value && assistant.value ? tokenAccounts(row) : []
  createDialog.extraScopes = assistant.value ? regular.filter(key => key !== REQUIRED_SCOPE) : []
  listenScopes.value = keys.filter(isListenScope)
  createDialog.delivery = keys.find(key => key === messageScope.send || key === messageScope.reply) ?? 'read'
  createDialog.replyPolicy = row?.replyPolicy ? { ...row.replyPolicy } : defaultReplyPolicy()
  createDialog.permanent = !row?.expiresAtUtc
  createDialog.expires = row?.expiresAtUtc ? new Date(row.expiresAtUtc) : null
  createDialog.visible = true
}

async function submitCreate() {
  if (createDialog.saving) return
  const name = createDialog.form.name.trim()
  if (!name) {
    ElMessage.warning('请输入令牌名称')
    return
  }
  const full = createDialog.mode === 'full'
  if (full && fullUnavailable.value) {
    ElMessage.warning(fullUnavailable.value)
    return
  }
  if (full && createDialog.source?.revokedAtUtc && !allAccounts.value) {
    ElMessage.warning('请重新选择当前全部账号')
    return
  }
  const accountIds = full ? accounts.value.map(account => account.id) : Array.from(new Set(createDialog.form.accountIds))
  if (accountIds.length === 0) {
    ElMessage.warning('请至少选择一个允许使用的账号')
    return
  }
  // 完整管理直接按概览生成授权，其他用途只提交当前表单中可见的选择。
  const selectedScopes = new Set([REQUIRED_SCOPE])
  const panelAdmin = full || (createDialog.mode === 'custom' && createDialog.panelAdmin)
  if (assistant.value) {
    if (!listenScopes.value.length) {
      ElMessage.warning('请至少选择一项监听范围')
      return
    }
    for (const key of createDialog.extraScopes) selectedScopes.add(key)
    for (const key of listenScopes.value) selectedScopes.add(key)
    if (createDialog.delivery !== 'read') selectedScopes.add(createDialog.delivery)
  } else {
    const regular = full ? scopes.value.map(scope => scope.key) : createDialog.form.scopes
    for (const key of regular) selectedScopes.add(key)
    if (panelAdmin && !full && (!hasPanelAdmin.value || !allAccounts.value)) {
      ElMessage.warning(adminWarning.value)
      return
    }
    if (panelAdmin) selectedScopes.add(PANEL_ADMIN)
  }
  const payload: CreateAccessTokenRequest = { name, accountIds, scopes: Array.from(selectedScopes), panelAdmin }
  if (!createDialog.permanent) {
    const expires = createDialog.expires
    if (!expires || !(expires.getTime() > Date.now())) {
      ElMessage.warning('请选择未来的到期时间')
      return
    }
    payload.expiresAtUtc = expires.toISOString()
  } else if (editing.value) {
    payload.expiresAtUtc = null
  }
  if (assistant.value) {
    const targets = targetPicker.value?.collect()
    if (!targets || typeof targets === 'string') {
      ElMessage.warning(targets || '请先指定消息目标')
      return
    }
    payload.messageTargets = targets
  }
  if (assistant.value && createDialog.delivery === messageScope.reply) {
    const policy = createDialog.replyPolicy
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
    const source = createDialog.source
    if (editing.value && source) {
      await panelApi.updateAccessToken(source.id, { ...payload, revision: source.revision })
      ElMessage.success('已更新访问令牌')
    } else {
      const result = await panelApi.createAccessToken(payload)
      createdDialog.name = name
      createdDialog.token = result.token
      createdDialog.visible = true
      ElMessage.success('访问令牌已创建')
    }
    createDialog.visible = false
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

.purpose-options {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  width: 100%;
  gap: 8px;
}

.purpose-options .el-radio {
  margin: 0;
  height: auto;
  padding: 12px;
}

.purpose-options :deep(.el-radio__label) {
  white-space: normal;
  line-height: 1.5;
}

.previous-grants {
  margin-bottom: 8px;
  line-height: 1.6;
  overflow-wrap: anywhere;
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
  .scope-grid, .purpose-options {
    grid-template-columns: minmax(0, 1fr);
  }

  .token-row {
    flex-direction: column;
    align-items: stretch;
  }
}
</style>
