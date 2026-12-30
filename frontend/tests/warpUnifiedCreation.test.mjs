import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import test from 'node:test'
import ts from 'typescript'
import { computed, reactive, ref, shallowRef } from 'vue'

const login = await readFile(new URL('../src/views/AccountLogin.vue', import.meta.url), 'utf8')
const imports = await readFile(new URL('../src/views/AccountImport.vue', import.meta.url), 'utf8')
const accounts = await readFile(new URL('../src/views/Accounts.vue', import.meta.url), 'utf8')
const pool = await readFile(new URL('../src/utils/useFirstConnectionProxies.ts', import.meta.url), 'utf8')
const warpRequest = await readFile(new URL('../src/utils/useWarpRequest.ts', import.meta.url), 'utf8')
const requestId = 'f1d6ca5d-e611-4d83-996e-d144059a2b8a'

function body(source, name) {
  const match = source.match(new RegExp(`(?:async )?function ${name}\\([^]*?\\n\\}`))
  assert.ok(match, `未找到 ${name}`)
  return match[0]
}

function execute(source, names, bindings) {
  const js = ts.transpileModule(source, { compilerOptions: { target: ts.ScriptTarget.ES2020 } }).outputText
  return new Function(...Object.keys(bindings), `${js}\nreturn { ${names.join(', ')} };`)(...Object.values(bindings))
}

function requestController(onBeforeUnmount = () => {}) {
  const hooks = execute(body(warpRequest, 'useWarpRequest'), ['useWarpRequest'], { shallowRef, computed, onBeforeUnmount })
  return hooks.useWarpRequest()
}

test('等待一对一出口时保持单个请求，主动取消和离开页面都中止服务端等待', async () => {
  let dispose
  const controller = requestController(callback => { dispose = callback })
  for (const cancel of [controller.cancelWarpRequest, dispose]) {
    let calls = 0
    const pending = controller.runWarpRequest('warp_per_account', signal => new Promise((resolve, reject) => {
      calls++
      signal.addEventListener('abort', () => reject(new Error('已取消')))
    }))
    assert.equal(controller.waitingForWarp.value, true)
    cancel()
    assert.equal(await pending, undefined)
    assert.equal(controller.waitingForWarp.value, false)
    assert.equal(calls, 1)
  }
  const api = await readFile(new URL('../src/api/panel.ts', import.meta.url), 'utf8')
  const { firstConnectionOptions } = execute(body(api, 'firstConnectionOptions'), ['firstConnectionOptions'], {})
  const created = await controller.runWarpRequest('warp_per_account', async signal => firstConnectionOptions(signal))
  assert.equal(created.timeout, 0)
  assert.equal(created.signal.aborted, false)
  const pooled = await controller.runWarpRequest('warp_pool', async signal => firstConnectionOptions(signal))
  assert.equal(pooled.timeout, 900_000)
  assert.equal(pooled.signal, undefined)
})

test('手机号和扫码登录选择一对一后直接提交，环境不可用时禁用，重试复用 UUID', () => {
  assert.doesNotMatch(login, /Cloudflare WARP 条款|cloudflare\.com\/application\/terms|v-model="acceptWarpTerms"/)
  const values = {
    proxyStrategy: ref('warp_per_account'), proxyId: ref(null), availableWarpPoolCount: ref(0),
    warpStatus: ref({ available: false }), warpRequestId: ref(''),
    createRequestId: () => requestId, computed, ElMessage: { warning() {} },
  }
  const selection = login.match(/const proxySelectionInvalid = computed\([^]*?\n\)/)[0]
  const state = execute(`${selection}\n${body(login, 'ensureProxySelected')}\n${body(login, 'selectedProxyPayload')}`,
    ['ensureProxySelected', 'selectedProxyPayload'], values)
  assert.equal(state.ensureProxySelected(), false)
  values.warpStatus.value.available = true
  assert.equal(state.ensureProxySelected(), true)
  assert.deepEqual(state.selectedProxyPayload(), {
    proxyStrategy: 'warp_per_account', proxyId: null, acceptWarpTerms: true, warpRequestId: requestId,
  })
  assert.equal(state.selectedProxyPayload().warpRequestId, requestId)
  values.proxyStrategy.value = 'direct'
  assert.equal(state.selectedProxyPayload().acceptWarpTerms, false)
  assert.equal(state.selectedProxyPayload().warpRequestId, null)
  for (const name of ['next', 'startQrLogin']) assert.match(body(login, name), /\.\.\.selectedProxyPayload\(\)/)
})

