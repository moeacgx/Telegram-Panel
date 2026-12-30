import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import test from 'node:test'
import ts from 'typescript'

const accounts = await readFile(new URL('../src/views/Accounts.vue', import.meta.url), 'utf8')
const panel = await readFile(new URL('../src/api/panel.ts', import.meta.url), 'utf8')
const dialog = accounts.slice(accounts.indexOf('const phoneDialog ='), accounts.indexOf('async function openEmailDialog'))
const methods = panel.slice(panel.indexOf('  sendChangePhoneCode:'), panel.indexOf('  batchChangeRecoveryEmail:'))
const script = ts.transpileModule('const panelApi = {' + methods + '}\n' + dialog, {
  compilerOptions: { target: ts.ScriptTarget.ES2020 },
}).outputText
const createDialog = new Function('api', 'reactive', 'window', 'Date', 'ElMessage', 'load', 'onBeforeUnmount',
  script + '\nreturn { phoneDialog, openPhoneDialog, submitPhoneChange, sendPhoneCode, cancelPhoneCode, closePhoneDialog }')

const path = '/accounts/17/change-phone/'
const sent = { success: true, displayPhone: '+86 13800138000', codeDeliverySummary: '短信', nextCodeDeliverySummary: '语音电话', timeoutSeconds: 30 }
const changed = { success: true, changed: true, displayPhone: sent.displayPhone }

function setup(...responses) {
  const calls = []
  const api = {
    async post(url, body) {
      calls.push([url, body])
      const data = responses.shift()
      if (data instanceof Error) throw data
      return { data }
    },
  }
  let tick, unmount, now = 0
  const timer = {
    setInterval(fn) { tick = fn; return 1 },
    clearInterval() { tick = undefined },
  }
  const messages = { success() {}, warning() {} }
  const handlers = createDialog(api, value => value, timer, { now: () => now }, messages,
    () => calls.push('刷新列表'), fn => { unmount = fn })
  handlers.openPhoneDialog({ id: 17, displayNumber: 2, displayPhone: '+1 2025550101' })
  handlers.phoneDialog.phone = ' +86 13800138000 '
  return { ...handlers, calls, unmount, advance(seconds) { now += seconds * 1000; tick?.() } }
}

test('单行账号安全菜单入口、两步表单、收码提示和关闭清理', () => {
  const group = accounts.slice(accounts.indexOf('>账号安全</li>'), accounts.indexOf('>账号管理</li>'))
  assert.match(group, /command="change-phone".*:disabled="isStatusRefreshing\(row.id\)">更换手机号/)
  assert.match(accounts, /case 'change-phone':\s+openPhoneDialog\(row\)/)
  assert.match(accounts, /:before-close="closePhoneDialog"/)
  assert.match(accounts, /accountLabel\(phoneDialog.row\)/)
  assert.match(accounts, /phoneDialog.pending.displayPhone[\s\S]*codeDeliverySummary[\s\S]*nextCodeDeliverySummary/)
  assert.match(accounts, /phoneDialog.pending \? '确认更换' : '发送验证码'/)
  assert.match(accounts, /@click="cancelPhoneCode\(\)">返回修改手机号/)
})

test('发送和重发使用账号内部 ID，倒计时结束后才重发，换号成功自动刷新', async () => {
  const page = setup(sent, { ...sent, codeDeliverySummary: '语音电话', timeoutSeconds: 10 }, changed)
  const state = page.phoneDialog
  await page.submitPhoneChange()
  assert.equal(state.seconds, 30)
  assert.equal(state.pending.codeDeliverySummary, '短信')
  state.code = '旧码'
  page.advance(29)
  await page.sendPhoneCode(true)
  assert.equal(page.calls.length, 1)
  page.advance(1)
  await page.sendPhoneCode(true)
  assert.equal(state.seconds, 10)
  assert.equal(state.pending.codeDeliverySummary, '语音电话')
  assert.equal(state.code, '')
  state.code = ' 01234 '
  await page.submitPhoneChange()
  assert.equal(state.visible, false)
  assert.equal(state.pending, null)
  assert.equal(state.code, '')
  page.unmount()
  assert.deepEqual(page.calls, [
    [path + 'send-code', { phone: sent.displayPhone }], [path + 'resend', {}],
    [path + 'confirm', { code: '01234' }], '刷新列表',
  ])
})

test('验证码错误保留第二步，返回修改、关闭弹窗和离开列表都清理验证', async () => {
  const page = setup(sent, new Error('验证码错误'), {}, sent, {}, sent, {})
  await page.submitPhoneChange()
  page.phoneDialog.code = '00000'
  await assert.rejects(page.submitPhoneChange(), /验证码错误/)
  assert.equal(page.phoneDialog.pending, sent)
  await page.cancelPhoneCode()
  assert.equal(page.phoneDialog.visible, true)
  assert.equal(page.phoneDialog.pending, null)
  await page.submitPhoneChange()
  await page.closePhoneDialog()
  assert.equal(page.phoneDialog.visible, false)
  page.openPhoneDialog({ id: 18 })
  page.phoneDialog.phone = '+12025550103'
  await page.submitPhoneChange()
  page.unmount()
  assert.deepEqual(page.calls.filter(([url]) => url.endsWith('/cancel')), [
    [path + 'cancel', {}], [path + 'cancel', {}], ['/accounts/18/change-phone/cancel', {}],
  ])
})

test('免验证码确认完成后直接关闭，不再请求验证码或取消', async () => {
  const page = setup(changed)
  await page.submitPhoneChange()
  assert.equal(page.phoneDialog.visible, false)
  assert.deepEqual(page.calls, [[path + 'send-code', { phone: sent.displayPhone }], '刷新列表'])
})
