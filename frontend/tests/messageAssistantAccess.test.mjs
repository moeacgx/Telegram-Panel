import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import test from 'node:test'
import ts from 'typescript'
import { computed, markRaw, nextTick, reactive, ref, watch } from 'vue'

// 使用组件的实际表单逻辑，只替换面板接口和 Vue 编译宏。
async function script(path, bindings = {}, expose = '') {
  const source = await readFile(new URL('../src/' + path, import.meta.url), 'utf8')
  const code = source.match(/<script setup lang="ts">([\s\S]*?)<\/script>/)?.[1] ?? source
  const file = ts.createSourceFile(path, code, ts.ScriptTarget.ES2020, false, ts.ScriptKind.TS)
  const body = file.statements.filter(node => !ts.isImportDeclaration(node)).map(node => node.getText(file)).join('\n')
  const js = ts.transpileModule(body + (expose ? `\nexport { ${expose} }` : ''), {
    compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS },
  }).outputText
  const dependencies = { exports: {}, computed, markRaw, reactive, ref, watch, defineExpose() {}, ...bindings }
  new Function(...Object.keys(dependencies), js)(...Object.values(dependencies))
  return dependencies.exports
}

const access = await script('components/api/messageAccess.ts')
const { groups, direct, send, reply } = access.messageScope
const { examples, requestCode } = await script('components/api/guides.ts', {
  window: { location: { origin: 'https://panel.example' } },
})

test('常规全选保留原有管理授权，切换消息权限会清除冲突范围并按需初始化策略', async () => {
  const regular = ['accounts:read', 'groups:read', 'messages:send', 'groups:send', 'channels:post', 'chats:read', 'messages:read']
  const overview = {
    accounts: [{ id: 128 }],
    scopes: [...regular, 'panel:admin', groups, direct, send, reply].map(key => ({ key })),
  }
  const requests = []
  const warnings = []
  const manager = await script('components/AccessTokenManager.vue', {
    ...access, defineProps: () => ({ overview }), defineEmits: () => () => {},
    ElMessage: { success() {}, warning: message => warnings.push(message) },
    panelApi: { async createAccessToken(payload) { requests.push(payload); return { token: 'test' } } },
  }, 'openCreate, submitCreate, createDialog, allAccounts, allScopes, messageScopes, targetPicker')
  const { createDialog, allAccounts, allScopes, messageScopes, targetPicker } = manager
  function open() {
    manager.openCreate()
    createDialog.form.name = '助手'
    allAccounts.value = true
    allScopes.value = true
    createDialog.panelAdmin = true
  }
  open()
  await manager.submitCreate()
  assert.deepEqual(requests[0], { name: '助手', accountIds: [128], scopes: [...regular, 'panel:admin'], panelAdmin: true })

  open()
  messageScopes.value = [groups]
  assert.equal(createDialog.panelAdmin, false)
  assert.deepEqual(createDialog.form.scopes, ['accounts:read', 'groups:read', 'chats:read', 'messages:read'])
  assert.equal(access.messageDisabled(send, [groups, reply]), true)
  assert.equal(access.messageDisabled(reply, [direct, send]), true)
  messageScopes.value = [direct, reply]
  allScopes.value = true
  assert.deepEqual(createDialog.form.scopes, ['accounts:read', 'groups:read'])
  allScopes.value = false
  assert.deepEqual(messageScopes.value, [direct, reply])
  const policy = { maxLength: 500, minIntervalSeconds: 60, maxPerHour: 20, humanPauseMinutes: 30, mentionsOnly: true, paused: false }
  assert.deepEqual(createDialog.replyPolicy, policy)
  const targets = [{ accountId: 128, userId: '12345' }]
  targetPicker.value = { collect: () => targets }
  createDialog.replyPolicy.maxLength = null
  await manager.submitCreate()
  assert.equal(requests.length, 1)
  assert.match(warnings[0], /4096/)
  createDialog.replyPolicy.maxLength = 4096
  await manager.submitCreate()
  assert.deepEqual(requests[1], {
    name: '助手', accountIds: [128], scopes: ['accounts:read', direct, reply], panelAdmin: false,
    messageTargets: targets, replyPolicy: { ...policy, maxLength: 4096 },
  })
  messageScopes.value = [reply]
  assert.deepEqual(messageScopes.value, [])
  assert.equal(createDialog.replyPolicy, undefined)
})

