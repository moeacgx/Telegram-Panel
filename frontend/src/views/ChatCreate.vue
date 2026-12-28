<template>
  <el-dialog
    v-model="visible"
    :title="`创建${kindName}`"
    width="min(510px, 94vw)"
    top="5vh"
    :close-on-click-modal="false"
    :close-on-press-escape="!saving"
    :show-close="!saving"
    @closed="emit('closed')"
  >
    <el-form label-position="top" :disabled="saving" @submit.prevent="createChat(false)">
      <el-form-item label="选择账号" required>
        <OperationAccountSelect v-model="form.accountId" :accounts="activeAccounts" filterable placeholder="请选择账号">
          <el-option label="请选择账号" :value="0" disabled />
        </OperationAccountSelect>
      </el-form-item>
      <el-form-item :label="`${kindName}分类`">
        <el-select v-model="form.categoryId">
          <el-option label="未分类" :value="0" />
          <el-option v-for="category in categories" :key="category.id" :label="category.name" :value="category.id" />
        </el-select>
      </el-form-item>
      <el-form-item :label="`${kindName}名称`" required>
        <el-input v-model="form.title" maxlength="255" :placeholder="`请输入${kindName}名称`" />
      </el-form-item>
      <el-form-item :label="`${kindName}简介`">
        <el-input v-model="form.about" type="textarea" :rows="2" maxlength="255" placeholder="选填" />
      </el-form-item>
      <label class="switch-line">
        设为公开{{ kindName }}
        <el-switch v-model="form.isPublic" />
      </label>
      <el-form-item v-if="form.isPublic" :label="`${kindName}用户名`" required>
        <el-input v-model="form.username" placeholder="5 至 32 个字母、数字或下划线">
          <template #prepend>@</template>
        </el-input>
      </el-form-item>
      <label v-if="kind === 'channel'" class="switch-line">
        允许转发
        <el-switch v-model="form.allowForwarding" />
      </label>
      <el-alert v-else title="将创建 Telegram 超级群组，并绑定到所选账号。" type="info" :closable="false" />
    </el-form>
    <template #footer>
      <el-button :disabled="saving" @click="visible = false">取消</el-button>
      <el-button type="primary" :loading="saving" @click="createChat(false)">创建{{ kindName }}</el-button>
    </template>
  </el-dialog>
</template>

<script setup lang="ts">
import { computed, reactive, ref } from 'vue'
import { ElMessage } from 'element-plus'
import { panelApi } from '@/api/panel'
import { extractApiErrorMessage } from '@/api/client'
import { showRiskWarning } from '@/utils/riskWarning'
import OperationAccountSelect from '@/components/OperationAccountSelect.vue'
import type { OperationAccount, SimpleCategory } from '@/api/types'

type Kind = 'channel' | 'group'
const ACCOUNT_RISK_CONFIRMATION_REQUIRED = 'ACCOUNT_RISK_CONFIRMATION_REQUIRED'
const props = defineProps<{
  kind: Kind
  accounts: OperationAccount[]
  categories: SimpleCategory[]
  accountId: number
  categoryId: number
}>()
const emit = defineEmits<{ created: []; closed: [] }>()
const visible = ref(true)
const kindName = props.kind === 'channel' ? '频道' : '群组'
const saving = ref(false)
const activeAccounts = computed(() => props.accounts.filter(account => account.isActive))
const form = reactive({
  accountId: activeAccounts.value.some(account => account.id === props.accountId) ? props.accountId : 0,
  categoryId: Math.max(0, props.categoryId),
  title: '',
  about: '',
  isPublic: false,
  username: '',
  allowForwarding: true,
})

async function createChat(ignoreRiskWarning: boolean) {
  if (form.accountId <= 0) {
    ElMessage.warning('请选择账号')
    return
  }
  if (!form.title.trim()) {
    ElMessage.warning(`请输入${kindName}名称`)
    return
  }
  if (form.isPublic && !form.username.trim()) {
    ElMessage.warning(`公开${kindName}需要设置用户名`)
    return
  }

  saving.value = true
  try {
    const payload = {
      accountId: form.accountId,
      title: form.title.trim(),
      about: form.about.trim(),
      isPublic: form.isPublic,
      username: form.username.trim(),
      ignoreRiskWarning,
    }
    const result = props.kind === 'channel'
      ? await panelApi.createChannel({ ...payload, groupId: form.categoryId || null, allowForwarding: form.allowForwarding })
      : await panelApi.createGroup({ ...payload, categoryId: form.categoryId || null })
    if (result.warning) ElMessage.warning(result.warning)
    else ElMessage.success(`${kindName}创建成功`)
    visible.value = false
    emit('created')
  } catch (error: any) {
    const message = extractApiErrorMessage(error?.response?.data)
    const code = error?.response?.data?.code
    if (!ignoreRiskWarning && code === ACCOUNT_RISK_CONFIRMATION_REQUIRED) {
      const action = await showRiskWarning({ title: '风控警告', message })
      if (action === 'continue') await createChat(true)
    } else if (!message) {
      ElMessage.error(error?.message || `创建${kindName}失败`)
    }
  } finally {
    saving.value = false
  }
}

</script>

<style scoped>
.switch-line {
  display: flex;
  align-items: center;
  justify-content: space-between;
  margin-bottom: 8px;
  color: var(--el-text-color-regular);
}
</style>
