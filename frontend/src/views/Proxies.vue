<template>
  <div class="proxies-page">
    <section class="network-strip" aria-label="网络出口状态">
      <div class="network-main">
        <span class="material-icons network-icon">public</span>
        <div>
          <div class="network-label">面板公网出口</div>
          <div class="network-value">
            <span>{{ panelEgressText }}</span>
            <el-tooltip
              v-if="!egressLoading && !panelEgressError && panelEgress?.warpStatus"
              :content="panelWarpStatusHelp"
              placement="top"
            >
              <el-tag
                size="small"
                :type="isWarpConnected(panelEgress.warpStatus) ? 'success' : 'info'"
              >
                {{ warpStatusLabel(panelEgress.warpStatus) }}
              </el-tag>
            </el-tooltip>
          </div>
          <div class="network-meta">
            {{ panelEgressMeta }}
            <span v-if="!egressLoading && !panelEgressError && panelEgress?.latencyMs != null"> · {{ panelEgress.latencyMs }} ms</span>
          </div>
          <div class="network-scope-note">这里只检测面板服务自身；各代理的独立出口见下方列表。</div>
        </div>
      </div>
      <el-button
        circle
        :icon="Refresh"
        :loading="egressLoading"
        title="重新检测面板公网出口"
        @click="loadPanelEgress"
      />
    </section>

    <el-card shadow="never" class="page-card">
      <div class="toolbar">
        <el-button type="primary" :icon="CirclePlus" @click="openCreate">新增代理</el-button>
        <el-button :icon="Upload" @click="openImportDialog">批量导入</el-button>
        <el-tooltip :content="globalProxyHelp" placement="top">
          <el-button :icon="Setting" :loading="globalProxyLoading" @click="openGlobalProxyDialog">
            全局代理 · {{ globalProxyLabel }}
          </el-button>
        </el-tooltip>
        <el-button
          type="success"
          :icon="MagicStick"
          :disabled="!lightweightWarpAvailable"
          @click="openLightweightWarpCreate"
        >
          一键创建 WARP
        </el-button>
        <el-button :icon="Refresh" :loading="loading" @click="refreshAll">刷新页面状态</el-button>
        <span class="toolbar-spacer" />
        <el-tag :type="lightweightWarpAvailable ? 'success' : 'info'" size="small">WARP {{ lightweightWarpAvailable ? '可用' : '不可用' }}</el-tag>
      </div>
      <div v-if="globalProxyError" class="runtime-error">全局代理：{{ globalProxyError }}</div>
      <div v-if="wgcfError || wgcfStatus?.reason" class="runtime-error" role="status">{{ wgcfError || wgcfStatus?.reason }}</div>
    </el-card>

    <WgcfWarpPanel ref="wgcfWarpPanel" @changed="loadProxies('quiet')" @state="updateWgcfState" />
    <ProxyBoundAccountsDialog ref="boundAccountsDialog" @changed="refreshBindings" />
    <el-dialog v-model="renameDialog.visible" title="重命名代理" width="min(440px, calc(100vw - 24px))"
      :close-on-click-modal="!renameDialog.saving" :close-on-press-escape="!renameDialog.saving" :show-close="!renameDialog.saving">
      <el-form label-position="top" @submit.prevent="saveRename">
        <el-form-item label="代理名称">
          <el-input v-model="renameDialog.name" maxlength="80" show-word-limit :disabled="renameDialog.saving" placeholder="请输入代理名称" />
        </el-form-item>
      </el-form>
      <el-alert v-if="renameDialog.error" :title="renameDialog.error" type="error" :closable="false" />
      <template #footer>
        <el-button :disabled="renameDialog.saving" @click="closeRename">取消</el-button>
        <el-button type="primary" :loading="renameDialog.saving" @click="saveRename">保存</el-button>
      </template>
    </el-dialog>

    <el-dialog
      v-model="globalProxyDialog.visible"
      title="账号全局代理设置"
      width="min(560px, calc(100vw - 24px))"
      :before-close="beforeGlobalProxyDialogClose"
      :close-on-click-modal="!globalProxyDialog.saving"
      :close-on-press-escape="!globalProxyDialog.saving"
      :show-close="!globalProxyDialog.saving"
      @closed="resetGlobalProxyDialog"
    >
      <el-alert
        class="mb-3"
        type="info"
        :closable="false"
        show-icon
        title="未绑定账号专属代理的账号默认使用这里的全局出口"
        description="账号明确选择直连时除外；账号专属代理优先。保存后会清理现有 Telegram 客户端连接，下次连接从一开始使用新代理，不会先直连再切换。"
      />
      <el-form :model="globalProxyDialog.form" label-position="top" :disabled="globalProxyDialog.saving">
        <el-switch v-model="globalProxyDialog.form.enabled" active-text="启用账号全局代理" />
        <template v-if="globalProxyDialog.form.enabled">
          <el-form-item label="配置方式" class="mt-3" required>
            <el-radio-group v-model="globalProxyDialog.form.sourceMode">
              <el-radio-button value="existing">从已有代理选择</el-radio-button>
              <el-radio-button value="manual">手动配置</el-radio-button>
            </el-radio-group>
          </el-form-item>

          <template v-if="globalProxyDialog.form.sourceMode === 'existing'">
            <el-form-item label="已有代理" required>
              <el-select
                v-model="globalProxyDialog.form.proxyId"
                class="full"
                filterable
                placeholder="选择 WARP、普通代理或 Resin"
              >
                <el-option-group
                  v-for="group in globalProxyGroups"
                  :key="group.kind"
                  :label="group.label"
                >
                  <el-option
                    v-for="proxy in group.items"
                    :key="proxy.id"
                    :label="`${proxy.name} · ${protocolLabel(proxy.protocol)} · ${proxy.host}:${proxy.port}`"
                    :value="proxy.id"
                    :disabled="!proxy.isEnabled"
                  />
                </el-option-group>
              </el-select>
            </el-form-item>
            <div v-if="globalSelectedProxy" class="selected-proxy-summary">
              <div class="selected-proxy-heading">
                <el-tag :type="kindTagType(globalSelectedProxy.kind)" size="small">
                  {{ kindLabel(globalSelectedProxy.kind) }}
                </el-tag>
                <strong>{{ globalSelectedProxy.name }}</strong>
                <el-tag v-if="globalSelectedProxy.category" size="small" effect="plain">
                  {{ globalSelectedProxy.category.name }}
                </el-tag>
              </div>
              <div class="cell-sub monospace">{{ globalSelectedProxy.host }}:{{ globalSelectedProxy.port }}</div>
              <div class="cell-sub">
                出口 IP：{{ egressIpText(globalSelectedProxy) }}
                <span v-if="globalSelectedProxy.egressCountry || globalSelectedProxy.egressCity">
                  · {{ [globalSelectedProxy.egressCountry, globalSelectedProxy.egressCity].filter(Boolean).join(' / ') }}
                </span>
              </div>
            </div>
            <el-alert
              v-else-if="globalProxyGroups.every((group) => group.items.length === 0)"
              type="warning"
              :closable="false"
              title="还没有可用代理，请创建 WARP 或添加其他代理，并检测出口"
            />
            <div class="global-proxy-actions">
              <el-button plain :icon="CirclePlus" @click="openProxyCreateForGlobal('resin')">
                新增 Resin
              </el-button>
              <el-button plain :icon="CirclePlus" @click="openProxyCreateForGlobal('wireguard_warp')">
                新增外部 WireGuard WARP
              </el-button>
              <el-button plain :icon="CirclePlus" @click="openProxyCreateForGlobal('manual')">
                新增普通代理
              </el-button>
            </div>
          </template>

          <template v-else>
            <el-form-item label="代理协议" required>
              <el-radio-group v-model="globalProxyDialog.form.protocol">
                <el-radio-button value="http">HTTP</el-radio-button>
                <el-radio-button value="socks5">SOCKS5</el-radio-button>
                <el-radio-button value="mtproto">MTProxy</el-radio-button>
              </el-radio-group>
            </el-form-item>
            <div class="form-grid">
              <el-form-item label="代理主机" required>
                <el-input v-model="globalProxyDialog.form.server" maxlength="253" placeholder="proxy.example.com" />
              </el-form-item>
              <el-form-item label="端口" required>
                <el-input-number
                  v-model="globalProxyDialog.form.port"
                  :min="1"
                  :max="65535"
                  controls-position="right"
                  class="full"
                />
              </el-form-item>
              <el-form-item v-if="globalProxyDialog.form.protocol !== 'mtproto'" label="用户名">
                <el-input
                  v-model="globalProxyDialog.form.username"
                  autocomplete="off"
                  maxlength="255"
                  placeholder="留空表示不使用用户名"
                />
              </el-form-item>
              <el-form-item v-if="globalProxyDialog.form.protocol !== 'mtproto'" label="密码">
                <div class="credential-field">
                  <el-input
                    v-model="globalProxyDialog.form.password"
                    type="password"
                    show-password
                    autocomplete="new-password"
                    maxlength="255"
                    :disabled="globalProxyDialog.form.clearPassword"
                    :placeholder="globalProxyDialog.hasPassword
                      ? '留空保持原密码'
                      : '留空表示不使用密码'"
                  />
                  <el-checkbox
                    v-if="globalProxyDialog.hasPassword"
                    v-model="globalProxyDialog.form.clearPassword"
                  >
                    清除已保存的密码
                  </el-checkbox>
                </div>
              </el-form-item>
            </div>
            <el-form-item v-if="globalProxyDialog.form.protocol === 'mtproto'" label="MTProxy Secret" required>
              <el-input
                v-model="globalProxyDialog.form.secret"
                type="password"
                show-password
                autocomplete="new-password"
                maxlength="500"
                :placeholder="globalProxyDialog.hasSecret ? '留空保持原 Secret' : '请输入 MTProxy Secret'"
              />
            </el-form-item>
          </template>
        </template>
        <el-alert
          v-else
          class="mt-3"
          type="warning"
          :closable="false"
          show-icon
          title="停用后，选择“全局代理”的账号将无法连接"
          description="系统会保持失败闭锁，不会静默回退到面板直连。请先给这些账号切换代理或明确选择直连。"
        />
      </el-form>
      <template #footer>
        <el-button :disabled="globalProxyDialog.saving" @click="closeGlobalProxyDialog">取消</el-button>
        <el-button type="primary" :loading="globalProxyDialog.saving" @click="saveGlobalProxy">保存</el-button>
      </template>
    </el-dialog>

    <el-card shadow="never" class="page-card mt-4">
      <div class="proxy-list-header">
        <el-tabs v-model="usageFilter" class="usage-tabs">
          <el-tab-pane name="all">
            <template #label>
              <span class="usage-tab-label">全部 <strong>{{ usageCounts.all }}</strong></span>
            </template>
          </el-tab-pane>
          <el-tab-pane name="used">
            <template #label>
              <span class="usage-tab-label">使用中 <strong>{{ usageCounts.used }}</strong></span>
            </template>
          </el-tab-pane>
          <el-tab-pane name="unused">
            <template #label>
              <span class="usage-tab-label">未使用 <strong>{{ usageCounts.unused }}</strong></span>
            </template>
          </el-tab-pane>
        </el-tabs>
        <div class="proxy-list-actions">
          <el-select
            v-model="categoryFilter"
            class="category-filter"
            :loading="proxyCategoryLoading"
            placeholder="代理分类"
          >
            <el-option label="全部分类" value="all" />
            <el-option label="未分类" value="uncategorized" />
            <el-option
              v-for="category in proxyCategories"
              :key="category.id"
              :label="category.name"
              :value="category.id"
            />
          </el-select>
          <el-dropdown trigger="click" placement="bottom-end" :disabled="batchDisabled">
            <el-button type="primary" plain :disabled="batchDisabled" :loading="batchDeleting || batchTesting">
              <template v-if="batchTesting">检测中 {{ testedCount }}/{{ testTotal }}</template>
              <template v-else-if="batchDeleting">删除中</template>
              <template v-else>
                批量操作<span v-if="selectedProxies.length">（{{ selectedProxies.length }}）</span>
                <el-icon class="el-icon--right"><ArrowDown /></el-icon>
              </template>
            </el-button>
            <template #dropdown>
              <el-dropdown-menu>
                <el-dropdown-item :icon="Connection" @click="testSelectedProxies">批量检测</el-dropdown-item>
                <el-dropdown-item :icon="CollectionTag" :disabled="selectedProxies.some((proxy) => proxy.id <= 0)" @click="openBatchCategory">
                  设置分类
                </el-dropdown-item>
                <el-dropdown-item divided :icon="Delete" class="batch-delete-item" @click="removeSelectedProxies">批量删除</el-dropdown-item>
              </el-dropdown-menu>
            </template>
          </el-dropdown>
          <el-button :icon="FolderOpened" @click="openCategoryManager">管理分类</el-button>
        </div>
      </div>

      <el-table
        ref="proxyTableRef"
        v-loading="loading"
        :data="filteredProxies"
        stripe
        row-key="rowKey"
        class="proxy-table"
        @selection-change="onProxySelectionChange"
      >
        <el-table-column type="selection" width="46" :reserve-selection="true" :selectable="isSelectableProxy" />
        <el-table-column label="名称" min-width="150">
          <template #default="{ row }">
            <div class="cell-main">{{ row.name }}</div>
            <div class="cell-sub">{{ row.id ? `#${row.id}` : '尚未生成代理' }}</div>
          </template>
        </el-table-column>
        <el-table-column label="类型" width="100">
          <template #default="{ row }">
            <el-tag :type="kindTagType(row.kind)" size="small">{{ row.managedWgcfProfile ? 'WARP' : kindLabel(row.kind) }}</el-tag>
          </template>
        </el-table-column>
        <el-table-column label="协议" width="100">
          <template #default="{ row }">{{ protocolLabel(row.protocol) }}</template>
        </el-table-column>
        <el-table-column label="分类" min-width="110">
          <template #default="{ row }">
            <el-tag
              v-if="row.category"
              size="small"
              effect="plain"
              :style="categoryTagStyle(row.category)"
            >
              {{ row.category.name }}
            </el-tag>
            <span v-else class="cell-sub">未分类</span>
          </template>
        </el-table-column>
        <el-table-column label="代理地址" min-width="190">
          <template #default="{ row }">
            <div class="monospace">{{ row.host && row.port ? `${row.host}:${row.port}` : '等待生成' }}</div>
            <div v-if="row.username" class="cell-sub">用户：{{ row.username }}</div>
          </template>
        </el-table-column>
        <el-table-column label="状态" min-width="150">
          <template #default="{ row }">
            <template v-if="row.wgcfProfile">
              <el-tag :type="wgcfPhaseType(row.wgcfProfile)" size="small">{{ wgcfPhaseLabel(row.wgcfProfile) }}</el-tag>
              <div class="cell-sub">{{ wgcfRuntimeLabel(row.wgcfProfile.runtime) }}</div>
              <div class="cell-sub">{{ row.wgcfProfile.desired ? '期望运行' : '期望停止' }}</div>
            </template>
            <el-tag v-else-if="row.managedWgcfProfile" type="warning" size="small">运行状态未读取</el-tag>
            <el-tag v-else-if="row.kind === 'warp'" type="warning" size="small">旧出口待迁移</el-tag>
            <el-tag v-else :type="row.isEnabled ? 'success' : 'info'" size="small">
              {{ row.isEnabled ? '已启用' : '已停用' }}
            </el-tag>
          </template>
        </el-table-column>
        <el-table-column label="公网出口 IP" min-width="260">
          <template #default="{ row }">
            <div class="egress-detail">
              <span class="egress-field-label">IP</span>
              <span class="monospace">{{ egressIpText(row) }}</span>
              <el-tag v-if="row.egressIp" size="small" effect="plain">
                {{ egressIpVersion(row) }}
              </el-tag>
            </div>
            <div v-if="row.egressIp" class="egress-detail cell-sub">
              <span class="egress-field-label">地区</span>
              <span>{{ [row.egressCountry, row.egressCity].filter(Boolean).join(' / ') || '未知' }}</span>
            </div>
            <div v-if="row.egressIp" class="egress-detail cell-sub">
              <span class="egress-field-label">ISP</span>
              <span>{{ row.egressIsp || '未知' }}</span>
            </div>
            <el-tag
              v-if="row.managedWgcfProfile || row.kind === 'wireguard_warp'"
              class="warp-egress-tag"
              :type="warpProxyStatusType(row.warpStatus)"
              size="small"
              effect="plain"
            >
              {{ warpStatusLabel(row.warpStatus) }}
            </el-tag>
          </template>
        </el-table-column>
        <el-table-column label="检测" min-width="170">
          <template #default="{ row }">
            <el-tooltip :content="row.lastError || testStatusLabel(row.testStatus)" placement="top">
              <el-tag :type="testStatusType(row.testStatus)" size="small">
                {{ testStatusLabel(row.testStatus) }}
                <span v-if="row.lastLatencyMs != null"> · {{ row.lastLatencyMs }} ms</span>
              </el-tag>
            </el-tooltip>
            <div v-if="row.lastTestedAtUtc" class="cell-sub">{{ formatTime(row.lastTestedAtUtc, '-') }}</div>
            <div v-if="row.lastError" class="cell-sub failure-count">{{ row.lastError }}</div>
          </template>
        </el-table-column>
        <el-table-column label="使用情况" width="150" align="center" class-name="proxy-usage-column">
          <template #default="{ row }">
            <el-tag v-if="row.isGlobal" type="warning" size="small">全局</el-tag>
            <el-tag :type="proxyIsUsed(row) ? 'success' : 'info'" size="small">
              {{ proxyIsUsed(row) ? '使用中' : '未使用' }}
            </el-tag>
            <el-button v-if="row.managedWgcfProfile && row.id > 0" class="proxy-account-count" link type="primary" @click="boundAccountsDialog?.open(row)">{{ row.accountCount || 0 }} 个绑定账号</el-button>
            <div v-else class="cell-sub">{{ proxyUsageCount(row) }} 个账号</div>
            <div v-if="row.managedWgcfProfile && row.isGlobal" class="cell-sub">共 {{ proxyUsageCount(row) }} 个账号使用</div>
          </template>
        </el-table-column>
        <el-table-column label="操作" width="104" align="center" fixed="right" class-name="proxy-actions-column">
          <template #default="{ row }">
            <el-dropdown trigger="click" placement="bottom-end" :teleported="true" :persistent="false">
              <el-button class="proxy-menu-button" :aria-label="`操作：${row.name}`" :loading="testingIds.has(row.id) || (row.wgcfProfile ? wgcfBusy(row.wgcfProfile) || deletingProfiles.has(row.managedWgcfProfile) : deletingIds.has(row.id))">操作<el-icon><ArrowDown /></el-icon></el-button>
              <template #dropdown><el-dropdown-menu>
                <el-dropdown-item :icon="Edit" :disabled="row.id <= 0 || renameDialog.saving || deletingIds.has(row.id) || deletingProfiles.has(row.managedWgcfProfile)" aria-label="重命名" @click="openRename(row)">重命名</el-dropdown-item>
                <template v-if="row.wgcfProfile">
                  <el-dropdown-item v-if="row.wgcfProfile.phase === 'failed'" :icon="RefreshRight" :disabled="wgcfUnavailable(row.wgcfProfile)" aria-label="继续创建此出口" @click="wgcfWarpPanel?.operate(row.wgcfProfile, 'resume')"><div>继续创建此出口</div></el-dropdown-item>
                  <el-dropdown-item v-else-if="!row.wgcfProfile.desired" :icon="VideoPlay" :disabled="wgcfUnavailable(row.wgcfProfile) || !row.wgcfProfile.generated || row.wgcfProfile.phase === 'creating'" aria-label="启动出口" @click="wgcfWarpPanel?.operate(row.wgcfProfile, 'start')"><div>启动出口</div></el-dropdown-item>
                  <el-dropdown-item v-else :icon="SwitchButton" :disabled="wgcfUnavailable(row.wgcfProfile) || proxyIsUsed(row) || row.wgcfProfile.phase === 'creating'" aria-label="停止出口" @click="wgcfWarpPanel?.operate(row.wgcfProfile, 'stop')"><div>停止出口<small v-if="proxyIsUsed(row)" class="proxy-menu-reason">请先解绑账号，并停用或切换全局代理</small></div></el-dropdown-item>
                  <el-dropdown-item :icon="Connection" :disabled="!!testSkipReason(row)" aria-label="检测出口 IP" @click="wgcfWarpPanel?.operate(row.wgcfProfile, 'test')"><div>检测出口 IP</div></el-dropdown-item>
                  <el-dropdown-item v-if="row.id > 0" :icon="User" aria-label="已绑定账号" @click="boundAccountsDialog?.open(row)">已绑定账号（{{ row.accountCount || 0 }}）</el-dropdown-item>
                  <el-dropdown-item :icon="CirclePlus" :disabled="wgcfUnavailable(row.wgcfProfile) || !wgcfWarpPanel?.canBind(row.wgcfProfile)" aria-label="添加绑定账号" @click="wgcfWarpPanel?.openBind(row.wgcfProfile)"><div>添加绑定账号</div></el-dropdown-item>
                  <el-dropdown-item divided :icon="Delete" :disabled="!!proxyDeleteReason(row)" aria-label="删除出口" @click="removeProxy(row)"><div>删除出口<small v-if="proxyDeleteReason(row)" class="proxy-menu-reason">{{ proxyDeleteReason(row) }}</small></div></el-dropdown-item>
                </template>
                <template v-else-if="row.managedWgcfProfile">
                  <el-dropdown-item :icon="User" :disabled="row.id <= 0" @click="boundAccountsDialog?.open(row)">已绑定账号</el-dropdown-item>
                  <el-dropdown-item divided :icon="Delete" disabled aria-label="删除出口"><div>删除出口<small v-if="proxyDeleteReason(row)" class="proxy-menu-reason">{{ proxyDeleteReason(row) }}</small></div></el-dropdown-item>
                </template>
                <el-dropdown-item v-else-if="row.kind === 'warp'" :icon="Delete" :disabled="!!proxyDeleteReason(row)" aria-label="删除旧出口" @click="removeProxy(row)">
                  <div>删除旧出口<small v-if="proxyDeleteReason(row)" class="proxy-menu-reason">{{ proxyDeleteReason(row) }}</small></div>
                </el-dropdown-item>
                <template v-else>
                  <el-dropdown-item :icon="VideoPlay"
                      :disabled="testingIds.has(row.id) || deletingIds.has(row.id) || !row.isEnabled"
                      title="检测出口 IP"
                      @click="testProxy(row)"><div>检测出口 IP</div></el-dropdown-item>
                  <el-dropdown-item :icon="Edit"
                      :disabled="deletingIds.has(row.id)"
                      title="编辑代理"
                      @click="openEdit(row)"><div>编辑代理</div></el-dropdown-item>
                  <el-dropdown-item divided :icon="Delete"
                      :disabled="deletingIds.has(row.id) || testingIds.has(row.id)"
                      title="删除出口"
                      @click="removeProxy(row)"><div>删除出口</div></el-dropdown-item>
                </template>
              </el-dropdown-menu></template>
            </el-dropdown>
          </template>
        </el-table-column>
        <template #empty>
          <el-empty :description="proxyRows.length ? '当前筛选下没有代理' : '暂无代理'" />
        </template>
      </el-table>
      <el-alert v-if="!batchTesting && testFailures.length" title="以下代理检测失败或已跳过" type="warning" @close="testFailures = []">
        <ul><li v-for="(failure, index) in testFailures" :key="index">{{ failure }}</li></ul>
      </el-alert>
      <el-alert v-if="deleteFailures.length" title="以下代理未删除，请处理原因后重试" type="warning" :closable="false">
        <ul><li v-for="failure in deleteFailures" :key="failure">{{ failure }}</li></ul>
      </el-alert>
    </el-card>

    <el-dialog
      v-model="batchCategoryDialog.visible"
      title="批量设置代理分类"
      width="min(440px, calc(100vw - 24px))"
      :close-on-click-modal="!batchCategoryDialog.saving"
      :close-on-press-escape="!batchCategoryDialog.saving"
      :show-close="!batchCategoryDialog.saving"
    >
      <el-form label-position="top" :disabled="batchCategoryDialog.saving">
        <el-form-item :label="`已选择 ${batchCategoryDialog.proxyIds.length} 个代理`">
          <el-select v-model="batchCategoryDialog.categoryId" class="full" clearable placeholder="未分类">
            <el-option
              v-for="category in proxyCategories"
              :key="category.id"
              :label="category.name"
              :value="category.id"
            />
          </el-select>
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button :disabled="batchCategoryDialog.saving" @click="batchCategoryDialog.visible = false">取消</el-button>
        <el-button type="primary" :loading="batchCategoryDialog.saving" @click="saveBatchCategory">保存</el-button>
      </template>
    </el-dialog>

    <el-dialog
      v-model="categoryManagerDialog.visible"
      title="代理分类管理"
      width="min(620px, calc(100vw - 24px))"
    >
      <div class="category-manager-toolbar">
        <el-button type="primary" :icon="CirclePlus" @click="openCategoryEditor()">新增分类</el-button>
      </div>
      <el-table v-loading="categoryManagerDialog.loading" :data="proxyCategories" row-key="id" max-height="420">
        <el-table-column label="分类" min-width="160">
          <template #default="{ row }">
            <el-tag size="small" effect="plain" :style="categoryTagStyle(row)">{{ row.name }}</el-tag>
          </template>
        </el-table-column>
        <el-table-column prop="description" label="说明" min-width="200">
          <template #default="{ row }">{{ row.description || '-' }}</template>
        </el-table-column>
        <el-table-column label="代理数" width="90" align="center">
          <template #default="{ row }">{{ categoryProxyCount(row) }}</template>
        </el-table-column>
        <el-table-column label="操作" width="100" align="right">
          <template #default="{ row }">
            <el-button link type="primary" :icon="Edit" title="编辑分类" @click="openCategoryEditor(row)" />
            <el-button link type="danger" :icon="Delete" title="删除分类" @click="removeCategory(row)" />
          </template>
        </el-table-column>
        <template #empty>
          <el-empty description="暂无分类" />
        </template>
      </el-table>
    </el-dialog>

    <el-dialog
      v-model="categoryEditorDialog.visible"
      :title="categoryEditorDialog.id ? '编辑代理分类' : '新增代理分类'"
      width="min(440px, calc(100vw - 24px))"
      append-to-body
      :close-on-click-modal="!categoryEditorDialog.saving"
      :close-on-press-escape="!categoryEditorDialog.saving"
      :show-close="!categoryEditorDialog.saving"
      @closed="resetCategoryEditor"
    >
      <el-form :model="categoryEditorDialog.form" label-position="top" :disabled="categoryEditorDialog.saving">
        <el-form-item label="分类名称" required>
          <el-input v-model="categoryEditorDialog.form.name" maxlength="40" placeholder="例如：美国住宅" />
        </el-form-item>
        <el-form-item label="标签颜色">
          <el-color-picker v-model="categoryEditorDialog.form.color" />
        </el-form-item>
        <el-form-item label="说明">
          <el-input
            v-model="categoryEditorDialog.form.description"
            type="textarea"
            :rows="3"
            maxlength="200"
            show-word-limit
          />
        </el-form-item>
      </el-form>
      <template #footer>
        <el-button :disabled="categoryEditorDialog.saving" @click="categoryEditorDialog.visible = false">取消</el-button>
        <el-button type="primary" :loading="categoryEditorDialog.saving" @click="saveCategory">保存</el-button>
      </template>
    </el-dialog>

    <el-dialog
      v-model="proxyDialog.visible"
      class="proxy-editor-dialog"
      :title="proxyDialog.id ? '编辑代理' : '新增代理'"
      width="min(620px, calc(100vw - 24px))"
      append-to-body
      :before-close="beforeProxyDialogClose"
      :close-on-click-modal="!proxyDialog.saving"
      :close-on-press-escape="!proxyDialog.saving"
      :show-close="!proxyDialog.saving"
      @closed="resetProxyDialog"
    >
      <el-form :model="proxyDialog.form" label-position="top" :disabled="proxyDialog.saving">
        <el-form-item label="代理类型" prop="kind" required>
          <el-radio-group v-model="proxyDialog.form.kind" @change="onProxyKindChange">
            <el-radio-button value="manual">普通代理</el-radio-button>
            <el-radio-button value="wireguard_warp">外部 WireGuard WARP</el-radio-button>
            <el-radio-button value="resin">Resin 动态代理</el-radio-button>
          </el-radio-group>
        </el-form-item>
        <el-alert
          v-if="proxyDialog.form.kind === 'wireguard_warp'"
          class="mb-3"
          type="info"
          :closable="false"
          show-icon
          title="面板只管理 HTTP/SOCKS 监听，不管理宿主 WireGuard"
          description="请先在面板外运行 wg/gost 等服务，并填写它暴露给面板容器访问的 HTTP 或 SOCKS5 地址；保存后检测会要求 Cloudflare Trace 返回 WARP 已启用。"
        />
        <div class="form-grid">
          <el-form-item label="名称" prop="name" required>
            <el-input v-model="proxyDialog.form.name" maxlength="80" placeholder="例如：香港 Socks5" />
          </el-form-item>
          <el-form-item label="分类">
            <el-select v-model="proxyDialog.form.categoryId" class="full" clearable filterable placeholder="未分类">
              <el-option
                v-for="category in proxyCategories"
                :key="category.id"
                :label="category.name"
                :value="category.id"
              />
            </el-select>
          </el-form-item>
          <el-form-item label="协议" prop="protocol" required>
            <el-select v-model="proxyDialog.form.protocol" class="full">
              <el-option label="SOCKS5" value="socks5" />
              <el-option label="HTTP" value="http" />
              <el-option v-if="proxyDialog.form.kind === 'manual'" label="MTProto" value="mtproto" />
            </el-select>
          </el-form-item>
          <el-form-item label="主机" prop="host" required>
            <el-input v-model="proxyDialog.form.host" placeholder="proxy.example.com" />
          </el-form-item>
          <el-form-item label="端口" prop="port" required>
            <el-input-number v-model="proxyDialog.form.port" :min="1" :max="65535" controls-position="right" class="full" />
          </el-form-item>
          <el-form-item :label="proxyDialog.form.kind === 'resin' ? '用户名（自动生成）' : '用户名'">
            <el-input
              v-model="proxyDialog.form.username"
              autocomplete="off"
              :disabled="proxyDialog.form.kind === 'resin'"
              :placeholder="proxyDialog.form.kind === 'resin'
                ? '由 Platform 和账号 ID 自动生成'
                : '留空表示不使用用户名'"
            />
          </el-form-item>
          <el-form-item :label="proxyDialog.form.kind === 'resin' ? 'Proxy Token' : '密码'">
            <div class="credential-field">
              <el-input
                v-model="proxyDialog.form.password"
                type="password"
                show-password
                autocomplete="new-password"
                :disabled="proxyDialog.form.clearPassword"
                :placeholder="proxyDialog.hasPassword
                  ? (proxyDialog.form.kind === 'resin' ? '留空保持原 Token' : '留空保持原密码')
                  : (proxyDialog.form.kind === 'resin' ? '可留空，需与 Resin 配置一致' : '')"
              />
              <el-checkbox
                v-if="proxyDialog.id && proxyDialog.hasPassword"
                v-model="proxyDialog.form.clearPassword"
              >
                清除已保存的{{ proxyDialog.form.kind === 'resin' ? ' Proxy Token' : '密码' }}
              </el-checkbox>
            </div>
          </el-form-item>
        </div>
        <el-form-item v-if="proxyDialog.form.protocol === 'mtproto'" label="MTProto Secret" required>
          <el-input
            v-model="proxyDialog.form.secret"
            type="password"
            show-password
            :placeholder="proxyDialog.hasSecret ? '留空保持原 Secret' : ''"
          />
        </el-form-item>
        <template v-if="proxyDialog.form.kind === 'resin'">
          <el-divider content-position="left">Resin 配置</el-divider>
          <div class="resin-project-reference">
            <span>开源项目：</span>
            <el-link
              type="primary"
              href="https://github.com/Resinat/Resin"
              target="_blank"
              rel="noopener noreferrer"
            >
              Resinat/Resin
            </el-link>
          </div>
          <el-alert
            title="需要 Resin RESIN_AUTH_VERSION=V1；账号身份由面板自动保持稳定"
            type="info"
            :closable="false"
            show-icon
            class="mb-3"
          />
          <div class="form-grid">
            <el-form-item label="平台标识" required>
              <el-input v-model="proxyDialog.form.resinPlatform" placeholder="telegram-panel" />
            </el-form-item>
            <el-form-item label="管理地址">
              <el-input v-model="proxyDialog.form.resinAdminUrl" placeholder="留空表示不配置管理地址" />
            </el-form-item>
          </div>
          <el-form-item label="管理令牌">
            <div class="credential-field">
              <el-input
                v-model="proxyDialog.form.resinAdminToken"
                type="password"
                show-password
                autocomplete="new-password"
                :disabled="proxyDialog.form.clearResinAdminToken"
                :placeholder="proxyDialog.hasResinAdminToken ? '留空保持原令牌' : ''"
              />
              <el-checkbox
                v-if="proxyDialog.id && proxyDialog.hasResinAdminToken"
                v-model="proxyDialog.form.clearResinAdminToken"
              >
                清除已保存的管理令牌
              </el-checkbox>
            </div>
          </el-form-item>
        </template>
        <div class="form-options">
          <el-switch v-model="proxyDialog.form.isEnabled" active-text="启用代理" />
          <el-checkbox v-model="proxyDialog.form.testAfterSave">保存后检测出口</el-checkbox>
        </div>
      </el-form>
      <template #footer>
        <el-button :disabled="proxyDialog.saving" @click="closeProxyDialog">取消</el-button>
        <el-button type="primary" :loading="proxyDialog.saving" @click="saveProxy">保存</el-button>
      </template>
    </el-dialog>

    <el-dialog
      v-model="importDialog.visible"
      title="批量导入代理"
      width="min(620px, calc(100vw - 24px))"
      :before-close="beforeImportDialogClose"
      :close-on-click-modal="!importDialog.importing"
      :close-on-press-escape="!importDialog.importing"
      :show-close="!importDialog.importing"
      @closed="resetImportDialog"
    >
      <el-form label-position="top" :disabled="importDialog.importing">
        <el-form-item label="代理文本">
          <el-input
            v-model="importDialog.text"
            type="textarea"
            :rows="10"
            placeholder="每行一个代理，例如 socks5://user:password@host:port；外部 WireGuard WARP 可用 wg-warp+socks5://127.0.0.1:1080 或 wg-warp+http://127.0.0.1:8080"
          />
        </el-form-item>
        <el-checkbox v-model="importDialog.testAfterImport">导入后逐个检测出口</el-checkbox>
      </el-form>
      <template #footer>
        <el-button :disabled="importDialog.importing" @click="closeImportDialog">取消</el-button>
        <el-button type="primary" :loading="importDialog.importing" @click="importProxyText">导入</el-button>
      </template>
    </el-dialog>

  </div>
