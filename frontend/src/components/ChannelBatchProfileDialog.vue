<template>
  <el-dialog
    v-model="visible" :title="labels[operation]" width="min(900px, 96vw)" top="5vh"
    :close-on-click-modal="false" :close-on-press-escape="!running" :show-close="!running"
    @closed="emit('closed')"
  >
    <el-alert v-if="operation === 'private'" type="warning" :closable="false"
      title="将清除公开用户名，原公开链接会失效。已私密的频道自动跳过。" />
    <el-alert v-else-if="operation === 'username'" type="info" :closable="false"
      title="设置成功后任何人都可通过公开链接查看频道。用户名是否可用以 Telegram 提交结果为准。" />
    <el-form v-if="!submitted && operation !== 'private'" label-position="top" class="profile-form">
      <el-form-item v-if="operation === 'username'">
        <div class="controls">
          <el-radio-group v-model="source">
            <el-radio-button value="template">变量模板</el-radio-button>
            <el-radio-button value="list">每行一个用户名</el-radio-button>
          </el-radio-group>
          <el-checkbox v-model="skipPublic">跳过已公开频道，保留原链接</el-checkbox>
        </div>
      </el-form-item>
      <el-form-item v-if="operation === 'avatar'" label="图片字典">
        <el-select v-model="imageId" :loading="loading" placeholder="选择图片字典">
          <el-option v-for="d in pictures" :key="d.id" :value="d.id"
            :label="d.displayName + ' {' + d.name + '} · ' + modeName(d)" />
        </el-select>
        <small v-if="!loading && !pictures.length">请先在数据字典中启用含有图片的字典。</small>
      </el-form-item>
      <el-form-item v-else-if="source === 'list'" label="按预览顺序分配，跳过的频道不占行">
        <el-input v-model="names" type="textarea" :rows="5" placeholder="每行一个，可带 @。空行留给对应频道补填。" />
        <small>共 {{ lines.length }} 行，需 {{ eligible.length }} 行。多余的行会忽略。</small>
      </el-form-item>
      <el-form-item v-else :label="fieldLabel + '模板'">
        <el-input v-model="pattern" :type="operation === 'about' ? 'textarea' : 'text'" :rows="3"
          :placeholder="operation === 'username' ? '例如 news_{city}_{index}，或直接填写 {字典名}' : '填写固定内容，或插入下方变量'" />
        <div class="controls tokens">
          <el-button v-for="token in variables" :key="token" size="small" plain @click="pattern += '{' + token + '}'">
            {{ '{' + token + '}' }}
          </el-button>
          <el-select v-model="dictionaryId" :loading="loading" filterable placeholder="选择文本字典" class="dictionary">
            <el-option v-for="d in texts" :key="d.id" :value="d.id" :label="d.displayName + ' {' + d.name + '} · ' + modeName(d)" />
          </el-select>
          <el-button size="small" :disabled="!chosen" @click="insertDictionary(false)">插入变量</el-button>
          <el-button size="small" :disabled="!chosen" @click="insertDictionary(true)">用作整个模板</el-button>
          <el-button size="small" @click="editWords = !editWords">{{ editWords ? '收起词条' : '编辑本批词条' }}</el-button>
        </div>
        <small>序号从 1 开始，id 为频道 Telegram ID。修改模板或分配规则会重新生成预览。</small>
        <template v-if="editWords && chosen">
          <div class="controls">
            <span>{{ '{' + chosen.name + '}' }} · 每行一条，仅用于本批</span>
            <el-radio-group v-model="chosen.readMode" size="small">
              <el-radio-button value="queue">队列轮询</el-radio-button>
              <el-radio-button value="random">随机</el-radio-button>
            </el-radio-group>
          </div>
          <el-input v-model="wordList" type="textarea" :rows="4" :disabled="!chosen.words"
            :placeholder="chosen.loading ? '正在读取词条…' : '每行一个词条'" />
        </template>
      </el-form-item>
      <div v-if="operation === 'avatar' || source === 'template'" class="controls">
        <small>队列从当前游标开始，编辑词条后从第一条开始。随机值以预览为准。共享字典和游标不会改变。</small>
        <el-button v-if="usesRandom" link type="primary" @click="generate">重新随机分配</el-button>
      </div>
      <el-button v-if="dictionaryError || requested.some(d => d.failed)" link type="danger" @click="retryDictionaries">字典加载失败，点击重新加载</el-button>
    </el-form>
    <div class="summary">
      <strong>{{ submitted ? '执行结果' : '分配预览' }} · {{ rows.length }} 个频道</strong>
      <span v-if="submitted">成功 {{ succeeded }}　失败 {{ failed }}　未执行 {{ eligible.length - succeeded - failed }}</span>
      <span v-else>可提交 {{ ready.length }}　待处理 {{ eligible.length - ready.length }}</span>
      <span>跳过 {{ rows.length - eligible.length }}</span>
    </div>
    <el-table :data="rows" row-key="id" max-height="38vh" size="small" border>
      <el-table-column label="频道 / 当前链接" min-width="150">
        <template #default="{ row }">
          <div>{{ row.title }}</div><small>{{ row.username ? '@' + row.username : '私密' }}</small>
        </template>
      </el-table-column>
      <el-table-column :label="operation === 'private' ? '变更' : '新' + fieldLabel" min-width="190">
        <template #default="{ row }">
          <span v-if="row.skip">保持原状</span>
          <span v-else-if="operation === 'private'">公开 → 私密</span>
          <div v-else-if="operation === 'avatar'" class="controls">
            <el-image v-if="row.image" lazy class="photo" fit="cover" :src="imageUrl(row.image)" />
            <span>{{ row.image?.fileName }}</span>
          </div>
          <template v-else>
            <el-input v-if="!submitted" v-model="row.value" :disabled="preparing" :aria-label="row.title + '的新' + fieldLabel"
              :type="operation === 'about' ? 'textarea' : 'text'" :rows="2" size="small" />
            <span v-else class="wrap">{{ row.value }}</span>
            <small v-if="operation === 'username' && !errors.has(row.id)" class="preview">t.me/{{ row.value.trim() }}</small>
          </template>
        </template>
      </el-table-column>
      <el-table-column :label="submitted ? '结果' : '检查结果'" min-width="140">
        <template #default="{ row }">
          <span v-if="row.skip">{{ row.skip }}</span>
          <span v-else-if="row.success" class="ok">已成功</span>
          <span v-else-if="preparing">正在读取字典…</span>
          <span v-else-if="row.failure || errors.has(row.id)" class="error">{{ row.failure || errors.get(row.id) }}</span>
          <span v-else-if="row.id === activeId">正在提交…</span>
          <span v-else>{{ submitted ? '未执行' : '可提交' }}</span>
        </template>
      </el-table-column>
    </el-table>
    <el-alert v-if="notice" type="warning" :closable="false" :title="notice" class="notice" />
    <template #footer>
      <div class="controls footer">
        <small v-if="!submitted || running">逐个提交，间隔 3 秒。收到限流时暂停后续操作。</small>
        <el-button v-if="running" :disabled="stopping" @click="stop">{{ stopping ? '正在停止…' : '停止后续操作' }}</el-button>
        <template v-else>
          <el-button @click="visible = false">{{ submitted ? '关闭' : '取消' }}</el-button>
          <el-button v-if="submitted && eligible.length > succeeded" :disabled="remaining > 0" type="primary" @click="retry">
            {{ remaining > 0 ? '请等待 ' + remaining + ' 秒' : '只处理未成功项' }}
          </el-button>
          <el-button v-if="!submitted" :type="operation === 'private' ? 'danger' : 'primary'" :disabled="!ready.length || confirming" @click="submit">
            确认{{ labels[operation].slice(2) }}（{{ ready.length }}）
          </el-button>
        </template>
      </div>
    </template>
  </el-dialog>
