import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import test from 'node:test'
import ts from 'typescript'
import { computed, effectScope, markRaw, nextTick, reactive, ref, shallowRef, watch } from 'vue'
import { createPinia, defineStore } from 'pinia'

async function script(path, names, dependencies = {}) {
  const source = await readFile(new URL('../src/' + path, import.meta.url), 'utf8')
  const code = source.match(/<script setup lang="ts">([\s\S]*?)<\/script>/)?.[1] ?? source
  // 测试直接注入依赖，按完整语句移除导入，兼容跨行的图标和类型列表。
  const file = ts.createSourceFile(path, code, ts.ScriptTarget.ES2020, false, ts.ScriptKind.TS)
  const body = file.statements
    .filter(statement => !ts.isImportDeclaration(statement))
    .map(statement => statement.getText(file).replace(/^export /, ''))
    .join('\n')
  const js = ts.transpileModule(body, {
    compilerOptions: { target: ts.ScriptTarget.ES2020 },
  }).outputText
  const bindings = { computed, markRaw, reactive, ref, shallowRef, watch, ...dependencies }
  return new Function(...Object.keys(bindings), js + '\nreturn { ' + names + ' }')(...Object.values(bindings))
}

test('API 池读取和保存申请平台，旧版单 API 一起带入且未标注项暂停分配', async () => {
  let request
  const state = await script('views/Settings.vue',
    'settings, telegram, normalizeTelegramSettings, knownApiPlatform, canAssignApi, saveTelegram, addApiProfile, fixedDefaultDevice', {
      useRoute: () => ({}), useRouter: () => ({}), onBeforeRouteLeave: () => {}, onMounted: () => {},
      panelApi: { saveTelegramApiSettings: async value => { request = value } },
    })
  const pool = state.normalizeTelegramSettings({
    apiId: '510', apiHash: 'a'.repeat(32), apiPlatform: 'desktop', officialApiEnabled: false,
    knownApiPlatforms: { 2040: 'desktop', 2834: 'macos', 6: 'android' },
    profiles: [
      { apiId: '511', apiHash: 'b'.repeat(32), platform: 'ios', weight: 2 },
      { apiId: '512', apiHash: 'c'.repeat(32) },
      { apiId: '2834', apiHash: 'd'.repeat(32), platform: 'android' },
    ],
  })
  Object.assign(state.telegram, pool)
  state.settings.value = { telegram: { defaultDeviceProfileKey: 'ios-default', deviceProfiles: [{ key: 'ios-default', name: '苹果手机' }] } }
  assert.equal(state.fixedDefaultDevice.value, '苹果手机')
  state.settings.value.telegram.defaultDeviceProfileKey = 'random'
  assert.equal(state.fixedDefaultDevice.value, '')
  state.settings.value.telegram.defaultDeviceProfileKey = 'auto'
  assert.equal(state.fixedDefaultDevice.value, '')
  assert.equal(state.knownApiPlatform(' 2040 '), 'desktop')
  assert.equal(state.knownApiPlatform('512'), undefined)
  assert.equal(state.canAssignApi('unknown'), false)
  assert.equal(state.canAssignApi('web'), false)
  assert.equal(state.canAssignApi('ios'), true)
  state.addApiProfile()
  assert.equal(state.telegram.profiles.at(-1).platform, 'unknown')
  Object.assign(state.telegram.profiles.at(-1), { apiId: '513', apiHash: 'e'.repeat(32), platform: 'android' })
  await state.saveTelegram()
  assert.deepEqual(request.profiles.map(item => item.platform), ['desktop', 'ios', 'unknown', 'macos', 'android'])
  assert.equal(request.profiles[1].weight, 2)
  assert.equal(request.apiId, '')
  assert.equal(request.officialApiEnabled, false)
  assert.equal(Object.hasOwn(request, 'defaultDeviceProfileKey'), false)
})