</template>

<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, reactive, ref, shallowRef } from 'vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import {
  ArrowDown,
  CirclePlus,
  CollectionTag,
  Connection,
  Delete,
  Edit,
  FolderOpened,
  MagicStick,
  Refresh,
  RefreshRight,
  Setting,
  SwitchButton,
  User,
  Upload,
  VideoPlay,
} from '@element-plus/icons-vue'
import { panelApi } from '@/api/panel'
import { useLatestRequest, type RequestMode } from '@/utils/useLatestRequest'
import { extractApiErrorMessage } from '@/api/client'
import WgcfWarpPanel from '@/components/WgcfWarpPanel.vue'
import ProxyBoundAccountsDialog from '@/components/ProxyBoundAccountsDialog.vue'
import type {
  GlobalProxySettings,
  NetworkEgress,
  OutboundProxy,
  ProxyCategory,
  ProxyKind,
  ProxyProtocol,
  GlobalProxySourceMode,
  SaveOutboundProxyRequest,
  SaveGlobalProxySettingsRequest,
  WgcfRuntimeStatus,
  WgcfProfile,
} from '@/api/types'
import { canShareProxy, mergeProxyRows, wgcfPhaseLabel, wgcfRuntimeLabel } from '@/utils/proxyRows'
import type { ProxyTableRow } from '@/utils/proxyRows'
import { formatTime } from '@/utils/format'
import { ipVersionLabel, isWarpConnected, warpStatusLabel } from '@/utils/networkEgress'

