import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import test from 'node:test'
import ts from 'typescript'
import { ref } from 'vue'

const proxiesSource = await readFile(new URL('../src/views/Proxies.vue', import.meta.url), 'utf8')
const panelApiSource = await readFile(new URL('../src/api/panel.ts', import.meta.url), 'utf8')
const typesSource = await readFile(new URL('../src/api/types.ts', import.meta.url), 'utf8')

test('代理列表支持对勾选项执行批量删除', () => {
  assert.match(proxiesSource, />\s*批量删除/)
  assert.match(proxiesSource, /selectedProxies\.value\.map\(\(proxy\) => proxy\.id\)/)
  assert.match(proxiesSource, /await deleteProxyItem\(current\)/)
  assert.match(panelApiSource, /deleteWgcfProfile:/)
  assert.match(panelApiSource, /\/proxies\/batch\/delete/)
})

test('批量操作菜单包含检测、分类和二次确认删除', () => {
  const menu = proxiesSource.match(/<el-dropdown [^>]*:disabled="batchDisabled"[^]*?<\/el-dropdown>/)?.[0]
  assert.ok(menu)
  assert.match(menu, /批量操作[^]*@click="testSelectedProxies">批量检测[^]*设置分类[^]*@click="removeSelectedProxies">批量删除/)
  assert.ok(panelApiSource.includes("post<ProxyBatchResult>('/proxies/batch/test'"))
})

test('旧 WARP 行保留删除入口，但继续隐藏旧运行维护操作', () => {
  assert.match(proxiesSource, /v-else-if="row\.kind === 'warp'"[\s\S]*删除旧出口/)
  assert.match(proxiesSource, /旧出口待迁移/)
})

test('批量删除展示逐项失败且保留被占用代理', () => {
  assert.match(typesSource, /interface ProxyBatchResult/)
  assert.match(proxiesSource, /deleteFailures\.value\.push/)
  assert.match(proxiesSource, /v-for="failure in deleteFailures"/)
  assert.match(proxiesSource, /占用中的项目会保留/)
})

function controller(api = {}) {
  const methods = ['proxyUsageCount', 'proxyIsUsed', 'proxyDeleteReason', 'deleteErrorMessage', 'deleteProxyItem', 'isSelectableProxy', 'removeSelectedProxies', 'removeProxy', 'testSkipReason', 'testSelectedProxies']
  const script = methods.map((name) => proxiesSource.match(new RegExp(`(?:async )?function ${name}\\([^]*?\\n\\}`))[0]).join('\n')
  const compiled = ts.transpileModule(script, { compilerOptions: { target: ts.ScriptTarget.ES2020 } }).outputText
  const calls = []
  const dependencies = { deletingProfiles: new Set(), deletingIds: new Set(), wgcfUnavailable: () => false,
    selectedProxies: ref([]), proxyRows: ref([]), batchDeleting: ref(false), deleteFailures: ref([]),
    batchDisabled: ref(false), batchTesting: ref(false), testFailures: ref([]), testingIds: new Set(), wgcfError: ref(''),
    testedCount: ref(0), testTotal: ref(0),
    extractApiErrorMessage: (data) => data?.message || '',
    ElMessageBox: { confirm: async () => {} }, ElMessage: { warning: () => {}, success: () => {}, error: () => {} },
    panelApi: { deleteWgcfProfile: async (id) => { calls.push(['wgcf', id]); return { success: true } },
      deleteProxy: async (id) => { calls.push(['ordinary', id]); return { success: true } }, ...api },
    loadProxies: async () => {}, loadProxyCategories: async () => {}, wgcfWarpPanel: ref(null), proxyTableRef: ref(null) }
  const state = new Function(...Object.keys(dependencies), `${compiled};return {${methods.join(',')}}`)(...Object.values(dependencies))
  return { ...state, ...dependencies, calls }
}
const ordinary = { id: 3, rowKey: 'proxy:3', name: '普通代理', kind: 'manual' }
const managed = { id: 4, rowKey: 'wgcf:p4', name: '轻量出口', kind: 'wireguard_warp', managedWgcfProfile: 'p4', wgcfProfile: { phase: 'ready', desired: true } }

test('混选按最新状态检测普通和轻量出口，跳过停用、未落库和已移除的行，保留选择', async () => {
  const targets = []
  const state = controller({ batchTestProxies: async ids => {
    targets.push(...ids)
    return { items: [{ proxyId: 3, success: true }, { proxyId: 4, success: false, error: '出口不通' }] }
  } })
  const stopped = { ...ordinary, rowKey: 'proxy:5', id: 5, name: '已停止', isEnabled: false }
  const pending = { ...managed, rowKey: 'wgcf:new', id: 0, name: '创建中' }
  state.proxyRows.value = [{ ...ordinary, isEnabled: true },
    { ...managed, isEnabled: true, wgcfProfile: { ...managed.wgcfProfile, runtime: 'listening' } }, stopped, pending]
  state.selectedProxies.value = [ordinary, managed, { ...stopped, isEnabled: true }, pending, { ...ordinary, rowKey: 'proxy:6' }]
  await state.testSelectedProxies()
  assert.deepEqual(targets, [3, 4])
  assert.equal(state.testFailures.value.length, 4)
  assert.deepEqual(new Set(state.testFailures.value), new Set([
    '已停止：跳过，已停用', '创建中：跳过，出口尚未创建完成', '普通代理：跳过，代理已移除', '轻量出口：出口不通',
  ]))
  assert.equal(state.selectedProxies.value.length, 5)
  assert.equal(state.testingIds.size, 0)
  assert.equal(state.batchTesting.value, false)
  assert.deepEqual(state.calls, [])
})