test('四个官方卡片独立开关和权重，新增项可以反复展开和闭合', async () => {
  let request
  const state = await script('views/Settings.vue',
    'telegram, normalizeTelegramSettings, apiCards, allocation, expandedApis, toggleApi, expandAllApis, addApiProfile, removeApiProfile, saveTelegram', {
      useRoute: () => ({}), useRouter: () => ({}), onBeforeRouteLeave: () => {}, onMounted: () => {},
      panelApi: { saveTelegramApiSettings: async value => { request = value } },
    })
  const officialApiProfiles = ['android', 'desktop', 'macos', 'ios'].map((key, index) => ({
    key, name: key, platform: key, apiId: ['6', '2040', '9', '8'][index], enabled: true, weight: 1,
  }))
  Object.assign(state.telegram, state.normalizeTelegramSettings({
    officialApiProfiles,
    profiles: [{ apiId: '111', apiHash: 'a'.repeat(32), platform: 'unknown', enabled: true }],
  }))
  assert.deepEqual(state.apiCards.value.map(p => p.apiId), ['6', '2040', '9', '8', '111'])
  assert.equal(state.expandedApis.size, 0)
  assert.equal(state.allocation.value.count, 4)
  assert.deepEqual(state.allocation.value.shares.map(s => s.percent), [25, 25, 25, 25])
  state.telegram.profiles.push({ apiId: '2040', apiHash: 'b'.repeat(32), platform: 'desktop', matchesOfficial: true, enabled: true, weight: 3 })
  assert.equal(state.allocation.value.count, 4)
  assert.deepEqual(state.allocation.value.shares.map(s => s.percent), [25, 25, 25, 25])
  state.telegram.officialApiProfiles[1].enabled = false
  assert.equal(state.allocation.value.shares[1].percent, 50)
  state.telegram.officialApiProfiles[1].enabled = true
  state.telegram.profiles.pop()
  state.expandAllApis()
  assert.equal(state.expandedApis.size, 5)
  state.expandedApis.clear()
  state.addApiProfile()
  const added = state.apiCards.value.at(-1)
  assert.equal(state.expandedApis.size, 1)
  assert.ok(state.expandedApis.has(added))
  state.toggleApi(added)
  assert.equal(state.expandedApis.size, 0)
  assert.equal((await state.saveTelegram()).success, false)
  assert.ok(state.expandedApis.has(added))
  state.removeApiProfile(added)
  assert.equal(state.expandedApis.size, 0)
  const [android, desktop] = state.apiCards.value
  state.toggleApi(desktop)
  android.enabled = false
  desktop.weight = 2
  state.toggleApi(desktop)
  assert.equal(state.expandedApis.size, 0)
  assert.equal(state.allocation.value.count, 3)
  assert.deepEqual(state.allocation.value.shares.map(s => s.percent), [0, 50, 25, 25])
  assert.equal(officialApiProfiles[0].enabled, true)
  await state.saveTelegram()
  assert.equal(request.officialApiEnabled, true)
  assert.deepEqual(request.officialApiProfiles, officialApiProfiles.map(({ key }) => ({
    key, enabled: key !== 'android', weight: key === 'desktop' ? 2 : 1,
  })))
  assert.equal(request.profiles.length, 1)
  state.telegram.officialApiProfiles.forEach(profile => { profile.enabled = false })
  assert.equal(state.allocation.value.count, 0)
  assert.deepEqual(state.allocation.value.shares.map(s => s.percent), [0, 0, 0, 0])
  await state.saveTelegram()
  assert.equal(request.officialApiEnabled, false)
})

function deferred() {
  let resolve
  const promise = new Promise(done => { resolve = done })
  return { promise, resolve }
}

test('旧响应晚到、后台轮询和退出页面都不会覆盖当前列表', async () => {
  let dispose
  const { useLatestRequest } = await script('utils/useLatestRequest.ts', 'useLatestRequest', {
    onBeforeUnmount: callback => { dispose = callback },
  })
  const request = useLatestRequest()
  const applied = []
  const apply = data => applied.push(data)
  const previous = deferred()
  let firstSignal
  const first = request.run(signal => { firstSignal = signal; return previous.promise }, apply)
  await request.run(() => assert.fail('在途读取时不应轮询'), apply, 'poll')
  await request.run(async () => '新条件', apply)
  assert.equal(firstSignal.aborted, true)
  previous.resolve('旧条件')
  await first
  assert.equal(request.loading.value, false)
  const stale = request.run(async () => '已离开', apply)
  dispose()
  await stale
  await request.run(() => assert.fail('卸载后不应继续刷新'), apply)
  assert.deepEqual(applied, ['新条件'])
})

