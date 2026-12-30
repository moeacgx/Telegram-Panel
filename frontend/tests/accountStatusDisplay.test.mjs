import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import test from 'node:test'
import ts from 'typescript'
import { h, ref } from 'vue'

const statusSource = await readFile(new URL('../src/utils/telegramStatus.ts', import.meta.url), 'utf8')
const accountsSource = await readFile(new URL('../src/views/Accounts.vue', import.meta.url), 'utf8')
const accountImportSource = await readFile(new URL('../src/views/AccountImport.vue', import.meta.url), 'utf8')
const accountLoginSource = await readFile(new URL('../src/views/AccountLogin.vue', import.meta.url), 'utf8')
const settingsSource = await readFile(new URL('../src/views/Settings.vue', import.meta.url), 'utf8')

const statusMethods = accountsSource.slice(accountsSource.indexOf('function buildStatusTitle('), accountsSource.indexOf('function proxyKindLabel('))
const statusCode = ts.transpileModule(statusSource + statusMethods, {
  compilerOptions: { target: ts.ScriptTarget.ES2020, module: ts.ModuleKind.CommonJS },
}).outputText
const { telegramStatusText, telegramStatusTagType, buildStatusTitle } = new Function(
  'exports', 'isStatusRefreshing', 'formatTime',
  statusCode + '\nreturn { telegramStatusText, telegramStatusTagType, buildStatusTitle }',
)({}, id => id === 99, value => value)