test('批量检测首批超时后继续后续项并释放忙碌状态', async () => {
  const batches = []
  const state = controller({ batchTestProxies: async ids => {
    batches.push(ids)
    if (batches.length === 1) throw new Error('请求超时')
    return { items: [{ proxyId: 5, success: true }] }
  } })
  state.proxyRows.value = [1, 2, 3, 4, 5].map(id => ({ ...ordinary, id, rowKey: String(id), isEnabled: true }))
  state.selectedProxies.value = state.proxyRows.value
  await state.testSelectedProxies()
  assert.deepEqual(batches, [[1, 2, 3, 4], [5]])
  assert.equal(state.testedCount.value, 5)
  assert.equal(state.testFailures.value.length, 4)
  assert.equal(state.testingIds.size, 0)
  assert.equal(state.batchTesting.value, false)
})

test('批量检测每批发送前复核行状态，等待期间已停用的行跳过，新增勾选留到下次', async () => {
  const batches = []
  const state = controller({ batchTestProxies: async ids => {
    batches.push(ids)
    state.proxyRows.value = state.proxyRows.value.map(row => row.id === 5 ? { ...row, isEnabled: false } : row)
    state.selectedProxies.value.push({ ...ordinary, id: 6, rowKey: '6' })
    return { items: ids.map(proxyId => ({ proxyId, success: true })) }
  } })
  state.proxyRows.value = [1, 2, 3, 4, 5, 6].map(id => ({ ...ordinary, id, rowKey: String(id), isEnabled: true }))
  state.selectedProxies.value = state.proxyRows.value.slice(0, 5)
  await state.testSelectedProxies()
  assert.deepEqual(batches, [[1, 2, 3, 4]])
  assert.equal(state.testedCount.value, 5)
  assert.equal(state.testFailures.value.length, 1)
  assert.match(state.testFailures.value[0], /已停用/)
})

test('删除按真实身份路由，未落库失败档案可删除且不先停止', async () => {
  const state = controller()
  await state.deleteProxyItem(ordinary)
  await state.deleteProxyItem(managed)
  await state.deleteProxyItem({ ...managed, id: 0, managedWgcfProfile: 'failed', wgcfProfile: { phase: 'failed' } })
  assert.deepEqual(state.calls, [['ordinary', 3], ['wgcf', 'p4'], ['wgcf', 'failed']])
  assert.equal(state.deletingProfiles.size, 0)
})

test('全局代理即使零用户以及绑定中或创建中的出口禁止删除', async () => {
  const state = controller()
  for (const proxy of [{ ...managed, isGlobal: true }, { ...managed, usageCount: 2 }, { ...managed, accountCount: 1 }, { ...managed, wgcfProfile: { phase: 'creating' } }]) {
    await assert.rejects(state.deleteProxyItem(proxy))
  }
  assert.deepEqual(state.calls, [])
})

test('混合批量删除逐项继续，所有失败有名称和原因且当前状态覆盖旧选择', async () => {
  const state = controller({ deleteProxy: async () => { throw new Error('请求超时') } })
  const stale = { ...managed, rowKey: 'wgcf:occupied', managedWgcfProfile: 'occupied', name: '已占用' }
  state.selectedProxies.value = [ordinary, managed, stale]
  state.proxyRows.value = [ordinary, managed, { ...stale, isGlobal: true }]
  await state.removeSelectedProxies()
  assert.deepEqual(state.calls, [['wgcf', 'p4']])
  assert.equal(state.deleteFailures.value.length, 2)
  assert.match(state.deleteFailures.value[0], /普通代理.*请求超时/)
  assert.match(state.deleteFailures.value[1], /已占用.*全局/)
  assert.equal(state.batchDeleting.value, false)
})

test('后端占用原因进入批删失败记录，单删后清除保留选择', async () => {
  const state = controller({ deleteWgcfProfile: async () => { throw Object.assign(new Error('HTTP 409'), { response: { data: { message: '首次连接仍在占用出口' } } }) } })
  state.selectedProxies.value = [managed]
  state.proxyRows.value = [managed]
  await state.removeSelectedProxies()
  assert.match(state.deleteFailures.value[0], /首次连接仍在占用/)
  let cleared = false
  state.proxyTableRef.value = { clearSelection: () => { cleared = true } }
  state.selectedProxies.value = [ordinary]
  await state.removeProxy(ordinary)
  assert.equal(cleared, true)
  assert.deepEqual(state.selectedProxies.value, [])
})
