<template>
  <div class="preferences" v-loading="loading">
    <div class="toolbar">
      <h1 v-if="route.query.embed !== '1'">系统设置</h1>
      <el-input
        :model-value="search"
        class="search"
        aria-label="搜索全部设置"
        placeholder="搜索设置，如在线、时区"
        :prefix-icon="Search"
        :disabled="busy"
        clearable
        @update:model-value="changeSearch"
      />
    </div>
    <nav aria-label="设置分类">
      <button
        v-for="group in groups"
        :key="group"
        type="button"
        :aria-pressed="!keyword && activeGroup === group"
        :disabled="busy"
        @click="changeGroup(group)"
      >{{ group }}</button>
    </nav>

    <el-result v-if="!loading && !settings" icon="error" title="设置加载失败">
      <template #extra><el-button @click="load">重新加载</el-button></template>
    </el-result>
    <section v-else-if="settings" class="setting-list" aria-label="设置项">
      <el-empty v-if="!visibleItems.length" description="没有找到匹配的设置">
        <el-button @click="changeSearch('')">清空搜索</el-button>
      </el-empty>
      <article v-for="item in visibleItems" :key="item.key" :class="{ expanded: opened === item.key }">
        <button
          type="button"
          class="setting-row"
          :aria-expanded="item.key === 'security' ? undefined : opened === item.key"
          :disabled="busy"
          @click="toggleItem(item)"
        >
          <span class="material-icons symbol" aria-hidden="true">{{ item.icon }}</span>
          <span class="description">
            <strong>{{ item.title }}</strong>
            <span class="muted">{{ keyword ? item.group + ' · ' : '' }}{{ item.description }}</span>
          </span>
          <span class="summary" :class="{ unavailable: item.warning }">
            <span v-if="item.enabled !== undefined" class="dot" :class="{ on: item.enabled }" />
            <span>{{ item.enabled === false ? '已关闭' : item.value }}</span>
          </span>
          <span class="material-icons arrow" aria-hidden="true">chevron_right</span>
        </button>
        <div v-if="opened === item.key" class="editor" :inert="busy || undefined" @submit.prevent>
          <template v-if="item.key === 'onlineMode'">
            <el-radio-group
              v-model="accountOnlineMode"
              aria-label="账号在线模式"
              class="online-mode"
            >
              <el-radio value="onDemand" border>
                <strong>按需（默认）</strong>
                <span class="muted">执行任务、同步数据或手动操作时连接。空闲时可复用已有连接，面板停止定期上报在线状态。</span>
              </el-radio>
              <el-radio value="resident" border>
                <strong>常驻在线</strong>
                <span class="muted">面板服务运行时保持连接并定期向 Telegram 上报在线，临时断线后自动重连。无需开启数据同步。</span>
              </el-radio>
            </el-radio-group>
            <details>
              <summary>哪些账号会受影响？</summary>
              <p>适用于已启用、登录有效且所在分类允许参与操作的账号。切回按需后，正在执行的任务会继续运行。在线状态的可见范围由 Telegram 隐私设置决定。</p>
            </details>
          </template>

          <template v-else-if="item.key === 'sync'">
            <el-form label-position="top">
              <el-switch v-model="sync.autoSyncEnabled" active-text="自动同步频道和群组" />
              <el-form-item v-if="sync.autoSyncEnabled" label="同步间隔（小时）" class="mt-3">
                <el-input-number v-model="sync.intervalHours" :min="1" :max="24" />
              </el-form-item>
            </el-form>
            <details>
              <summary>同步哪些数据？</summary>
              <p>将活跃账号可见的频道和群组写入本地数据库，供列表和批量任务使用。自动同步和立即同步的进度、失败明细都可以在任务中心查看。</p>
              <p>遇到连接异常时会轻量刷新账号状态，跳过创建频道探测与验证码收取。</p>
            </details>
          </template>

          <template v-else-if="item.key === 'botAutoSync'">
            <el-form label-position="top">
              <el-switch v-model="botAutoSync.enabled" active-text="自动同步 Bot 频道" />
              <el-form-item v-if="botAutoSync.enabled" label="轮询间隔（秒）" class="mt-3">
                <el-input-number v-model="botAutoSync.intervalSeconds" :min="2" :max="60" />
                <div class="muted mt-2">建议 2-10 秒；过低可能更容易触发 Telegram 限流。</div>
              </el-form-item>
            </el-form>
            <details>
              <summary>更新方式</summary>
              <p>后台轮询 Bot API（getUpdates），根据 my_chat_member 更新同步机器人的频道加入和撤权记录。</p>
            </details>
          </template>

          <el-form v-else-if="item.key === 'telegramStatus'" label-position="top">
            <el-switch v-model="telegramStatus.enabled" active-text="自动复查临时连接失败的账号" />
            <el-row v-if="telegramStatus.enabled" :gutter="12" class="mt-3">
              <el-col :xs="24" :sm="12">
                <el-form-item label="复查间隔（分钟）">
                  <el-input-number v-model="telegramStatus.intervalMinutes" :min="5" :max="1440" class="full" />
                </el-form-item>
              </el-col>
              <el-col :xs="24" :sm="12">
                <el-form-item label="每轮账号数">
                  <el-input-number v-model="telegramStatus.batchSize" :min="1" :max="50" class="full" />
                </el-form-item>
              </el-col>
              <el-col :xs="24" :sm="12">
                <el-form-item label="最小状态年龄（分钟）">
                  <el-input-number v-model="telegramStatus.minAgeMinutes" :min="1" :max="1440" class="full" />
                </el-form-item>
              </el-col>
              <el-col :xs="24" :sm="12">
                <el-form-item label="账号间延迟（毫秒）">
                  <el-input-number v-model="telegramStatus.delayMs" :min="0" :max="30000" :step="500" class="full" />
                </el-form-item>
              </el-col>
            </el-row>
          </el-form>

          <template v-else-if="item.key === 'telegram'">
            <el-alert v-if="fixedDefaultDevice" type="info" :closable="false" show-icon class="mb-3">
              <template #title>默认使用「{{ fixedDefaultDevice }}」，新账号只会分配匹配此设备的 API。</template>
              <el-link type="primary" @click="router.push('/device-profiles')">前往设备指纹，改为跟随 API 申请平台</el-link>
            </el-alert>
            <el-form label-position="top">
              <div class="api-overview">
                <strong>{{ allocation.count }} 个可分配</strong>
                <span v-for="share in allocation.shares" :key="share.label" class="muted">{{ share.label }} {{ share.percent }}%</span>
                <div class="api-expand-actions">
                  <el-button link type="primary" @click="expandAllApis">全部展开</el-button>
                  <el-button link type="primary" @click="expandedApis.clear()">全部闭合</el-button>
                </div>
              </div>
              <div
                v-for="(profile, index) in apiCards"
                :key="profile.key || index"
                class="api-profile-row"
                :class="{ 'built-in-api-profile': profile.key }"
              >
                <div class="api-profile-title">
                  <button type="button" class="api-toggle" :aria-expanded="expandedApis.has(profile)" @click="toggleApi(profile)">
                    <span class="material-icons" aria-hidden="true">{{ expandedApis.has(profile) ? 'expand_more' : 'chevron_right' }}</span>
                    <el-tag size="small" :type="profile.key ? 'primary' : 'info'">{{ profile.key ? '内置官方' : '自定义' }}</el-tag>
                    <strong :title="profile.name || ''">{{ profile.name || '未命名 API' }}</strong>
                    <span>ApiId {{ profile.apiId || '待填写' }}</span>
                    <el-tag size="small" effect="plain" :type="!profile.enabled ? 'info' : canAssignApi(profile.platform) ? 'success' : 'warning'">
                      {{ profile.enabled ? platformLabel(profile.platform) : '已停用' }}
                    </el-tag>
                    <span>权重 {{ profile.weight || 1 }}</span>
                  </button>
                  <el-switch v-model="profile.enabled" :aria-label="'启用 ' + (profile.name || '未命名 API')" @click.stop />
                </div>
                <div v-if="expandedApis.has(profile)" class="api-fields">
                  <el-row :gutter="12">
                    <el-col :xs="24" :sm="8">
                      <el-form-item label="名称">
                        <el-input v-model="profile.name" :readonly="!!profile.key" placeholder="备用 API" />
                      </el-form-item>
                    </el-col>
                    <el-col :xs="24" :sm="5">
                      <el-form-item label="ApiId">
                        <el-input v-model="profile.apiId" :readonly="!!profile.key" @input="profile.matchesOfficial = false"
                          @change="profile.platform = knownApiPlatform(profile.apiId) || 'unknown'" />
                      </el-form-item>
                    </el-col>
                    <el-col :xs="24" :sm="7">
                      <el-form-item label="ApiHash">
                        <el-input v-if="profile.key" model-value="已内置" readonly />
                        <el-input v-else v-model="profile.apiHash" type="password" show-password @input="profile.matchesOfficial = false" />
                      </el-form-item>
                    </el-col>
                    <el-col :xs="12" :sm="4">
                      <el-form-item label="权重">
                        <el-input-number v-model="profile.weight" :min="1" :max="1000" :precision="0" :controls="false" class="full" />
                      </el-form-item>
                    </el-col>
                    <el-col :xs="24" :sm="10">
                      <el-form-item label="申请平台">
                        <el-select v-model="profile.platform" class="full" :disabled="!!profile.key || !!knownApiPlatform(profile.apiId)">
                          <el-option v-for="choice in apiPlatforms" :key="choice.value" :label="choice.label" :value="choice.value" />
                        </el-select>
                      </el-form-item>
                    </el-col>
                    <el-col v-if="!profile.key" :xs="24" :sm="14">
                      <el-form-item label="备注">
                        <el-input v-model="profile.notes" placeholder="可选" />
                      </el-form-item>
                    </el-col>
                  </el-row>
                  <el-alert v-if="apiInputError(profile)" type="warning" :closable="false" show-icon :title="apiInputError(profile)" />
                  <el-alert v-else-if="profile.enabled && !canAssignApi(profile.platform)" type="warning" :closable="false" show-icon
                    :title="profile.platform === 'unknown' ? '请按申请 API 时选择的平台补选，补选前暂停分配新账号。' : '该平台暂时没有适配的设备模板，已跳过新账号分配。'" />
                  <div class="api-footer">
                    <el-button v-if="!profile.key" text type="danger" @click="removeApiProfile(profile)">删除此配置</el-button>
                    <el-button text @click="expandedApis.delete(profile)">收起</el-button>
                  </div>
                </div>
              </div>
              <el-button plain @click="addApiProfile">添加 API 配置</el-button>
            </el-form>
            <el-alert :type="settings?.telegram.hasUsableApi === false ? 'warning' : 'info'" :closable="false" show-icon class="mt-3 mb-3">
              <template #title>{{ settings?.telegram.hasUsableApi === false ? '已保存的 API 池暂无可分配项' : '已保存的首个可用 ApiId：' + effectiveApiId }}</template>
              <div v-if="settings?.telegram.hasUsableApi">当前来源：{{ effectiveApiSourceLabel }}</div>
            </el-alert>
            <details>
              <summary>轮询规则与旧版配置</summary>
              <p>占比按全部可分配 API 的权重计算。指定模板时只轮询匹配项。Windows、Linux 使用 Desktop，macOS 优先使用原生 API，缺少时回退到 Desktop。</p>
              <p>内置官方 API 固定在最顶上。已知 API 自动标注平台，已有账号沿用原 API 和设备。</p>
            </details>
          </template>

          <el-form v-else-if="item.key === 'batch'" class="field-grid" label-position="top">
            <el-form-item label="默认操作间隔（毫秒）">
              <el-input-number v-model="batch.defaultDelayMs" :min="1000" :max="60000" :step="500" />
              <div class="muted mt-2">建议 2000-5000ms；最高 60000ms，用于降低批量操作频率。</div>
            </el-form-item>
            <el-form-item label="最大并发任务数">
              <el-input-number v-model="batch.maxConcurrent" :min="1" :max="10" />
              <div class="muted mt-2">同时执行的任务数量。</div>
            </el-form-item>
            <el-form-item label="历史任务保留上限">
              <el-input-number v-model="batch.historyRetentionLimit" :min="0" :max="5000" />
              <div class="muted mt-2">仅保留最新的已完成/失败任务，0 表示不限制。</div>
            </el-form-item>
            <el-switch class="wide" v-model="batch.autoRetry" active-text="失败自动重试" />
            <el-form-item v-if="batch.autoRetry" label="最大重试次数" class="wide">
              <el-input-number v-model="batch.maxRetries" :min="1" :max="5" />
              <div class="muted mt-2">群聊活跃任务会重试连接取消、超时和失效目标；权限、Session 与风控错误不会重试。</div>
            </el-form-item>
          </el-form>

          <el-form v-else-if="item.key === 'timeZone'" label-position="top">
            <el-form-item label="时区（用于面板显示和 Cron 计划）">
              <el-select v-model="timeZone.timeZoneId" class="full">
                <el-option label="北京时间（Asia/Shanghai）" value="Asia/Shanghai" />
                <el-option label="UTC" value="UTC" />
                <el-option label="北京时间（Windows: China Standard Time）" value="China Standard Time" />
              </el-select>
              <div class="muted mt-2">当前生效：{{ timeZone.effectiveHint || '-' }}</div>
            </el-form-item>
          </el-form>

          <el-form v-else-if="item.key === 'cloudMail'" label-position="top">
            <el-form-item label="Cloud Mail URL">
              <el-input v-model="cloudMail.baseUrl" />
              <div class="muted mt-2">例如：https://mail.example.com，无需填写 /api。</div>
            </el-form-item>
            <el-form-item label="邮箱域名">
              <el-input v-model="cloudMail.domain" />
              <div class="muted mt-2">例如：xx.com，将生成 手机号数字@xx.com。</div>
            </el-form-item>
            <el-form-item label="Authorization Token">
              <el-input v-model="cloudMail.token" type="password" show-password />
              <div class="muted mt-2">Cloud Mail 的全局 Token，生成新 Token 会使旧 Token 失效。</div>
            </el-form-item>
            <details>
              <summary>生成 Token（可选）</summary>
              <el-form-item label="管理员邮箱"><el-input v-model="cloudToken.adminEmail" /></el-form-item>
              <el-form-item label="管理员密码"><el-input v-model="cloudToken.adminPassword" type="password" show-password /></el-form-item>
              <el-button :loading="saving.cloudToken" @click="generateToken">生成并填入 Token</el-button>
            </details>
            <el-link href="https://github.com/maillab/cloud-mail" target="_blank" type="primary">Cloud Mail 项目主页</el-link>
          </el-form>

          <el-form v-else-if="item.key === 'ai'" label-position="top">
            <el-form-item label="OpenAI 自定义端点">
              <el-input v-model="ai.endpoint" />
              <div class="muted mt-2">只填写 https://xxx.com/v1，程序会自动拼接 /chat/completions。</div>
            </el-form-item>
            <el-form-item label="API Key">
              <el-input v-model="ai.apiKey" type="password" show-password />
              <div class="muted mt-2">后续任务和模块会复用这套全局 AI 配置。</div>
            </el-form-item>
            <el-form-item label="默认模型">
              <el-input v-model="ai.defaultModel" />
              <div class="muted mt-2">任务里未单独选择模型时，回退使用这里的默认模型。</div>
            </el-form-item>
            <el-form-item label="预设模型（每行一个）">
              <el-input v-model="presetModelsText" type="textarea" :rows="4" />
              <div class="muted mt-2">例如：gpt-4o-mini、qwen-vl-plus；任务编辑器会直接复用这里的预设。</div>
            </el-form-item>
            <el-form-item label="AI 失败重试次数">
              <el-input-number v-model="ai.retryCount" :min="0" :max="5" />
              <div class="muted mt-2">0 表示不重试；实际最多请求次数 = 1 + 重试次数。建议 2。</div>
            </el-form-item>
            <details>
              <summary>测试说明</summary>
              <p>测试连通使用当前表单里的端点、Key、模型和重试次数，可在保存前测试。</p>
            </details>
          </el-form>

          <el-form v-else-if="item.key === 'logging'" label-position="top">
            <el-switch v-model="logging.enabled" active-text="启用日志输出" />
            <el-form-item label="日志级别" class="mt-3">
              <el-select v-model="logging.level" class="full" :disabled="!logging.enabled">
                <el-option label="Debug" value="Debug" />
                <el-option label="Information" value="Information" />
                <el-option label="Warning" value="Warning" />
                <el-option label="Error" value="Error" />
              </el-select>
            </el-form-item>
            <el-form-item label="日志保留天数">
              <el-input-number v-model="logging.retentionDays" :disabled="!logging.enabled" :min="1" :max="90" />
            </el-form-item>
            <details>
              <summary>关闭日志会怎样？</summary>
              <p>停止写入日志文件，控制台仅输出 Error/Fatal。Docker 仍可能记录标准输出和错误，可在 Compose 中配置日志滚动。</p>
            </details>
          </el-form>

          <template v-else-if="item.key === 'bucketBackup'">
            <el-skeleton v-if="loadingBackup" :rows="3" animated />
            <el-alert v-else-if="!backup" type="error" :closable="false" title="备份设置加载失败">
              <el-button :loading="loadingBackup" @click="loadBackup">重新加载</el-button>
            </el-alert>
            <template v-else>
              <el-alert type="warning" :closable="false" show-icon class="mb-3">
                <template #title>会打包数据库、appsettings.local.json、后台凭据和 sessions 后上传到指定 URL；URL 可包含 {date}、{timestamp}、{version}。</template>
              </el-alert>
              <el-form label-position="top">
                <el-switch v-model="bucketBackup.enabled" active-text="启用在线备份" />
                <el-form-item label="上传 URL" class="mt-3">
                  <el-input v-model="bucketBackup.uploadUrl" placeholder="https://bucket.example.com/backups/tp-{timestamp}.zip 或预签名 URL" />
                </el-form-item>
                <el-form-item label="HTTP 方法">
                  <el-select v-model="bucketBackup.method" class="full">
                    <el-option label="PUT（S3/R2/OSS 预签名常用）" value="PUT" />
                    <el-option label="POST" value="POST" />
                  </el-select>
                </el-form-item>
                <el-form-item label="Authorization Header（可选）">
                  <el-input v-model="bucketBackup.authorizationHeader" type="password" show-password placeholder="Bearer xxx；留空保持旧值" />
                  <div class="muted mt-2">当前{{ bucketBackup.hasAuthorizationHeader ? '已保存鉴权头' : '未保存鉴权头' }}；勾选清空会删除旧值。</div>
                </el-form-item>
                <el-checkbox v-model="bucketBackup.clearAuthorizationHeader">清空已保存 Authorization Header</el-checkbox>
                <el-form-item label="超时（秒）" class="mt-3">
                  <el-input-number v-model="bucketBackup.timeoutSeconds" :min="30" :max="1800" />
                </el-form-item>
              </el-form>
            </template>
          </template>

          <el-descriptions v-else-if="item.key === 'info'" :column="1" border>
            <el-descriptions-item label="版本">{{ settings?.system.version || '-' }}</el-descriptions-item>
            <el-descriptions-item label="运行时">{{ settings?.system.runtime || '-' }}</el-descriptions-item>
            <el-descriptions-item label="数据库">{{ settings?.system.database || '-' }}</el-descriptions-item>
            <el-descriptions-item label="配置文件存在">{{ settings?.localConfigExists ? '是' : '否' }}</el-descriptions-item>
            <el-descriptions-item label="写入位置">{{ settings.localConfigPath || '-' }}</el-descriptions-item>
            <el-descriptions-item label="当前生效 ApiId">{{ settings?.system.effectiveApiId || '（未配置）' }}</el-descriptions-item>
          </el-descriptions>

          <div class="actions">
            <el-button v-if="item.key === 'sync'" link type="primary" :loading="saving.syncNow" @click="syncNow">立即同步频道/群组</el-button>
            <el-button v-if="item.key === 'ai'" link type="primary" :loading="saving.aiTest" @click="testAi">测试连通</el-button>
            <el-button v-if="item.key === 'bucketBackup' && backup" link type="primary" :loading="saving.bucketBackupRun" @click="runBucketBackup">立即备份</el-button>
            <el-button v-if="item.key === 'info'" link type="warning" :loading="saving.cache" @click="clearCache">清除缓存</el-button>
            <el-button class="cancel" @click="closeEditor">{{ item.save ? '取消' : '收起' }}</el-button>
            <el-button v-if="item.save" type="primary" :loading="submitting" :disabled="!dirty && item.key !== 'telegram'" @click="saveItem(item)">保存修改</el-button>
          </div>
        </div>
      </article>
    </section>
  </div>
