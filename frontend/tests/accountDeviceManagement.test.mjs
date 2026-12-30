import assert from 'node:assert/strict'
import { readFile } from 'node:fs/promises'
import test from 'node:test'

const typesSource = await readFile(new URL('../src/api/types.ts', import.meta.url), 'utf8')
const panelSource = await readFile(new URL('../src/api/panel.ts', import.meta.url), 'utf8')
const accountsSource = await readFile(new URL('../src/views/Accounts.vue', import.meta.url), 'utf8')
const exportSource = await readFile(new URL('../../src/TelegramPanel.Web/Services/AccountExportService.cs', import.meta.url), 'utf8')
const deviceProfilesSource = await readFile(new URL('../src/views/TelegramDeviceProfiles.vue', import.meta.url), 'utf8')
const importSource = await readFile(new URL('../src/views/AccountImport.vue', import.meta.url), 'utf8')
const loginSource = await readFile(new URL('../src/views/AccountLogin.vue', import.meta.url), 'utf8')

test('在线设备授权 hash 使用字符串避免 64 位精度丢失', () => {
  assert.match(typesSource, /export interface TelegramAuthorization \{[\s\S]*hash: string/)
  assert.match(panelSource, /kickDevice: \(id: number, hash: string\)/)
  assert.match(panelSource, /encodeURIComponent\(hash\).*\/kick/)
})

test('踢出设备失败时显示失败结果，成功后立即移除并刷新设备列表', () => {
  assert.match(accountsSource, /const result = await panelApi\.kickDevice\(listDialog\.accountId, device\.hash\)/)
  assert.match(accountsSource, /if \(!result\.success\) \{[\s\S]*踢出设备失败/)
  assert.match(accountsSource, /listDialog\.devices = listDialog\.devices\.filter\(\(item\) => !removedHashes\.has\(item\.hash\)\)/)
  assert.match(accountsSource, /await refreshDevicesAfterKick\(removedHashes\)/)
})

test('账号详情只读展示五项实际设备参数，编辑备注不提交画像', () => {
  for (const field of ['deviceModel', 'systemVersion', 'appVersion', 'systemLangCode', 'langCode']) {
    assert.ok(accountsSource.includes('details.account.deviceProfile.' + field))
  }
  assert.doesNotMatch(accountsSource, /deviceProfileKey:|v-model="details\.form\.deviceProfile/)
})

test('设备指纹页只读展示后端匹配的 API，缺失时可跳转设置', () => {
  assert.match(deviceProfilesSource, /<template #header>设备指纹目录<\/template>/)
  assert.match(deviceProfilesSource, /保存默认画像/)
  for (const source of [deviceProfilesSource, importSource, loginSource]) {
    assert.match(source, /label="跟随 API 申请平台" value="auto"/)
    assert.ok(source.includes("data.defaultKey || 'auto'"))
  }
  assert.match(deviceProfilesSource, /<el-option label="随机设备指纹" value="random" \/>[\s\S]*v-for="profile in deviceProfiles"/)
  assert.match(importSource, /<el-option label="随机设备指纹" value="random" \/>[\s\S]*v-for="profile in deviceProfiles"/)
  assert.match(loginSource, /<el-option label="随机设备指纹" value="random" \/>[\s\S]*v-for="profile in deviceProfiles"/)
  assert.doesNotMatch(accountsSource, /<el-option label="随机设备指纹"/)
  assert.match(deviceProfilesSource, /const requestedDefaultKey = defaultDeviceProfileKey\.value[\s\S]*defaultDeviceProfileKey: requestedDefaultKey[\s\S]*defaultDeviceProfileKey\.value = requestedDefaultKey/)
  assert.doesNotMatch(deviceProfilesSource, /Telegram API 状态/)
  assert.match(deviceProfilesSource, /当前匹配的可用 API/)
  assert.match(deviceProfilesSource, /in row\.matchingApis/)
  assert.match(deviceProfilesSource, /暂无匹配 API/)
  assert.ok(deviceProfilesSource.includes("$router.push('/telegram-api')"))
  assert.doesNotMatch(deviceProfilesSource, /v-model="[^"]*api/i)
  assert.doesNotMatch(deviceProfilesSource, /effectiveApiSource/)
})

test('独立导出和压缩包沿用账号绑定的设备参数', () => {
  assert.match(exportSource, /device_profile = TelegramDeviceBinding\.ForAccount\(account,/)
  assert.match(exportSource, /var fingerprint = .*TelegramDeviceBinding\.ForAccount\(account,/)
  assert.match(exportSource, /"app_version" or "device_model" or "system_version" or "system_lang_code" or "lang_code" => fingerprint\.GetConfigValue/)
  assert.doesNotMatch(exportSource, /ForCurrentAuthorization\(|ForStableKey\(/)
})
