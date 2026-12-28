<template>
  <el-drawer
    v-model="visible"
    size="min(520px, 100vw)"
    :close-on-click-modal="view === 'list' && !saving"
    :close-on-press-escape="!saving"
    :show-close="!saving"
    @closed="emit('closed')"
  >
    <template #header="{ titleId, titleClass }">
      <div class="drawer-title">
        <el-button v-if="view !== 'list'" :icon="ArrowLeft" text :disabled="saving" aria-label="返回分类列表" @click="view = 'list'" />
        <span :id="titleId" :class="titleClass">{{ title }}</span>
      </div>
    </template>

    <div v-if="view === 'list'" v-loading="saving">
      <div class="category-line">
        <span class="muted">共 {{ categories.length }} 个分类</span>
        <el-button type="primary" :icon="Plus" @click="beginEdit()">新增分类</el-button>
      </div>
      <el-empty v-if="!categories.length" description="暂无分类" :image-size="80" />
      <div v-for="category in categories" :key="category.id" class="category-line category-row">
        <div class="category-info">
          <strong>{{ category.name }}</strong>
          <el-tag size="small" effect="light">{{ category.itemCount }} 个{{ kindName }}</el-tag>
          <div v-if="category.description" class="muted">{{ category.description }}</div>
        </div>
        <div class="category-actions">
          <el-button link type="primary" @click="beginBinding(category)">绑定{{ kindName }}</el-button>
          <el-button link type="primary" @click="beginEdit(category)">编辑</el-button>
          <el-button link type="danger" @click="deleteCategory(category)">删除</el-button>
        </div>
      </div>
    </div>

    <el-form v-else-if="view === 'edit'" label-position="top" :disabled="saving" @submit.prevent="saveCategory">
      <el-form-item label="分类名称" required>
        <el-input v-model="form.name" placeholder="请输入分类名称" />
      </el-form-item>
      <el-form-item label="描述">
        <el-input v-model="form.description" type="textarea" :rows="3" placeholder="选填" />
      </el-form-item>
    </el-form>

    <template v-else>
      <div class="category-line">
        <OperationAccountSelect
          v-model="accountId"
          class="account-filter"
          :accounts="accounts"
          :disabled="resourceLoading || saving"
          filterable
          @change="loadResources"
        >
          <el-option label="全部账号" :value="0" />
        </OperationAccountSelect>
        <el-button :icon="Refresh" :loading="resourceLoading" :disabled="saving" @click="loadResources">刷新</el-button>
      </div>
      <el-alert
        class="binding-hint"
        type="info"
        :closable="false"
        :title="`保存当前账号范围内所有页的勾选。取消原有勾选会将对应${kindName}移至未分类。`"
      />
      <div ref="bindingList" v-loading="resourceLoading" class="binding-list">
        <el-empty v-if="!resourceLoading && !resources.length" :description="`暂无可绑定的${kindName}`" :image-size="80" />
        <el-checkbox
          v-if="resources.length"
          :model-value="selectedIds.size === resources.length"
          :indeterminate="selectedIds.size > 0 && selectedIds.size < resources.length"
          :disabled="saving"
          @change="toggleAll"
        >全选当前范围（{{ resources.length }}）</el-checkbox>
        <el-checkbox
          v-for="row in pageRows"
          :key="row.id"
          class="binding-row"
          :model-value="selectedIds.has(row.id)"
          :disabled="saving"
          @change="toggleRow(row.id)"
        >
          <TelegramAvatar :kind="kind" :id="row.id" :name="row.title" :version="row.syncedAt" :size="32" />
          <span class="binding-info">
            {{ row.title }}
            <span v-if="row.username" class="muted">@{{ row.username }}</span>
            <span class="muted">{{ row.creatorDisplayPhone || (row.creatorAccountId ? '账号 ' + row.creatorAccountId : '非系统创建') }}</span>
          </span>
          <span class="binding-category">{{ rowCategoryName(row) || '未分类' }}</span>
        </el-checkbox>
      </div>
      <el-pagination
        v-model:current-page="page"
        :page-size="pageSize"
        :total="resources.length"
        :pager-count="5"
        layout="prev, pager, next"
        size="small"
        hide-on-single-page
        @current-change="bindingList?.scrollIntoView({ block: 'start' })"
      />
    </template>

    <template #footer>
      <el-button v-if="view === 'list'" :disabled="saving" @click="visible = false">完成</el-button>
      <div v-else class="category-line">
        <span v-if="view === 'bind'" class="muted">已选 {{ selectedIds.size }} 个</span>
        <div class="category-actions">
          <el-button :disabled="saving" @click="view = 'list'">取消</el-button>
          <el-button v-if="view === 'edit'" type="primary" :loading="saving" :disabled="!form.name.trim()" @click="saveCategory">
            {{ current ? '保存修改' : '添加分类' }}
          </el-button>
          <el-button v-else type="primary" :loading="saving" :disabled="resourceLoading || !resources.length" @click="saveAssignments">
            保存绑定
          </el-button>
        </div>
      </div>
    </template>
  </el-drawer>