</template>

<script setup lang="ts">
import { computed, onMounted, reactive, ref } from 'vue'
import { onBeforeRouteLeave, useRoute, useRouter } from 'vue-router'
import { Search } from '@element-plus/icons-vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { panelApi } from '@/api/panel'
import type { AccountOnlineMode, BucketBackupSettings, OfficialApiProfile, OperationResult, SettingsPayload, TelegramApiPlatform, TelegramApiSettings, TelegramApiProfile } from '@/api/types'

const route = useRoute()
const router = useRouter()
const settings = ref<SettingsPayload | null>(null)
const cloudMail = reactive({ baseUrl: '', domain: '', token: '' })
const cloudToken = reactive({ adminEmail: '', adminPassword: '' })
type ApiCard = TelegramApiProfile & { key?: string }
const telegram = reactive({
  officialApiProfiles: [] as OfficialApiProfile[],
  profiles: [] as TelegramApiProfile[],
  knownApiPlatforms: {} as Record<string, TelegramApiPlatform>,
})
const apiCards = computed<ApiCard[]>(() => [...telegram.officialApiProfiles, ...telegram.profiles])
const expandedApis = reactive(new Set<ApiCard>())
const allocation = computed(() => summarizeApis(apiCards.value))
const ai = reactive({ endpoint: '', apiKey: '', defaultModel: '', presetModels: [] as string[], retryCount: 2 })
const batch = reactive({ defaultDelayMs: 2000, maxConcurrent: 1, historyRetentionLimit: 0, autoRetry: false, maxRetries: 3 })
const sync = reactive({ autoSyncEnabled: true, intervalHours: 6 })
const accountOnlineMode = ref<AccountOnlineMode>('onDemand')
const botAutoSync = reactive({ enabled: false, intervalSeconds: 2 })
const telegramStatus = reactive({ enabled: true, intervalMinutes: 30, batchSize: 3, minAgeMinutes: 10, delayMs: 5000 })
const logging = reactive({ enabled: false, level: 'Information', retentionDays: 30 })
const bucketBackup = reactive({ enabled: false, uploadUrl: '', method: 'PUT' as 'PUT' | 'POST', authorizationHeader: '', clearAuthorizationHeader: false, hasAuthorizationHeader: false, timeoutSeconds: 300 })
const timeZone = reactive({ timeZoneId: '', effectiveHint: '' as string | null })
const presetModelsText = computed({
  get: () => ai.presetModels.join('\n'),
  set: (value: string) => {
    ai.presetModels = value.split(/\r?\n/).map((x) => x.trim()).filter(Boolean)
  },
})
const backup = ref<BucketBackupSettings | null>(null)
const loading = ref(true)
const loadingBackup = ref(false)
const submitting = ref(false)
const saving = reactive({ cloudToken: false, aiTest: false, syncNow: false, bucketBackupRun: false, cache: false })
const busy = computed(() => loading.value || submitting.value || Object.values(saving).some(Boolean))