test('页码与每页条数同时变化只取一次，回车会取消未触发的搜索', async () => {
  const callbacks = new Set()
  const window = { setTimeout(fn) { callbacks.add(fn); return fn }, clearTimeout: fn => callbacks.delete(fn) }
  const lifecycle = { onBeforeUnmount: () => {} }
  const { useLatestRequest } = await script('utils/useLatestRequest.ts', 'useLatestRequest', lifecycle)
  const { usePagedList } = await script('utils/usePagedList.ts', 'usePagedList', { ...lifecycle, useLatestRequest, window })
  const reads = []
  const scope = effectScope()
  const list = scope.run(() => usePagedList(async pagination => {
    reads.push(pagination)
    return { total: 300, items: [] }
  }, () => {}))
  list.page.value = 2
  list.pageSize.value = 50
  await nextTick()
  list.debouncedLoad()
  list.debouncedLoad()
  await list.load(true, 'poll')
  assert.equal(callbacks.size, 1, '后台更新代理状态不能取消待执行的搜索')
  list.reloadFirst()
  await nextTick()
  assert.equal(callbacks.size, 0)
  assert.deepEqual(reads, [{ page: 2, pageSize: 50 }, { page: 1, pageSize: 50 }])
  scope.stop()
})

test('并发导航等待同一个身份请求，登录结果优先于晚到的身份读取', async () => {
  const response = deferred()
  let calls = 0
  const panelApi = {
    me() { calls++; return response.promise },
    login: async () => ({ authenticated: true }),
  }
  const { useAuthStore } = await script('stores/auth.ts', 'useAuthStore', { defineStore, panelApi })
  const auth = useAuthStore(createPinia())
  const first = auth.fetchMe()
  const second = auth.fetchMe()
  assert.equal(calls, 1)
  await auth.login('admin', 'demo')
  response.resolve({ authenticated: false })
  const results = await Promise.all([first, second])
  assert.deepEqual(results[0], results[1])
  assert.equal(auth.me.authenticated, true)
  auth.$dispose()
})

test('重置二级密码后保留勾选，旧请求不能覆盖提醒，正常翻页仍清空选择', async () => {
  const lifecycle = { onBeforeUnmount() {} }
  const window = { clearTimeout() {} }
  const { useLatestRequest } = await script('utils/useLatestRequest.ts', 'useLatestRequest', lifecycle)
  const { usePagedList } = await script('utils/usePagedList.ts', 'usePagedList', { ...lifecycle, useLatestRequest, window })
  const previous = deferred()
  const applied = []
  const scope = effectScope()
  let count = 0
  const list = scope.run(() => usePagedList(({ page }) => {
    if (++count === 1) return previous.promise
    return Promise.resolve({ items: [{ twoFactorResetReady: page === 1 }], total: 50 })
  }, (items, keepSelection) => applied.push([items[0].twoFactorResetReady, keepSelection])))
  const old = list.load()
  await list.load(true)
  previous.resolve({ items: [{ twoFactorResetReady: false }], total: 50 })
  await old
  list.page.value = 2
  await nextTick()
  await list.load(true, 'poll')
  assert.deepEqual(applied, [[true, true], [false, false], [false, true]])
  scope.stop()
})

function chatListDependencies() {
  return {
    useRoute: () => ({ query: { accountId: '7', botId: '9' } }), useRouter: () => ({}),
    defineProps: () => ({ kind: 'channel' }), defineAsyncComponent: () => ({}), onMounted() {},
    useChannelCooldown: () => ({}), usePersistentColumnVisibility: () => ({}),
    useLazyOptions: () => ({ items: ref([]) }), usePagedList: () => ({ loading: ref(false) }),
  }
}