</template>

<script setup lang="ts">
import { computed, onBeforeUnmount, reactive, ref, shallowRef } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { ArrowLeft, Plus, Refresh } from '@element-plus/icons-vue'
import { panelApi } from '@/api/panel'
import TelegramAvatar from '@/components/TelegramAvatar.vue'
import OperationAccountSelect from '@/components/OperationAccountSelect.vue'
import type { ChannelListItem, GroupListItem, OperationAccount, SimpleCategory } from '@/api/types'

type Kind = 'channel' | 'group'
type Resource = ChannelListItem | GroupListItem
const props = defineProps<{
  kind: Kind
  accounts: OperationAccount[]
  categories: SimpleCategory[]
  refresh: () => Promise<void>
}>()
const emit = defineEmits<{ closed: [] }>()
const kindName = props.kind === 'channel' ? '频道' : '群组'
const visible = ref(true)
const view = ref<'list' | 'edit' | 'bind'>('list')
const current = ref<SimpleCategory | null>(null)
const saving = ref(false)
const form = reactive({ name: '', description: '' })
const title = computed(() => {
  if (view.value === 'bind') return `绑定${kindName} · ${current.value?.name}`
  if (view.value === 'edit') return current.value ? '编辑分类' : '新增分类'
  return `${kindName}分类`
})

const accountId = ref(0)
const resourceLoading = ref(false)
const bindingList = ref<HTMLElement>()
const resources = shallowRef<Resource[]>([])
const selectedIds = ref(new Set<number>())
const page = ref(1)
const pageSize = 50
const pageRows = computed(() => resources.value.slice((page.value - 1) * pageSize, page.value * pageSize))

function beginEdit(category: SimpleCategory | null = null) {
  current.value = category
  form.name = category?.name || ''
  form.description = category?.description || ''
  view.value = 'edit'
}

async function saveCategory() {
  if (saving.value || !form.name.trim()) return
  const payload = { name: form.name.trim(), description: form.description.trim() || null }
  const id = current.value?.id
  saving.value = true
  try {
    if (props.kind === 'channel') {
      if (id) await panelApi.updateChannelGroup(id, payload)
      else await panelApi.createChannelGroup(payload)
    } else {
      if (id) await panelApi.updateGroupCategory(id, payload)
      else await panelApi.createGroupCategory(payload)
    }
    view.value = 'list'
    ElMessage.success('分类已保存')
    await props.refresh()
  } finally {
    saving.value = false
  }
}

async function deleteCategory(category: SimpleCategory) {
  const confirmed = await ElMessageBox.confirm(
    `确定删除分类「${category.name}」吗？关联的 ${category.itemCount} 个${kindName}将变为未分类。`,
    '删除分类',
    { type: 'warning', confirmButtonText: '确认删除', cancelButtonText: '取消' },
  ).catch(() => false)
  if (!confirmed) return
  saving.value = true
  try {
    if (props.kind === 'channel') await panelApi.deleteChannelGroup(category.id)
    else await panelApi.deleteGroupCategory(category.id)
    ElMessage.success('分类已删除')
    await props.refresh()
  } finally {
    saving.value = false
  }
}

function beginBinding(category: SimpleCategory) {
  current.value = category
  accountId.value = 0
  view.value = 'bind'
  return loadResources()
}