const effectiveApiId = computed(() => settings.value?.telegram.effectiveApiId || settings.value?.system.effectiveApiId || '')
const fixedDefaultDevice = computed(() => {
  const config = settings.value?.telegram
  const key = config?.defaultDeviceProfileKey
  if (!key || key === 'auto' || key === 'random') return ''
  return config?.deviceProfiles?.find(profile => profile.key === key)?.name || key
})
const effectiveApiSourceLabel = computed(() => {
  const source = settings.value?.telegram.effectiveApiSource
  if (source === 'built_in_official') return settings.value?.telegram.effectiveApiName || '内置官方 API'
  if (source === 'api_profile') return settings.value?.telegram.effectiveApiName || 'API 池'
  if (source === 'custom_default') return '旧版单 API'
  if (source === 'invalid') return '配置不可用'
  return settings.value ? '未配置' : '加载中'
})

const apiPlatforms = [
  { value: 'unknown', label: '待补选' },
  { value: 'desktop', label: 'Desktop（桌面版）' },
  { value: 'android', label: 'Android' },
  { value: 'ios', label: 'iOS' },
  { value: 'macos', label: 'macOS 专用' },
  { value: 'web', label: 'Web（暂不支持）' },
  { value: 'other', label: '其他（暂不支持）' },
] as const

