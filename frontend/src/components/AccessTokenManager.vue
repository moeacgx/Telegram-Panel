<template>
  <div>
    <el-alert
      title="同一枚令牌可用于 API、MCP 和 CLI。为每个外部程序单独授权，方便按需撤销。"
      type="info"
      :closable="false"
      show-icon
      class="mb-3"
    />

    <el-card shadow="never" class="page-card">
      <div class="toolbar">
        <div class="toolbar-title">访问令牌 ({{ tokens.length }})</div>
        <div class="toolbar-spacer" />
        <el-button :icon="Refresh" :loading="loading" @click="load">刷新</el-button>
        <el-button type="primary" :icon="Plus" @click="openCreate">创建令牌</el-button>
      </div>
    </el-card>

    <el-card shadow="never" class="page-card mt-4">
      <el-table v-loading="loading" :data="tokens" stripe empty-text="还没有访问令牌，点击“创建令牌”生成一枚。">
        <el-table-column label="令牌" min-width="190">
          <template #default="{ row }">
            <div class="cell-main">{{ row.name }}</div>
            <div class="cell-sub mono">{{ row.prefix }}…</div>
          </template>
        </el-table-column>
        <el-table-column label="授权账号" min-width="230">
          <template #default="{ row }">
            <div v-for="id in row.accountIds" :key="id">{{ accountLabel(id) }}</div>
            <div v-if="row.accountIds.length === 0" class="cell-sub">未授权账号</div>
          </template>
        </el-table-column>
        <el-table-column label="操作权限" min-width="220">
          <template #default="{ row }">
            <div class="scope-tags">
              <el-tag v-for="key in row.scopes" :key="key" size="small" type="info" :title="key">{{ scopeLabel(key) }}</el-tag>
            </div>
          </template>
        </el-table-column>
        <el-table-column label="状态" width="90">
          <template #default="{ row }">
            <el-tag :type="row.revokedAtUtc ? 'info' : 'success'" size="small">{{ row.revokedAtUtc ? '已撤销' : '有效' }}</el-tag>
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
        <el-table-column label="操作" width="90" fixed="right">
          <template #default="{ row }">
            <el-button
              v-if="!row.revokedAtUtc"
              link
              type="danger"
              :loading="revokingId === row.id"
              :disabled="!!revokingId && revokingId !== row.id"
              @click="revoke(row)"
            >撤销</el-button>
            <span v-else class="cell-sub">-</span>
          </template>
        </el-table-column>
      </el-table>
    </el-card>

    <el-card shadow="never" class="page-card mt-4">
      <template #header>最近调用记录（本次启动以来，最多 100 条）</template>
      <el-table :data="logs" size="small" stripe max-height="360" empty-text="暂无调用记录">
        <el-table-column label="时间" min-width="170">
          <template #default="{ row }">{{ formatTime(row.timeUtc) }}</template>
        </el-table-column>
        <el-table-column label="令牌" min-width="180">
          <template #default="{ row }">{{ logTokenLabel(row.tokenId) }}</template>
        </el-table-column>
        <el-table-column label="操作" min-width="220" prop="operation" />
        <el-table-column label="状态码" width="100">
          <template #default="{ row }">
            <el-tag :type="row.status >= 400 ? 'danger' : 'success'" size="small">{{ row.status }}</el-tag>
          </template>
        </el-table-column>
      </el-table>
    </el-card>

    <el-card shadow="never" class="page-card mt-4">
      <template #header>接入说明</template>
      <div class="guide-grid">
        <section class="guide-block">
          <h3>HTTP API</h3>
          <p class="cell-sub">
            根地址 <code>{{ apiBase }}</code>，每个请求携带请求头
            <code>Authorization: Bearer &lt;访问令牌&gt;</code>。
            可用 <code>GET /context</code> 查看授权目录，<code>GET /openapi.json</code> 获取接口定义。
          </p>
          <pre class="guide-code">{{ apiExample }}</pre>
          <el-button link type="primary" :icon="CopyDocument" @click="copyText(apiExample, 'API 示例')">复制示例</el-button>
        </section>

        <section class="guide-block">
          <h3>MCP</h3>
          <p class="cell-sub">
            Streamable HTTP 地址 <code>{{ mcpUrl }}</code>，请求头同样使用
            <code>Authorization: Bearer &lt;访问令牌&gt;</code>。
          </p>
          <pre class="guide-code">{{ mcpExample }}</pre>
          <el-button link type="primary" :icon="CopyDocument" @click="copyText(mcpExample, 'MCP 示例')">复制示例</el-button>
        </section>

        <section class="guide-block">
          <h3>命令行 tgpanel</h3>
          <p class="cell-sub">
            CLI 从环境变量 <code>TGPANEL_URL</code> 和 <code>TGPANEL_TOKEN</code> 读取面板地址与访问令牌。
          </p>
          <pre class="guide-code">{{ cliExample }}</pre>
          <el-button link type="primary" :icon="CopyDocument" @click="copyText(cliExample, 'CLI 示例')">复制示例</el-button>
        </section>
      </div>

      <el-alert type="info" :closable="false" class="mt-4">
        <template #title>权限说明</template>
        <ul class="scope-guide">
          <li><code>accounts:read</code>（必选）：列出令牌授权范围内的账号，调用时使用稳定的账号 ID。</li>
          <li><code>channels:create</code>：为授权账号创建单个私密频道，立即执行或带 <code>at</code> 定时执行。</li>
          <li><code>tasks:read</code>：查询本令牌提交的任务。</li>
          <li><code>tasks:cancel</code>：取消本令牌尚未执行的任务。</li>
        </ul>
      </el-alert>
    </el-card>

    <el-dialog
      v-model="createDialog.visible"
      title="创建访问令牌"
      width="min(820px, 94vw)"
      destroy-on-close
      :close-on-click-modal="false"
    >
      <el-form label-position="top">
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
            <el-option
              v-for="account in accounts"
              :key="account.id"
              :label="accountOptionLabel(account)"
              :value="account.id"
            />
          </el-select>
          <div class="field-hint">外部程序使用账号 ID。显示编号在账号删除后可以复用。</div>
        </el-form-item>

        <el-form-item label="操作权限" required>
          <el-checkbox-group v-model="createDialog.form.scopes" class="scope-list">
            <section v-for="group in scopeGroups" :key="group.title">
              <h4>{{ group.title }}</h4>
              <div class="scope-grid">
                <el-checkbox
                  v-for="scope in group.items"
                  :key="scope.key"
                  :value="scope.key"
                  :disabled="scope.key === REQUIRED_SCOPE"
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
          <div class="field-hint">默认仅授权查看账号。系统级权限适用于整个面板，勾选前请核对范围。</div>
        </el-form-item>
      </el-form>

      <template #footer>
        <el-button :disabled="createDialog.saving" @click="createDialog.visible = false">取消</el-button>
        <el-button type="primary" :loading="createDialog.saving" @click="submitCreate">创建令牌</el-button>
      </template>
    </el-dialog>

    <el-dialog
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
import { computed, onMounted, reactive, ref } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { CopyDocument, Plus, Refresh } from '@element-plus/icons-vue'
import { panelApi } from '@/api/panel'
import { writeClipboardText } from '@/utils/clipboard'
import { formatTime } from '@/utils/format'
import type {
  AccessTokenAccountOption,
  AccessTokenItem,
  AccessTokenLogEntry,
  AccessTokenScopeOption,
} from '@/api/types'