const { loading, run: loadProxyList } = useLatestRequest()
const egressLoading = ref(false)
const proxies = shallowRef<OutboundProxy[]>([])
const proxyCategories = ref<ProxyCategory[]>([])
const usageFilter = ref<'all' | 'used' | 'unused'>('all')
const categoryFilter = ref<number | 'all' | 'uncategorized'>('all')
const selectedProxies = ref<ProxyTableRow[]>([])
const proxyTableRef = ref<{ clearSelection: () => void } | null>(null)
const panelEgress = ref<NetworkEgress | null>(null)
const panelEgressError = ref('')
const globalProxy = ref<GlobalProxySettings | null>(null)
const globalProxyLoading = ref(false)
const globalProxyError = ref('')
const wgcfStatus = shallowRef<WgcfRuntimeStatus | null>(null)
const wgcfError = ref('')
const proxyCategoryLoading = ref(false)
const testingIds = reactive(new Set<number>())
const renameDialog = reactive({ visible: false, saving: false, id: 0, name: '', error: '' })
const deletingIds = reactive(new Set<number>())
const deletingProfiles = reactive(new Set<string>())
const deleteFailures = ref<string[]>([])
const batchDeleting = ref(false)
const batchTesting = ref(false)
const testedCount = ref(0)
const testTotal = ref(0)
const testFailures = ref<string[]>([])
const batchDisabled = computed(() => !selectedProxies.value.length || loading.value || batchDeleting.value || batchTesting.value)
const AUTO_STATUS_REFRESH_MS = 30_000
let autoStatusRefreshTimer: ReturnType<typeof setInterval> | null = null
let panelEgressOperationToken = 0
let globalProxyOperationToken = 0
let proxySaveOperationToken = 0
let proxyImportOperationToken = 0