function knownApiPlatform(apiId?: string | null) {
  return telegram.knownApiPlatforms[String(Number(apiId))]
}

function canAssignApi(platform?: TelegramApiPlatform | null) {
  return platform === 'desktop' || platform === 'android' || platform === 'ios' || platform === 'macos'
}

function platformLabel(platform?: TelegramApiPlatform | null) {
  return apiPlatforms.find(choice => choice.value === platform)?.label || '待补选'
}

function apiInputError(profile: ApiCard) {
  if (!profile.weight) return '请填写 1 到 1000 之间的整数权重。'
  if (profile.key) return ''
  const id = profile.apiId?.trim() || ''
  if (!/^[0-9]+$/.test(id) || Number(id) < 1 || Number(id) > 2147483647) return 'ApiId 应为正整数。'
  if (!/^[a-f0-9]{32}$/i.test(profile.apiHash?.trim() || '')) return 'ApiHash 应为 32 位十六进制字符串。'
  return ''
}

function summarizeApis(cards: ApiCard[]) {
  const labels = { android: 'Android', desktop: 'Desktop', macos: 'macOS', ios: 'iOS' }
  const weights = new Map<string, number>()
  const seen = new Set<string>()
  let total = 0
  for (const card of cards) {
    const platform = card.platform
    if (!card.enabled || !platform || !canAssignApi(platform) || apiInputError(card)) continue
    // 同凭据仅首项参与分配，内置 Hash 由服务端比对。
    const identity = card.key || card.matchesOfficial
      ? 'official:' + Number(card.apiId)
      : Number(card.apiId) + ':' + card.apiHash?.trim().toLowerCase()
    if (seen.has(identity)) continue
    seen.add(identity)
    weights.set(platform, (weights.get(platform) || 0) + card.weight)
    total += card.weight
  }
  const shares = Object.entries(labels).map(([key, label]) => ({
    label,
    percent: total ? Number(((weights.get(key) || 0) * 100 / total).toFixed(1)) : 0,
  }))
  return { count: seen.size, shares }
}