const REQUIRED_SCOPE = 'accounts:read'

const loading = ref(false)
const revokingId = ref('')
const tokens = ref<AccessTokenItem[]>([])
const scopes = ref<AccessTokenScopeOption[]>([])
const accounts = ref<AccessTokenAccountOption[]>([])
const logs = ref<AccessTokenLogEntry[]>([])

const scopeGroups = computed(() => {
  const sections: Record<string, string> = {
    accounts: '账号', dashboard: '账号', chats: '私聊', messages: '私聊',
    channels: '频道', groups: '群组', tasks: '本令牌的任务',
  }
  const grouped = new Map<string, AccessTokenScopeOption[]>()
  for (const scope of scopes.value) {
    const title = sections[scope.key.split(':')[0]] ?? '系统级权限 · 适用于整个面板'
    const items = grouped.get(title) ?? []
    items.push(scope)
    grouped.set(title, items)
  }
  return Array.from(grouped, ([title, items]) => ({ title, items }))
})

const createDialog = reactive({
  visible: false,
  saving: false,
  form: {
    name: '',
    accountIds: [] as number[],
    scopes: [REQUIRED_SCOPE] as string[],
  },
})

const createdDialog = reactive({
  visible: false,
  name: '',
  token: '',
})

const origin = window.location.origin
const apiBase = `${origin}/api/v1`
const mcpUrl = `${origin}/mcp`