type DialogCloseDone = () => void

const blankGlobalProxyForm = (): SaveGlobalProxySettingsRequest => ({
  enabled: false,
  sourceMode: 'existing',
  proxyId: null,
  protocol: 'socks5',
  server: '',
  port: 1080,
  username: '',
  password: '',
  secret: '',
  clearPassword: false,
})

const globalProxyDialog = reactive({
  visible: false,
  saving: false,
  hasPassword: false,
  hasSecret: false,
  form: blankGlobalProxyForm(),
})

const batchCategoryDialog = reactive({
  visible: false,
  saving: false,
  categoryId: null as number | null,
  proxyIds: [] as number[],
})

const categoryManagerDialog = reactive({
  visible: false,
  loading: false,
})

const categoryEditorDialog = reactive({
  visible: false,
  saving: false,
  id: null as number | null,
  form: {
    name: '',
    color: '#409eff' as string | null,
    description: '',
  },
})

const blankProxyForm = (): SaveOutboundProxyRequest => ({
  name: '',
  kind: 'manual',
  protocol: 'socks5',
  host: '',
  port: 1080,
  username: '',
  password: '',
  clearPassword: false,
  secret: '',
  resinPlatform: '',
  resinAdminUrl: '',
  resinAdminToken: '',
  clearResinAdminToken: false,
  categoryId: null,
  isEnabled: true,
  testAfterSave: true,
})

