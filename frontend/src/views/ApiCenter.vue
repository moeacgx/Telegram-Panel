<template>
  <div class="api-center">
    <header ref="heading" class="api-row heading">
      <div>
        <h1>API 管理</h1>
        <p class="api-lead">用同一枚访问令牌连接 AI 助手、外部程序和命令行。</p>
      </div>
      <div class="actions">
        <el-button type="primary" :icon="CopyDocument" :disabled="!copyContent" @click="copyText(copyContent, copyLabel)">
          复制{{ copyLabel }}
        </el-button>
        <el-button :icon="Plus" :disabled="!overview || loading" @click="tokenManager?.openCreate()">创建令牌</el-button>
      </div>
    </header>

    <el-tabs v-model="activeTab" class="api-tabs">
      <el-tab-pane v-for="guide in guides" :key="guide.id" :label="guide.label" :name="guide.id" lazy>
        <ApiGuidePanel
          v-model="clients[guide.id]" :guide="guide" :count="operations.length"
          @tokens="activeTab = 'tokens'" @tools="showTool()" @example="showExample" @copy="copyText"
        />
      </el-tab-pane>
      <el-tab-pane label="工具目录" name="tools" lazy>
        <ApiToolDirectory
          ref="directory" v-loading="loading" :operations="operations" :actions="overview?.panelActions" @copy="copyText" @example="showExample"
        />
      </el-tab-pane>
      <el-tab-pane label="请求示例" name="examples" lazy>
        <el-card v-loading="loading" shadow="never" class="page-card">
          <div class="examples">
            <div class="scenarios">
              <el-button
                v-for="item in examples" :key="item.name" text
                :class="{ selected: item.name === sample.name }" :aria-pressed="item.name === sample.name"
                @click="sample = item"
              >{{ item.title }}</el-button>
            </div>
            <section v-if="operation">
              <h2>{{ sample.title }}</h2>
              <p class="api-lead">{{ sample.result }}</p>
              <div class="permissions">
                所需权限 <code v-for="scope in sampleScopes" :key="scope">{{ scope }}</code>
                <el-button link type="primary" @click="showTool(operation.name)">查看参数</el-button>
              </div>
              <el-segmented v-model="format" :options="formats" aria-label="请求方式" />
              <ApiSnippet :code="sampleCode" :title="resumeCode ? '首次读取 · ' + sampleTitle : sampleTitle" @copy="copyText" />
              <template v-if="resumeCode">
                <p class="api-note">{{ resumeHint }}</p>
                <ApiSnippet :code="resumeCode" :title="'按游标续读 · ' + sampleTitle" @copy="copyText" />
              </template>
              <p class="api-note">{{ sampleHint }}</p>
            </section>
            <el-empty v-else-if="!loading" description="当前工具目录中没有此操作" />
          </div>
        </el-card>
      </el-tab-pane>
      <el-tab-pane label="访问令牌" name="tokens">
        <AccessTokenManager
          v-if="overview" ref="tokenManager" :overview="overview" :loading="loading" @refresh="load"
        />
      </el-tab-pane>
      <el-tab-pane label="调用记录" name="logs" lazy>
        <el-card shadow="never" class="page-card">
          <div class="api-row">
            <h2>调用记录</h2>
            <el-button :icon="Refresh" :loading="loading" @click="load">刷新</el-button>
          </div>
          <p class="api-lead">显示本次启动以来最近 100 条调用。点击工具名可以查看参数和权限。</p>
          <el-table v-loading="loading" :data="overview?.logs ?? []" class="mt-4" empty-text="暂无调用记录">
            <el-table-column label="时间" min-width="170">
              <template #default="{ row }">{{ formatTime(row.timeUtc) }}</template>
            </el-table-column>
            <el-table-column label="令牌" min-width="180">
              <template #default="{ row }">{{ tokenLabels.get(row.tokenId) ?? row.tokenId }}</template>
            </el-table-column>
            <el-table-column label="工具" min-width="220">
              <template #default="{ row }">
                <el-button type="primary" link @click="showTool(row.operation.split(' · ')[0])">{{ row.operation }}</el-button>
              </template>
            </el-table-column>
            <el-table-column label="状态码" width="100">
              <template #default="{ row }">
                <el-tag :type="row.status >= 400 ? 'danger' : 'success'" size="small">{{ row.status }}</el-tag>
              </template>
            </el-table-column>
          </el-table>
        </el-card>
      </el-tab-pane>
      <el-tab-pane label="原模块 API" name="module" lazy>
        <ModuleApiManager />
      </el-tab-pane>
    </el-tabs>
    <el-alert v-if="loadFailed && activeTab !== 'module'" type="warning" show-icon :closable="false" class="mt-4">
      <template #title>
        工具目录和令牌信息加载失败，请检查登录状态与面板版本。
        <el-button link type="primary" :loading="loading" @click="load">重新加载</el-button>
      </template>
    </el-alert>
  </div>