</template>

<script setup lang="ts">
import { computed, markRaw, onMounted, onUnmounted, ref, watch } from 'vue'
import { isAxiosError } from 'axios'
import { ElMessageBox } from 'element-plus'
import { extractApiErrorMessage } from '@/api/client'
import { panelApi } from '@/api/panel'
import { useChannelCooldown } from '@/utils/channelCooldown'
import type { ChannelListItem, ChannelProfileOperation, DataDictionary, DataDictionaryItem } from '@/api/types'

type Dictionary = Pick<DataDictionary, 'id' | 'name' | 'displayName' | 'type' | 'readMode' | 'nextIndex'> & {
  words?: string[]
  images?: DataDictionaryItem[]
  loading?: boolean
  failed?: boolean
}

interface PreviewRow extends ChannelListItem {
  skip: string
  value: string
  image?: DataDictionaryItem
  success?: boolean
  failure?: string
}

const props = defineProps<{ operation: ChannelProfileOperation; channels: ChannelListItem[] }>()
const emit = defineEmits<{ saved: []; closed: [] }>()
const labels = {
  username: '批量设置用户名并公开', private: '批量转私密', title: '批量修改标题',
  about: '批量修改简介', avatar: '批量修改头像',
}
const operation = props.operation
const fieldLabel = { username: '用户名', private: '公开状态', title: '标题', about: '简介', avatar: '头像' }[operation]
const variables = ['index', 'id', 'time']
if (operation !== 'username') variables.push('title')
// 保存选中顺序，列表刷新、按同步时间重新排序都不会改变分配结果。
let targets = props.channels.slice()
const visible = ref(true)
const dictionaries = ref<Dictionary[]>([])
const loading = ref(false)
const dictionaryError = ref(false)
const texts = computed(() => dictionaries.value.filter(d => d.type === 'text' && !variables.includes(d.name)))
const pictures = computed(() => dictionaries.value.filter(d => d.type === 'image'))
const dictionaryId = ref(0)
const editWords = ref(false)
const localWords = ref<Record<number, string>>({})
const imageId = ref<number>()
const chosen = computed(() => texts.value.find(d => d.id === dictionaryId.value))
const wordList = computed({
  get: () => localWords.value[dictionaryId.value] ?? chosen.value?.words?.join('\n') ?? '',
  set: (value: string) => { localWords.value[dictionaryId.value] = value },
})
const picture = computed(() => pictures.value.find(d => d.id === imageId.value))
const source = ref<'template' | 'list'>('template')
const names = ref('')
const lines = computed(() => names.value ? names.value.replace(/\r/g, '').replace(/\n$/, '').split('\n') : [])
const skipPublic = ref(true)
const pattern = ref('')
const rows = ref<PreviewRow[]>([])
const eligible = computed(() => rows.value.filter(row => !row.skip))
const confirming = ref(false)
const submitted = ref(false)
const running = ref(false)
const stopping = ref(false)
const activeId = ref<number>()
const notice = ref('')
const { remaining, start: startCooldown } = useChannelCooldown()
const succeeded = computed(() => eligible.value.filter(row => row.success).length)
const failed = computed(() => eligible.value.filter(row => row.failure).length)
const referenced = computed(() => {
  if (operation === 'avatar') return picture.value ? [picture.value] : []
  if (operation === 'private' || source.value === 'list') return []
  const tokens = new Set(Array.from(pattern.value.toLowerCase().matchAll(/\{([a-z0-9_]+)\}/g), match => match[1]))
  return tokens.size ? texts.value.filter(d => tokens.has(d.name)) : []
})
const requested = computed(() => {
  const editor = editWords.value && source.value === 'template' && chosen.value
  return editor && !referenced.value.includes(editor) ? [...referenced.value, editor] : referenced.value
})
const preparing = computed(() => referenced.value.some(d => d.loading))
const usesRandom = computed(() => referenced.value.some(d => d.readMode === 'random'))