const proxyDialog = reactive({
  visible: false,
  saving: false,
  id: null as number | null,
  hasPassword: false,
  hasSecret: false,
  hasResinAdminToken: false,
  selectForGlobal: false,
  form: blankProxyForm(),
})

const importDialog = reactive({
  visible: false,
  importing: false,
  text: '',
  testAfterImport: false,
})

const wgcfWarpPanel = ref<InstanceType<typeof WgcfWarpPanel> | null>(null)
const boundAccountsDialog = ref<InstanceType<typeof ProxyBoundAccountsDialog> | null>(null)
async function refreshBindings() {
  const results = await Promise.allSettled([loadProxies('quiet'), wgcfWarpPanel.value?.loadStatus()])
  if (results.some((result) => result.status === 'rejected')) ElMessage.warning('账号绑定已处理，代理列表刷新失败，请手动刷新')
}
const lightweightWarpAvailable = computed(() => !!wgcfStatus.value?.available && !wgcfError.value)
const proxyRows = computed(() => mergeProxyRows(proxies.value, wgcfStatus.value?.profiles ?? []))
const usageCounts = computed(() => {
  const used = proxyRows.value.filter(proxyIsUsed).length
  return { all: proxyRows.value.length, used, unused: proxyRows.value.length - used }
})
const filteredProxies = computed(() => proxyRows.value.filter((proxy) => {
  if (usageFilter.value === 'used' && !proxyIsUsed(proxy)) return false
  if (usageFilter.value === 'unused' && proxyIsUsed(proxy)) return false
  if (categoryFilter.value === 'uncategorized' && proxy.category) return false
  if (typeof categoryFilter.value === 'number' && proxy.category?.id !== categoryFilter.value) return false
  return true
}))
const globalProxyGroups = computed(() => ([
  { kind: 'wgcf' as const, label: '轻量 WARP（可共享）', items: proxies.value.filter((proxy) => !!proxy.managedWgcfProfile && canShareProxy(proxy, wgcfStatus.value)) },
  { kind: 'wireguard_warp' as const, label: '外部 WireGuard WARP', items: proxies.value.filter((proxy) => proxy.kind === 'wireguard_warp' && !proxy.managedWgcfProfile) },
  { kind: 'manual' as const, label: '普通代理', items: proxies.value.filter((proxy) => proxy.kind === 'manual') },
  { kind: 'resin' as const, label: 'Resin 动态代理', items: proxies.value.filter((proxy) => proxy.kind === 'resin') },
]).filter((group) => group.items.length > 0))
const globalSelectedProxy = computed(() => proxies.value.find(
  (proxy) => proxy.id === globalProxyDialog.form.proxyId,
) ?? null)
const globalProxyLabel = computed(() => {
  if (globalProxyLoading.value && !globalProxy.value) return '读取中'
  if (globalProxyError.value) return '读取失败'
  if (!globalProxy.value?.enabled) return '未启用'
  if (globalProxy.value.sourceMode === 'existing') {
    return globalProxy.value.proxyName
      || proxies.value.find((proxy) => proxy.id === globalProxy.value?.proxyId)?.name
      || '已有代理'
  }
  return protocolLabel(globalProxy.value.protocol)
})
const globalProxyHelp = computed(() => {
  if (globalProxyError.value) return globalProxyError.value
  if (!globalProxy.value?.enabled) return '尚未启用账号全局代理，点击进行配置'
  if (globalProxy.value.sourceMode === 'existing') {
    const selected = proxies.value.find((proxy) => proxy.id === globalProxy.value?.proxyId)
    return selected
      ? `${kindLabel(selected.kind)} · ${selected.name} · ${selected.host}:${selected.port}`
      : globalProxy.value.proxyName
        ? `${globalProxy.value.proxyKind ? kindLabel(globalProxy.value.proxyKind) : '已有代理'} · ${globalProxy.value.proxyName}`
        : '当前引用的已有代理不可用，请重新选择'
  }
  return `${protocolLabel(globalProxy.value.protocol)} · ${globalProxy.value.server}:${globalProxy.value.port}`
})

const panelEgressText = computed(() => {
  if (egressLoading.value) return '检测中'
  if (panelEgressError.value) return '检测失败'
  if (!panelEgress.value) return '尚未检测'
  if (!panelEgress.value.success) return '检测失败'
  return panelEgress.value.ip || '未知'
})

const panelEgressMeta = computed(() => {
  if (egressLoading.value) return '正在检测网络出口'
  if (panelEgressError.value) return panelEgressError.value
  return [ipVersionLabel(panelEgress.value?.ip), egressLocation(panelEgress.value)]
    .filter(Boolean)
    .join(' · ')
})

const panelWarpStatusHelp = computed(() => {
  const status = panelEgress.value?.warpStatus
  if (isWarpConnected(status)) {
    return '这里只表示面板服务自身的公网出口已使用 Cloudflare WARP；下方代理仍会分别检测。'
  }
  return '“未使用 WARP”只表示面板服务自身直连，不代表下方独立 WARP 代理失效。'
})

function normalizeOptional(value?: string | null) {
  const normalized = value?.trim()
  return normalized || null
}

function kindLabel(kind: ProxyKind) {
  if (kind === 'wireguard_warp') return 'WireGuard WARP'
  if (kind === 'resin') return 'Resin'
  if (kind === 'warp') return '旧 WARP'
  return '普通'
}

function kindTagType(kind: ProxyKind) {
  if (kind === 'warp') return 'success'
  if (kind === 'wireguard_warp') return 'primary'
  if (kind === 'resin') return 'warning'
  return 'info'
}

function protocolLabel(protocol: ProxyProtocol) {
  if (protocol === 'socks5') return 'SOCKS5'
  if (protocol === 'mtproto') return 'MTProto'
  return 'HTTP'
}

function testStatusLabel(status?: string | null) {
  const value = status?.toLowerCase()
  if (value === 'success' || value === 'ok' || value === 'passed') return '可用'
  if (value === 'testing' || value === 'pending') return '检测中'
  if (value === 'fail' || value === 'failed' || value === 'error') return '失败'
  return '未检测'
}

function testStatusType(status?: string | null) {
  const value = status?.toLowerCase()
  if (value === 'success' || value === 'ok' || value === 'passed') return 'success'
  if (value === 'testing' || value === 'pending') return 'warning'
  if (value === 'fail' || value === 'failed' || value === 'error') return 'danger'
  return 'info'
}

function warpProxyStatusType(status?: string | null) {
  if (!status) return 'info'
  return isWarpConnected(status) ? 'success' : 'danger'
}

function egressIpText(proxy: OutboundProxy) {
  if (proxy.egressIp) return proxy.egressIp
  const status = proxy.testStatus?.toLowerCase()
  return status === 'fail' || status === 'failed' || status === 'error'
    ? '检测失败'
    : '尚未检测'
}

function proxyUsageCount(proxy: OutboundProxy) {
  return proxy.usageCount ?? proxy.accountCount ?? 0
}

function proxyIsUsed(proxy: OutboundProxy) {
  return !!proxy.isGlobal || !!proxy.isInUse || proxyUsageCount(proxy) > 0 || (proxy.accountCount ?? 0) > 0
}

function egressIpVersion(proxy: OutboundProxy) {
  return ipVersionLabel(proxy.egressIp)
}

function egressRegionText(proxy: OutboundProxy) {
  return [proxy.egressCountry, proxy.egressCity].filter(Boolean).join(' / ') || '未知'
}

function categoryTagStyle(category: ProxyCategory) {
  if (!category.color) return undefined
  return { borderColor: category.color, color: category.color }
}

function categoryProxyCount(category: ProxyCategory) {
  return category.proxyCount ?? proxies.value.filter((proxy) => proxy.category?.id === category.id).length
}

function isSelectableProxy(proxy: OutboundProxy) {
  return proxy.id > 0 || !!proxy.managedWgcfProfile
}

function onProxySelectionChange(rows: ProxyTableRow[]) {
  selectedProxies.value = rows.filter(isSelectableProxy)
}

function egressLocation(egress?: NetworkEgress | null) {
  if (!egress) return '尚未检测网络出口'
  if (!egress.success) return egress.error || '无法获取出口信息'
  return [egress.country, egress.city, egress.isp].filter(Boolean).join(' / ') || '位置未知'
}

function beforeProxyDialogClose(done: DialogCloseDone) {
  if (proxyDialog.saving) return
  resetProxyDialog()
  done()
}

function beforeGlobalProxyDialogClose(done: DialogCloseDone) {
  if (globalProxyDialog.saving) return
  resetGlobalProxyDialog()
  done()
}

function beforeImportDialogClose(done: DialogCloseDone) {
  if (importDialog.importing) return
  resetImportDialog()
  done()
}


async function loadProxies(mode: RequestMode = 'manual') {
  await loadProxyList(panelApi.proxies, result => { proxies.value = result }, mode)
}

async function loadPanelEgress() {
  const operationToken = ++panelEgressOperationToken
  egressLoading.value = true
  panelEgressError.value = ''
  try {
    const result = await panelApi.networkEgress()
    if (operationToken === panelEgressOperationToken) panelEgress.value = result
  } catch (error) {
    if (operationToken === panelEgressOperationToken) {
      panelEgress.value = null
      panelEgressError.value = error instanceof Error ? error.message : '无法检测面板公网出口'
    }
  } finally {
    if (operationToken === panelEgressOperationToken) egressLoading.value = false
  }
}

async function loadProxyCategories(showLoading = false) {
  if (showLoading) categoryManagerDialog.loading = true
  proxyCategoryLoading.value = true
  try {
    proxyCategories.value = await panelApi.proxyCategories()
  } finally {
    proxyCategoryLoading.value = false
    if (showLoading) categoryManagerDialog.loading = false
  }
}