const apiExample = [
  `curl -s "${apiBase}/accounts" \\`,
  '  -H "Authorization: Bearer <访问令牌>"',
].join('\n')

const mcpExample = [
  `curl -s "${mcpUrl}" \\`,
  '  -H "Authorization: Bearer <访问令牌>" \\',
  '  -H "Content-Type: application/json" \\',
  '  -H "Accept: application/json, text/event-stream" \\',
  `  -d '{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}'`,
].join('\n')

const cliExample = [
  `export TGPANEL_URL="${origin}"`,
  'export TGPANEL_TOKEN="<访问令牌>"',
  'tgpanel accounts --json',
].join('\n')

function scopeLabel(key: string): string {
  return scopes.value.find((item) => item.key === key)?.label
    || key
}

function accountOptionLabel(account: AccessTokenAccountOption): string {
  return `${account.name} · 编号 #${account.displayNumber} · ID ${account.id}`
}

function accountLabel(id: number): string {
  const account = accounts.value.find((item) => item.id === id)
  return account ? accountOptionLabel(account) : `ID ${id}`
}

function logTokenLabel(tokenId: string): string {
  const token = tokens.value.find((item) => item.id === tokenId)
  return token ? `${token.name}（${token.prefix}…）` : tokenId
}

async function load() {
  loading.value = true
  try {
    const data = await panelApi.accessTokens()
    tokens.value = data.tokens || []
    scopes.value = data.scopes || []
    accounts.value = data.accounts || []
    logs.value = data.logs || []
  } catch {
    // 全局响应拦截器已显示服务端返回的 message。
  } finally {
    loading.value = false
  }
}

function openCreate() {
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
  const selectedScopes = new Set(createDialog.form.scopes)
  selectedScopes.add(REQUIRED_SCOPE)

  createDialog.saving = true
  try {
    const result = await panelApi.createAccessToken({
      name,
      accountIds,
      scopes: Array.from(selectedScopes),
    })
    createDialog.visible = false
    createdDialog.name = name
    createdDialog.token = result.token
    createdDialog.visible = true
    ElMessage.success('访问令牌已创建')
    await load()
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

async function copyText(text: string, label: string) {
  try {
    await writeClipboardText(text)
    ElMessage.success(`已复制${label}`)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : '复制失败，请手动选择文本复制')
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
    await load()
  } catch {
    // 全局响应拦截器已显示服务端返回的 message。
  } finally {
    revokingId.value = ''
  }
}

onMounted(load)
</script>

<style scoped>
.mono {
  font-family: 'IBM Plex Mono', Consolas, monospace;
}

.scope-tags {
  display: flex;
  flex-wrap: wrap;
  gap: 4px;
}

.guide-grid {
  display: grid;
  grid-template-columns: repeat(3, minmax(0, 1fr));
  gap: 16px;
}

.guide-block {
  min-width: 0;
  display: flex;
  flex-direction: column;
  align-items: flex-start;
  gap: 8px;
}

.guide-block h3 {
  margin: 0;
  font-size: 14px;
  font-weight: 600;
}

.guide-block p {
  margin: 0;
  line-height: 1.7;
}

.guide-code {
  width: 100%;
  margin: 0;
  padding: 10px 12px;
  border: 1px solid var(--tp-border);
  border-radius: 4px;
  background: var(--tp-code-bg);
  color: var(--tp-text);
  font-family: 'IBM Plex Mono', Consolas, monospace;
  font-size: 12px;
  line-height: 1.65;
  white-space: pre-wrap;
  word-break: break-word;
}

.guide-block code,
.scope-guide code,
.field-hint code {
  font-family: 'IBM Plex Mono', Consolas, monospace;
  background: var(--tp-info-bg);
  color: var(--tp-accent);
  border-radius: 4px;
  padding: 1px 5px;
  font-size: 12px;
  word-break: break-all;
}

.scope-guide {
  margin: 6px 0 0;
  padding-left: 18px;
  line-height: 1.8;
}

.field-hint {
  margin-top: 4px;
  color: var(--tp-muted);
  font-size: 12px;
  line-height: 1.6;
}

.scope-list {
  width: 100%;
  max-height: 42vh;
  overflow-y: auto;
}

.scope-list h4 {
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

@media (max-width: 960px) {
  .guide-grid {
    grid-template-columns: minmax(0, 1fr);
  }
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