function modeName(d: Dictionary) {
  return d.readMode === 'queue' ? '队列轮询' : '随机'
}
function imageUrl(image: DataDictionaryItem) {
  return '/' + image.assetPath!.replace(/^\/+/, '')
}
function insertDictionary(replace: boolean) {
  if (!chosen.value) return
  if (!chosen.value.id) editWords.value = true
  pattern.value = (replace ? '' : pattern.value) + '{' + chosen.value.name + '}'
}
async function loadDictionaries() {
  loading.value = true
  dictionaryError.value = false
  try {
    const available = await panelApi.dictionarySummaries(true)
    let temporaryName = 'words'
    while (available.some(d => d.name === temporaryName)) temporaryName = 'batch_' + temporaryName
    dictionaries.value = [{
      id: 0, name: temporaryName, displayName: '临时词典', type: 'text', readMode: 'queue',
      nextIndex: 0, words: [],
    }, ...available]
    if (operation === 'avatar') imageId.value = pictures.value[0]?.id
  } catch {
    dictionaryError.value = true
  } finally {
    loading.value = false
  }
}
// 同一弹窗内只读取引用过的字典一次，预览和重试共用这一份词条。
async function loadItems(d: Dictionary) {
  if (d.words || d.images || d.loading) return
  d.loading = true
  d.failed = false
  try {
    const data = await panelApi.dictionary(d.id)
    if (!data.isEnabled || data.name !== d.name || data.type !== d.type) {
      d.failed = true
      return
    }
    d.nextIndex = data.nextIndex
    if (d.type === 'image') {
      d.images = markRaw(data.items.filter(item => item.isEnabled && item.assetPath))
    } else {
      d.words = markRaw(data.items.filter(item => item.isEnabled && item.textValue?.trim()).map(item => item.textValue!.trim()))
    }
  } catch {
    d.failed = true
  } finally {
    d.loading = false
  }
}
function retryDictionaries() {
  if (dictionaryError.value) return loadDictionaries()
  for (const d of requested.value) {
    if (d.failed) void loadItems(d)
  }
}
watch(requested, dictionaries => {
  for (const d of dictionaries) if (!d.failed) void loadItems(d)
})
function pick<T>(items: T[], mode: string, start: number, index: number) {
  const position = mode === 'queue' ? (Math.max(0, start) + index) % items.length : Math.floor(Math.random() * items.length)
  return items[position]
}
const byName = computed(() => new Map(referenced.value.map(d => {
  const edited = localWords.value[d.id]
  const words = edited === undefined
    ? d.words ?? []
    : edited.split(/\r?\n/).map(s => s.trim()).filter(Boolean)
  return [d.name, { words, readMode: d.readMode, start: edited === undefined ? d.nextIndex : 0 }]
})))
function generate() {
  if (submitted.value || confirming.value) return
  const now = new Date()
  const time = [now.getFullYear(), now.getMonth() + 1, now.getDate(), now.getHours(), now.getMinutes(), now.getSeconds()]
    .map(n => String(n).padStart(2, '0')).join('')
  let index = 0
  rows.value = targets.map(channel => {
    const row: PreviewRow = { ...channel, skip: '', value: '' }
    if (operation === 'private' && !channel.username) row.skip = '已是私密'
    if (operation === 'username' && skipPublic.value && channel.username) row.skip = '保留现有链接'
    if (row.skip) return row
    if (operation === 'avatar') {
      const d = picture.value
      if (d?.images?.length) row.image = pick(d.images, d.readMode, d.nextIndex, index)
    } else if (source.value === 'list') {
      row.value = (lines.value[index] || '').trim().replace(/^@/, '')
    } else if (operation !== 'private') {
      const values = new Map([['id', String(channel.telegramId)], ['time', time], ['index', String(index + 1)]])
      if (operation !== 'username') values.set('title', channel.title)
      row.value = pattern.value.replace(/\{([a-zA-Z0-9_]+)\}/g, (token, key: string) => {
        const name = key.toLowerCase()
        const dictionary = byName.value.get(name)
        if (!values.has(name) && dictionary?.words.length) {
          values.set(name, pick(dictionary.words, dictionary.readMode, dictionary.start, index))
        }
        return values.get(name) ?? token
      }).trim()
      if (operation === 'username') row.value = row.value.replace(/^@/, '')
    }
    index++
    return row
  })
}
watch([source, pattern, names, skipPublic, byName, () => picture.value?.images], generate, { immediate: true })
onMounted(() => { if (operation !== 'private') void loadDictionaries() })