async function loadGlobalProxy(showLoading = true) {
  const operationToken = ++globalProxyOperationToken
  if (showLoading) globalProxyLoading.value = true
  globalProxyError.value = ''
  try {
    const result = await panelApi.globalProxySettings()
    if (operationToken !== globalProxyOperationToken) return false
    globalProxy.value = result
    return true
  } catch (error) {
    if (operationToken === globalProxyOperationToken) {
      globalProxyError.value = error instanceof Error ? error.message : '无法读取全局代理配置'
    }
    return false
  } finally {
    if (operationToken === globalProxyOperationToken) globalProxyLoading.value = false
  }
}

async function refreshAll() {
  await Promise.allSettled([loadProxies(), loadProxyCategories(), loadGlobalProxy(), wgcfWarpPanel.value?.loadStatus()])
}

function openBatchCategory() {
  if (selectedProxies.value.length === 0 || batchCategoryDialog.saving || selectedProxies.value.some((proxy) => proxy.id <= 0 || !isSelectableProxy(proxy))) return
  batchCategoryDialog.proxyIds = selectedProxies.value.map((proxy) => proxy.id)
  batchCategoryDialog.categoryId = null
  batchCategoryDialog.visible = true
}

async function saveBatchCategory() {
  if (batchCategoryDialog.saving || batchCategoryDialog.proxyIds.length === 0) return
  const proxyIds = [...batchCategoryDialog.proxyIds]
  const categoryId = batchCategoryDialog.categoryId
  batchCategoryDialog.saving = true
  try {
    const result = await panelApi.batchSetProxyCategory(proxyIds, categoryId)
    ElMessage.success(result.message || `已更新 ${proxyIds.length} 个代理的分类`)
    batchCategoryDialog.visible = false
    batchCategoryDialog.proxyIds = []
    await Promise.all([loadProxies(), loadProxyCategories()])
    proxyTableRef.value?.clearSelection()
    selectedProxies.value = []
  } finally {
    batchCategoryDialog.saving = false
  }
}

function testSkipReason(proxy: ProxyTableRow) {
  if (proxy.kind === 'warp') return '旧出口待迁移'
  if (proxy.protocol === 'mtproto') return 'MTProto 不支持出口 IP 检测'
  if (proxy.id <= 0) return '出口尚未创建完成'
  if (!proxy.isEnabled) return '已停用'
  if (testingIds.has(proxy.id) || deletingIds.has(proxy.id)) return '正在操作'
  if (proxy.managedWgcfProfile) {
    const profile = proxy.wgcfProfile
    if (!profile || wgcfUnavailable(profile) || !['ready', 'verifying'].includes(profile.phase) || !profile.desired || profile.runtime !== 'listening')
      return '轻量出口尚未就绪'
  }
  return ''
}

async function testSelectedProxies() {
  if (batchDisabled.value) return
  const selected = [...selectedProxies.value]
  testFailures.value = []
  batchTesting.value = true
  testedCount.value = 0
  testTotal.value = selected.length
  let passed = 0
  let skipped = 0
  try {
    // 固定本次勾选范围，每批发送前重新读取状态，跳过等待期间已停用或移除的出口。
    for (let offset = 0; offset < selected.length; offset += 4) {
      const rows = new Map(proxyRows.value.map(row => [row.rowKey, row]))
      const targets = new Map<number, string>()
      for (const item of selected.slice(offset, offset + 4)) {
        const current = rows.get(item.rowKey)
        const reason = current ? testSkipReason(current) : '代理已移除'
        if (!current || reason) {
          testFailures.value.push(`${current?.name ?? item.name}：跳过，${reason}`)
          skipped++
          testedCount.value++
        } else targets.set(current.id, current.name)
      }
      const batch = [...targets.keys()]
      if (!batch.length) continue
      batch.forEach(id => testingIds.add(id))
      try {
        const result = await panelApi.batchTestProxies(batch)
        for (const item of result.items) {
          if (item.success) passed++
          else testFailures.value.push(`${targets.get(item.proxyId)}：${item.error || item.summary}`)
        }
      } catch {
        for (const id of batch) testFailures.value.push(`${targets.get(id)}：未取得检测结果`)
      } finally {
        batch.forEach(id => testingIds.delete(id))
        testedCount.value += batch.length
      }
    }
    if (skipped === selected.length) {
      ElMessage.warning('所选代理均已跳过，详情见列表下方')
      return
    }
    const refreshed = await Promise.allSettled([loadProxies('quiet'), wgcfWarpPanel.value?.loadStatus()])
    if (refreshed.some(result => result.status === 'rejected') || wgcfError.value)
      ElMessage.warning('检测已完成，列表刷新失败，请刷新页面状态')
    if (testFailures.value.length) ElMessage.warning(`通过 ${passed} 个，失败 ${selected.length - skipped - passed} 个，跳过 ${skipped} 个，详情见列表下方`)
    else ElMessage.success(`已检测 ${passed} 个代理，全部通过`)
  } finally {
    batchTesting.value = false
  }
}

async function removeSelectedProxies() {
  if (batchDeleting.value || selectedProxies.value.length === 0) return
  if (selectedProxies.value.some((proxy) => !isSelectableProxy(proxy))) return
  const selected = selectedProxies.value.map((selected) => proxyRows.value.find((row) => row.rowKey === selected.rowKey) ?? selected)
  const proxyIds = selected.map((proxy) => proxy.id)
  try {
    await ElMessageBox.confirm(
      `确定删除选中的 ${proxyIds.length} 个代理吗？占用中的项目会保留。WARP 会停止进程并删除本地记录与注册材料，不会注销 Cloudflare 账户。`,
      '确认批量删除',
      { type: 'warning', confirmButtonText: '批量删除', cancelButtonText: '取消' },
    )
  } catch {
    return
  }

  if (batchDeleting.value) return
  batchDeleting.value = true
  deleteFailures.value = []
  let success = 0
  try {
    for (const proxy of selected) {
      try {
        const current = proxyRows.value.find((row) => row.rowKey === proxy.rowKey) ?? proxy
        await deleteProxyItem(current)
        success++
      }
      catch (error) { deleteFailures.value.push(`${proxy.name}：${deleteErrorMessage(error)}`) }
    }
    if (deleteFailures.value.length) ElMessage.warning(`已删除 ${success} 个，${deleteFailures.value.length} 个未删除，详情见列表下方`)
    else ElMessage.success(`已删除 ${success} 个代理`)
  } finally {
    await Promise.allSettled([loadProxies(), loadProxyCategories(), wgcfWarpPanel.value?.loadStatus()])
    proxyTableRef.value?.clearSelection()
    selectedProxies.value = []
    batchDeleting.value = false
  }
}

async function openCategoryManager() {
  categoryManagerDialog.visible = true
  await loadProxyCategories(true)
}

function resetCategoryEditor() {
  categoryEditorDialog.id = null
  categoryEditorDialog.form = {
    name: '',
    color: '#409eff',
    description: '',
  }
}

function openCategoryEditor(category?: ProxyCategory) {
  resetCategoryEditor()
  if (category) {
    categoryEditorDialog.id = category.id
    categoryEditorDialog.form = {
      name: category.name,
      color: category.color || '#409eff',
      description: category.description || '',
    }
  }
  categoryEditorDialog.visible = true
}

async function saveCategory() {
  if (categoryEditorDialog.saving) return
  const name = categoryEditorDialog.form.name.trim()
  if (!name) {
    ElMessage.warning('请填写分类名称')
    return
  }
  const duplicated = proxyCategories.value.some((category) => (
    category.id !== categoryEditorDialog.id
    && category.name.trim().toLocaleLowerCase() === name.toLocaleLowerCase()
  ))
  if (duplicated) {
    ElMessage.warning('已存在同名代理分类')
    return
  }

  const payload = {
    name,
    color: normalizeOptional(categoryEditorDialog.form.color),
    description: normalizeOptional(categoryEditorDialog.form.description),
  }
  categoryEditorDialog.saving = true
  try {
    if (categoryEditorDialog.id) {
      await panelApi.updateProxyCategory(categoryEditorDialog.id, payload)
      ElMessage.success('代理分类已更新')
    } else {
      await panelApi.createProxyCategory(payload)
      ElMessage.success('代理分类已创建')
    }
    categoryEditorDialog.visible = false
    resetCategoryEditor()
    await loadProxyCategories()
  } finally {
    categoryEditorDialog.saving = false
  }
}

async function removeCategory(category: ProxyCategory) {
  try {
    await ElMessageBox.confirm(
      `确定删除代理分类“${category.name}”吗？分类标签会从代理移除，代理本身不会被删除。`,
      '确认删除分类',
      { type: 'warning', confirmButtonText: '删除', cancelButtonText: '取消' },
    )
  } catch {
    return
  }

  const result = await panelApi.deleteProxyCategory(category.id)
  ElMessage.success(result.message || '代理分类已删除')
  if (categoryFilter.value === category.id) categoryFilter.value = 'all'
  await Promise.allSettled([loadProxyCategories(), loadProxies()])
}

async function openGlobalProxyDialog() {
  if (globalProxyDialog.saving) return
  if (!await loadGlobalProxy()) {
    ElMessage.error(globalProxyError.value || '无法读取全局代理配置，请稍后重试')
    return
  }
  const current = globalProxy.value
  const sourceMode: GlobalProxySourceMode = current?.sourceMode === 'existing' || current?.proxyId
    ? 'existing'
    : current?.server
      ? 'manual'
      : 'existing'
  globalProxyDialog.hasPassword = Boolean(current?.hasPassword)
  globalProxyDialog.hasSecret = Boolean(current?.hasSecret)
  globalProxyDialog.form = current
    ? {
        enabled: current.enabled,
        sourceMode,
        proxyId: current.proxyId ?? null,
        protocol: current.protocol,
        server: current.server || '',
        port: current.port || 1080,
        username: current.username || '',
        password: '',
        secret: '',
        clearPassword: false,
      }
    : blankGlobalProxyForm()
  globalProxyDialog.visible = true
}

function resetGlobalProxyDialog() {
  globalProxyDialog.hasPassword = false
  globalProxyDialog.hasSecret = false
  globalProxyDialog.form = blankGlobalProxyForm()
}

function closeGlobalProxyDialog() {
  if (globalProxyDialog.saving) return
  resetGlobalProxyDialog()
  globalProxyDialog.visible = false
}