function normalizeTelegramSettings(source: TelegramApiSettings) {
  const knownApiPlatforms = source.knownApiPlatforms || {}
  const profiles = (source.profiles || []).map<TelegramApiProfile>((profile) => ({
    name: profile.name || '',
    apiId: profile.apiId || '',
    apiHash: profile.apiHash || '',
    matchesOfficial: profile.matchesOfficial,
    platform: knownApiPlatforms[String(Number(profile.apiId))] || profile.platform || 'unknown',
    enabled: profile.enabled !== false,
    weight: Math.max(1, Math.min(1000, profile.weight || 1)),
    notes: profile.notes || '',
  }))
  const legacyApiId = !source.apiId || source.apiId === '0' ? '' : source.apiId.trim()
  const legacyApiHash = source.apiHash?.trim() || ''
  if (legacyApiId && legacyApiHash && !profiles.some((profile) => sameApi(profile, legacyApiId, legacyApiHash))) {
    profiles.unshift({
      name: '旧版单 API',
      apiId: legacyApiId,
      apiHash: legacyApiHash,
      matchesOfficial: source.matchesOfficial,
      platform: knownApiPlatforms[String(Number(legacyApiId))] || source.apiPlatform || 'unknown',
      enabled: true,
      weight: 1,
      notes: '从旧版单 API 自动带入。',
    })
  }
  const officialApiProfiles = source.officialApiProfiles?.map(profile => ({ ...profile })) ?? [{
    key: 'android', platform: 'android' as const, name: source.officialApiName || 'Telegram 官方 Android API',
    apiId: source.officialApiId || '6', enabled: source.officialApiEnabled !== false, weight: 1,
  }]
  return { officialApiProfiles, profiles, knownApiPlatforms }
}

function sameApi(profile: TelegramApiProfile, apiId: string, apiHash: string) {
  return (profile.apiId || '').trim() === apiId
    && (profile.apiHash || '').trim().toLowerCase() === apiHash.toLowerCase()
}

function toggleApi(profile: ApiCard) {
  if (!expandedApis.delete(profile)) expandedApis.add(profile)
}

function expandAllApis() {
  apiCards.value.forEach(profile => expandedApis.add(profile))
}

function addApiProfile() {
  const profile: TelegramApiProfile = { name: '', apiId: '', apiHash: '', platform: 'unknown', enabled: true, weight: 1, notes: '' }
  telegram.profiles.push(profile)
  expandedApis.add(profile)
}

function removeApiProfile(profile: TelegramApiProfile) {
  expandedApis.delete(profile)
  telegram.profiles.splice(telegram.profiles.indexOf(profile), 1)
}

async function saveTelegram() {
  const invalid = apiCards.value.find(apiInputError)
  if (invalid) {
    expandedApis.add(invalid)
    return { success: false, message: apiInputError(invalid) }
  }
  return panelApi.saveTelegramApiSettings({
    apiId: '',
    apiHash: '',
    officialApiEnabled: telegram.officialApiProfiles.some(profile => profile.enabled),
    officialApiProfiles: telegram.officialApiProfiles.map(({ key, enabled, weight }) => ({ key, enabled, weight })),
    profiles: telegram.profiles,
  })
}

function saveBucketBackup() {
  return panelApi.saveBucketBackupSettings({
    enabled: bucketBackup.enabled,
    uploadUrl: bucketBackup.uploadUrl,
    method: bucketBackup.method,
    authorizationHeader: bucketBackup.authorizationHeader,
    clearAuthorizationHeader: bucketBackup.clearAuthorizationHeader,
    timeoutSeconds: bucketBackup.timeoutSeconds,
  })
}