const errors = computed(() => {
  const issues = new Map<number, string>()
  const owners = new Map<string, number>()
  for (const row of eligible.value) {
    const value = row.value.trim()
    if (operation === 'private') continue
    if (operation === 'avatar') {
      if (!row.image) issues.set(row.id, '请选择图片字典')
    } else if (!value) issues.set(row.id, '待补填')
    else if (/\{[a-zA-Z0-9_]+\}/.test(value)) issues.set(row.id, '变量不存在或不可用')
    else if (operation === 'username') {
      const key = value.toLowerCase()
      if (!/^[a-z][a-z0-9_]{3,30}[a-z0-9]$/.test(key)) {
        issues.set(row.id, '5–32 位，字母开头，仅限英文、数字和下划线，末位不能为下划线')
      } else if (owners.has(key)) {
        issues.set(owners.get(key)!, '批内重复')
        issues.set(row.id, '批内重复')
      } else {
        owners.set(key, row.id)
        if (key === row.username?.toLowerCase()) issues.set(row.id, '与当前相同')
      }
    } else if (value === row[operation]) issues.set(row.id, '与当前相同')
  }
  return issues
})
const ready = computed(() => preparing.value ? [] : eligible.value.filter(row => !errors.value.has(row.id)))

let finishDelay: (() => void) | undefined
function stop() {
  stopping.value = true
  finishDelay?.()
}
onUnmounted(stop)
function waitBetweenRequests() {
  return new Promise<void>(resolve => {
    const timer = window.setTimeout(resolve, 3000)
    finishDelay = () => { window.clearTimeout(timer); resolve() }
  })
}
function retry() {
  rows.value = eligible.value.filter(row => !row.success).map(row => ({ ...row, failure: undefined }))
  targets = rows.value
  submitted.value = false
  notice.value = ''
}
async function submit() {
  if (!ready.value.length || confirming.value || running.value) return
  const batch = ready.value
  const replaced = batch.filter(row => row.username).length
  let message = '将为 ' + batch.length + ' 个频道' + labels[operation].slice(2) + '，其余 ' + (rows.value.length - batch.length) + ' 个跳过。'
  if (operation === 'username') message += '其中新增公开 ' + (batch.length - replaced) + ' 个，替换现有公开链接 ' + replaced + ' 个。'
  if (operation === 'private') message += '原公开链接将失效，释放的用户名可能被他人占用。'
  confirming.value = true
  try {
    await ElMessageBox.confirm(message, labels[operation], {
      type: 'warning', confirmButtonText: operation === 'private' ? '确认转私密' : '确认执行', cancelButtonText: '返回修改',
    })
  } catch {
    return
  } finally {
    confirming.value = false
  }
  submitted.value = true
  running.value = true
  stopping.value = false
  try {
    for (const [i, row] of batch.entries()) {
      if (i > 0 && !stopping.value) await waitBetweenRequests()
      if (stopping.value) {
        notice.value = '已停止后续操作。'
        break
      }
      activeId.value = row.id
      try {
        await panelApi.patchChannelProfile(row.id, {
          operation, value: row.value.trim(),
          original: operation === 'title' || operation === 'about' ? row[operation] : row.username,
          dictionaryId: row.image ? imageId.value : undefined, itemId: row.image?.id,
        })
        row.success = true
      } catch (error) {
        const response = isAxiosError(error) ? error.response : undefined
        row.failure = extractApiErrorMessage(response?.data) || '未收到保存结果，请同步频道核对状态'
        if (response?.status === 429 || row.failure.includes('PEER_FLOOD')) {
          notice.value = row.failure + '。已暂停后续操作。'
          startCooldown(Number(response?.headers['retry-after']))
          break
        }
        if (!response || response.status >= 500 || response.status === 401) {
          notice.value = '连接或服务异常，已停止后续操作。请同步频道后核对结果。'
          break
        }
      } finally {
        activeId.value = undefined
      }
    }
  } finally {
    running.value = false
    if (succeeded.value) emit('saved')
  }
}
</script>

<style scoped>
.profile-form, .notice { margin-top: 14px; }
.controls, .summary { display: flex; align-items: center; flex-wrap: wrap; gap: 8px; }
.controls :deep(.el-button + .el-button) { margin-left: 0; }
.tokens { margin-top: 6px; }
.dictionary { width: 210px; }
.summary { margin: 14px 0 8px; }
.summary strong, .footer small { margin-right: auto; }
.footer { justify-content: flex-end; }
small { color: var(--el-text-color-secondary); line-height: 1.6; }
.photo { width: 36px; height: 36px; border-radius: 50%; }
.wrap { white-space: pre-wrap; overflow-wrap: anywhere; }
.preview { display: block; color: var(--el-color-primary); }
.ok { color: var(--el-color-success); }
.error { color: var(--el-color-danger); }
</style>