async function saveGlobalProxy() {
  if (globalProxyDialog.saving) return
  const form = { ...globalProxyDialog.form }
  if (form.enabled) {
    if (form.sourceMode === 'existing') {
      const selected = proxies.value.find((proxy) => proxy.id === form.proxyId)
      if (!selected) {
        ElMessage.warning('请选择一个已有代理')
        return
      }
      if (!canShareProxy(selected, wgcfStatus.value)) {
        ElMessage.warning('所选代理当前不可用，请刷新出口状态并重新选择')
        return
      }
      if (!selected.isEnabled) {
        ElMessage.warning('所选代理已停用，请先启用或选择其他代理')
        return
      }
      if (selected.kind === 'wireguard_warp' && (selected.testStatus !== 'ok' || !selected.egressIp)) {
        ElMessage.warning('外部 WireGuard WARP 端点必须先检测成功后才能作为全局代理')
        return
      }
    } else {
      if (!form.server.trim() || form.port < 1 || form.port > 65535) {
        ElMessage.warning('请填写有效的全局代理主机和端口')
        return
      }
      if (form.protocol === 'mtproto' && !form.secret.trim() && !globalProxyDialog.hasSecret) {
        ElMessage.warning('请填写 MTProxy Secret')
        return
      }
    }
  }

  const payload: SaveGlobalProxySettingsRequest = {
    ...form,
    sourceMode: form.sourceMode,
    proxyId: form.sourceMode === 'existing' ? form.proxyId : null,
    server: form.server.trim(),
    username: form.username.trim(),
    password: form.password.trim(),
    secret: form.secret.trim(),
  }
  globalProxyDialog.saving = true
  try {
    const result = await panelApi.saveGlobalProxySettings(payload)
    ElMessage.success(result.message || (payload.enabled ? '全局代理已保存' : '全局代理已停用'))
    globalProxyDialog.visible = false
    resetGlobalProxyDialog()
    await Promise.allSettled([loadGlobalProxy(), loadProxies('quiet'), wgcfWarpPanel.value?.loadStatus()])
  } finally {
    globalProxyDialog.saving = false
  }
}

function openCreate() {
  if (proxyDialog.saving) return
  proxySaveOperationToken += 1
  proxyDialog.id = null
  proxyDialog.form = blankProxyForm()
  proxyDialog.hasPassword = false
  proxyDialog.hasSecret = false
  proxyDialog.hasResinAdminToken = false
  proxyDialog.selectForGlobal = false
  proxyDialog.visible = true
}

function openProxyCreateForGlobal(kind: 'manual' | 'resin' | 'wireguard_warp') {
  openCreate()
  proxyDialog.selectForGlobal = true
  proxyDialog.form.kind = kind
  if (kind === 'resin') {
    proxyDialog.form.protocol = 'socks5'
    proxyDialog.form.resinPlatform = 'telegram-panel'
  }
}

function resetProxyDialog() {
  proxyDialog.id = null
  proxyDialog.hasPassword = false
  proxyDialog.hasSecret = false
  proxyDialog.hasResinAdminToken = false
  proxyDialog.selectForGlobal = false
  proxyDialog.form = blankProxyForm()
}

function closeProxyDialog() {
  if (proxyDialog.saving) return
  resetProxyDialog()
  proxyDialog.visible = false
}

function openRename(proxy: ProxyTableRow) {
  if (renameDialog.saving || proxy.id <= 0 || deletingIds.has(proxy.id)
    || (proxy.managedWgcfProfile && deletingProfiles.has(proxy.managedWgcfProfile))) return
  Object.assign(renameDialog, { visible: true, id: proxy.id, name: proxy.name, error: '' })
}

function closeRename() {
  if (renameDialog.saving) return
  renameDialog.visible = false
}

async function saveRename() {
  if (renameDialog.saving || !renameDialog.visible || renameDialog.id <= 0) return
  const name = renameDialog.name.trim()
  if (!name || name.length > 80) {
    renameDialog.error = '代理名称不能为空且不能超过 80 个字符'
    return
  }
  renameDialog.saving = true
  renameDialog.error = ''
  try {
    const result = await panelApi.renameProxy(renameDialog.id, { name })
    if (!result.success) throw new Error(result.message || '重命名失败')
    renameDialog.visible = false
    ElMessage.success('代理名称已更新')
    await Promise.allSettled([loadProxies('quiet'), loadGlobalProxy(false), wgcfWarpPanel.value?.loadStatus()])
  } catch (error) {
    const data = (error as { response?: { data?: unknown } })?.response?.data
    renameDialog.error = extractApiErrorMessage(data) || (error instanceof Error ? error.message : '重命名失败，请重试')
  } finally {
    renameDialog.saving = false
  }
}

function openEdit(proxy: OutboundProxy) {
  if (proxyDialog.saving || proxy.managedWgcfProfile || !isSelectableProxy(proxy)) return
  proxySaveOperationToken += 1
  proxyDialog.id = proxy.id
  proxyDialog.hasPassword = Boolean(proxy.hasPassword)
  proxyDialog.hasSecret = Boolean(proxy.hasSecret)
  proxyDialog.hasResinAdminToken = Boolean(proxy.hasResinAdminToken)
  proxyDialog.form = {
    name: proxy.name,
    kind: proxy.kind === 'resin' ? 'resin' : proxy.kind === 'wireguard_warp' ? 'wireguard_warp' : 'manual',
    protocol: proxy.protocol,
    host: proxy.host,
    port: proxy.port,
    username: proxy.username || '',
    password: '',
    clearPassword: false,
    secret: '',
    resinPlatform: proxy.resinPlatform || '',
    resinAdminUrl: proxy.resinAdminUrl || '',
    resinAdminToken: '',
    clearResinAdminToken: false,
    categoryId: proxy.category?.id ?? null,
    isEnabled: proxy.isEnabled,
    testAfterSave: false,
  }
  proxyDialog.visible = true
}

function openImportDialog() {
  if (importDialog.importing) return
  proxyImportOperationToken += 1
  resetImportDialog()
  importDialog.visible = true
}

function resetImportDialog() {
  importDialog.text = ''
  importDialog.testAfterImport = false
}

function closeImportDialog() {
  if (importDialog.importing) return
  resetImportDialog()
  importDialog.visible = false
}
function onProxyKindChange(kind: string | number | boolean | undefined) {
  if ((kind === 'resin' || kind === 'wireguard_warp') && proxyDialog.form.protocol === 'mtproto') {
    proxyDialog.form.protocol = 'socks5'
  }
}

async function saveProxy() {
  if (proxyDialog.saving) return
  const form = { ...proxyDialog.form }
  const editingId = proxyDialog.id
  const selectForGlobal = proxyDialog.selectForGlobal
  if (!form.name.trim() || !form.host.trim() || !form.port) {
    ElMessage.warning('请填写名称、主机和端口')
    return
  }
  if (form.kind === 'resin' && !form.resinPlatform?.trim()) {
    ElMessage.warning('请填写 Resin 平台标识')
    return
  }
  if (form.protocol === 'mtproto' && !form.secret?.trim() && !proxyDialog.hasSecret) {
    ElMessage.warning('请填写 MTProto Secret')
    return
  }

  const payload: SaveOutboundProxyRequest = {
    ...form,
    name: form.name.trim(),
    host: form.host.trim(),
    // 空字符串表示显式清空；null 在更新接口中表示沿用旧值。
    username: form.username?.trim() ?? '',
    password: normalizeOptional(form.password),
    clearPassword: Boolean(form.clearPassword),
    secret: normalizeOptional(form.secret),
    resinPlatform: form.kind === 'resin' ? normalizeOptional(form.resinPlatform) : null,
    resinAdminUrl: form.kind === 'resin' ? form.resinAdminUrl?.trim() ?? '' : null,
    resinAdminToken: form.kind === 'resin' ? normalizeOptional(form.resinAdminToken) : null,
    clearResinAdminToken: form.kind === 'resin' && Boolean(form.clearResinAdminToken),
  }

  const operationToken = ++proxySaveOperationToken
  proxyDialog.saving = true
  try {
    const saved = editingId
      ? await panelApi.updateProxy(editingId, payload)
      : await panelApi.createProxy(payload)
    if (operationToken !== proxySaveOperationToken) return
    const passed = ['success', 'ok', 'passed'].includes(saved.testStatus.toLowerCase())
    if (payload.testAfterSave && !passed) {
      ElMessage.warning(saved.lastError || `${editingId ? '代理已更新' : '代理已创建'}，但出口检测失败`)
    } else {
      ElMessage.success(editingId ? '代理已更新' : '代理已创建')
    }
    proxyDialog.visible = false
    resetProxyDialog()
    if (selectForGlobal) {
      globalProxyDialog.form.sourceMode = 'existing'
      globalProxyDialog.form.proxyId = saved.id
    }
  } finally {
    await Promise.allSettled([loadProxies()])
    if (operationToken === proxySaveOperationToken) proxyDialog.saving = false
  }
}

async function testProxy(proxy: OutboundProxy) {
  testingIds.add(proxy.id)
  try {
    const result = await panelApi.testProxy(proxy.id)
    const passed = ['success', 'ok', 'passed'].includes(result.testStatus.toLowerCase())
    if (passed) {
      const location = egressRegionText(result)
      const isp = result.egressIsp || '未知'
      ElMessage.success(`出口 ${result.egressIp || '检测成功'} · ${location} · ISP ${isp} · ${result.lastLatencyMs ?? '-'} ms`)
    }
    else ElMessage.error(result.lastError || '代理检测失败')
    await loadProxies()
  } finally {
    testingIds.delete(proxy.id)
  }
}

function proxyDeleteReason(proxy: ProxyTableRow) {
  if (proxy.isGlobal) return '请先停用或切换全局代理'
  if (proxyIsUsed(proxy)) return '请先解绑账号或换绑到其他代理'
  if (proxy.managedWgcfProfile) {
    if (deletingProfiles.has(proxy.managedWgcfProfile)) return '正在删除'
    if (!proxy.wgcfProfile || wgcfUnavailable(proxy.wgcfProfile)) return '出口状态不可用，请刷新后重试'
    if (proxy.wgcfProfile.phase === 'creating') return '出口正在创建，请稍后再删除'
  } else if (deletingIds.has(proxy.id)) return '正在删除'
  return ''
}

