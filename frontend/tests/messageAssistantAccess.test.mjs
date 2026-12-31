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

const regular = ['accounts:read', 'groups:read', 'messages:send', 'groups:send', 'channels:post', 'chats:read', 'messages:read']
const catalog = [...regular, 'panel:admin', groups, direct, send, reply]

async function tokenManager(ids = [128, 205], keys = catalog) {
  const overview = { accounts: ids.map(id => ({ id })), scopes: keys.map(key => ({ key })) }
  const requests = []
  const warnings = []
  const manager = await script('components/AccessTokenManager.vue', {
    ...access, defineProps: () => ({ overview }), defineEmits: () => () => {},
    ElMessage: { success() {}, warning: message => warnings.push(message) },
    panelApi: {
      async createAccessToken(payload) { requests.push(payload); return { token: 'test' } },
      async updateAccessToken(id, input) { requests.push({ id, input }) },
    },
  }, `openCreate, submitCreate, createDialog, allAccounts, allScopes, listenScopes, extraOptions,
      fullUnavailable, targetPicker, initialSelections, previousSelections, reselectPrevious, canReselect,
      selectedAccounts, readGroups, readDirect`)
  return { ...manager, requests, warnings }
}

test('切换三种用途保留名称和期限，完整管理一键提交全部账号和常规权限，排除消息助手', async () => {
  const manager = await tokenManager()
  const { createDialog, listenScopes, requests } = manager
  manager.openCreate()
  assert.equal(createDialog.mode, 'custom')
  assert.deepEqual(createDialog.form.scopes, ['accounts:read'])
  createDialog.form.name = '自用'
  createDialog.permanent = false
  createDialog.expires = new Date('2099-01-01T08:00:00+08:00')
  createDialog.mode = 'assistant'
  listenScopes.value = [groups]
  createDialog.delivery = reply
  createDialog.mode = 'full'
  await manager.submitCreate()
  assert.deepEqual(requests, [{
    name: '自用', accountIds: [128, 205], scopes: [...regular, 'panel:admin'], panelAdmin: true,
    expiresAtUtc: '2099-01-01T00:00:00.000Z',
  }])
})

test('缺少管理权限或可选账号时，完整管理给出原因并阻止提交', async () => {
  for (const [ids, keys, reason] of [[[], catalog, /暂无可选账号/], [[128], regular, /业务管理权限/]]) {
    const manager = await tokenManager(ids, keys)
    manager.openCreate()
    assert.match(manager.fullUnavailable.value, reason)
    manager.createDialog.form.name = '自用'
    manager.createDialog.mode = 'full'
    await manager.submitCreate()
    assert.match(manager.warnings[0], reason)
    assert.equal(manager.requests.length, 0)
  }
})

test('自定义全选与管理授权独立，切回自定义不会带上助手目标或策略', async () => {
  const manager = await tokenManager()
  const { createDialog, allAccounts, allScopes } = manager
  manager.openCreate()
  createDialog.form.name = '常规'
  allAccounts.value = true
  allScopes.value = true
  assert.equal(createDialog.panelAdmin, false)
  assert.deepEqual(createDialog.form.scopes, regular)
  createDialog.panelAdmin = true
  allScopes.value = false
  assert.deepEqual(createDialog.form.scopes, ['accounts:read'])
  allScopes.value = true
  createDialog.mode = 'assistant'
  manager.listenScopes.value = [direct]
  createDialog.delivery = reply
  createDialog.mode = 'custom'
  await manager.submitCreate()
  assert.deepEqual(manager.requests, [{ name: '常规', accountIds: [128, 205], scopes: [...regular, 'panel:admin'], panelAdmin: true }])
  allAccounts.value = false
  assert.equal(createDialog.panelAdmin, false)
})

test('消息助手必须选择监听范围和目标，取消最后一项监听会退回仅读取', async () => {
  const manager = await tokenManager()
  const { createDialog, listenScopes, extraOptions, warnings } = manager
  manager.openCreate()
  createDialog.mode = 'assistant'
  createDialog.form.name = '值守'
  await manager.submitCreate()
  assert.match(warnings[0], /账号/)
  manager.allAccounts.value = true
  await manager.submitCreate()
  assert.match(warnings[1], /监听范围/)
  listenScopes.value = [groups]
  assert.deepEqual(extraOptions.value.map(option => option.key), ['groups:read', 'chats:read', 'messages:read'])
  createDialog.extraScopes = ['groups:read', 'chats:read', 'messages:read']
  listenScopes.value = [groups, direct]
  assert.deepEqual(extraOptions.value.map(option => option.key), ['groups:read'])
  assert.deepEqual(createDialog.extraScopes, ['groups:read'])
  createDialog.delivery = send
  await manager.submitCreate()
  assert.match(warnings[2], /目标/)
  listenScopes.value = []
  assert.equal(createDialog.delivery, 'read')
  assert.equal(manager.requests.length, 0)
})