test('三种导入载荷携带条款和稳定 UUID，未接受时拒绝提交', async () => {
  const values = {
    ...requestController(),
    proxyStrategy: ref('warp_per_account'), proxyId: ref(null), availableWarpPoolCount: ref(0),
    warpCreateAvailable: ref(true), acceptWarpTerms: ref(false), warpRequestId: ref(''), warpRequestKind: ref(''),
    isPerAccountProxyBatch: ref(false), perAccountProxyCount: ref(0), perAccountProxyLimitExceeded: ref(false),
    createRequestId: () => requestId, computed, ElMessage: { warning() {} }, warpStatus: ref({ available: true }),
    busy: ref(false), ensureTelegramApiConfigured: () => true, sessionString: ref('secret-session'),
    importCategoryId: ref(null), deviceProfileKey: ref('random'), stringAccountId: ref(null), importingString: ref(false),
    panelApi: { importAccountsStringSession: async (payload) => { received.push(payload); throw new Error('timeout') } },
  }
  const received = []
  const selection = imports.match(/const proxySelectionInvalid = computed\([^]*?\n\)/)[0]
  const source = `let importOperationToken = 0;\n${selection}\n${['ensureProxySelected', 'ensureWarpRequestId', 'appendProxyFields', 'appendZipProxyFields', 'importStringSession'].map((name) => body(imports, name)).join('\n')}`
  const state = execute(source, ['ensureProxySelected', 'appendProxyFields', 'appendZipProxyFields', 'importStringSession'], values)
  await state.importStringSession()
  assert.equal(received.length, 0)
  values.acceptWarpTerms.value = true
  const forms = [new FormData(), new FormData()]
  state.appendProxyFields(forms[0], 'warp_per_account', null)
  state.appendZipProxyFields(forms[1], 'warp_per_account', null, '')
  for (const form of forms) {
    assert.equal(form.get('acceptWarpTerms'), 'true')
    assert.equal(form.get('warpRequestId'), requestId)
  }
  await assert.rejects(state.importStringSession(), /timeout/)
  await assert.rejects(state.importStringSession(), /timeout/)
  assert.equal(received.length, 2)
  assert.equal(received[0].acceptWarpTerms, true)
  assert.equal(received[0].warpRequestId, requestId)
  assert.equal(received[1].warpRequestId, requestId)
  const direct = new FormData()
  state.appendProxyFields(direct, 'direct', null)
  assert.equal(direct.has('acceptWarpTerms'), false)
})

for (const accountIds of [[11], [11, 12]]) {
  test('取消 ' + accountIds.length + ' 个账号的一对一创建后回读实际绑定', async () => {
    const controller = requestController()
    const dialog = reactive({ visible: true, running: false, accountIds, strategy: 'warp_per_account',
      expectedProxyId: 0, acceptWarpTerms: true, warpRequestId: requestId })
    let reloads = 0
    const waitForCancel = (_id, _payload, signal) => new Promise((resolve, reject) => {
      signal.addEventListener('abort', () => reject(new Error('已取消')))
    })
    const state = execute('let accountProxyOperationToken = 0;\n' + body(accounts, 'saveAccountProxy'), ['saveAccountProxy'], {
      ...controller, proxyDialog: dialog, warpAvailable: ref(true),
      panelApi: { setAccountProxy: waitForCancel, batchSetAccountProxy: waitForCancel },
      load: async () => { reloads++ },
    })
    const operation = state.saveAccountProxy()
    controller.cancelWarpRequest()
    await operation
    assert.equal(dialog.visible, false)
    assert.equal(dialog.running, false)
    assert.equal(reloads, 1)
  })

  test(`${accountIds.length} 个账号创建轻量出口必须接受条款且重试保持 UUID`, async () => {
    const received = []
    const fail = async (...args) => { received.push(args); throw new Error('timeout') }
    const dialog = reactive({ running: false, accountIds, strategy: 'warp_per_account', proxyId: null,
      expectedProxyId: 0, expectedUseGlobalProxy: false, acceptWarpTerms: false, warpRequestId: requestId })
    const state = execute(`let accountProxyOperationToken = 0;\n${body(accounts, 'saveAccountProxy')}`, ['saveAccountProxy'], {
      ...requestController(), proxyDialog: dialog, warpAvailable: ref(true), warpStatus: ref({ available: true }), proxies: ref([]),
      panelApi: { setAccountProxy: fail, batchSetAccountProxy: fail }, ElMessage: { warning() {} },
    })
    await state.saveAccountProxy()
    assert.equal(received.length, 0)
    dialog.acceptWarpTerms = true
    await assert.rejects(state.saveAccountProxy(), /timeout/)
    await assert.rejects(state.saveAccountProxy(), /timeout/)
    assert.equal(received.length, 2)
    for (const [, payload] of received) {
      assert.equal(payload.acceptWarpTerms, true)
      assert.equal(payload.warpRequestId, requestId)
    }
    assert.equal(dialog.running, false)
  })
}

