<template>
  <span
    class="tg-avatar"
    aria-hidden="true"
    :style="{ '--avatar-size': size + 'px', backgroundColor: color }"
  >
    {{ initial }}
    <img
      v-if="src && !failed"
      :key="src"
      :src="src"
      alt=""
      loading="lazy"
      decoding="async"
      @error="failed = true"
    />
  </span>
</template>

<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { avatarUrl, type AvatarKind } from '@/api/avatars'

const props = withDefaults(defineProps<{
  kind: AvatarKind
  id?: number | null
  userId?: number | null
  name?: string | null
  size?: number
  version?: string | number | null
}>(), { size: 38 })

const palette = ['#407ac8', '#bf6541', '#6368be', '#14836c', '#55749b', '#8a62c5', '#c4517b']
const initial = computed(() => Array.from(props.name?.trim().replace(/^@/, '') || '?')[0].toUpperCase())
const color = computed(() => palette[(initial.value.codePointAt(0) || 0) % palette.length])
const src = computed(() => avatarUrl(props.kind, props.id, props.userId, props.version))
const failed = ref(false)
watch(src, () => { failed.value = false })
</script>

<style scoped>
.tg-avatar {
  display: inline-grid;
  position: relative;
  flex: none;
  place-items: center;
  vertical-align: middle;
  width: var(--avatar-size);
  height: var(--avatar-size);
  overflow: hidden;
  border-radius: 50%;
  color: white;
  font-size: calc(var(--avatar-size) * 0.44);
  font-weight: 600;
  line-height: 1;
  user-select: none;
}

.tg-avatar img {
  position: absolute;
  inset: 0;
  width: 100%;
  height: 100%;
  object-fit: cover;
}
</style>