test('编辑保留令牌与消息目标，续期使用 UTC，撤销后重新授权须重新选择账号', async () => {
  const row = {
    id: 'token-id', name: '助手', accountIds: [7], scopes: ['accounts:read', groups, direct, reply],
    revision: 3, expiresAtUtc: '2020-01-01T00:00:00Z',
    replyPolicy: { ...access.defaultReplyPolicy(), paused: true },
    messageTargets: [{ accountId: 7, groupId: 36 }, { accountId: 7, userId: '9007199254740993' }],
  }
  const overview = { accounts: [{ id: 7 }], scopes: row.scopes.map(key => ({ key })), tokens: [row] }
  const requests = []
  const manager = await script('components/AccessTokenManager.vue', {
    ...access, defineProps: () => ({ overview }), defineEmits: () => () => {},
    ElMessage: { success() {}, warning() {} },
    panelApi: { async updateAccessToken(id, input) { requests.push({ id, input }) } },
  }, 'openCreate, submitCreate, createDialog, editing, activeCount, initialSelections, targetPicker, createdDialog')
  assert.equal(manager.activeCount.value, 0)
  manager.openCreate(row)
  const form = manager.createDialog
  assert.equal(form.permanent, false)
  const picker = await script('components/api/MessageTargetPicker.vue', {
    ...access, defineProps: () => ({ accounts: overview.accounts, readGroups: true, readDirect: true,
      initialSelections: manager.initialSelections.value }),
  }, 'collect')
  manager.targetPicker.value = picker
  assert.deepEqual(picker.collect(), row.messageTargets)
  await manager.submitCreate()
  assert.equal(requests.length, 0)
  form.expires = new Date('2099-01-01T08:00:00+08:00')
  await manager.submitCreate()
  assert.equal(requests[0].id, row.id)
  assert.equal(requests[0].input.revision, 3)
  assert.equal(requests[0].input.expiresAtUtc, '2099-01-01T00:00:00.000Z')
  assert.deepEqual(requests[0].input.messageTargets, row.messageTargets)
  assert.deepEqual(requests[0].input.replyPolicy, row.replyPolicy)
  assert.equal(manager.createdDialog.visible, false)
  manager.openCreate({ ...row, revokedAtUtc: '2020-01-01T00:00:00Z' })
  assert.equal(manager.editing.value, false)
  assert.deepEqual(form.form.accountIds, [])
  assert.deepEqual(manager.initialSelections.value, [])
  assert.deepEqual(row.accountIds, [7])
})

test('按账号打开群选择器才加载，旧响应不会串号或恢复已移除账号的授权', async () => {
  const props = reactive({ accounts: [{ id: 128 }, { id: 205 }], readGroups: true, readDirect: true })
  const calls = []
  let resolveFirst
  const panelApi = {
    async accountGroups(id) {
      calls.push(id)
      if (id === 128) return new Promise(resolve => { resolveFirst = resolve })
      return [{ id: 36, telegramId: 99999, title: '新群', isCreator: true }]
    },
  }
  const picker = await script('components/api/MessageTargetPicker.vue', {
    ...access, panelApi, defineProps: () => props,
  }, 'accountId, current, loadGroups, collect')
  assert.deepEqual(calls, [])
  const pending = picker.loadGroups(true)
  picker.current.value.userIds = '12345'
  picker.accountId.value = 205
  await picker.loadGroups(true)
  await picker.loadGroups(true)
  assert.deepEqual(calls, [128, 205])
  picker.current.value.groupIds = [picker.current.value.groups[0].value]
  picker.current.value.userIds = '9007199254740993，9007199254740993'
  props.accounts = [{ id: 205 }]
  await nextTick()
  props.accounts = [{ id: 128 }, { id: 205 }]
  await nextTick()
  resolveFirst([{ id: 11, title: '旧群' }])
  await pending
  assert.equal(picker.current.value.groups[0].value, 36)
  assert.deepEqual(picker.collect(), [{ accountId: 205, groupId: 36 }, { accountId: 205, userId: '9007199254740993' }])
  picker.accountId.value = 128
  assert.equal(picker.current.value.groups, undefined)
  props.readGroups = false
  await nextTick()
  assert.deepEqual(picker.collect(), [{ accountId: 205, userId: '9007199254740993' }])
  props.readGroups = true
  await nextTick()
  assert.match(picker.collect(), /群组/)
})