const groups = ['账号与同步', 'Telegram API', '任务与时区', '外部服务', '系统维护'] as const
const fromApi = route.redirectedFrom?.path === '/telegram-api'
const activeGroup = ref<typeof groups[number]>(fromApi ? 'Telegram API' : '账号与同步')
const search = ref('')
const keyword = computed(() => search.value.trim().toLowerCase())
const forms = reactive({
  onlineMode: accountOnlineMode, sync, botAutoSync, telegramStatus, telegram, batch, timeZone,
  cloudMail: { cloudMail, cloudToken }, ai, logging, bucketBackup,
})
type SettingKey = keyof typeof forms | 'info' | 'security'
interface SettingItem {
  key: SettingKey
  group: typeof groups[number]
  icon: string
  title: string
  description: string
  keywords: string
  value: string
  enabled?: boolean
  warning?: boolean
  save?: () => Promise<OperationResult>
}

// 摘要读取服务端已保存值，避免编辑中的内容改变搜索结果或显示为已生效。
const items = computed<SettingItem[]>(() => {
  const data = settings.value
  if (!data) return []
  const pool = normalizeTelegramSettings(data.telegram)
  const enabledCount = data.telegram.availableApiCount ?? summarizeApis([...pool.officialApiProfiles, ...pool.profiles]).count
  const apiUnavailable = data.telegram.hasUsableApi === false
  return [
    {
      key: 'onlineMode', group: '账号与同步', icon: 'person_outline', title: '账号在线模式',
      description: '决定账号何时连接 Telegram', keywords: '按需 常驻在线',
      value: data.accountOnlineMode === 'resident' ? '常驻在线' : '按需',
      save: () => panelApi.saveAccountOnlineMode(accountOnlineMode.value),
    },
    {
      key: 'sync', group: '账号与同步', icon: 'sync', title: '频道与群组同步',
      description: '定时更新活跃账号的频道和群组列表', keywords: '数据同步 自动同步 立即同步 同步间隔',
      enabled: data.sync.autoSyncEnabled, value: `每 ${data.sync.intervalHours} 小时`,
      save: () => panelApi.saveSyncSettings({ ...sync }),
    },
    {
      key: 'botAutoSync', group: '账号与同步', icon: 'smart_toy', title: 'Bot 频道更新',
      description: '跟踪机器人加入频道和授权的变化', keywords: '自动同步 Bot 频道秒级更新 轮询间隔',
      enabled: data.botAutoSync.enabled, value: `每 ${data.botAutoSync.intervalSeconds} 秒`,
      save: () => panelApi.saveBotAutoSyncSettings({ ...botAutoSync }),
    },
    {
      key: 'telegramStatus', group: '账号与同步', icon: 'monitor_heart', title: '账号状态复查',
      description: '自动复查临时连接失败或超时的账号', keywords: '账号状态自动刷新 复查间隔 每轮账号数 最小状态年龄 账号间延迟',
      enabled: data.telegramStatus.enabled, value: `每 ${data.telegramStatus.intervalMinutes} 分钟`,
      save: () => panelApi.saveTelegramStatusSettings({ ...telegramStatus }),
    },
    {
      key: 'telegram', group: 'Telegram API', icon: 'code', title: 'Telegram API 池',
      description: '设置申请平台和新账号分配权重', keywords: 'ApiId ApiHash 申请平台 桌面 Android iOS 权重 备注 添加 API 配置',
      warning: apiUnavailable, value: apiUnavailable ? '暂无可分配项' : `${enabledCount} 个可分配`,
      save: saveTelegram,
    },
    {
      key: 'batch', group: '任务与时区', icon: 'layers', title: '批量操作',
      description: '设置执行间隔、并发数和失败重试', keywords: '默认操作间隔 最大并发任务数 历史任务保留上限 失败自动重试 最大重试次数',
      value: `${data.batch.maxConcurrent} 个并发 · 间隔 ${data.batch.defaultDelayMs / 1000} 秒`,
      save: () => panelApi.saveBatchSettings({ ...batch }),
    },
    {
      key: 'timeZone', group: '任务与时区', icon: 'schedule', title: '面板时区',
      description: '用于时间显示和 Cron 计划', keywords: '本地化 北京时间 UTC',
      value: data.timeZone.timeZoneId || data.timeZone.effectiveHint || '系统默认',
      save: () => panelApi.saveTimeZoneSettings({ ...timeZone }),
    },
    {
      key: 'cloudMail', group: '外部服务', icon: 'mail_outline', title: 'Cloud Mail',
      description: '设置邮箱服务地址、域名和访问令牌', keywords: 'Cloud Mail 对接 URL 邮箱域名 Authorization Token 管理员邮箱 生成',
      value: data.cloudMail.domain || '未配置', save: () => panelApi.saveCloudMailSettings({ ...cloudMail }),
    },
    {
      key: 'ai', group: '外部服务', icon: 'auto_awesome', title: 'AI 设置',
      description: '配置模型服务并测试连通性', keywords: 'OpenAI 自定义端点 默认模型 API Key 预设模型 失败重试次数',
      value: data.ai.defaultModel || '未配置', save: () => panelApi.saveAiSettings({ ...ai }),
    },
    {
      key: 'security', group: '系统维护', icon: 'security', title: '账号安全',
      description: '管理面板管理员的登录密码', keywords: '后台', value: '修改密码',
    },
    {
      key: 'logging', group: '系统维护', icon: 'description', title: '日志设置',
      description: '管理日志输出、级别和保留时间', keywords: '日志保留天数 日志级别',
      enabled: data.logging.enabled, value: `${data.logging.level} · ${data.logging.retentionDays} 天`,
      save: () => panelApi.saveLoggingSettings({ ...logging }),
    },
    {
      key: 'bucketBackup', group: '系统维护', icon: 'cloud_upload', title: '存储桶备份',
      description: '将数据库、凭据和会话上传到存储桶', keywords: '在线备份 立即备份 上传 URL HTTP 超时 授权 Authorization Header S3 R2 OSS',
      enabled: backup.value?.enabled, value: loadingBackup.value ? '加载中' : backup.value ? '已启用' : '加载失败',
      warning: !loadingBackup.value && !backup.value, save: backup.value ? saveBucketBackup : undefined,
    },
    {
      key: 'info', group: '系统维护', icon: 'info_outline', title: '系统信息',
      description: '查看版本和配置文件，清除客户端缓存', keywords: '清除缓存 写入位置 路径 运行时 数据库 ApiId',
      value: data.system.version || '-',
    },
  ]
})