function rowCategoryId(row: Resource) {
  return props.kind === 'channel' ? (row as ChannelListItem).groupId : (row as GroupListItem).categoryId
}

function rowCategoryName(row: Resource) {
  return props.kind === 'channel' ? (row as ChannelListItem).groupName : (row as GroupListItem).categoryName
}

let loadVersion = 0
onBeforeUnmount(() => { loadVersion++ })

async function loadResources() {
  const version = ++loadVersion
  resourceLoading.value = true
  resources.value = []
  selectedIds.value.clear()
  page.value = 1
  try {
    const items = await loadAllResources(accountId.value, version)
    if (version !== loadVersion) return
    resources.value = items
    selectedIds.value = new Set(items.filter(row => rowCategoryId(row) === current.value?.id).map(row => row.id))
  } finally {
    if (version === loadVersion) resourceLoading.value = false
  }
}

async function loadAllResources(scopeAccountId: number, version: number) {
  const pageSize = 500
  const items: Resource[] = []
  let currentPage = 1
  let total = 0

  do {
    const params = {
      page: currentPage,
      pageSize,
      accountId: scopeAccountId || null,
      filterType: 'all',
      membershipRole: 'all',
      search: '',
    }
    const result = props.kind === 'channel'
      ? await panelApi.channels({ ...params, groupId: -1 })
      : await panelApi.groups({ ...params, categoryId: -1 })

    if (version !== loadVersion || view.value !== 'bind') return []
    if (!result.items.length && items.length < result.total) {
      ElMessage.warning('列表已变化，请刷新后重新勾选')
      return []
    }
    items.push(...result.items)
    total = result.total
    currentPage += 1
  } while (items.length < total)

  return items
}

function toggleAll() {
  if (selectedIds.value.size === resources.value.length) selectedIds.value.clear()
  else selectedIds.value = new Set(resources.value.map(row => row.id))
}

function toggleRow(id: number) {
  if (selectedIds.value.has(id)) selectedIds.value.delete(id)
  else selectedIds.value.add(id)
}

async function saveAssignments() {
  if (saving.value || resourceLoading.value || !current.value || !resources.value.length) return
  // 绑定接口按完整账号范围计算取消勾选的项，不能只提交抽屉当前页。
  const scopeIds = resources.value.map(row => row.id)
  const selected = scopeIds.filter(id => selectedIds.value.has(id))
  saving.value = true
  try {
    if (props.kind === 'channel') await panelApi.saveChannelGroupAssignments(current.value.id, scopeIds, selected)
    else await panelApi.saveGroupCategoryAssignments(current.value.id, scopeIds, selected)
    view.value = 'list'
    ElMessage.success('分类绑定已保存')
    await props.refresh()
  } finally {
    saving.value = false
  }
}
</script>

<style scoped>
.drawer-title,
.category-line {
  display: flex;
  align-items: center;
  gap: 10px;
  min-width: 0;
  overflow-wrap: anywhere;
}

.category-line {
  flex-wrap: wrap;
  justify-content: space-between;
}

.category-row,
.binding-row {
  padding: 14px 0;
  border-bottom: 1px solid var(--el-border-color-lighter);
}

.category-info,
.account-filter {
  flex: 1 1 130px;
  min-width: 0;
}

.category-info .el-tag {
  margin-left: 8px;
  vertical-align: middle;
}

.category-info .muted,
.binding-info .muted {
  display: block;
  margin-top: 4px;
}

.category-actions {
  margin-left: auto;
}

.binding-hint,
.binding-list {
  margin: 14px 0;
}

.binding-list {
  min-height: 100px;
}

.binding-row {
  display: flex;
  width: 100%;
  height: auto;
  margin: 0;
  white-space: normal;
}

.binding-row :deep(.el-checkbox__label) {
  display: flex;
  flex: 1;
  min-width: 0;
  align-items: center;
  gap: 10px;
  overflow-wrap: anywhere;
}

.binding-info {
  flex: 1;
  min-width: 0;
}

.binding-category {
  max-width: 32%;
  color: var(--el-text-color-secondary);
  font-size: 13px;
}
</style>