test('助手三种发送方式互斥，仅受限自动回复校验并提交策略，隔离常规发送与管理授权', async () => {
  const targets = [{ accountId: 128, userId: '12345' }]
  const policy = { maxLength: 500, minIntervalSeconds: 60, maxPerHour: 20, humanPauseMinutes: 30, mentionsOnly: true, paused: false }
  for (const delivery of ['read', send, reply]) {
    const manager = await tokenManager([128])
    const { createDialog, requests } = manager
    manager.openCreate()
    createDialog.form.name = '助手'
    manager.allAccounts.value = true
    manager.allScopes.value = true
    createDialog.panelAdmin = true
    createDialog.mode = 'assistant'
    manager.listenScopes.value = [direct]
    createDialog.extraScopes = ['groups:read']
    manager.targetPicker.value = { collect: () => targets }
    assert.equal(createDialog.delivery, 'read')
    createDialog.delivery = reply
    assert.deepEqual(createDialog.replyPolicy, policy)
    createDialog.replyPolicy.maxLength = null
    createDialog.delivery = delivery
    if (delivery === reply) {
      await manager.submitCreate()
      assert.equal(requests.length, 0)
      assert.match(manager.warnings[0], /4096/)
      createDialog.replyPolicy.maxLength = 4096
    }
    await manager.submitCreate()
    const expected = {
      name: '助手', accountIds: [128], scopes: ['accounts:read', 'groups:read', direct], panelAdmin: false,
      messageTargets: targets,
    }
    if (delivery !== 'read') expected.scopes.push(delivery)
    if (delivery === reply) expected.replyPolicy = { ...policy, maxLength: 4096 }
    assert.deepEqual(requests, [expected])
  }
})

test('编辑和重新授权按账号集合与全部常规权限识别完整管理，部分权限的管理令牌原样提交', async () => {
  const row = { id: 'id', revision: 4, accountIds: [205, 128], name: '管理', scopes: [...regular, 'panel:admin'] }
  const manager = await tokenManager()
  const { createDialog, requests } = manager
  manager.openCreate(row)
  assert.equal(createDialog.mode, 'full')
  const revokedAtUtc = '2025-01-01T00:00:00Z'
  manager.openCreate({ ...row, revokedAtUtc })
  assert.equal(createDialog.mode, 'full')
  await manager.submitCreate()
  assert.equal(requests.length, 0)
  manager.allAccounts.value = true
  await manager.submitCreate()
  assert.deepEqual(requests[0], { name: row.name, accountIds: [128, 205], scopes: row.scopes, panelAdmin: true })

  const scopes = ['accounts:read', 'groups:read', 'panel:admin']
  manager.openCreate({ ...row, scopes })
  assert.equal(createDialog.mode, 'custom')
  assert.equal(createDialog.panelAdmin, true)
  await manager.submitCreate()
  assert.deepEqual(requests[1], { id: row.id, input: {
    revision: 4, name: row.name, accountIds: row.accountIds, scopes, panelAdmin: true, expiresAtUtc: null,
  } })
  manager.openCreate({ ...row, scopes, revokedAtUtc })
  assert.equal(createDialog.mode, 'custom')
  manager.reselectPrevious()
  await manager.submitCreate()
  assert.deepEqual(requests[2], { name: row.name, accountIds: row.accountIds, scopes, panelAdmin: true })
  manager.openCreate({ ...row, scopes: regular, accountIds: [128] })
  assert.equal(createDialog.mode, 'custom')
  await manager.submitCreate()
  assert.deepEqual(requests[3].input.accountIds, [128])
  assert.equal(requests[3].input.panelAdmin, false)
})

test('原管理令牌缺少部分账号时不静默降权，也不凭账号数量误判全选', async () => {
  const manager = await tokenManager()
  for (const accountIds of [[128], [128, 999]]) {
    manager.openCreate({ accountIds, name: '管理', scopes: [...regular, 'panel:admin'] })
    assert.equal(manager.createDialog.mode, 'custom')
    assert.equal(manager.createDialog.panelAdmin, true)
    assert.equal(manager.allAccounts.value, false)
    await manager.submitCreate()
    assert.match(manager.warnings.at(-1), /全部账号/)
  }
  assert.equal(manager.requests.length, 0)
})