const visibleItems = computed(() => items.value.filter(item => {
  if (!keyword.value) return item.group === activeGroup.value
  const value = item.enabled === false ? '已关闭' : item.value
  return [item.group, item.title, item.description, item.keywords, value]
    .some(text => text.toLowerCase().includes(keyword.value))
}))
const opened = ref<SettingKey | null>(null)
const initial = ref('')
const draft = computed(() => {
  const key = opened.value
  if (!key || key === 'info' || key === 'security') return ''
  return JSON.stringify(forms[key])
})
const dirty = computed(() => draft.value !== initial.value)

function openEditor(key: SettingKey) {
  const data = settings.value
  if (!data) return
  if (key === 'onlineMode') accountOnlineMode.value = data.accountOnlineMode
  else if (key === 'telegram') {
    Object.assign(telegram, normalizeTelegramSettings(data.telegram))
    expandedApis.clear()
  } else if (key === 'cloudMail') Object.assign(cloudMail, data.cloudMail)
  else if (key === 'bucketBackup') {
    Object.assign(bucketBackup, backup.value, { authorizationHeader: '', clearAuthorizationHeader: false })
  } else if (key !== 'info' && key !== 'security') {
    Object.assign(forms[key], data[key])
  }
  opened.value = key
  initial.value = draft.value
}

function closeEditor() {
  opened.value = null
  initial.value = ''
  cloudToken.adminEmail = ''
  cloudToken.adminPassword = ''
  bucketBackup.authorizationHeader = ''
}

async function confirmLeave() {
  if (busy.value && !loading.value) return false
  if (!dirty.value) return true
  return ElMessageBox.confirm('离开后会丢弃这一项的修改。', '还有修改未保存', {
    type: 'warning', confirmButtonText: '放弃修改', cancelButtonText: '继续编辑',
  }).then(() => true, () => false)
}

onBeforeRouteLeave(confirmLeave)

async function changeGroup(group: SettingItem['group']) {
  if (group === activeGroup.value && !search.value) return
  if (!await confirmLeave()) return
  closeEditor()
  search.value = ''
  activeGroup.value = group
}

async function changeSearch(value: string) {
  if (opened.value) {
    if (!await confirmLeave()) return
    closeEditor()
  }
  search.value = value
}

async function toggleItem(item: SettingItem) {
  if (!await confirmLeave()) return
  const collapse = opened.value === item.key
  closeEditor()
  if (collapse) return
  if (item.key === 'security') {
    await router.push('/admin/password')
    return
  }
  openEditor(item.key)
}

async function loadBackup() {
  loadingBackup.value = true
  try {
    backup.value = await panelApi.bucketBackupSettings()
    if (opened.value === 'bucketBackup') openEditor('bucketBackup')
  } catch {
    backup.value = null
  } finally {
    loadingBackup.value = false
  }
}

async function load() {
  loading.value = true
  try {
    void loadBackup()
    settings.value = await panelApi.settings()
    if (fromApi) openEditor('telegram')
  } finally {
    loading.value = false
  }
}

async function saveItem(item: SettingItem) {
  if (!item.save || busy.value) return
  submitting.value = true
  try {
    const result = await item.save()
    if (!result.success) {
      ElMessage.error(result.message || '保存失败')
      return
    }
    closeEditor()
    ElMessage.success(result.message || '设置已保存')
    if (item.key === 'bucketBackup') {
      await loadBackup()
    } else {
      try {
        settings.value = await panelApi.settings()
      } catch {
        settings.value = null
      }
    }
  } finally {
    submitting.value = false
  }
}

async function run(key: keyof typeof saving, action: () => Promise<{ message?: string | null } | void>) {
  saving[key] = true
  try {
    const result = await action()
    if (result?.message) ElMessage.success(result.message)
  } finally {
    saving[key] = false
  }
}

async function generateToken() {
  if (!cloudMail.baseUrl.trim() || !cloudToken.adminEmail.trim() || !cloudToken.adminPassword.trim()) {
    ElMessage.warning('请填写 Cloud Mail URL、管理员邮箱和密码')
    return
  }
  saving.cloudToken = true
  try {
    const result = await panelApi.generateCloudMailToken({
      baseUrl: cloudMail.baseUrl,
      adminEmail: cloudToken.adminEmail,
      adminPassword: cloudToken.adminPassword,
    })
    cloudMail.token = result.token
    ElMessage.success('Token 已生成并填入')
  } finally {
    saving.cloudToken = false
  }
}

async function testAi() {
  saving.aiTest = true
  try {
    const result = await panelApi.testAiSettings({ ...ai })
    ElMessage.success(`AI 连通成功：${result.model || ai.defaultModel || '默认模型'}`)
  } finally {
    saving.aiTest = false
  }
}

function syncNow() {
  return run('syncNow', () => panelApi.startSyncNow())
}

async function runBucketBackup() {
  await ElMessageBox.confirm('将立即打包并上传数据库、凭据和 Session，确认继续？', '立即存储桶备份', { type: 'warning' })
  await run('bucketBackupRun', async () => {
    const result = await panelApi.runBucketBackup()
    return { message: result.message }
  })
}

async function clearCache() {
  await ElMessageBox.confirm('确定要清除 Telegram 客户端缓存吗？', '确认清除', { type: 'warning' })
  await run('cache', () => panelApi.clearCache())
}

onMounted(load)
</script>

<style scoped>
.preferences {
  width: min(100%, 1080px);
  margin: 0 auto 32px;
}

.toolbar {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  margin: 8px 0 16px;
}

h1 {
  margin: 0;
  font-size: 24px;
  font-weight: 600;
}

.search {
  width: min(60%, 295px);
  margin-left: auto;
}

nav {
  display: flex;
  gap: 26px;
  overflow-x: auto;
  scrollbar-width: thin;
  border-bottom: 1px solid var(--tp-border);
  margin-bottom: 20px;
}