test('同步过程中不能重复提交，限流和跳过都提示原因，成功后刷新当前列表', async () => {
  const pending = deferred()
  const requests = []
  const warnings = []
  const successes = []
  let loads = 0
  const results = [pending.promise, { failures: [], skippedAccounts: 1, message: '已跳过同步' }, { failures: [], message: '同步完成' }]
  const state = await script('views/ChatResources.vue', 'syncChats, syncing', {
    ...chatListDependencies(),
    panelApi: { syncChannels(id) { requests.push(id); return results.shift() } },
    usePagedList: () => ({ load: () => { loads++ } }),
    ElMessage: { warning: value => warnings.push(value), success: value => successes.push(value) },
  })
  const first = state.syncChats('current')
  await state.syncChats('all')
  assert.deepEqual(requests, [7])
  pending.resolve({ failures: [{ error: 'FLOOD_WAIT，请等待 30 秒' }] })
  await first
  await state.syncChats('current')
  assert.deepEqual(warnings, ['FLOOD_WAIT，请等待 30 秒', '已跳过同步'])
  assert.equal(loads, 0)
  await state.syncChats('current')
  assert.deepEqual(successes, ['同步完成'])
  assert.equal(loads, 1)
  assert.equal(state.syncing.value, undefined)
})

test('确认导出期间刷新列表或切换账号仍然只导出原先勾选的资源', async () => {
  for (const [view, action, ids, expected] of [
    ['ChatResources', 'batchExportInvites', [8, 4], '/downloads/channels/invites.txt?ids=8%2C4&accountId=7'],
    ['BotChannels', 'exportInvites', [-8, -4], '/downloads/bots/9/invites.txt?ids=-8%2C-4'],
  ]) {
    const confirm = deferred()
    const window = { location: { href: '' } }
    const state = await script('views/' + view + '.vue', 'selectedRows, filters, ' + action, {
      ...chatListDependencies(), panelApi: {}, window, ElMessageBox: { confirm: () => confirm.promise },
    })
    state.selectedRows.value = ids.map(telegramId => ({ telegramId }))
    const download = view === 'BotChannels'
      ? state.exportInvites(state.selectedRows.value, state.filters.botId)
      : state.batchExportInvites()
    state.selectedRows.value = []
    Object.assign(state.filters, { accountId: 10, botId: 11 })
    confirm.resolve()
    await download
    assert.equal(window.location.href, expected)
  }
})

test('Bot 频道单行操作只使用当前行和该行的可用机器人，保留其他勾选', async () => {
  const { sharedChannelBots } = await script('utils/botChannelAdmin.ts', 'sharedChannelBots')
  const window = { location: { href: '' } }
  const state = await script('views/BotChannels.vue', 'selectedRows, filters, bots, adminDialog, runChannelAction', {
    ...chatListDependencies(), sharedChannelBots, panelApi: {}, window, ElMessageBox: { confirm: async () => {} },
  })
  state.bots.value = [{ id: 9, isActive: true }, { id: 10, isActive: true }]
  state.selectedRows.value = [{ id: 1, telegramId: -8, boundBots: [{ id: 9 }] }]
  const row = { id: 2, title: '目标频道', telegramId: -4, boundBots: [{ id: 10 }] }
  await state.runChannelAction('export', [row])
  assert.equal(window.location.href, '/downloads/bots/10/invites.txt?ids=-4')
  state.runChannelAction('bot', [row])
  assert.deepEqual(state.adminDialog.value.rows, [row])
  assert.deepEqual(state.selectedRows.value.map(item => item.id), [1])
  assert.equal(state.filters.botId, 9)
})

test('频道批量预览按模板读取字典，跳过公开频道且重用队列快照', async () => {
  const calls = []
  const city = { id: 5, name: 'city', type: 'text', readMode: 'queue', nextIndex: 1, isEnabled: true }
  const panelApi = {
    dictionarySummaries: async () => [city, { ...city, id: 6, name: 'unused' }],
    dictionary: async id => {
      calls.push(id)
      return { ...city, items: ['bj', 'sh'].map(textValue => ({ textValue, isEnabled: true })) }
    },
  }
  const channels = [{ id: 1 }, { id: 2, username: 'public' }, { id: 3 }]
  let mount
  const state = await script('components/ChannelBatchProfileDialog.vue', 'pattern, rows, ready, localWords, source', {
    panelApi, defineProps: () => ({ operation: 'username', channels }), defineEmits: () => () => {},
    useChannelCooldown: () => ({}), onMounted: callback => { mount = callback }, onUnmounted: () => {},
  })
  mount()
  await new Promise(resolve => setImmediate(resolve))
  assert.deepEqual(calls, [])
  state.pattern.value = 'news_{city}_{city}_{index}'
  await new Promise(resolve => setImmediate(resolve))
  assert.deepEqual(state.ready.value.map(row => row.value), ['news_sh_sh_1', 'news_bj_bj_2'])
  state.pattern.value = 'other_{city}_{index}'
  state.localWords.value[5] = 'one\ntwo'
  await nextTick()
  assert.deepEqual(state.ready.value.map(row => row.value), ['other_one_1', 'other_two_2'])
  assert.deepEqual(calls, [5])
  assert.equal(city.nextIndex, 1)
})

