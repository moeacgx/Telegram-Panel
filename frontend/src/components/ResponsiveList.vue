<template>
  <div ref="container" class="responsive-list" :class="{ compact: layout.compact }">
    <el-table ref="table" v-bind="$attrs" stripe row-key="id">
      <el-table-column type="selection" :width="layout.selectionWidth" :reserve-selection="reserveSelection" />
      <el-table-column v-if="layout.folded.length" type="expand" :width="layout.expandWidth">
        <template #default="{ row }">
          <dl class="folded-fields">
            <div v-for="column in layout.folded" :key="column.key">
              <dt>{{ column.label }}</dt>
              <dd><slot name="cell" :row="row" :column="column.key" :compact="false" /></dd>
            </div>
          </dl>
        </template>
      </el-table-column>
      <el-table-column
        v-for="column in layout.visible"
        :key="column.key"
        :label="column.label"
        :min-width="column.width"
      >
        <template #default="{ row }">
          <div><slot name="cell" :row="row" :column="column.key" :compact="layout.compact" /></div>
        </template>
      </el-table-column>
      <el-table-column label="操作" :width="layout.actionWidth" align="center">
        <template #default="{ row }">
          <div><slot name="actions" :row="row" /></div>
        </template>
      </el-table-column>
    </el-table>
    <div v-if="layout.folded.length" class="fold-hint muted">点行首箭头查看其余 {{ layout.folded.length }} 项信息</div>
  </div>
</template>

<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import type { TableInstance } from 'element-plus'
import { fitListColumns, type ListColumn } from '@/utils/listLayout'

defineOptions({ inheritAttrs: false })
const props = defineProps<{ columns: ListColumn[]; reserveSelection?: boolean }>()
const table = ref<TableInstance>()
const container = ref<HTMLDivElement>()
const width = ref(0)
const layout = computed(() => fitListColumns(props.columns, width.value))
const observer = new ResizeObserver(([entry]) => {
  width.value = entry.contentRect.width
})
onMounted(() => {
  width.value = container.value!.clientWidth
  observer.observe(container.value!)
})
onBeforeUnmount(() => observer.disconnect())

function cycleSelection(rows: { id: number }[], mode: 'select' | 'invert' | 'clear') {
  const instance = table.value
  if (!instance) return mode
  if (mode === 'clear') {
    instance.clearSelection()
    return 'select'
  }
  const selected = new Set(instance.getSelectionRows().map(row => row.id))
  if (mode === 'select') {
    // 整页选择只派发一次变更事件。已手动选满时避免反向取消。
    if (selected.size !== rows.length) instance.toggleAllSelection()
    return 'invert'
  }
  if (!selected.size) instance.toggleAllSelection()
  else if (selected.size === rows.length) instance.clearSelection()
  else {
    instance.clearSelection()
    for (const row of rows) {
      if (!selected.has(row.id)) instance.toggleRowSelection(row, true)
    }
  }
  return 'clear'
}

defineExpose({
  clearSelection: () => table.value?.clearSelection(),
  cycleSelection,
})
</script>

<style scoped>
.responsive-list {
  min-width: 0;
  width: 100%;
  container-type: inline-size;
}

.responsive-list :deep(.el-table .cell) {
  padding: 0 8px;
  word-break: normal;
  overflow-wrap: anywhere;
}

.responsive-list :deep(.el-table-column--selection .cell),
.responsive-list :deep(.el-table__expand-column .cell) {
  padding: 0;
  text-align: center;
}

.responsive-list :deep(.el-tag) {
  max-width: 100%;
  height: auto;
  min-height: 20px;
  white-space: normal;
  line-height: 1.4;
}

.responsive-list :deep(.el-table__expanded-cell) {
  padding: 14px 24px;
  background: var(--tp-panel-2);
}

.folded-fields {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(min(100%, 165px), 1fr));
  margin: 0;
  gap: 14px 22px;
  overflow-wrap: anywhere;
}

dt {
  color: var(--tp-muted);
  font-size: 12px;
}

dd {
  margin: 4px 0 0;
  white-space: normal;
}

.fold-hint {
  margin-top: 10px;
}

.compact :deep(.el-table .cell) {
  padding: 0 3px;
  font-size: 12px;
  line-height: 18px;
}

.compact :deep(.tg-identity) {
  gap: 5px;
}

.compact .folded-fields {
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 10px;
}

.compact :deep(.el-table__expanded-cell) {
  padding: 12px;
}

@container (max-width: 320px) {
  .responsive-list :deep(.tg-identity > .tg-avatar) {
    display: none;
  }
}
</style>