nav button,
.api-toggle,
.setting-row {
  border: 0;
  background: transparent;
  color: inherit;
  font: inherit;
  cursor: pointer;
}

nav button:focus-visible,
.api-toggle:focus-visible,
.setting-row:focus-visible {
  outline: 2px solid var(--tp-accent);
  outline-offset: -2px;
}

nav button {
  padding: 10px 1px 12px;
  white-space: nowrap;
  color: var(--tp-muted);
  border-bottom: 3px solid transparent;
}

nav button[aria-pressed="true"] {
  border-color: var(--tp-accent);
  font-weight: 600;
}

nav button:hover,
nav button[aria-pressed="true"],
.expanded strong,
.expanded .arrow {
  color: var(--tp-accent);
}

.setting-list {
  overflow: hidden;
  border: 1px solid var(--tp-border);
  border-radius: 8px;
  background: var(--tp-panel);
}

article + article {
  border-top: 1px solid var(--tp-border);
}

.setting-row {
  display: grid;
  grid-template-columns: 40px minmax(0, 1fr) auto 20px;
  align-items: center;
  width: 100%;
  gap: 16px;
  padding: 22px 24px;
  text-align: left;
}

.setting-row:hover,
.expanded {
  background: var(--tp-panel-2);
}

.symbol {
  display: grid;
  place-items: center;
  height: 40px;
  border-radius: 9px;
  color: var(--tp-accent);
  background: var(--tp-info-bg);
  font-size: 22px;
}

.description {
  display: grid;
  gap: 4px;
  line-height: 1.5;
}

.description strong {
  font-size: 15px;
  font-weight: 600;
}

.muted,
details {
  color: var(--tp-muted);
  font-size: 13px;
}

.summary {
  display: flex;
  align-items: center;
  gap: 9px;
  max-width: 30ch;
  overflow-wrap: anywhere;
}

.unavailable {
  color: var(--el-color-danger);
}

.dot {
  flex: none;
  width: 7px;
  height: 7px;
  border-radius: 50%;
  background: var(--el-text-color-placeholder);
}

.dot.on {
  background: var(--el-color-success);
}

.arrow {
  color: var(--tp-muted);
  font-size: 20px;
}

.expanded .arrow {
  transform: rotate(90deg);
}

.editor {
  padding: 0 60px 22px 80px;
  overflow-wrap: anywhere;
}

.editor :deep(.el-switch__label),
.editor :deep(.el-checkbox__label) {
  white-space: normal;
  height: auto;
}

.editor :deep(.el-descriptions__table) {
  table-layout: fixed;
}

.editor :deep(.el-descriptions__label) {
  width: 128px;
}

details {
  margin: 12px 0;
  line-height: 1.6;
}

summary {
  cursor: pointer;
  color: var(--tp-accent);
}

details[open] summary {
  margin-bottom: 10px;
}

.field-grid,
.online-mode {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  column-gap: 18px;
}

.field-grid .wide {
  grid-column: 1 / -1;
}

.online-mode :deep(.el-radio.is-bordered) {
  align-items: flex-start;
  margin: 0;
  height: auto;
  padding: 12px;
  white-space: normal;
}

.online-mode :deep(.el-radio.is-checked) {
  background: var(--tp-info-bg);
}

.online-mode :deep(.el-radio__input) {
  margin-top: 3px;
}

.online-mode .muted {
  display: block;
  margin-top: 4px;
  line-height: 1.6;
}

.actions {
  display: flex;
  flex-wrap: wrap;
  justify-content: flex-end;
  align-items: center;
  gap: 10px;
  margin-top: 20px;
}

.actions .el-button {
  margin: 0;
}

.actions .cancel {
  margin-left: auto;
}

.full {
  width: 100%;
}

.mt-2 {
  margin-top: 8px;
}

.mt-3 {
  margin-top: 12px;
}

.api-profile-row {
  border: 1px solid var(--el-border-color-lighter);
  border-radius: 8px;
  padding: 0 12px;
  margin-bottom: 8px;
}

.api-overview,
.api-profile-title,
.api-toggle,
.api-footer {
  display: flex;
  align-items: center;
  gap: 12px;
  font-size: 13px;
}

.api-overview {
  flex-wrap: wrap;
  margin-bottom: 12px;
}

.api-expand-actions {
  margin-left: auto;
}

.api-toggle {
  flex: 1;
  min-width: 0;
  padding: 12px 0;
  text-align: left;
  white-space: nowrap;
}

.api-toggle strong,
.api-toggle span:not(.material-icons, .el-tag) {
  overflow: hidden;
  text-overflow: ellipsis;
}

.api-toggle strong {
  flex: 1;
  font-size: 14px;
}

.api-fields {
  padding: 14px 0 8px;
  border-top: 1px solid var(--el-border-color-lighter);
}

.api-footer {
  justify-content: flex-end;
}

.built-in-api-profile {
  border-color: var(--el-color-primary-light-7);
  background: var(--tp-info-bg);
}

@media (max-width: 760px) {
  .api-overview,
  .api-toggle {
    gap: 6px;
    flex-wrap: wrap;
  }

  .api-toggle strong {
    flex-basis: calc(100% - 110px);
  }

  .api-toggle span:nth-child(4) {
    margin-left: 30px;
  }

  .api-expand-actions {
    width: 100%;
  }

  h1 {
    font-size: 20px;
  }

  nav {
    gap: 18px;
    margin-bottom: 14px;
  }

  .setting-row {
    padding: 16px 12px;
    gap: 6px 10px;
    grid-template-columns: 34px minmax(0, 1fr) 20px;
  }

  .symbol {
    height: 34px;
    align-self: start;
  }

  .summary {
    grid-column: 2;
    font-size: 13px;
  }

  .arrow {
    grid-column: 3;
    grid-row: 1 / 3;
  }

  .editor {
    padding: 0 14px 16px;
  }

  .field-grid,
  .online-mode {
    grid-template-columns: 1fr;
    row-gap: 8px;
  }

  .actions :deep(.is-link) {
    flex-basis: 100%;
    justify-content: flex-start;
  }
}
</style>
