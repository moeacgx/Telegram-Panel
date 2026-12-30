<template>
  <el-dropdown
    trigger="click"
    placement="bottom-end"
    :persistent="false"
    :disabled="disabled"
    max-height="min(520px, 48vh)"
    @command="emit('command', String($event))"
  >
    <el-button v-if="label" :disabled="disabled">{{ label }}<el-icon class="el-icon--right"><ArrowDown /></el-icon></el-button>
    <el-button v-else type="primary" plain class="row-menu-button" :aria-label="'操作 ' + title">
      操作<el-icon><ArrowDown /></el-icon>
    </el-button>
    <template #dropdown>
      <el-dropdown-menu class="list-menu">
        <li class="menu-title" role="presentation">{{ title }}</li>
        <slot />
      </el-dropdown-menu>
    </template>
  </el-dropdown>
</template>

<script setup lang="ts">
import { ArrowDown } from '@element-plus/icons-vue'

defineProps<{ title: string; label?: string; disabled?: boolean }>()
const emit = defineEmits<{ command: [value: string] }>()
</script>

<style scoped>
.row-menu-button {
  min-height: 30px;
  height: 30px;
  padding: 0 6px;
  font-size: 13px;
}

.row-menu-button .el-icon {
  margin-left: 3px;
  font-size: 12px;
}

.list-menu {
  width: min(368px, calc(100vw - 24px));
  box-sizing: border-box;
  padding: 6px 8px 8px;
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 2px 4px;
}

.menu-title,
.list-menu :deep(.menu-group) {
  grid-column: 1 / -1;
  padding: 7px 8px 3px;
  overflow-wrap: anywhere;
}

.menu-title {
  font-weight: 600;
  color: var(--tp-text);
}

.list-menu :deep(.menu-group) {
  font-size: 12px;
  color: var(--tp-muted);
  border-top: 1px solid var(--tp-border);
  margin-top: 4px;
}

.list-menu :deep(.el-dropdown-menu__item) {
  padding: 7px 8px;
  font-size: 13px;
  line-height: 1.45;
  white-space: normal;
  border-radius: 4px;
}

.list-menu :deep(.el-dropdown-menu__item .el-icon) {
  flex-shrink: 0;
}

.list-menu :deep(.el-dropdown-menu__item.is-disabled .el-icon) {
  color: var(--el-text-color-secondary);
}

.list-menu :deep(.danger:not(.is-disabled)) {
  color: var(--el-color-danger);
}
</style>
