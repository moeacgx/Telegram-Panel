<template>
  <el-tooltip v-if="waiting" :content="deadline" placement="top">
    <el-button class="reset-badge" type="warning" plain size="small" :icon="Clock" @click.stop="showDeadline">
      重置剩 {{ remainingText }}
    </el-button>
  </el-tooltip>
  <el-button
    v-else
    class="reset-badge"
    :type="ready ? 'success' : 'primary'"
    :plain="!ready"
    :icon="ready ? CircleCheck : Unlock"
    :disabled="disabled"
    size="small"
    @click.stop="ready ? emit('setup') : emit('complete')"
  >{{ ready ? '可设置新密码' : '到期 · 完成重置' }}</el-button>
</template>

<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { CircleCheck, Clock, Unlock } from '@element-plus/icons-vue'
import { ElMessageBox } from 'element-plus'
import { formatTime } from '@/utils/format'

const props = defineProps<{ untilUtc?: string | null; ready?: boolean; disabled: boolean }>()
const emit = defineEmits<{ setup: []; complete: [] }>()
const remaining = ref(0)
const waiting = computed(() => !props.ready && remaining.value > 0)
const deadline = computed(() => `请在 ${formatTime(props.untilUtc)}（本地时间）后完成重置。`)
const minute = 60_000
const hour = 60 * minute
const day = 24 * hour
const remainingText = computed(() => {
  if (remaining.value >= day) return `${Math.ceil(remaining.value / day)} 天`
  if (remaining.value >= hour) return `${Math.ceil(remaining.value / hour)} 小时`
  return `${Math.ceil(remaining.value / minute)} 分钟`
})

// 只更新等待中的徽标。每次按真实截止时间重算，切回后台标签页后也能追上进度。
watch(() => props.untilUtc, (untilUtc, _, onCleanup) => {
  const end = untilUtc ? Date.parse(untilUtc) : 0
  let timer: number | undefined
  function tick() {
    remaining.value = end - Date.now()
    if (remaining.value > 0) timer = window.setTimeout(tick, Math.min(minute, remaining.value))
  }
  tick()
  onCleanup(() => window.clearTimeout(timer))
}, { immediate: true })

function showDeadline() {
  ElMessageBox.alert(deadline.value, '二级密码重置等待中', { confirmButtonText: '知道了' })
}
</script>

<style scoped>
.reset-badge {
  display: flex;
  height: auto;
  max-width: 100%;
  margin: 4px 0 0;
  padding: 3px 6px;
  font-weight: 600;
  white-space: normal;
  line-height: 1.4;
}
</style>