</template>

<script setup lang="ts">
import { computed, nextTick, onMounted, reactive, ref, shallowRef, watch } from 'vue'
import { ElMessage } from 'element-plus'
import { CopyDocument, Plus, Refresh } from '@element-plus/icons-vue'
import { panelApi } from '@/api/panel'
import type { AccessTokenOverview } from '@/api/types'
import AccessTokenManager from '@/components/AccessTokenManager.vue'
import ApiGuidePanel from '@/components/api/ApiGuidePanel.vue'
import ApiSnippet from '@/components/api/ApiSnippet.vue'
import ApiToolDirectory from '@/components/api/ApiToolDirectory.vue'
import ModuleApiManager from '@/components/api/ModuleApiManager.vue'
import { examples, guides, instructions, requestCode } from '@/components/api/guides'
import { isMessageScope, messageScope } from '@/components/api/messageAccess'
import { writeClipboardText } from '@/utils/clipboard'
import { formatTime } from '@/utils/format'
import { useLatestRequest } from '@/utils/useLatestRequest'

const activeTab = ref('mcp')
const heading = ref<HTMLElement>()
const tokenManager = ref<InstanceType<typeof AccessTokenManager>>()
const directory = ref<InstanceType<typeof ApiToolDirectory>>()
const overview = shallowRef<AccessTokenOverview>()
const { loading, run: loadOverview } = useLatestRequest()
const loadFailed = ref(false)
const operations = computed(() => overview.value?.operations ?? [])
const tokenLabels = computed(() => new Map(overview.value?.tokens.map(t => [t.id, `${t.name}（${t.prefix}…）`])))
const clients = reactive<Record<string, number>>({ mcp: 0, http: 0, cli: 0 })
const activeGuide = computed(() => guides.find(guide => guide.id === activeTab.value))
const formats = [
  { value: 'http', label: 'HTTP API' },
  { value: 'mcp', label: 'MCP' },
  { value: 'cli', label: '命令行' },
]
const format = ref('http')
const sample = shallowRef(examples[0])
const operation = computed(() => operations.value.find(op => op.name === sample.value.name))
const sampleScopes = computed(() => {
  const scope = operation.value?.scope
  if (scope === messageScope.send || scope === messageScope.reply) {
    return ['group' in sample.value.args ? messageScope.groups : messageScope.direct, scope]
  }
  return [scope || '有效令牌']
})
const sampleCode = computed(() => operation.value ? requestCode(sample.value, operation.value, format.value) : '')
const resumeCode = computed(() => operation.value && 'subscription' in sample.value.args
  ? requestCode(sample.value, operation.value, format.value, true) : '')
const resumeHint = '处理完一页后，按令牌、账号、会话和 subscription 保存 next_cursor。重连时替换 CURSOR，处理失败则沿用原游标。若 history_gap 有值，先核对缺失的进度消息。'
const sampleTitle = computed(() => {
  if (format.value === 'cli') return 'telegrampanel · Bash'
  if (format.value === 'mcp') return sample.value.name
  return `${operation.value?.method} ${operation.value?.path}`
})
const sampleHint = computed(() => {
  const ids = operation.value && isMessageScope(operation.value.scope) ? '请将示例中的 ID 替换为实际值。' : ''
  if (format.value === 'cli') return ids + '请先设置 TGPANEL_URL 和 TGPANEL_TOKEN。'
  if (format.value === 'mcp') return ids + '完成 MCP 初始化后发送这条 JSON-RPC 请求。'
  return ids + '运行前设置本机环境变量 TGPANEL_TOKEN。'
})
const copyLabel = computed(() => {
  if (activeTab.value === 'examples') return '请求示例'
  return activeGuide.value ? '接入说明' : 'MCP 说明'
})
const copyContent = computed(() => {
  if (activeTab.value === 'examples') {
    if (!sampleCode.value) return ''
    return [
      sample.value.title, sampleTitle.value, sampleCode.value, sample.value.result,
      ...(resumeCode.value ? [resumeHint, resumeCode.value] : []), sampleHint.value,
    ].join('\n')
  }
  const guide = activeGuide.value ?? guides[0]
  return instructions(guide, guide.clients[clients[guide.id]])
})

async function showTool(name = '') {
  activeTab.value = 'tools'
  await nextTick()
  directory.value?.showTool(name)
}

function showExample(name: string) {
  const item = examples.find(item => item.name === name)
  if (!item) return
  sample.value = item
  if (activeGuide.value) format.value = activeGuide.value.id
  activeTab.value = 'examples'
}

async function copyText(text: string, label: string) {
  try {
    await writeClipboardText(text)
    ElMessage.success(`已复制${label}`)
  } catch (error) {
    ElMessage.error(error instanceof Error ? error.message : '复制失败，请手动选择文本复制')
  }
}