test('分类绑定跨页增减勾选只加载一次并提交全部范围', async () => {
  const ids = Array.from({ length: 501 }, (_, index) => index + 1)
  let reads = 0
  let saved
  const panelApi = {
    async chatAssignmentOptions(kind, accountId) {
      reads++
      assert.equal(kind, 'channel')
      assert.equal(accountId, 0)
      return ids.map(id => ({ id, categoryId: id === 1 || id === 80 ? 4 : null }))
    },
    async saveChannelGroupAssignments(...args) { saved = args },
  }
  const { useLatestRequest } = await script('utils/useLatestRequest.ts', 'useLatestRequest', { onBeforeUnmount() {} })
  const state = await script('views/ChatCategories.vue', 'beginBinding, page, pageRows, toggleRow, saveAssignments', {
    panelApi, useLatestRequest, ElMessage: { success() {} }, defineEmits: () => () => {},
    defineProps: () => ({ kind: 'channel', refresh: async () => {} }),
  })
  await state.beginBinding({ id: 4 })
  assert.equal(state.pageRows.value.length, 50)
  state.toggleRow(1)
  state.toggleRow(20)
  state.page.value = 11
  assert.deepEqual(state.pageRows.value.map(row => row.id), [501])
  state.toggleRow(501)
  await state.saveAssignments()
  assert.equal(reads, 1)
  assert.deepEqual(saved, [4, ids, [20, 80, 501]])
})

test('首连代理池在恢复和占用后自动更新，跳过后台与冻结阶段并丢弃旧快照', async () => {
  const cleanups = []
  let mount, tick, visibility
  const onBeforeUnmount = fn => cleanups.push(fn)
  const window = {
    setInterval(fn, ms) { assert.equal(ms, 5000); tick = fn; return 1 },
    clearInterval(id) { assert.equal(id, 1); tick = null },
  }
  const document = {
    visibilityState: 'visible',
    addEventListener(event, fn) { assert.equal(event, 'visibilitychange'); visibility = fn },
    removeEventListener(event, fn) { assert.equal(fn, visibility); visibility = null },
  }
  const row = { id: 24, kind: 'wireguard_warp', managedWgcfProfile: 'web-24', isEnabled: true,
    testStatus: 'ok', egressIp: '203.0.113.24', accountCount: 0 }
  const profile = { profile: 'web-24', proxyId: 24, phase: 'ready', runtime: 'listening', desired: true,
    poolEligible: true, shareEligible: true, testStatus: 'ok', egressIp: row.egressIp, accountCount: 0 }
  let snapshot = { ...profile, phase: 'verifying', testStatus: 'fail', poolEligible: false }
  let reads = 0
  let delay, signal
  const panelApi = {
    async proxies(token, silent) {
      assert.equal(silent, true)
      reads++
      signal = token
      return [row]
    },
    async wgcfStatus(token, silent) {
      assert.equal(silent, true)
      assert.equal(token, signal)
      if (!snapshot) throw new Error('运行器暂不可用')
      return delay?.promise ?? { available: true, profiles: [snapshot] }
    },
  }
  const { useLatestRequest } = await script('utils/useLatestRequest.ts', 'useLatestRequest', { onBeforeUnmount })
  const helpers = await script('utils/proxyRows.ts', 'countAvailableWgcfPool, canShareProxy')
  const { useFirstConnectionProxies } = await script('utils/useFirstConnectionProxies.ts', 'useFirstConnectionProxies', {
    ...helpers, panelApi, useLatestRequest, window, document, onBeforeUnmount, onMounted: fn => { mount = fn },
  })
  const locked = ref(false)
  const scope = effectScope()
  const state = scope.run(() => useFirstConnectionProxies(locked))
  const flush = () => new Promise(resolve => setImmediate(resolve))
  mount()
  await flush()
  assert.equal(state.availableWarpPoolCount.value, 0)
  assert.match(state.warpPoolHint.value, /重试检测/)
  snapshot = profile
  await tick()
  assert.equal(state.availableWarpPoolCount.value, 1)
  assert.equal(state.selectableProxies.value.length, 1)
  delay = deferred()
  const previous = tick()
  const oldSignal = signal
  await tick()
  locked.value = true
  await nextTick()
  await tick()
  assert.equal(reads, 3)
  const delayed = delay
  delay = null
  snapshot = { ...profile, accountCount: 1, poolEligible: false }
  locked.value = false
  await flush()
  assert.equal(oldSignal.aborted, true)
  delayed.resolve({ available: true, profiles: [profile] })
  await previous
  assert.equal(state.availableWarpPoolCount.value, 0)
  document.visibilityState = 'hidden'
  await tick()
  assert.equal(reads, 4)
  document.visibilityState = 'visible'
  snapshot = profile
  visibility()
  await flush()
  assert.equal(state.availableWarpPoolCount.value, 1)
  snapshot = null
  await tick()
  assert.equal(state.availableWarpPoolCount.value, 0)
  assert.match(state.warpPoolHint.value, /读取失败/)
  snapshot = profile
  await tick()
  assert.equal(state.availableWarpPoolCount.value, 1)
  delay = deferred()
  const last = tick()
  cleanups.forEach(fn => fn())
  scope.stop()
  assert.equal(signal.aborted, true)
  assert.equal(tick, null)
  assert.equal(visibility, null)
  delay.resolve({ available: true, profiles: [] })
  await last
  assert.equal(state.availableWarpPoolCount.value, 1)
})