test('私聊只接受明确的正整数 ID，每类读取权限都需要对应目标', () => {
  for (const userIds of ['', '0', '-1', '@username', '1e6', '9223372036854775808']) {
    assert.match(access.collectMessageTargets({ 128: { groupIds: [36], userIds } }, true, true), /私聊/)
  }
  const selections = { 128: { groupIds: [36], userIds: '' }, 205: { groupIds: [], userIds: '12345' } }
  assert.deepEqual(access.collectMessageTargets(selections, true, true), [
    { accountId: 128, groupId: 36 }, { accountId: 205, userId: '12345' },
  ])
})

test('单令牌和全局暂停使用各自的路径，只提交 paused', async () => {
  const posts = []
  const api = { async post(path, body) { posts.push({ path, body }); return { data: { success: true } } } }
  const { panelApi } = await script('api/panel.ts', { api })
  await panelApi.setAccessTokenReplyPaused('token/id', true)
  await panelApi.setGlobalReplyPaused(false)
  assert.deepEqual(posts, [
    { path: '/access-tokens/token%2Fid/reply-pause', body: { paused: true } },
    { path: '/access-tokens/reply-pause', body: { paused: false } },
  ])
})

test('GET 示例保留布尔值、零值和特殊字符，路径参数不重复进入查询串', () => {
  const args = { account: 128, group: 36, query: 'C++ & 中文', since: '2026-12-01T12:00:00+08:00', cursor: 'a+/=' }
  const code = requestCode({ args }, { method: 'GET', path: '/accounts/{account}/groups/{group}/messages/search' }, 'http')
  const url = new URL(code.match(/curl -sS "([^"]+)"/)[1])
  assert.equal(url.pathname, '/api/v1/accounts/128/groups/36/messages/search')
  assert.deepEqual(Object.fromEntries(url.searchParams), { query: args.query, since: args.since, cursor: args.cursor })
  const context = examples.find(item => item.name === 'telegram_context')
  assert.match(requestCode(context, { method: 'GET', path: '/context' }, 'http'), /context\?compact=true/)
  const directContext = examples.find(item => item.name === 'telegram_direct_message_context')
  const path = '/accounts/{account}/direct/{user_id}/messages/{message_id}/context'
  assert.match(requestCode(directContext, { method: 'GET', path }, 'http'), /\/direct\/12345\/messages\/4242\/context\?around=0/)
})

test('增量示例可按游标续读，受限回复沿用独立的预览命令和正式命令', () => {
  const wait = examples.find(item => item.name === 'telegram_messages_wait_new')
  const op = { name: wait.name, method: 'GET', path: '/accounts/{account}/groups/{group}/messages/wait-new' }
  assert.match(requestCode(wait, op, 'http', true), /subscription=support&limit=100&timeout=15&cursor=CURSOR/)
  assert.equal(JSON.parse(requestCode(wait, op, 'mcp', true)).params.arguments.cursor, 'CURSOR')
  assert.match(requestCode(wait, op, 'cli', true), /--cursor CURSOR/)
  assert.doesNotMatch(requestCode(wait, op, 'http'), /cursor=/)
  for (const [name, command, suffix] of [
    ['telegram_reply_preview', 'reply-preview', 'reply-preview'],
    ['telegram_guarded_reply', 'guarded-reply', 'reply'],
  ]) {
    const sample = examples.find(item => item.name === name)
    const operation = { name, method: 'POST', path: '/accounts/{account}/messages/' + suffix }
    const http = requestCode(sample, operation, 'http')
    assert.ok(http.includes('/api/v1/accounts/128/messages/' + suffix + '"'))
    assert.doesNotMatch(http, /"account"/)
    assert.match(http, /"reply_to": 4242/)
    assert.deepEqual(JSON.parse(requestCode(sample, operation, 'mcp')).params, { name, arguments: sample.args })
    assert.ok(requestCode(sample, operation, 'cli').startsWith('telegrampanel ' + command + ' '))
  }
})
