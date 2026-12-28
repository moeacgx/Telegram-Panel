<template>
  <el-card shadow="never" class="page-card">
    <div class="guide-grid">
      <section>
        <h2>{{ guide.title }}</h2>
        <p class="api-lead">{{ guide.description }}</p>
        <ol class="steps">
          <li v-for="(step, index) in steps" :key="index">
            <template v-for="(part, n) in step" :key="n"><code v-if="n % 2">{{ part }}</code><template v-else>{{ part }}</template></template>
            <el-button v-if="index === 0" type="primary" link @click="emit('tokens')">管理令牌</el-button>
          </li>
        </ol>
        <div class="address">
          <label :for="guide.id + '-address'">{{ guide.addressLabel }}</label>
          <el-input :id="guide.id + '-address'" readonly :model-value="guide.address" @focus="selectAddress">
            <template #suffix>
              <el-button
                link :icon="CopyDocument" title="复制地址" aria-label="复制地址"
                @click="emit('copy', guide.address, '地址')"
              />
            </template>
          </el-input>
          <p class="api-note">{{ guide.addressHint }}</p>
        </div>
      </section>
      <section>
        <div class="api-row">
          <el-segmented v-model="clientIndex" :options="options" aria-label="选择客户端" />
          <span class="filename">{{ client.file }}</span>
        </div>
        <ApiSnippet :title="client.title" :code="client.code" @copy="(text, label) => emit('copy', text, label)" />
        <p class="api-note">{{ guide.hint }}</p>
      </section>
    </div>
    <section class="rules">
      <div class="api-row">
        <h3>工具与执行规则</h3>
        <el-button type="primary" link @click="emit('tools')">
          {{ count ? '查看 ' + count + ' 个工具' : '查看工具目录' }}<el-icon><ArrowRight /></el-icon>
        </el-button>
      </div>
      <ul><li v-for="rule in rules" :key="rule">{{ rule }}</li></ul>
      <div class="shortcuts">
        <strong>常用示例</strong>
        <el-button
          v-for="sample in examples.slice(0, 3)" :key="sample.name"
          type="primary" link @click="emit('example', sample.name)"
        >{{ sample.title }}</el-button>
      </div>
    </section>
  </el-card>
</template>

<script setup lang="ts">
import { computed } from 'vue'
import { ArrowRight, CopyDocument } from '@element-plus/icons-vue'
import ApiSnippet from './ApiSnippet.vue'
import { examples, guideSteps, rules, type ApiGuide } from './guides'

const props = defineProps<{ guide: ApiGuide; count: number }>()
const clientIndex = defineModel<number>({ required: true })
const emit = defineEmits<{
  copy: [text: string, label: string]
  tokens: []
  tools: []
  example: [name: string]
}>()
const options = computed(() => props.guide.clients.map(({ label }, value) => ({ label, value })))
const client = computed(() => props.guide.clients[clientIndex.value])
const steps = computed(() => guideSteps(props.guide, client.value).map(step =>
  step.split(/(TGPANEL_TOKEN|TGPANEL_URL|telegram_context|account_ids|operations|Authorization|tools\/telegrampanel|telegrampanel accounts --json|~\/\.[\w./]+)/),
))

function selectAddress(event: FocusEvent) {
  // 输入框右侧的复制按钮也能触发组件的聚焦事件。
  if (event.target instanceof HTMLInputElement) {
    event.target.select()
  }
}
</script>

<style scoped>
.guide-grid {
  display: grid;
  grid-template-columns: minmax(0, 2fr) minmax(0, 3fr);
  gap: clamp(24px, 3cqw, 42px);
}

.steps {
  margin: 22px 0 0;
  padding: 0;
  list-style: none;
  counter-reset: step;
}

.steps li {
  position: relative;
  padding-left: 32px;
  line-height: 1.85;
  overflow-wrap: anywhere;
  counter-increment: step;
}

.steps li + li { margin-top: 16px; }
.steps li::before {
  content: counter(step);
  position: absolute;
  top: 2px;
  left: 0;
  width: 22px;
  border-radius: 50%;
  background: var(--tp-info-bg);
  color: var(--tp-accent);
  font: 600 13px/22px Roboto, sans-serif;
  text-align: center;
}

.address, .rules {
  border-top: 1px solid var(--api-line);
  margin-top: 24px;
  padding-top: 20px;
}

.address label, .shortcuts strong { font-size: 13px; font-weight: 600; }
.address .el-input { margin-top: 8px; }
.address :deep(.el-input__wrapper) { min-height: 44px; border-radius: 7px; }
.address :deep(.el-input__inner) { font: 13px var(--api-mono); }
.filename { color: var(--api-muted); font: 12px var(--api-mono); overflow-wrap: anywhere; }
.rules h3 { font-size: 16px; margin: 0; font-weight: 600; }
.rules ul { margin: 12px 0 0; padding-left: 18px; color: var(--api-secondary); }
.rules li { padding-left: 3px; margin-top: 8px; line-height: 1.7; }
.rules li::marker { color: var(--api-muted); }
.shortcuts { display: flex; align-items: center; flex-wrap: wrap; gap: 6px 16px; margin-top: 16px; }
.shortcuts .el-button { margin: 0; }

@container (max-width: 790px) {
  .guide-grid { grid-template-columns: minmax(0, 1fr); }
  .steps { margin-top: 14px; }
  .steps li + li { margin-top: 10px; }
  .address, .rules { margin-top: 17px; padding-top: 15px; }
}
</style>