test('扫码登录串行轮询，复用图片，重新生成后忽略原会话迟到的状态', async () => {
  const timers = new Set()
  const window = { setTimeout(fn) { timers.add(fn); return fn }, clearTimeout: fn => timers.delete(fn) }
  function tick() {
    assert.equal(timers.size, 1)
    const [callback] = timers
    timers.delete(callback)
    return callback()
  }
  const delayed = deferred()
  const pending = { status: 'pending', loginId: 10, qrLoginUrl: 'first' }
  const images = []
  const starts = []
  let polls = 0
  const panelApi = {
    async startAccountQrLogin({ loginId, accountId, deviceProfileKey }) {
      starts.push([loginId, accountId, deviceProfileKey])
      return loginId ? { ...pending, qrLoginUrl: 'second' } : pending
    },
    async pollAccountQrLogin() {
      polls++
      if (polls === 1) return pending
      if (polls === 2) return delayed.promise
      return { success: true, status: 'authorized', loginId: 10 }
    },
  }
  const { useWarpRequest } = await script('utils/useWarpRequest.ts', 'useWarpRequest', { onBeforeUnmount() {} })
  const state = await script('views/AccountLogin.vue', 'startQrLogin, proxyStrategy, qrStatus, qrDataUrl, qrStoredAccountId, deviceProfileKey', {
    useWarpRequest, useFirstConnectionProxies: () => ({}),
    window, panelApi, useRouter: () => ({}), onMounted() {}, onBeforeUnmount() {}, ElMessage: { success() {} },
    QRCode: { async toDataURL(url) { images.push(url); return url } },
  })
  state.proxyStrategy.value = 'direct'
  state.qrStoredAccountId.value = 27
  state.deviceProfileKey.value = 'random'
  await state.startQrLogin()
  await tick()
  assert.deepEqual(images, ['first'])
  const oldPoll = tick()
  assert.equal(timers.size, 0)
  await state.startQrLogin()
  assert.deepEqual(starts, [[undefined, 27, null], [10, 27, null]])
  delayed.resolve({ status: 'expired', loginId: 10 })
  await oldPoll
  assert.equal(state.qrStatus.value, 'pending')
  assert.equal(state.qrDataUrl.value, 'second')
  await tick()
  assert.equal(state.qrStatus.value, 'authorized')
  assert.equal(timers.size, 0)
})