async function load() {
  try {
    await loadOverview(panelApi.accessTokens, data => {
      overview.value = data
      loadFailed.value = !data.operations
    })
  } catch {
    loadFailed.value = true
  }
}

onMounted(load)
watch(activeTab, tab => {
  heading.value?.scrollIntoView({ block: 'nearest' })
  if (tab === 'logs') load()
}, { flush: 'post' })
</script>

<style scoped>
.api-center {
  --api-mono: 'IBM Plex Mono', Consolas, monospace;
  --api-line: #dce3ed;
  --api-muted: #5e718d;
  --api-secondary: #405574;
  --api-subtle: #f7f9fc;
  --api-ink: #101e34;
  container-type: inline-size;
  width: min(100%, 1320px);
  margin: 16px auto 32px;
  color: var(--api-ink);
}

html.dark .api-center {
  --api-line: var(--tp-border);
  --api-muted: var(--tp-muted);
  --api-secondary: var(--el-text-color-regular);
  --api-subtle: var(--tp-panel-2);
  --api-ink: var(--tp-text);
}

.api-center :deep(.api-row), .actions, .permissions {
  display: flex;
  align-items: center;
  flex-wrap: wrap;
  gap: 10px;
}

.api-center :deep(.api-row) { justify-content: space-between; }
.heading { margin-bottom: 24px; }
.heading h1 { margin: 0; font-size: 27px; font-weight: 650; line-height: 1.4; }
.actions .el-button { margin: 0; border-radius: 7px; }
.api-center :deep(.api-lead) { margin: 4px 0 0; color: var(--api-muted); line-height: 1.8; }
.api-center :deep(.api-note) { margin: 10px 0 0; color: var(--api-muted); font-size: 13px; line-height: 1.7; }
.api-center :deep(.api-row .api-note) { margin: 0; }
.api-center :deep(h2) { margin: 0; font-size: 19px; line-height: 1.55; font-weight: 650; }
.api-center :deep(code) {
  font: 12.5px/1.6 var(--api-mono);
  color: var(--api-secondary);
  background: var(--api-subtle);
  overflow-wrap: anywhere;
  border-radius: 4px;
  padding: 2px 5px;
}

.api-tabs :deep(.el-tabs__header) { margin: 0 0 22px; }
.api-tabs :deep(.el-tabs__nav-wrap::after) { height: 1px; background: var(--api-line); }
.api-tabs :deep(.el-tabs__item) { height: 46px; color: var(--api-secondary); }
.api-tabs :deep(.el-tabs__item:hover) { color: var(--tp-accent); }
.api-tabs :deep(.el-tabs__item.is-active) { font-weight: 600; color: var(--api-ink); }
.api-tabs :deep(.el-tabs__active-bar) { background: var(--api-ink); }
.api-tabs :deep(.page-card) {
  color: var(--api-ink);
  border: 1px solid var(--api-line);
  border-radius: 13px;
  box-shadow: none;
}

.api-tabs :deep(.page-card > .el-card__body) { padding: clamp(18px, 2.4cqw, 30px); }
.api-tabs :deep(.el-button.is-link) { min-height: 24px; font-size: 13px; }
.api-tabs :deep(.el-button.is-link .el-icon) { font-size: 15px; }
.api-tabs :deep(.el-segmented) {
  --el-segmented-bg-color: transparent;
  --el-segmented-item-selected-color: var(--api-ink);
  --el-segmented-item-selected-bg-color: var(--api-subtle);
  --el-segmented-item-hover-bg-color: var(--tp-info-bg);
  --el-border-radius-base: 9px;
  min-height: 37px;
  font-size: 13px;
}

.api-tabs :deep(.el-segmented__item-selected) {
  border: 1px solid var(--api-line);
  box-shadow: 0 1px 2px rgba(32, 50, 77, .08);
}
.api-tabs :deep(.el-segmented__item.is-selected) { font-weight: 600; }
.examples { display: grid; grid-template-columns: 195px minmax(0, 1fr); gap: 26px; }
.scenarios { display: flex; flex-direction: column; gap: 4px; }
.scenarios .el-button { justify-content: flex-start; margin: 0; border-radius: 7px; }
.scenarios .selected { color: var(--tp-accent); background: var(--tp-info-bg); font-weight: 600; }
.permissions { margin: 12px 0 16px; }

@container (max-width: 790px) {
  .heading { margin-bottom: 12px; }
  .heading h1 { font-size: 23px; }
  .actions .el-button { font-size: 13px; padding-inline: 10px; }
  .api-tabs :deep(.el-tabs__header) { margin-bottom: 16px; }
  .api-tabs :deep(.el-tabs__item) { padding: 0 12px; }
  .examples { grid-template-columns: minmax(0, 1fr); gap: 16px; }
  .scenarios { flex-direction: row; overflow-x: auto; }
  .scenarios .el-button { flex: none; padding-inline: 10px; }
}
</style>