test('代理失败优先于过时的正常、未检测或连接异常，提示给出当前代理编号与检测时间', () => {
  const proxy = { id: 12, isEnabled: true, protocol: 'socks5', testStatus: 'fail', lastTestedAtUtc: '17:23:30' }
  for (const summary of ['正常', null, '连接失败', '无法连接 Telegram', '请求超时']) {
    const row = { isActive: true, proxy, telegramStatusOk: summary === '正常', telegramStatusSummary: summary }
    assert.equal(telegramStatusText(row), '代理失效')
    assert.equal(telegramStatusTagType(row), 'danger')
    assert.match(buildStatusTitle(row), /代理 #12.*检测失败.*17:23:30/)
  }
  const global = { isActive: true, useGlobalProxy: true, globalProxyStatus: proxy }
  assert.equal(telegramStatusText(global), '代理失效')
  assert.match(buildStatusTitle(global), /全局代理 #12/)
  assert.equal(telegramStatusText({ ...global, useGlobalProxy: false }), '未检测')
})

test('换绑和恢复后移除旧故障，保留停用、刷新、会话失效与限流状态', () => {
  const proxy = { id: 9, isEnabled: true, protocol: 'socks5', testStatus: 'fail' }
  const row = { isActive: true, proxy, telegramStatusOk: false, telegramStatusSummary: '连接失败' }
  assert.equal(telegramStatusText({ ...row, id: 99 }), '刷新中…')
  assert.equal(telegramStatusText({ ...row, isActive: false }), '停用')
  assert.equal(telegramStatusText({ ...row, telegramStatusSummary: 'Session 失效' }), '会话异常')
  assert.equal(telegramStatusText({ ...row, telegramStatusSummary: '触发限流（FLOOD_WAIT）' }), '检测异常')
  assert.equal(telegramStatusText({ ...row, proxy: null }), '连接异常')
  assert.equal(telegramStatusText({ ...row, proxy: { ...proxy, protocol: 'mtproto' } }), '连接异常')
  assert.equal(telegramStatusText({ ...row, proxy: { ...proxy, testStatus: 'unknown' } }), '连接异常')
  row.proxy = { ...proxy, id: 16, testStatus: 'ok' }
  assert.equal(telegramStatusText(row), '连接异常')
  row.telegramStatusSummary = '正常'
  row.telegramStatusOk = true
  assert.equal(telegramStatusText(row), '正常')
  row.proxy.isEnabled = false
  assert.equal(telegramStatusText(row), '代理失效')
  assert.match(buildStatusTitle(row), /代理 #16 已停用/)
  row.proxy.isEnabled = true
  assert.equal(telegramStatusTagType(row), 'success')
})

test('临时故障、会话问题和可恢复的受限状态不显示为废号', () => {
  for (const [summary, expected] of [
    ['连接失败，可能是 Session 失效', '连接异常'], ['请求超时', '连接异常'], ['刷新失败', '连接异常'],
    ['创建频道探测失败', '检测异常'], ['无法获取账号资料', '检测异常'], ['已取消', '检测异常'],
    ['未恢复登录', '会话异常'], ['Session 失效（AUTH_KEY_UNREGISTERED）', '会话异常'],
    ['需要两步验证密码（SESSION_PASSWORD_NEEDED）', '需两步验证'], ['账号被冻结（创建频道接口受限）', '接口冻结'],
    ['账号被封禁/停用', '待复查'], ['未知错误', '待复查'], ['账号受限（Restricted）', '账号受限'],
  ]) {
    const row = { isActive: true, telegramStatusOk: summary.startsWith('账号受限'), telegramStatusSummary: summary }
    assert.equal(telegramStatusText(row), expected, summary)
    assert.equal(telegramStatusTagType(row), 'warning', summary)
  }
})

test('账号导入页复用同一状态分类', () => {
  for (const source of [accountImportSource, accountsSource]) {
    assert.match(source, /telegramStatusDisplay\(row\)\.text/)
    assert.match(source, /telegramStatusDisplay\(row\)\.type/)
  }
})

test('封禁和注销只展示有检测时间的明确结论', () => {
  for (const [summary, expected] of [['账号被封禁（Telegram 已确认）', '已封禁'], ['账号已注销（Telegram 已确认）', '已注销']]) {
    const row = { isActive: true, telegramStatusOk: false, telegramStatusSummary: summary, telegramStatusCheckedAtUtc: '2026-12-29' }
    assert.equal(telegramStatusText(row), expected)
    assert.equal(telegramStatusTagType(row), 'danger')
    assert.equal(telegramStatusText({ ...row, telegramStatusCheckedAtUtc: null }), '待复查')
    assert.equal(telegramStatusText({ ...row, lastLoginAt: '2026-12-30' }), '待复查')
    assert.equal(telegramStatusText({ ...row, telegramStatusOk: true }), '待复查')
  }
})

function cleanupDialog(confirm) {
  const requests = []
  const source = accountsSource.slice(accountsSource.indexOf('async function cleanupWaste('), accountsSource.indexOf('function openChatDialog('))
  const code = ts.transpileModule(source, { compilerOptions: { target: ts.ScriptTarget.ES2020 } }).outputText
  const dependencies = {
    h, ref, ElCheckbox: {}, ElMessageBox: { confirm },
    panelApi: { async cleanupWasteAccounts(payload) { requests.push(payload); return { deleted: 0, skipped: 1, failed: 0, items: [] } } },
    ensureSelected: () => true, ensureAccountsIdle: () => true, filters: { categoryId: 2, search: 'demo' },
    selectedIds: ref([7]), rows: ref([{ id: 7 }]), statusRefreshCount: ref(0), batchRunning: ref(false),
    resultDialog: {}, load: async () => {},
  }
  const cleanup = new Function(...Object.keys(dependencies), code + '\nreturn cleanupWaste')(...Object.values(dependencies))
  return { cleanup, requests, selected: dependencies.selectedIds }
}

test('清理弹窗取消或关闭时三个范围都不提交，废号页禁用直接删除', async () => {
  for (const action of ['cancel', 'close']) {
    const { cleanup, requests } = cleanupDialog(async () => { throw action })
    for (const scope of ['selected', 'filtered', 'all']) await cleanup(scope)
    assert.deepEqual(requests, [])
  }
  assert.equal(accountsSource.match(/command="delete"[^>]*:disabled="filters.onlyWaste/g)?.length, 2)
})

test('普通复查明确确认后才提交初始选择，全量深度探测二次取消也会退出', async () => {
  const state = cleanupDialog(async (message, title, options) => {
    assert.equal(options.confirmButtonText, '复查并清理')
    assert.equal(options.cancelButtonText, '取消')
    assert.equal(message().children[2].props.modelValue, false)
    state.selected.value = [99]
  })
  await state.cleanup('selected')
  assert.deepEqual(state.requests, [{ scope: 'selected', accountIds: [7], categoryId: 2, search: 'demo', probeCreateChannel: false }])

  const deep = cleanupDialog(async message => {
    if (typeof message === 'string') throw 'cancel'
    message().children[2].props['onUpdate:modelValue'](true)
  })
  await deep.cleanup('all')
  assert.deepEqual(deep.requests, [])
})

test('导入页只展示已导入账号并引导去账号列表操作', () => {
  assert.match(accountImportSource, /已导入账号（仅展示）/)
  assert.match(accountImportSource, /去账号列表操作/)
  assert.match(accountImportSource, /导入页不再提供批量操作/)
  assert.doesNotMatch(accountImportSource, /<BatchChatMembershipDialog/)
  assert.doesNotMatch(accountImportSource, /batchRefreshStatus/)
  assert.doesNotMatch(accountImportSource, /batchKickDevices/)
  assert.doesNotMatch(accountImportSource, /handleBatchCommand/)
})

test('导入和登录页使用服务端有效 API 状态', () => {
  for (const source of [accountImportSource, accountLoginSource]) {
    assert.match(source, /const data = await panelApi\.deviceProfiles\(\)/)
    assert.match(source, /effectiveApiId\.value = data\.effectiveApiId === '0' \? '' : data\.effectiveApiId/)
    assert.match(source, /telegramApiConfigured\.value = data\.hasUsableApi/)
    assert.doesNotMatch(source, /panelApi\.settings\(\)/)
  }
})

test('系统设置内管理 Telegram API 池和内置官方 API', () => {
  assert.match(settingsSource, /内置官方 API 固定在最顶上/)
  assert.match(settingsSource, /v-for="\(profile, index\) in apiCards"/)
  assert.match(settingsSource, /:aria-expanded="expandedApis.has\(profile\)" @click="toggleApi\(profile\)"/)
  assert.match(settingsSource, /<el-switch v-model="profile.enabled" [^>]*@click\.stop/)
  assert.match(settingsSource, /model-value="已内置" readonly/)
  assert.match(settingsSource, /@click="expandedApis.delete\(profile\)">收起/)
  assert.match(settingsSource, /@click="expandedApis.clear\(\)">全部闭合/)
  assert.match(settingsSource, /@click="expandAllApis">全部展开/)
  assert.match(settingsSource, /profiles: telegram\.profiles/)
  assert.doesNotMatch(settingsSource, /改用内置官方 API/)
})