test('编辑保留令牌与消息目标，续期使用 UTC，撤销后重新授权须重新选择账号', async () => {
  const row = {
    id: 'token-id', name: '助手', accountIds: [7], scopes: ['accounts:read', 'groups:read', groups, direct, reply],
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
  assert.equal(form.mode, 'assistant')
  assert.deepEqual(form.listenScopes, [groups, direct])
  assert.equal(form.delivery, reply)
  assert.deepEqual(form.extraScopes, ['groups:read'])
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
  assert.deepEqual(requests[0].input.scopes, row.scopes)
  assert.equal(requests[0].input.expiresAtUtc, '2099-01-01T00:00:00.000Z')
  assert.deepEqual(requests[0].input.messageTargets, row.messageTargets)
  assert.deepEqual(requests[0].input.replyPolicy, row.replyPolicy)
  assert.equal(manager.createdDialog.visible, false)
  manager.openCreate({ ...row, revokedAtUtc: '2020-01-01T00:00:00Z' })
  assert.equal(manager.editing.value, false)
  assert.equal(form.mode, 'assistant')
  assert.equal(form.delivery, reply)
  assert.deepEqual(form.replyPolicy, row.replyPolicy)
  assert.deepEqual(form.form.accountIds, [])
  assert.deepEqual(manager.initialSelections.value, [])
  assert.deepEqual(row.accountIds, [7])
})

test('重新授权显示原目标，明确重选后以新令牌提交，账号失效时禁止沿用', async () => {
  const row = {
    id: 'old', name: '助手', accountIds: [128], revokedAtUtc: '2025-01-01T00:00:00Z',
    scopes: ['accounts:read', 'chats:read', groups, send], messageTargets: [{ accountId: 128, groupId: 36 }],
  }
  const manager = await tokenManager()
  manager.openCreate(row)
  assert.equal(manager.createDialog.mode, 'assistant')
  assert.equal(manager.createDialog.delivery, send)
  assert.deepEqual(manager.previousSelections.value, [{ id: 128, groupIds: [36], userIds: [] }])
  assert.equal(manager.canReselect.value, true)
  await manager.submitCreate()
  assert.equal(manager.requests.length, 0)
  manager.reselectPrevious()
  manager.targetPicker.value = await script('components/api/MessageTargetPicker.vue', {
    ...access, defineProps: () => ({ accounts: [{ id: 128 }], readGroups: true, readDirect: false,
      initialSelections: manager.initialSelections.value }),
  }, 'collect')
  await manager.submitCreate()
  assert.deepEqual(manager.requests, [{
    name: row.name, accountIds: row.accountIds, scopes: row.scopes, panelAdmin: false, messageTargets: row.messageTargets,
  }])
  manager.openCreate({ ...row, accountIds: [999] })
  assert.equal(manager.canReselect.value, false)
})

test('切换用途保留助手草稿，隐藏期间移除账号或取消全部监听后不恢复原目标', async () => {
  const manager = await tokenManager()
  const { createDialog, listenScopes, initialSelections } = manager
  manager.openCreate({
    name: '值守', accountIds: [128, 205], scopes: ['accounts:read', groups, direct],
    messageTargets: [{ accountId: 128, groupId: 36 }, { accountId: 205, userId: '12345' }],
  })
  assert.equal(createDialog.delivery, 'read')
  const picker = await script('components/api/MessageTargetPicker.vue', {
    ...access, defineProps: () => ({
      get accounts() { return manager.selectedAccounts.value },
      get readGroups() { return manager.readGroups.value },
      get readDirect() { return manager.readDirect.value },
      initialSelections: initialSelections.value,
    }),
  }, 'current, collect')
  picker.current.value.groupIds = [42]
  createDialog.mode = 'custom'
  createDialog.form.accountIds = [128]
  await nextTick()
  createDialog.mode = 'assistant'
  manager.allAccounts.value = true
  await nextTick()
  assert.match(picker.collect(), /私聊/)
  listenScopes.value = [groups]
  await nextTick()
  assert.deepEqual(picker.collect(), [{ accountId: 128, groupId: 42 }])
  listenScopes.value = []
  await nextTick()
  assert.deepEqual(initialSelections.value, [])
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