test('切换导入类型分配新 UUID，同类型失败重试保留原 UUID', () => {
  let count = 0
  const state = execute(body(imports, 'ensureWarpRequestId'), ['ensureWarpRequestId'], {
    warpRequestKind: ref(''), warpRequestId: ref(''), createRequestId: () => `uuid-${++count}`,
  })
  assert.equal(state.ensureWarpRequestId('zip'), 'uuid-1')
  assert.equal(state.ensureWarpRequestId('zip'), 'uuid-1')
  assert.equal(state.ensureWarpRequestId('session-files'), 'uuid-2')
  assert.equal(state.ensureWarpRequestId('string-session'), 'uuid-3')
})

test('多个账号可明确选择同一已占用轻量出口，无须新建或接受注册条款', async () => {
  const utility = await readFile(new URL('../src/utils/proxyRows.ts', import.meta.url), 'utf8')
  const js = ts.transpileModule(utility, { compilerOptions: { module: ts.ModuleKind.ESNext } }).outputText
  const { canShareProxy } = await import(`data:text/javascript;base64,${Buffer.from(js).toString('base64')}`)
  const calls = []
  const dialog = reactive({ running: false, accountIds: [11, 12], strategy: 'existing', proxyId: 7, acceptWarpTerms: false })
  const runtime = ref({ available: true, profiles: [{ profile: 'shared', proxyId: 7, shareEligible: true,
    phase: 'ready', desired: true, runtime: 'listening', testStatus: 'ok', egressIp: '1.2.3.4', accountCount: 3 }] })
  const state = execute(`let accountProxyOperationToken = 0;\n${body(accounts, 'saveAccountProxy')}`, ['saveAccountProxy'], {
    ...requestController(), proxyDialog: dialog, canShareProxy, warpStatus: runtime,
    proxies: ref([{ id: 7, managedWgcfProfile: 'shared', isEnabled: true, kind: 'wireguard_warp' }]),
    panelApi: { batchSetAccountProxy: async (...args) => { calls.push(args); return { success: 2, failed: 0, items: [] } } },
    ElMessage: { warning() {} }, showBatchResult() {}, load: async () => {}, loadProxies: async () => {},
  })
  await state.saveAccountProxy()
  assert.deepEqual(calls[0][0], [11, 12])
  assert.equal(calls[0][1].proxyId, 7)
  assert.equal(calls[0][1].acceptWarpTerms, false)
  runtime.value.profiles[0].shareEligible = false
  await state.saveAccountProxy()
  assert.equal(calls.length, 1)
})

test('创建可用性取轻量运行器，登录和导入允许显式共享出口', () => {
  for (const source of [pool, accounts]) {
    assert.match(source, /panelApi\.wgcfStatus\(/)
    assert.doesNotMatch(source, /panelApi\.warpStatus\(\)|warpStatus\.value\.dockerAvailable/)
  }
  for (const source of [login, imports]) assert.match(source, /useFirstConnectionProxies\(/)
  assert.match(pool, /filter\(\(proxy\) => canShareProxy\(proxy, warpStatus\.value\)\)/)
})
