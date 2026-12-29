<template>
  <el-card shadow="never" class="page-card">
    <div class="api-row">
      <h2>工具目录</h2>
      <span class="api-note">{{ filtered.length }} 个工具<span v-if="actions.length"> · {{ matches.length }} 项面板操作</span></span>
    </div>
    <p class="api-lead">展开查看 HTTP 路径、工具名和参数。调用 <code>telegram_context</code> 时传入 <code>compact=true</code> 可快速核对账号和权限。</p>
    <div class="filters">
      <el-input v-model="query" :prefix-icon="Search" clearable placeholder="搜索工具、路径、权限或用途" aria-label="搜索工具" />
      <el-select v-model="category" aria-label="按分类筛选" placeholder="全部分类" clearable>
        <el-option v-for="item in categories" :key="item" :label="item" :value="item" />
      </el-select>
      <el-select v-model="method" aria-label="按方法筛选" placeholder="全部方法" clearable>
        <el-option label="GET" value="GET" />
        <el-option label="POST" value="POST" />
      </el-select>
    </div>
    <el-collapse v-if="filtered.length" v-model="expanded">
      <el-collapse-item v-for="op in filtered" :key="op.name" :name="op.name">
        <template #title>
          <span class="summary">
            <span>{{ op.description }}<span class="tool-name">{{ op.name }}</span></span>
            <span class="path"><b :class="op.method">{{ op.method }}</b> {{ op.path }}</span>
          </span>
        </template>
        <div class="tool-actions">
          <span>所需权限 <code>{{ op.scope || '有效令牌' }}</code></span>
          <el-button link type="primary" @click="emit('copy', op.name, '工具名')">复制工具名</el-button>
          <el-button link type="primary" @click="emit('copy', '/api/v1' + op.path, '接口路径')">复制接口路径</el-button>
          <el-button v-if="exampleTitles.has(op.name)" link type="primary" @click="emit('example', op.name)">查看示例</el-button>
        </div>
        <p v-if="op.scope === messageScope.send || op.scope === messageScope.reply" class="api-note">
          群组填写 <code>group</code>，私聊填写 <code>user_id</code>，二选一。令牌还需有该会话的专用读取权限。
        </p>
        <div v-if="Object.keys(op.inputSchema.properties).length" class="params">
          <table>
            <thead><tr><th>参数</th><th>类型</th><th>要求</th><th>说明</th></tr></thead>
            <tbody>
              <tr v-for="(field, name) in op.inputSchema.properties" :key="name">
                <td><code>{{ name }}</code></td><td>{{ field.type }}</td>
                <td>{{ op.inputSchema.required.includes(name) ? '必填' : '可选' }}</td>
                <td>{{ field.description }}</td>
              </tr>
            </tbody>
          </table>
        </div>
        <p v-else class="api-note">无需参数</p>
      </el-collapse-item>
    </el-collapse>
    <template v-if="matches.length">
      <h3>面板业务操作</h3>
      <p class="api-lead">需单独授予 <code>panel:admin</code>。复制 action 后保留花括号，实际 ID 填在 route 中。写入时还需传 request_id。</p>
      <el-collapse>
        <el-collapse-item v-for="item in matches" :key="item.action" :name="item.action">
          <template #title>
            <span class="summary">
              <span>{{ item.title }}<span class="tool-name">{{ item.action }}</span></span>
              <span class="path">{{ item.tool }}</span>
            </span>
          </template>
          <div class="tool-actions">
            <code>{{ item.tool === 'telegram_panel_query' ? 'GET /api/v1/panel/query' : 'POST /api/v1/panel/execute' }}</code>
            <el-button link type="primary" @click="emit('copy', item.action, 'action')">复制 action</el-button>
            <el-button link type="primary" @click="emit('copy', item.tool, '工具名')">复制工具名</el-button>
          </div>
          <p v-for="field in actionFields(item)" :key="field.key" class="action-field">
            <strong>{{ field.key }}</strong> {{ field.value }}
          </p>
          <p v-if="item.form" class="action-field"><strong>表单</strong> {{ item.form }}</p>
        </el-collapse-item>
      </el-collapse>
    </template>
    <el-empty v-if="!filtered.length && !matches.length" description="没有匹配的工具或面板操作" :image-size="76" />
  </el-card>
</template>