function deleteErrorMessage(error: unknown) {
  const data = (error as { response?: { data?: unknown } })?.response?.data
  return extractApiErrorMessage(data) || (error instanceof Error ? error.message : '删除失败，请刷新后重试')
}

async function deleteProxyItem(proxy: ProxyTableRow) {
  const reason = proxyDeleteReason(proxy)
  if (reason) throw new Error(reason)
  if (proxy.managedWgcfProfile) deletingProfiles.add(proxy.managedWgcfProfile)
  else deletingIds.add(proxy.id)
  try {
    const result = proxy.managedWgcfProfile
      ? await panelApi.deleteWgcfProfile(proxy.managedWgcfProfile)
      : await panelApi.deleteProxy(proxy.id)
    if (!result.success) throw new Error(result.message || '删除失败')
    return result
  } finally {
    if (proxy.managedWgcfProfile) deletingProfiles.delete(proxy.managedWgcfProfile)
    else deletingIds.delete(proxy.id)
  }
}

async function removeProxy(proxy: ProxyTableRow) {
  if (proxyDeleteReason(proxy) || !isSelectableProxy(proxy)) return
  try {
    await ElMessageBox.confirm(
      proxy.managedWgcfProfile
        ? `确定删除出口“${proxy.name}”吗？会停止进程并删除本地记录与注册材料，不会注销 Cloudflare 账户。`
        : `确定删除出口“${proxy.name}”吗？已绑定账号需要先切换为直连或其他代理。`,
      '确认删除',
      { type: 'warning', confirmButtonText: '删除', cancelButtonText: '取消' },
    )
  } catch {
    return
  }

  try {
    const current = proxyRows.value.find((row) => row.rowKey === proxy.rowKey) ?? proxy
    const result = await deleteProxyItem(current)
    ElMessage.success(result.message || '代理已删除')
  } catch (error) {
    ElMessage.error(deleteErrorMessage(error))
  } finally {
    await Promise.allSettled([loadProxies(), loadProxyCategories(), wgcfWarpPanel.value?.loadStatus()])
    proxyTableRef.value?.clearSelection()
    selectedProxies.value = []
  }
}

async function importProxyText() {
  if (importDialog.importing) return
  const text = importDialog.text.trim()
  if (!text) {
    ElMessage.warning('请填写代理文本')
    return
  }
  const operationToken = ++proxyImportOperationToken
  importDialog.importing = true
  try {
    const imported = await panelApi.importProxies({ text, testAfterImport: importDialog.testAfterImport })
    if (operationToken !== proxyImportOperationToken) return
    ElMessage.success(`已导入 ${imported.length} 个代理`)
    importDialog.visible = false
    resetImportDialog()
  } finally {
    // 超时或取消时后端可能已完成前半批，始终重新读取实际列表。
    await Promise.allSettled([loadProxies()])
    if (operationToken === proxyImportOperationToken) importDialog.importing = false
  }
}

function updateWgcfState(status: WgcfRuntimeStatus | null, error: string) {
  wgcfStatus.value = status
  wgcfError.value = error
}

function wgcfUnavailable(profile: WgcfProfile) {
  return deletingProfiles.has(profile.profile) || (wgcfWarpPanel.value?.operationUnavailable(profile) ?? true)
}

function wgcfPhaseType(profile: WgcfProfile) {
  if (profile.phase === 'failed') return 'danger'
  if (profile.phase === 'verifying' || profile.testStatus === 'fail') return 'warning'
  return profile.phase === 'ready' ? 'success' : 'info'
}

function wgcfBusy(profile: WgcfProfile) {
  return wgcfWarpPanel.value?.busyProfiles.has(profile.profile) ?? false
}

function openLightweightWarpCreate() {
  if (lightweightWarpAvailable.value) wgcfWarpPanel.value?.openCreate()
}

onMounted(() => {
  void Promise.allSettled([loadProxies(), loadProxyCategories(), loadPanelEgress(), loadGlobalProxy()])
  autoStatusRefreshTimer = setInterval(() => {
    if (document.visibilityState !== 'visible'
      || deletingIds.size > 0) return
    void loadProxies('poll').catch(() => undefined)
  }, AUTO_STATUS_REFRESH_MS)
})

onBeforeUnmount(() => {
  if (autoStatusRefreshTimer) clearInterval(autoStatusRefreshTimer)
  autoStatusRefreshTimer = null
})
</script>

<style scoped>
.proxy-menu-button { padding: 6px 10px; min-height: 32px; gap: 6px; }
.batch-delete-item { color: var(--el-color-danger); }
.proxy-menu-reason { display: block; max-width: 240px; white-space: normal; overflow-wrap: anywhere; line-height: 1.5; }
.proxy-account-count { display: flex; width: 100%; min-width: 0; padding: 4px 0; white-space: normal; }
.proxy-account-count :deep(span) { white-space: normal; overflow-wrap: anywhere; }
.proxy-table :deep(.proxy-usage-column .cell) { overflow: hidden; overflow-wrap: anywhere; }
/* 固定列使用不透明背景，避免横向滚动时下方账号数透出。 */
.proxy-table :deep(td.proxy-actions-column) { background: var(--tp-panel); }
.proxy-table :deep(th.proxy-actions-column) { background: var(--tp-table-header-bg); }
.proxies-page {
  width: min(100%, 1536px);
  margin: 0 auto;
}

.network-strip {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 16px;
  margin-bottom: 16px;
  padding: 14px 16px;
  border: 1px solid var(--tp-border);
  border-left: 4px solid var(--el-color-primary);
  border-radius: 4px;
  background: var(--tp-panel);
  box-shadow: var(--tp-card-shadow);
}

.network-main,
.network-value,
.form-options {
  display: flex;
  align-items: center;
}

.network-main {
  min-width: 0;
  gap: 12px;
}

.network-icon {
  color: var(--el-color-primary);
  font-size: 30px;
}

.network-label,
.network-meta,
.runtime-error {
  color: var(--tp-muted);
  font-size: 12px;
}

.network-value {
  flex-wrap: wrap;
  gap: 8px;
  margin-top: 2px;
  font-size: 18px;
  font-weight: 600;
}

.network-meta {
  margin-top: 3px;
  overflow-wrap: anywhere;
}

.network-scope-note {
  margin-top: 3px;
  color: var(--tp-muted);
  font-size: 12px;
}

.runtime-error {
  margin-top: 8px;
  text-align: right;
}

.failure-count {
  color: var(--el-color-danger);
}

.monospace {
  font-family: Consolas, "Microsoft YaHei", monospace;
}

.warp-egress-tag {
  margin-top: 4px;
}

.selected-proxy-summary {
  display: grid;
  gap: 5px;
  margin: -2px 0 14px;
  padding: 12px;
  border: 1px solid var(--tp-border);
  border-radius: 4px;
  background: var(--tp-panel-2);
}

.selected-proxy-heading,
.global-proxy-actions,
.proxy-list-header,
.proxy-list-actions,
.egress-detail {
  display: flex;
  align-items: center;
}

.selected-proxy-heading,
.global-proxy-actions,
.proxy-list-actions {
  flex-wrap: wrap;
  gap: 8px;
}

.global-proxy-actions {
  margin-top: 4px;
}

.proxy-list-header {
  justify-content: space-between;
  gap: 16px;
  margin-bottom: 12px;
}

.usage-tabs {
  flex: 1;
  min-width: 260px;
}

.usage-tabs :deep(.el-tabs__header) {
  margin: 0;
}

.usage-tabs :deep(.el-tabs__content) {
  display: none;
}

.usage-tab-label {
  display: inline-flex;
  align-items: baseline;
  gap: 5px;
}

.usage-tab-label strong {
  color: var(--tp-muted);
  font-size: 12px;
}

.category-filter {
  width: 160px;
}

.egress-detail {
  align-items: flex-start;
  gap: 6px;
  min-height: 20px;
}

.egress-field-label {
  flex: 0 0 30px;
  color: var(--tp-muted);
  font-size: 12px;
}

.category-manager-toolbar {
  margin-bottom: 12px;
}

.form-hint {
  width: 100%;
  margin-top: 6px;
  color: var(--tp-muted);
  font-size: 12px;
  line-height: 1.5;
}

.form-grid {
  display: grid;
  grid-template-columns: repeat(2, minmax(0, 1fr));
  gap: 0 16px;
}

.credential-field {
  display: grid;
  width: 100%;
  gap: 4px;
}

.resin-project-reference {
  display: flex;
  align-items: center;
  gap: 4px;
  margin-bottom: 12px;
  color: var(--tp-muted);
  font-size: 13px;
}

.resin-project-reference :deep(.el-link) {
  font-weight: 600;
}

.form-options {
  justify-content: space-between;
  gap: 16px;
  flex-wrap: wrap;
}

.proxy-table :deep(.cell) {
  overflow-wrap: anywhere;
}

@media (max-width: 640px) {
  :global(.proxy-editor-dialog) {
    display: flex;
    flex-direction: column;
    max-height: calc(100vh - 24px);
    margin: 12px auto !important;
  }

  :global(.proxy-editor-dialog .el-dialog__body) {
    flex: 1;
    min-height: 0;
    overflow-y: auto;
  }

  :global(.proxy-editor-dialog .el-dialog__footer) {
    flex: none;
  }

  .network-strip,
  .network-main {
    align-items: flex-start;
  }

  .form-grid {
    grid-template-columns: 1fr;
  }

  .proxy-list-header,
  .proxy-list-actions {
    align-items: stretch;
    flex-direction: column;
  }

  .usage-tabs,
  .category-filter,
  .proxy-list-actions .el-button {
    width: 100%;
  }

  .proxy-list-actions .el-button {
    margin-left: 0;
  }

}
</style>
