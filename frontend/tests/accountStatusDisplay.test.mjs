import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import test from 'node:test'
import ts from 'typescript'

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
  assert.equal(telegramStatusText({ ...row, telegramStatusSummary: 'Session 失效' }), '失效')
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

test('临时 Telegram 网络错误与账号失效分开展示', () => {
  assert.match(statusSource, /'连接失败'/)
  assert.match(statusSource, /'请求超时'/)
  assert.match(statusSource, /'刷新失败'/)
  assert.match(accountsSource, /isTransientTelegramStatus\(row\.telegramStatusSummary\)\) return '连接异常'/)
  assert.match(accountsSource, /isInconclusiveTelegramStatus\(row\.telegramStatusSummary\)\) return 'warning'/)
})

test('账号导入页复用同一状态分类', () => {
  assert.match(accountImportSource, /telegramStatusTagType\(row\)/)
  assert.match(accountImportSource, /isTransientTelegramStatus\(row\.telegramStatusSummary\)\) return '连接异常'/)
  assert.match(accountImportSource, /isInconclusiveTelegramStatus\(row\.telegramStatusSummary\)\) return 'warning'/)
})

test('不确定检测结果不会显示为账号失效', () => {
  assert.match(statusSource, /'创建频道探测失败'/)
  assert.match(statusSource, /'无法获取账号资料'/)
  assert.match(accountsSource, /isInconclusiveTelegramStatus\(row\.telegramStatusSummary\)\) return '检测异常'/)
  assert.match(accountImportSource, /isInconclusiveTelegramStatus\(row\.telegramStatusSummary\)\) return '检测异常'/)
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
  assert.match(settingsSource, /telegram\.officialApiEnabled/)
  assert.match(settingsSource, /profiles: telegram\.profiles/)
  assert.doesNotMatch(settingsSource, /改用内置官方 API/)
})
