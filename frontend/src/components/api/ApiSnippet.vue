<template>
  <div class="snippet">
    <div class="api-row snippet-header">
      <span>{{ title }}</span>
      <el-button link :icon="CopyDocument" @click="emit('copy', code, '代码')">复制</el-button>
    </div>
    <div class="snippet-body">
      <div v-for="(line, index) in lines" :key="index" class="code-line">
        <span class="line-number" aria-hidden="true">{{ index + 1 }}</span>
        <span class="source"><span v-for="(part, n) in line" :key="n" :class="part.kind">{{ part.text }}</span></span>
      </div>
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed } from 'vue'
import { CopyDocument } from '@element-plus/icons-vue'

const props = defineProps<{ title: string; code: string }>()
const emit = defineEmits<{ copy: [code: string, label: string] }>()

// 仅标记示例中的键名、字符串和命令，所有内容都通过 Vue 文本插值渲染。
const lines = computed(() => props.code.split('\n').map(line => {
  const tokens = /("(?:[^"\\]|\\.)*"|\[mcp_servers\.\w+\]|\b(?:url|bearer_token_env_var)(?=\s*=)|\b(?:telegrampanel|git|cd|python3?|pip|curl|export|from|import|print|with|as)\b|\$[A-Za-z_:]+|\b\d+\b)/g
  const parts = line.split(tokens)
  return parts.map((text, index) => {
    if (index % 2 === 0) return { text, kind: '' }
    if (/^\s*[:=]/.test(parts[index + 1])) return { text, kind: 'key' }
    if (text.startsWith('"')) return { text, kind: 'string' }
    return { text, kind: 'keyword' }
  })
}))
</script>

<style scoped>
.snippet {
  margin-top: 16px;
  overflow: hidden;
  background: var(--api-subtle);
  border: 1px solid var(--api-line);
  border-radius: 9px;
}

.snippet-header {
  padding: 6px 12px 6px 16px;
  min-height: 42px;
  border-bottom: 1px solid var(--api-line);
  color: var(--api-muted);
  overflow-wrap: anywhere;
  font-size: 13px;
}

.snippet-body {
  padding: 12px 0 16px;
  font: 13px/1.95 var(--api-mono);
  color: var(--api-secondary);
}

.code-line {
  display: grid;
  grid-template-columns: 44px minmax(0, 1fr);
  padding-right: 14px;
}

.code-line:hover {
  background: var(--tp-info-bg);
}

.line-number {
  color: var(--api-muted);
  opacity: .72;
  padding-right: 16px;
  text-align: right;
  user-select: none;
}

.source {
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}

.key { color: var(--tp-accent); }
.string { color: #08705e; }
.keyword { color: #704bbe; }
html.dark .string { color: #77d8b9; }
html.dark .keyword { color: #c6adff; }

@media (max-width: 640px) {
  .snippet-body { font-size: 12px; }
  .code-line { grid-template-columns: 32px minmax(0, 1fr); padding-right: 8px; }
  .line-number { padding-right: 10px; }
}
</style>