<script setup lang="ts">
import { computed, ref } from 'vue'
import { Search } from '@element-plus/icons-vue'
import type { OpenApiOperation, PanelAction } from '@/api/types'
import { examples } from './guides'
import { isMessageScope, messageScope } from './messageAccess'

const props = withDefaults(defineProps<{ operations: OpenApiOperation[]; actions?: PanelAction[] }>(), { actions: () => [] })
const emit = defineEmits<{ copy: [text: string, label: string]; example: [name: string] }>()
const query = ref('')
const category = ref('')
const method = ref('')
const expanded = ref<string[]>([])
const exampleTitles = new Map(examples.map(item => [item.name, item.title]))
const groups: Record<string, string> = {
  accounts: '账号', channels: '频道', groups: '群组',
  account_categories: '账号', channel_groups: '频道', group_categories: '群组', panel: '面板业务',
  chats: '私聊', messages: '私聊', bots: '机器人', dictionaries: '字典',
}

function group(op: OpenApiOperation) {
  if (!op.scope) return '接入'
  if (isMessageScope(op.scope)) return '消息助手'
  return groups[op.scope.split(':')[0]] ?? '统计'
}

const categories = computed(() => [...new Set(props.operations.map(group))])
const matches = computed(() => {
  if (category.value && category.value !== '面板业务') return []
  const keyword = query.value.trim().toLowerCase()
  return props.actions.filter(item => {
    const verb = item.tool === 'telegram_panel_query' ? 'GET' : 'POST'
    if (method.value && method.value !== verb) return false
    return [item.title, item.action, item.tool, 'panel:admin', '面板业务'].some(value => value.toLowerCase().includes(keyword))
  })
})

function actionFields(item: PanelAction) {
  return (['route', 'query', 'body'] as const).map(key => ({
    key: key === 'body' && item.body_required ? 'body（必填）' : key,
    value: Object.entries(item[key] ?? {}).map(([name, type]) => name + ' (' + type + ')').join('、'),
  })).filter(field => field.value)
}

const filtered = computed(() => {
  const keyword = query.value.trim().toLowerCase()
  const exact = props.operations.find(op => op.name === keyword)
  return props.operations.filter(op => {
    if (category.value && category.value !== group(op)) return false
    if (method.value && method.value !== op.method) return false
    if (exact) return op === exact
    return [op.name, op.scope, op.description, op.path, op.method, group(op), exampleTitles.get(op.name)]
      .some(value => value?.toLowerCase().includes(keyword))
  })
})

function showTool(name: string) {
  category.value = ''
  method.value = ''
  query.value = name
  expanded.value = name ? [name] : []
}

defineExpose({ showTool })
</script>

<style scoped>
.filters, .tool-actions {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 10px 14px;
  margin: 18px 0;
}

.filters .el-input { flex: 1 1 250px; max-width: 420px; }
.filters .el-select { width: 138px; }
.tool-actions .el-button { margin: 0; }
.action-field { overflow-wrap: anywhere; line-height: 1.8; }
.action-field strong { margin-right: 10px; }
h3 { margin-top: 24px; }
:deep(.el-collapse-item__header) { height: auto; min-height: 72px; text-align: left; }
:deep(.el-collapse-item__header:hover) { background: var(--api-subtle); }
.summary {
  display: grid;
  grid-template-columns: minmax(0, 1.2fr) minmax(0, 1fr);
  align-items: center;
  gap: 6px 20px;
  width: 100%;
  padding: 12px 6px;
  overflow-wrap: anywhere;
  font-size: 14px;
  line-height: 1.55;
}

.tool-name, .path { display: block; font: 13px/1.65 var(--api-mono); }
.tool-name { margin-top: 3px; color: var(--api-muted); }
.path b { margin-right: 4px; }
.GET { color: #137558; }
.POST { color: #a85510; }
html.dark .GET { color: #77d8b9; }
html.dark .POST { color: #f8ba77; }
.params { overflow-x: auto; }
table { width: 100%; border-collapse: collapse; text-align: left; }
th, td { padding: 10px; border-bottom: 1px solid var(--api-line); white-space: nowrap; }
th { background: var(--api-subtle); font-weight: 550; }
td:last-child { min-width: 155px; white-space: normal; }

@container (max-width: 700px) {
  .summary { grid-template-columns: minmax(0, 1fr); }
  .filters .el-input { flex-basis: 100%; max-width: none; }
  .filters .el-select { flex: 1; min-width: 100px; }
}
</style>
