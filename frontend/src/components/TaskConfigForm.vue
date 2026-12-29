<template>
  <div class="task-config-form">
    <el-alert v-if="loading" title="正在加载配置项..." type="info" :closable="false" class="mb-3" />

    <template v-if="taskType === 'user_chat_active'">
      <el-alert
        title="MaxMessages=0 表示持续运行，直到在任务中心手动取消；MaxMessages>0 时每次运行最多按可用账号数发送，每个账号最多 1 条。目标支持固定群组/频道/Bot 用户名/链接，也支持单个文本字典变量（如 {groups}）；每条消息规则支持多段文字、图片字典、{time} 和文本字典变量。"
        type="info"
        :closable="false"
        class="mb-3"
      />
      <el-row :gutter="12" class="account-source-row">
        <el-col :xs="24" :sm="8">
          <el-form-item label="账号来源">
            <el-select v-model="forms.userChatActive.accountSourceMode" class="full">
              <el-option v-for="item in accountSourceOptions" :key="item.value" :label="item.label" :value="item.value" />
            </el-select>
          </el-form-item>
        </el-col>
        <el-col v-if="forms.userChatActive.accountSourceMode === 'category'" :xs="24" :sm="16">
          <el-form-item label="账号分类">
            <el-select v-model="forms.userChatActive.categoryIds" multiple collapse-tags collapse-tags-tooltip class="full" placeholder="请选择执行账号分类">
              <el-option v-for="item in accountCategories" :key="item.id" :label="categoryLabel(item)" :value="item.id" />
            </el-select>
          </el-form-item>
        </el-col>
        <el-col v-else :xs="24" :sm="16">
          <el-form-item label="账号编号">
            <el-input v-model="forms.userChatActive.accountNumbersText" type="textarea" :rows="2" :placeholder="accountNumbersPlaceholder" />
            <SelectedAccountAvatars :accounts="selectedOperationAccounts(forms.userChatActive.accountNumbersText)" />
            <div class="form-hint no-offset">账号编号是账号列表里的「编号」，删除账号后可复用。</div>
          </el-form-item>
        </el-col>
      </el-row>
      <el-form-item label="目标">
        <el-input v-model="forms.userChatActive.targetsText" type="textarea" :rows="5" placeholder="每行一个固定目标，或单独填写一个文本字典变量，例如 {groups}" />
        <div class="form-hint no-offset">支持文本字典变量：{{ targetVariableHint }}。字典内容可放 t.me 链接、@用户名、频道 ID、Bot 用户名/链接；字典项内可用换行、空格或逗号分隔多个目标。</div>
      </el-form-item>
      <el-form-item label="发送动作">
        <el-radio-group v-model="forms.userChatActive.messageActionMode">
          <el-radio-button value="send_generated_text">发送消息规则</el-radio-button>
          <el-radio-button value="forward_url">转发消息链接</el-radio-button>
        </el-radio-group>
        <div class="form-hint no-offset">发送消息规则可选回复指定消息；转发模式会把来源消息转发到目标，支持保留或隐藏引用来源。</div>
      </el-form-item>
      <el-form-item label="去重发送">
        <el-switch v-model="forms.userChatActive.skipIfLastMessageFromSelf" active-text="启用" inactive-text="关闭" />
        <div class="form-hint no-offset">启用后，发送前读取目标最新消息；如果上一条普通消息仍是当前执行账号发出的，本轮跳过不发送。</div>
      </el-form-item>
      <el-form-item v-if="forms.userChatActive.messageActionMode === 'send_generated_text'" label="回复消息链接">
        <el-input v-model="forms.userChatActive.replyToMessageUrl" placeholder="可选，例如 https://t.me/channel/123；新消息会回复这条链接对应的消息" />
      </el-form-item>
      <template v-else>
        <el-form-item label="转发来源消息链接" label-width="128px">
          <el-input v-model="forms.userChatActive.forwardSourceUrlsText" type="textarea" :rows="4" placeholder="每行一个 Telegram 消息链接，例如 https://t.me/channel/123 或 https://t.me/c/1234567890/123" />
          <div class="form-hint no-offset">也可单独填写一个文本字典变量，例如 {forward_sources}；字典内容可放多条 Telegram 消息链接。</div>
        </el-form-item>
        <el-form-item label="转发方式">
          <el-radio-group v-model="forms.userChatActive.forwardMode">
            <el-radio-button value="with_attribution">带引用转发</el-radio-button>
            <el-radio-button value="hide_attribution">不带引用转发</el-radio-button>
          </el-radio-group>
        </el-form-item>
      </template>

      <div v-if="forms.userChatActive.messageActionMode === 'send_generated_text'" class="message-rule-section">
        <div class="message-rule-toolbar">
          <div>
            <strong>消息规则</strong>
            <div class="form-hint no-offset compact">规则按「消息规则模式」随机或队列循环；每条规则可以是多段文字、图片字典，或图片 + 说明文字。</div>
          </div>
          <el-button type="primary" plain size="small" @click="addUserChatActiveRule()">添加规则</el-button>
        </div>

        <div v-for="(rule, index) in forms.userChatActive.messageRules" :key="rule.id" class="message-rule-card">
          <div class="message-rule-card-head">
            <span>规则 {{ index + 1 }}</span>
            <el-button link type="danger" :disabled="forms.userChatActive.messageRules.length <= 1" @click="removeUserChatActiveRule(index)">删除</el-button>
          </div>
          <el-form-item label="消息内容">
            <el-input v-model="rule.text" type="textarea" :rows="4" placeholder="可写多行段落，支持 {time} 和文本字典变量；留空时可只发送图片。" />
          </el-form-item>
          <el-form-item label="图片字典">
            <el-select v-model="rule.imageDictionaryName" class="full" placeholder="不发送图片">
              <el-option label="不发送图片" value="" />
              <el-option v-for="name in imageDictionaryNames" :key="name" :label="name" :value="name" />
            </el-select>
          </el-form-item>
        </div>

        <el-form-item label="批量追加">
          <el-input v-model="forms.userChatActive.bulkRulesText" type="textarea" :rows="3" placeholder="一行一条文字消息；点击追加后会生成多条规则。需要段落格式时，直接在上方规则卡片里写多行。" />
        </el-form-item>
        <div class="form-hint">
          <el-button size="small" @click="appendUserChatActiveLineRules">按行追加为规则</el-button>
          可用文本变量：{{ textVariableHint }}
        </div>
      </div>

      <el-row :gutter="12">
        <el-col :span="8">
          <el-form-item label="最小间隔">
            <el-input-number v-model="forms.userChatActive.delayMinSeconds" :min="0" :max="600" :precision="2" class="full" />
          </el-form-item>
        </el-col>
        <el-col :span="8">
          <el-form-item label="最大间隔">
            <el-input-number v-model="forms.userChatActive.delayMaxSeconds" :min="0" :max="600" :precision="2" class="full" />
          </el-form-item>
        </el-col>
        <el-col :span="8">
          <el-form-item label="最多条数">
            <el-input-number v-model="forms.userChatActive.maxMessages" :min="0" :max="1000000" class="full" />
          </el-form-item>
        </el-col>
      </el-row>

      <el-row :gutter="12">
        <el-col :span="forms.userChatActive.messageActionMode === 'send_generated_text' ? 8 : 12">
          <el-form-item label="账号模式">
            <el-select v-model="forms.userChatActive.accountMode" class="full">
              <el-option label="随机" value="random" />
              <el-option label="队列循环" value="queue" />
            </el-select>
          </el-form-item>
        </el-col>
        <el-col :span="forms.userChatActive.messageActionMode === 'send_generated_text' ? 8 : 12">
          <el-form-item label="目标模式">
            <el-select v-model="forms.userChatActive.targetMode" class="full">
              <el-option label="随机" value="random" />
              <el-option label="队列循环" value="queue" />
            </el-select>
          </el-form-item>
        </el-col>
        <el-col v-if="forms.userChatActive.messageActionMode === 'send_generated_text'" :span="8">
          <el-form-item label="内容模式">
            <el-select v-model="forms.userChatActive.messageMode" class="full">
              <el-option label="随机" value="random" />
              <el-option label="队列循环" value="queue" />
            </el-select>
          </el-form-item>
        </el-col>
      </el-row>

      <el-form-item v-if="forms.userChatActive.messageActionMode === 'send_generated_text'" label="AI 验证">
        <el-switch v-model="forms.userChatActive.enableAiVerification" active-text="启用" inactive-text="关闭" />
      </el-form-item>
      <template v-if="forms.userChatActive.messageActionMode === 'send_generated_text' && forms.userChatActive.enableAiVerification">
        <el-row :gutter="12">
          <el-col :span="12">
            <el-form-item label="任务模型">
              <el-select v-model="forms.userChatActive.selectedAiModelOption" class="full">
                <el-option :label="globalAiModelLabel" value="__global__" />
                <el-option v-for="model in selectableAiModels" :key="model" :label="model" :value="model" />
                <el-option label="自定义模型" value="__custom__" />
              </el-select>
            </el-form-item>
          </el-col>
          <el-col :span="12">
            <el-form-item label="超时秒数">
              <el-input-number v-model="forms.userChatActive.verificationTimeoutSeconds" :min="3" :max="300" class="full" />
            </el-form-item>
          </el-col>
        </el-row>
        <el-form-item v-if="forms.userChatActive.selectedAiModelOption === '__custom__'" label="模型名">
          <el-input v-model="forms.userChatActive.customAiModel" placeholder="例如 gpt-4o-mini、qwen-vl-plus" />
        </el-form-item>
        <el-form-item label="匹配方式">
          <el-radio-group v-model="forms.userChatActive.verificationMatchMode">
            <el-radio-button value="mention_or_reply">仅 @账号 / 回复</el-radio-button>
            <el-radio-button value="keyword">关键词</el-radio-button>
            <el-radio-button value="regex">正则</el-radio-button>
          </el-radio-group>
        </el-form-item>
        <el-form-item label="指定机器人">
          <el-switch v-model="forms.userChatActive.verificationBotUsernameFilterEnabled" active-text="启用" inactive-text="关闭" />
        </el-form-item>
        <el-form-item v-if="forms.userChatActive.verificationBotUsernameFilterEnabled" label="机器人名单">
          <el-input v-model="forms.userChatActive.verificationBotUsernamesText" type="textarea" :rows="4" placeholder="每行一个用户名或 ID" />
        </el-form-item>
        <el-form-item v-if="forms.userChatActive.verificationMatchMode === 'keyword'" label="关键词">
          <el-input v-model="forms.userChatActive.verificationKeywordsText" type="textarea" :rows="4" placeholder="每行一个关键词" />
        </el-form-item>
        <el-form-item v-if="forms.userChatActive.verificationMatchMode === 'regex'" label="正则">
          <el-input v-model="forms.userChatActive.verificationRegexText" type="textarea" :rows="4" placeholder="每行一个正则" />
        </el-form-item>
        <el-form-item label="超时失败">
          <el-switch v-model="forms.userChatActive.verificationTimeoutAsFailure" active-text="计入失败" inactive-text="仅记录" />
        </el-form-item>
      </template>
    </template>

    <template v-else-if="taskType === 'channel_group_private_create'">
      <el-row :gutter="12" class="account-source-row">
        <el-col :xs="24" :sm="8">
          <el-form-item label="账号来源">
            <el-select v-model="forms.privateCreate.accountSourceMode" class="full">
              <el-option v-for="item in accountSourceOptions" :key="item.value" :label="item.label" :value="item.value" />
            </el-select>
          </el-form-item>
        </el-col>
        <el-col v-if="forms.privateCreate.accountSourceMode === 'category'" :xs="24" :sm="16">
          <el-form-item label="账号分类">
            <el-select v-model="forms.privateCreate.categoryIds" multiple collapse-tags collapse-tags-tooltip class="full" placeholder="请选择执行账号分类">
              <el-option v-for="item in accountCategories" :key="item.id" :label="categoryLabel(item)" :value="item.id" />
            </el-select>
          </el-form-item>
        </el-col>
        <el-col v-else :xs="24" :sm="16">
          <el-form-item label="账号编号">
            <el-input v-model="forms.privateCreate.accountNumbersText" type="textarea" :rows="2" :placeholder="accountNumbersPlaceholder" />
            <SelectedAccountAvatars :accounts="selectedOperationAccounts(forms.privateCreate.accountNumbersText)" />
            <div class="form-hint no-offset">账号编号是账号列表里的「编号」，删除账号后可复用。</div>
          </el-form-item>
        </el-col>
      </el-row>
      <el-form-item label="创建对象">
        <el-radio-group v-model="forms.privateCreate.createType">
          <el-radio-button value="channel">频道</el-radio-button>
          <el-radio-button value="group">群组</el-radio-button>
        </el-radio-group>
      </el-form-item>
      <el-form-item v-if="forms.privateCreate.createType === 'channel'" label="频道分组">
        <el-select v-model="forms.privateCreate.channelGroupId" class="full">
          <el-option label="未分组" :value="0" />
          <el-option v-for="item in channelGroups" :key="item.id" :label="item.name" :value="item.id" />
        </el-select>
      </el-form-item>
      <el-form-item v-else label="群组分类">
        <el-select v-model="forms.privateCreate.groupCategoryId" class="full">
          <el-option label="未分类" :value="0" />
          <el-option v-for="item in groupCategories" :key="item.id" :label="item.name" :value="item.id" />
        </el-select>
      </el-form-item>

      <el-row :gutter="12">
        <el-col :span="12">
          <el-form-item label="每账号累计创建上限">
            <el-input-number v-model="forms.privateCreate.systemCreatedLimit" :min="1" :max="100000" class="full" />
          </el-form-item>
        </el-col>
        <el-col :span="12">
          <el-form-item label="本轮每账号创建数">
            <el-input-number v-model="forms.privateCreate.perAccountBatchSize" :min="1" :max="1000" class="full" />
          </el-form-item>
        </el-col>
      </el-row>
      <div class="form-hint">
        每账号累计创建上限：统计该账号已由系统任务创建并记录的频道/群组数量，达到上限后本轮不会继续创建。
        本轮每账号创建数：本次任务里每个账号最多创建几个。比如上限 10、某账号已有 9 个、本轮每账号创建数填 5，
        该账号本轮最多也只会再创建 1 个。
      </div>

      <el-form-item label="标题模板">
        <el-input v-model="forms.privateCreate.titleTemplate" placeholder="支持 {time} 和文本字典变量，例如：临时频道{time}" />
      </el-form-item>
      <div class="form-hint">可用文本变量：{{ textVariableHint }}</div>

      <AvatarFields
        :avatar-source="forms.privateCreate.avatarSource"
        :fixed-avatar-asset-path="forms.privateCreate.fixedAvatarAssetPath"
        :avatar-dictionary-name="forms.privateCreate.avatarDictionaryName"
        :image-dictionaries="imageDictionaryNames"
        :uploading="forms.privateCreate.uploadingAvatar"
        @update:avatar-source="forms.privateCreate.avatarSource = $event"
        @update:avatar-dictionary-name="forms.privateCreate.avatarDictionaryName = $event"
        @upload="uploadAvatar('privateCreate', $event)"
      />

      <DelayFields
        v-model:min-delay="forms.privateCreate.minDelaySeconds"
        v-model:max-delay="forms.privateCreate.maxDelaySeconds"
        v-model:jitter="forms.privateCreate.jitterPercent"
      />
    </template>

    <template v-else-if="taskType === 'channel_group_publicize'">
      <el-row :gutter="12" class="account-source-row">
        <el-col :xs="24" :sm="8">
          <el-form-item label="账号来源">
            <el-select v-model="forms.publicize.accountSourceMode" class="full">
              <el-option v-for="item in accountSourceOptions" :key="item.value" :label="item.label" :value="item.value" />
            </el-select>
          </el-form-item>
        </el-col>
        <el-col v-if="forms.publicize.accountSourceMode === 'category'" :xs="24" :sm="16">
          <el-form-item label="账号分类">
            <el-select v-model="forms.publicize.categoryIds" multiple collapse-tags collapse-tags-tooltip class="full" placeholder="请选择执行账号分类">
              <el-option v-for="item in accountCategories" :key="item.id" :label="categoryLabel(item)" :value="item.id" />
            </el-select>
          </el-form-item>
        </el-col>
        <el-col v-else :xs="24" :sm="16">
          <el-form-item label="账号编号">
            <el-input v-model="forms.publicize.accountNumbersText" type="textarea" :rows="2" :placeholder="accountNumbersPlaceholder" />
            <SelectedAccountAvatars :accounts="selectedOperationAccounts(forms.publicize.accountNumbersText)" />
            <div class="form-hint no-offset">账号编号是账号列表里的「编号」，删除账号后可复用。</div>
          </el-form-item>
        </el-col>
      </el-row>
      <el-form-item label="处理对象">
        <el-radio-group v-model="forms.publicize.targetType">
          <el-radio-button value="channel">频道</el-radio-button>
          <el-radio-button value="group">群组</el-radio-button>
        </el-radio-group>
      </el-form-item>
      <el-form-item v-if="forms.publicize.targetType === 'channel'" label="来源分组">
        <el-select v-model="forms.publicize.channelGroupId" class="full">
          <el-option label="未分组" :value="0" />
          <el-option v-for="item in channelGroups" :key="item.id" :label="item.name" :value="item.id" />
        </el-select>
      </el-form-item>
      <el-form-item v-else label="来源分类">
        <el-select v-model="forms.publicize.groupCategoryId" class="full">
          <el-option label="未分类" :value="0" />
          <el-option v-for="item in groupCategories" :key="item.id" :label="item.name" :value="item.id" />
        </el-select>
      </el-form-item>
      <el-form-item v-if="forms.publicize.targetType === 'channel'" label="公开后分组">
        <el-select v-model="forms.publicize.targetChannelGroupId" class="full">
          <el-option label="保持原分组" :value="-1" />
          <el-option label="移动到未分组" :value="0" />
          <el-option v-for="item in channelGroups" :key="item.id" :label="item.name" :value="item.id" />
        </el-select>
      </el-form-item>
      <el-form-item v-else label="公开后分类">
        <el-select v-model="forms.publicize.targetGroupCategoryId" class="full">
          <el-option label="保持原分类" :value="-1" />
          <el-option label="移动到未分类" :value="0" />
          <el-option v-for="item in groupCategories" :key="item.id" :label="item.name" :value="item.id" />
        </el-select>
      </el-form-item>

      <el-row :gutter="12">
        <el-col :span="8">
          <el-form-item label="私密创建满天数">
            <el-input-number v-model="forms.publicize.minSystemCreatedDays" :min="0" :max="3650" class="full" />
          </el-form-item>
        </el-col>
        <el-col :span="8">
          <el-form-item label="每账号公开保有上限">
            <el-input-number v-model="forms.publicize.maxPublicCount" :min="1" :max="1000" class="full" />
          </el-form-item>
        </el-col>
        <el-col :span="8">
          <el-form-item label="本轮每账号处理数">
            <el-input-number v-model="forms.publicize.perAccountBatchSize" :min="1" :max="1000" class="full" />
          </el-form-item>
        </el-col>
      </el-row>
      <div class="form-hint">
        私密创建满天数：只公开系统记录为私密创建、且已创建达到该天数以上的频道/群组。
        这个限制用于避免刚创建的私密资源太快公开，降低风控和封禁风险。
        公开后分组/分类默认保持原值，也可以在公开成功后自动移动到指定分组。
      </div>

      <el-form-item label="标题模板">
        <el-input v-model="forms.publicize.titleTemplate" placeholder="支持 {time} 和文本字典变量" />
      </el-form-item>
      <el-form-item label="描述模板">
        <el-input v-model="forms.publicize.descriptionTemplate" type="textarea" :rows="3" placeholder="可留空，留空则保持原描述不变" />
      </el-form-item>
      <el-form-item label="公开用户名">
        <el-input v-model="forms.publicize.usernameTemplate" placeholder="支持变量，最终结果会按 Telegram 用户名规则校验" />
      </el-form-item>
      <div class="form-hint">可用文本变量：{{ textVariableHint }}</div>

      <AvatarFields
        :avatar-source="forms.publicize.avatarSource"
        :fixed-avatar-asset-path="forms.publicize.fixedAvatarAssetPath"
        :avatar-dictionary-name="forms.publicize.avatarDictionaryName"
        :image-dictionaries="imageDictionaryNames"
        :uploading="forms.publicize.uploadingAvatar"
        @update:avatar-source="forms.publicize.avatarSource = $event"
        @update:avatar-dictionary-name="forms.publicize.avatarDictionaryName = $event"
        @upload="uploadAvatar('publicize', $event)"
      />

      <DelayFields
        v-model:min-delay="forms.publicize.minDelaySeconds"
        v-model:max-delay="forms.publicize.maxDelaySeconds"
        v-model:jitter="forms.publicize.jitterPercent"
      />
    </template>

    <template v-else-if="taskType === 'fragment_username_monitor'">
      <el-alert
        title="任务中心内直接创建和编辑 Fragment 用户名监控；模块页仍保留为独立入口。保存后只更新任务配置，不跳转到模块页面。"
        type="info"
        :closable="false"
        class="mb-3"
      />
      <el-form-item label="监控用户名">
        <el-input v-model="forms.fragmentUsername.usernamesText" type="textarea" :rows="5" placeholder="每行一个用户名，例如：example1" />
        <div class="form-hint no-offset">不需要填写 @；只接受 Telegram 公开用户名格式，重复项会自动去重。</div>
      </el-form-item>
      <el-form-item label="目标频道分类">
        <el-select v-model="forms.fragmentUsername.targetGroupIds" multiple collapse-tags collapse-tags-tooltip class="full" placeholder="请选择私密频道所在分类">
          <el-option v-for="item in channelGroups" :key="item.id" :label="item.name" :value="item.id" />
        </el-select>
        <div class="form-hint no-offset">用户名可注册时，系统会从所选分类下由账号创建、且没有公开用户名的私密频道池中挑选频道。</div>
      </el-form-item>
      <el-row :gutter="12">
        <el-col :span="8">
          <el-form-item label="检查间隔(秒)">
            <el-input-number v-model="forms.fragmentUsername.checkIntervalSeconds" :min="60" :max="3600" :step="30" class="full" />
          </el-form-item>
        </el-col>
        <el-col :span="8">
          <el-form-item label="查询延迟(ms)">
            <el-input-number v-model="forms.fragmentUsername.queryDelayMs" :min="500" :max="5000" :step="100" class="full" />
          </el-form-item>
        </el-col>
        <el-col :span="8">
          <el-form-item label="运行时长(小时)">
            <el-input-number v-model="forms.fragmentUsername.durationHours" :min="0" :max="720" class="full" />
          </el-form-item>
        </el-col>
      </el-row>
      <div class="form-hint">运行时长填 0 表示持续运行；保存会重置本任务的运行态字段，避免沿用旧的抢注结果或错误状态。</div>
    </template>

    <template v-else-if="taskType === 'auto_change_login_email'">
      <el-alert
        title="默认只处理匹配 777000 登录邮箱重置通知的账号；强制执行仅用于人工确认后的补救场景。Cloud Mail URL/Token 使用系统设置页配置。"
        type="info"
        :closable="false"
        class="mb-3"
      />
      <el-row :gutter="12" class="account-source-row">
        <el-col :xs="24" :sm="8">
          <el-form-item label="账号来源">
            <el-select v-model="forms.autoLoginEmail.accountSourceMode" class="full">
              <el-option v-for="item in accountSourceOptions" :key="item.value" :label="item.label" :value="item.value" />
            </el-select>
          </el-form-item>
        </el-col>
        <el-col v-if="forms.autoLoginEmail.accountSourceMode === 'category'" :xs="24" :sm="16">
          <el-form-item label="账号分类">
            <el-select v-model="forms.autoLoginEmail.categoryIds" multiple collapse-tags collapse-tags-tooltip class="full" placeholder="请选择执行账号分类">
              <el-option v-for="item in accountCategories" :key="item.id" :label="categoryLabel(item)" :value="item.id" />
            </el-select>
          </el-form-item>
        </el-col>
        <el-col v-else :xs="24" :sm="16">
          <el-form-item label="账号编号">
            <el-input v-model="forms.autoLoginEmail.accountNumbersText" type="textarea" :rows="2" :placeholder="accountNumbersPlaceholder" />
            <SelectedAccountAvatars :accounts="selectedOperationAccounts(forms.autoLoginEmail.accountNumbersText)" />
            <div class="form-hint no-offset">账号编号是账号列表里的「编号」，删除账号后可复用。</div>
          </el-form-item>
        </el-col>
      </el-row>
      <el-form-item label="邮箱域名池">
        <el-input v-model="forms.autoLoginEmail.domain" type="textarea" :rows="3" placeholder="example.com&#10;example.net" />
        <div class="form-hint no-offset">支持换行、空格、逗号或分号分隔多个域名；留空时使用系统 CloudMail:Domain。多个域名会优先避开账号当前登录邮箱掩码中的原域名。</div>
      </el-form-item>
      <el-row :gutter="12">
        <el-col :span="8">
          <el-form-item label="通知距今天数">
            <el-input-number v-model="forms.autoLoginEmail.triggerDaysAgo" :min="0" :max="30" class="full" />
          </el-form-item>
        </el-col>
        <el-col :span="8">
          <el-form-item label="通知窗口(小时)">
            <el-input-number v-model="forms.autoLoginEmail.triggerWindowHours" :min="1" :max="336" class="full" />
          </el-form-item>
        </el-col>
        <el-col :span="8">
          <el-form-item label="最多扫描通知">
            <el-input-number v-model="forms.autoLoginEmail.maxSystemMessages" :min="20" :max="1000" class="full" />
          </el-form-item>
        </el-col>
      </el-row>
      <el-form-item label="触发短语">
        <el-input v-model="forms.autoLoginEmail.triggerPhrasesText" type="textarea" :rows="3" placeholder="可留空使用默认短语；每行一个额外匹配短语" />
      </el-form-item>
      <el-row :gutter="12">
        <el-col :span="12">
          <el-form-item label="强制执行">
            <el-switch v-model="forms.autoLoginEmail.force" active-text="启用" inactive-text="关闭" />
          </el-form-item>
        </el-col>
        <el-col :span="12">
          <el-form-item label="自动确认">
            <el-switch v-model="forms.autoLoginEmail.autoConfirm" active-text="启用" inactive-text="关闭" />
          </el-form-item>
        </el-col>
      </el-row>
      <el-row v-if="forms.autoLoginEmail.autoConfirm" :gutter="12">
        <el-col :span="12">
          <el-form-item label="收码间隔(秒)">
            <el-input-number v-model="forms.autoLoginEmail.pollIntervalSeconds" :min="2" :max="30" class="full" />
          </el-form-item>
        </el-col>
        <el-col :span="12">
          <el-form-item label="收码超时(秒)">
            <el-input-number v-model="forms.autoLoginEmail.pollTimeoutSeconds" :min="10" :max="600" class="full" />
          </el-form-item>
        </el-col>
      </el-row>
    </template>

    <el-alert v-if="draft.validationError" :title="draft.validationError" type="warning" :closable="false" class="mt-2" />
  </div>
</template>

<script setup lang="ts">
import { computed, defineComponent, h, reactive, ref, shallowRef, watch } from 'vue'
import { ElButton, ElCol, ElFormItem, ElInputNumber, ElOption, ElRadioButton, ElRadioGroup, ElRow, ElSelect, ElText, ElUpload, ElMessage } from 'element-plus'
import type { UploadFile } from 'element-plus'
import { panelApi } from '@/api/panel'
import SelectedAccountAvatars from './SelectedAccountAvatars.vue'
import type { AccountCategory, DataDictionarySummary, OperationAccount, SimpleCategory } from '@/api/types'

type AvatarSource = 'none' | 'fixed' | 'dictionary'
type AccountSourceMode = 'category' | 'number'

type AutomationKind = 'privateCreate' | 'publicize'
type UserChatActiveMessageActionMode = 'send_generated_text' | 'forward_url'
type UserChatActiveForwardMode = 'with_attribution' | 'hide_attribution'
type FragmentUsernameForm = ReturnType<typeof defaultFragmentUsernameForm>

export interface TaskConfigDraft {
  total: number
  config: string | null
  canSubmit: boolean
  validationError: string | null
}

interface UserChatActiveMessageRuleForm {
  id: string
  text: string
  imageDictionaryName: string
}

const props = defineProps<{
  taskType: string
  initialConfigJson?: string | null
}>()

const emit = defineEmits<{
  'draft-changed': [draft: TaskConfigDraft]
}>()

const accountNumbersPlaceholder = '可选：每行一个，或用英文逗号、中文逗号、顿号分隔；如 #1,#2、#3'

const loading = ref(false)
const accountCategories = ref<AccountCategory[]>([])
const operationAccounts = shallowRef<OperationAccount[]>([])
const accountIndex = computed(() => {
  const byNumber = new Map<number, OperationAccount>()
  const categoryCounts = new Map<number, number>()
  for (const account of operationAccounts.value) {
    if (!account.isActive) continue
    byNumber.set(account.displayNumber, account)
    if (account.categoryId) {
      categoryCounts.set(account.categoryId, (categoryCounts.get(account.categoryId) || 0) + 1)
    }
  }
  return { byNumber, categoryCounts }
})
const channelGroups = ref<SimpleCategory[]>([])
const groupCategories = ref<SimpleCategory[]>([])
const dictionaries = shallowRef<DataDictionarySummary[]>([])
const selectableAiModels = ref<string[]>([])
const globalDefaultAiModel = ref('')

const accountSourceOptions: Array<{ label: string; value: AccountSourceMode }> = [
  { label: '账号分类选择', value: 'category' },
  { label: '账号编号填写', value: 'number' },
]


const draft = reactive<TaskConfigDraft>({
  total: 0,
  config: null,
  canSubmit: false,
  validationError: '配置加载中',
})

const forms = reactive({
  userChatActive: defaultUserChatActiveForm(),
  privateCreate: defaultPrivateCreateForm(),
  publicize: defaultPublicizeForm(),
  fragmentUsername: defaultFragmentUsernameForm() as FragmentUsernameForm,
  autoLoginEmail: defaultAutoLoginEmailForm(),
})

const textDictionaryNames = computed(() =>
  dictionaries.value
    .filter((x) => x.type === 'text')
    .map((x) => x.name)
    .sort((a, b) => a.localeCompare(b, 'zh-Hans-CN')),
)

const imageDictionaryNames = computed(() =>
  dictionaries.value
    .filter((x) => x.type === 'image')
    .map((x) => x.name)
    .sort((a, b) => a.localeCompare(b, 'zh-Hans-CN')),
)

const textVariableHint = computed(() => {
  const names = ['{time}', ...textDictionaryNames.value.map((x) => `{${x}}`)]
  return names.join('、')
})

const targetVariableHint = computed(() => {
  return textDictionaryNames.value.length > 0
    ? textDictionaryNames.value.map((x) => `{${x}}`).join('、')
    : '暂无可用文本字典'
})

const globalAiModelLabel = computed(() => {
  const model = globalDefaultAiModel.value.trim()
  return model ? `使用全局默认（${model}）` : '使用全局默认（未配置）'
})

const availableTextDictionaries = computed(() => new Set(textDictionaryNames.value.map(name => name.toLowerCase())))
const metadataError = ref('')
let metadataVersion = 0

watch(
  () => [props.taskType, props.initialConfigJson],
  () => {
    resetForms()
    applyInitialConfig()
    void loadMetadata()
  },
  { immediate: true },
)

watch(() => {
  switch (props.taskType) {
    case 'user_chat_active': return forms.userChatActive
    case 'channel_group_private_create': return forms.privateCreate
    case 'channel_group_publicize': return forms.publicize
    case 'fragment_username_monitor': return forms.fragmentUsername
    case 'auto_change_login_email': return forms.autoLoginEmail
  }
}, pushDraft, { deep: true })

async function loadMetadata() {
  const version = ++metadataVersion
  const type = props.taskType
  const automation = type === 'channel_group_private_create' || type === 'channel_group_publicize'
  const monitor = type === 'fragment_username_monitor'
  const chat = type === 'user_chat_active'
  const email = type === 'auto_change_login_email'
  loading.value = true
  metadataError.value = ''
  pushDraft()
  try {
    const [categories, accounts, cGroups, gCategories, dicts, defaults] = await Promise.all([
      monitor ? [] : panelApi.accountCategories(),
      monitor ? [] : panelApi.operationAccounts(),
      automation || monitor ? panelApi.channelGroups() : [],
      automation ? panelApi.groupCategories() : [],
      automation || chat ? panelApi.dictionarySummaries(true) : [],
      email || chat ? panelApi.taskDefaults() : null,
    ])
    if (version !== metadataVersion) return
    accountCategories.value = categories
      .filter((x) => !x.excludeFromOperations)
      .sort((a, b) => a.name.localeCompare(b.name, 'zh-Hans-CN'))
    operationAccounts.value = accounts
    channelGroups.value = cGroups
    groupCategories.value = gCategories
    dictionaries.value = dicts
    if (chat && defaults) {
      selectableAiModels.value = Array.from(new Set(defaults.aiPresetModels.map(x => x.trim()).filter(Boolean)))
      globalDefaultAiModel.value = defaults.aiDefaultModel
      applyAiModelSelection(forms.userChatActive.aiModel)
    }
    if (email && defaults && !forms.autoLoginEmail.domain.trim()) {
      forms.autoLoginEmail.domain = normalizeEmailDomains(defaults.cloudMailDomain).join('\n')
    }
  } catch {
    if (version === metadataVersion) metadataError.value = '配置项读取失败，请重新打开表单'
  } finally {
    if (version === metadataVersion) {
      loading.value = false
      pushDraft()
    }
  }
}

function resetForms() {
  Object.assign(forms.userChatActive, defaultUserChatActiveForm())
  Object.assign(forms.privateCreate, defaultPrivateCreateForm())
  Object.assign(forms.publicize, defaultPublicizeForm())
  Object.assign(forms.fragmentUsername, defaultFragmentUsernameForm())
  Object.assign(forms.autoLoginEmail, defaultAutoLoginEmailForm())
}

function applyInitialConfig() {
  const raw = (props.initialConfigJson || '').trim()
  if (!raw) return

  let cfg: Record<string, unknown>
  try {
    cfg = JSON.parse(raw) as Record<string, unknown>
  } catch {
    return
  }

  if (props.taskType === 'user_chat_active') {
    const form = forms.userChatActive
    const categoryIds = normalizeIds(cfg.category_ids, readNumber(cfg.category_id))
    const accountNumbers = readNumberArray(cfg.account_numbers)
    form.categoryIds = categoryIds
    form.accountNumbersText = formatAccountNumbers(accountNumbers)
    form.accountSourceMode = resolveInitialAccountSourceMode(cfg.account_source_mode, categoryIds, accountNumbers)

    form.targetsText = readStringArray(cfg.targets).join('\n')
    form.messageActionMode = normalizeMessageActionMode(readString(cfg.message_action_mode, 'send_generated_text'))
    form.replyToMessageUrl = readString(cfg.reply_to_message_url)
    form.forwardSourceUrlsText = readStringArray(cfg.forward_source_urls).join('\n')
    form.forwardMode = normalizeForwardMode(readString(cfg.forward_mode, 'with_attribution'))
    form.skipIfLastMessageFromSelf = readBoolean(cfg.skip_if_last_message_from_self)
    const legacyDictionary = readStringArray(cfg.dictionary)
    const legacyImageDictionaryName = extractDictionaryName(readString(cfg.image_dictionary_token))
    form.messageRules = readUserChatActiveMessageRules(cfg.message_rules, legacyDictionary, legacyImageDictionaryName)
    form.bulkRulesText = ''
    form.delayMinSeconds = millisecondsToSeconds(readNumber(cfg.delay_min_ms, 15000))
    form.delayMaxSeconds = millisecondsToSeconds(readNumber(cfg.delay_max_ms, 45000))
    form.maxMessages = readNumber(cfg.max_messages, 0)
    form.accountMode = normalizeMode(readString(cfg.account_mode, 'random'))
    form.targetMode = normalizeMode(readString(cfg.target_mode, 'queue'))
    form.accountQueueCursor = Math.max(0, readNumber(cfg.account_queue_cursor, 0))
    form.messageMode = normalizeMode(readString(cfg.message_mode, 'random'))
    form.enableAiVerification = readBoolean(cfg.enable_ai_verification)
    form.aiModel = readString(cfg.ai_model)
    form.verificationTimeoutSeconds = clamp(readNumber(cfg.verification_timeout_seconds, 15), 3, 300)
    form.verificationTimeoutAsFailure = readBoolean(cfg.verification_timeout_as_failure)
    form.verificationMatchMode = normalizeVerificationMode(readString(cfg.verification_match_mode, 'mention_or_reply'))
    form.verificationKeywordsText = readStringArray(cfg.verification_keywords).join('\n')
    form.verificationRegexText = readStringArray(cfg.verification_regexes).join('\n')
    form.verificationBotUsernameFilterEnabled = readBoolean(cfg.verification_bot_username_filter)
    form.verificationBotUsernamesText = readStringArray(cfg.verification_bot_usernames).join('\n')
    applyAiModelSelection(form.aiModel)
    return
  }

  if (props.taskType === 'channel_group_private_create') {
    const form = forms.privateCreate
    const categoryIds = normalizeIds(cfg.category_ids)
    const accountNumbers = readNumberArray(cfg.account_numbers)
    form.categoryIds = categoryIds
    form.accountNumbersText = formatAccountNumbers(accountNumbers)
    form.accountSourceMode = resolveInitialAccountSourceMode(cfg.account_source_mode, categoryIds, accountNumbers)

    form.createType = normalizeObjectType(readString(cfg.create_type, 'channel'))
    form.channelGroupId = readNumber(cfg.channel_group_id, 0)
    form.groupCategoryId = readNumber(cfg.group_category_id, 0)
    form.systemCreatedLimit = Math.max(1, readNumber(cfg.system_created_limit, 10))
    form.perAccountBatchSize = Math.max(1, readNumber(cfg.per_account_batch_size, 1))
    form.minDelaySeconds = Math.max(0, readNumber(cfg.min_delay_seconds, 10))
    form.maxDelaySeconds = Math.max(0, readNumber(cfg.max_delay_seconds, 30))
    form.jitterPercent = clamp(readNumber(cfg.jitter_percent, 20), 0, 100)
    form.titleTemplate = readString(cfg.title_template)
    form.avatarSource = normalizeAvatarSource(readString(cfg.avatar_source, 'none'))
    form.fixedAvatarAssetPath = readString(cfg.fixed_avatar_asset_path)
    form.avatarDictionaryName = extractDictionaryName(readString(cfg.avatar_dictionary_token))
    form.assetScopeId = readString(cfg.asset_scope_id) || newScopeId()
    return
  }

  if (props.taskType === 'channel_group_publicize') {
    const form = forms.publicize
    const categoryIds = normalizeIds(cfg.category_ids)
    const accountNumbers = readNumberArray(cfg.account_numbers)
    form.categoryIds = categoryIds
    form.accountNumbersText = formatAccountNumbers(accountNumbers)
    form.accountSourceMode = resolveInitialAccountSourceMode(cfg.account_source_mode, categoryIds, accountNumbers)

    form.targetType = normalizeObjectType(readString(cfg.target_type, 'channel'))
    form.channelGroupId = readNumber(cfg.channel_group_id, 0)
    form.groupCategoryId = readNumber(cfg.group_category_id, 0)
    form.targetChannelGroupId = readOptionalCategoryId(cfg.target_channel_group_id)
    form.targetGroupCategoryId = readOptionalCategoryId(cfg.target_group_category_id)
    form.minSystemCreatedDays = Math.max(0, readNumber(cfg.min_system_created_days, 0))
    form.maxPublicCount = Math.max(1, readNumber(cfg.max_public_count, 10))
    form.perAccountBatchSize = Math.max(1, readNumber(cfg.per_account_batch_size, 1))
    form.minDelaySeconds = Math.max(0, readNumber(cfg.min_delay_seconds, 10))
    form.maxDelaySeconds = Math.max(0, readNumber(cfg.max_delay_seconds, 30))
    form.jitterPercent = clamp(readNumber(cfg.jitter_percent, 20), 0, 100)
    form.titleTemplate = readString(cfg.title_template)
    form.descriptionTemplate = readString(cfg.description_template)
    form.usernameTemplate = readString(cfg.username_template)
    form.avatarSource = normalizeAvatarSource(readString(cfg.avatar_source, 'none'))
    form.fixedAvatarAssetPath = readString(cfg.fixed_avatar_asset_path)
    form.avatarDictionaryName = extractDictionaryName(readString(cfg.avatar_dictionary_token))
    form.assetScopeId = readString(cfg.asset_scope_id) || newScopeId()
    return
  }
  if (props.taskType === 'fragment_username_monitor') {
    const form = forms.fragmentUsername
    form.usernamesText = readStringArray(cfg.Usernames ?? cfg.usernames).join('\n')
    form.targetGroupIds = normalizeIds(cfg.TargetGroupIds ?? cfg.targetGroupIds)
    form.checkIntervalSeconds = clamp(readNumber(cfg.CheckIntervalSeconds ?? cfg.checkIntervalSeconds, 300), 60, 3600)
    form.queryDelayMs = clamp(readNumber(cfg.QueryDelayMs ?? cfg.queryDelayMs, 1500), 500, 5000)
    form.durationHours = clamp(readNumber(cfg.DurationHours ?? cfg.durationHours, 0), 0, 720)
    return
  }

  if (props.taskType === 'auto_change_login_email') {
    const form = forms.autoLoginEmail
    const categoryIds = normalizeIds(cfg.category_ids)
    const accountNumbers = readNumberArray(cfg.account_numbers)
    form.categoryIds = categoryIds
    form.accountNumbersText = formatAccountNumbers(accountNumbers)
    form.accountSourceMode = resolveInitialAccountSourceMode(cfg.account_source_mode, categoryIds, accountNumbers)

    const configuredDomains = normalizeEmailDomains(cfg.domains)
    const domains = configuredDomains.length > 0 ? configuredDomains : normalizeEmailDomains(readString(cfg.domain))
    form.domain = domains.join('\n')
    form.triggerDaysAgo = clamp(readNumber(cfg.trigger_days_ago, 6), 0, 30)
    form.triggerWindowHours = clamp(readNumber(cfg.trigger_window_hours, 24), 1, 336)
    form.maxSystemMessages = clamp(readNumber(cfg.max_system_messages, 300), 20, 1000)
    form.force = readBoolean(cfg.force)
    form.autoConfirm = cfg.auto_confirm === undefined ? true : readBoolean(cfg.auto_confirm)
    form.pollIntervalSeconds = clamp(readNumber(cfg.poll_interval_seconds, 5), 2, 30)
    form.pollTimeoutSeconds = clamp(readNumber(cfg.poll_timeout_seconds, 90), 10, 600)
    form.triggerPhrasesText = readStringArray(cfg.trigger_phrases).join('\n')
    return
  }
}

function pushDraft() {
  let next: TaskConfigDraft
  try {
    if (loading.value) {
      next = invalidDraft('配置加载中')
    } else if (metadataError.value) {
      next = invalidDraft(metadataError.value)
    } else if (props.taskType === 'user_chat_active') {
      next = buildUserChatActiveDraft()
    } else if (props.taskType === 'channel_group_private_create') {
      next = buildPrivateCreateDraft()
    } else if (props.taskType === 'channel_group_publicize') {
      next = buildPublicizeDraft()
    } else if (props.taskType === 'fragment_username_monitor') {
      next = buildFragmentUsernameDraft()
    } else if (props.taskType === 'auto_change_login_email') {
      next = buildAutoLoginEmailDraft()
    } else {
      next = invalidDraft('该任务类型没有专用配置表单')
    }
  } catch (error) {
    next = invalidDraft(error instanceof Error ? error.message : '任务配置无效')
  }

  Object.assign(draft, next)
  emit('draft-changed', { ...next })
}

function buildUserChatActiveDraft(): TaskConfigDraft {
  const form = forms.userChatActive

  const { categoryIds, selectedCategories, accountNumbers } = activeAccountSource(form)
  validateAccountSource(form.accountSourceMode, categoryIds, selectedCategories, accountNumbers)


  const targets = uniqueLines(form.targetsText)
  const messageRules = form.messageActionMode === 'send_generated_text'
    ? normalizeUserChatActiveMessageRules(form.messageRules)
    : []
  const dictionary = messageRules.map((x) => x.text).filter(Boolean)
  const sharedImageDictionaryName = sharedRuleImageDictionaryName(messageRules)
  const forwardSourceUrls = form.messageActionMode === 'forward_url' ? uniqueLines(form.forwardSourceUrlsText) : []
  const effectiveMessageMode = form.messageActionMode === 'send_generated_text' ? form.messageMode : 'random'

  if (targets.length === 0) throw new Error('请至少填写一个目标群组/频道/Bot')
  validateUserChatActiveTargetDictionaries(targets)
  if (form.messageActionMode === 'forward_url') {
    if (forwardSourceUrls.length === 0) throw new Error('请至少填写一个转发来源消息链接')
    validateUserChatActiveForwardSourceDictionaries(forwardSourceUrls)
  } else {
    if (messageRules.length === 0) throw new Error('请至少添加一条消息规则')
    for (const rule of messageRules) {
      if (rule.imageDictionaryName && !imageDictionaryNames.value.includes(rule.imageDictionaryName)) throw new Error('请选择有效的图片字典')
    }
  }
  if (form.delayMaxSeconds < form.delayMinSeconds) throw new Error('最大间隔不能小于最小间隔')
  if (!isValidMode(form.accountMode) || !isValidMode(form.targetMode) || !isValidMode(effectiveMessageMode)) throw new Error('模式参数无效')
  if (!isValidMessageActionMode(form.messageActionMode) || !isValidForwardMode(form.forwardMode)) throw new Error('发送动作参数无效')

  const verificationKeywords = form.enableAiVerification ? uniqueLines(form.verificationKeywordsText) : []
  const verificationRegexes = form.enableAiVerification ? uniqueLines(form.verificationRegexText) : []
  const verificationBotUsernames = form.enableAiVerification ? uniqueLines(form.verificationBotUsernamesText).map((x) => x.replace(/^@+/, '')) : []
  if (form.messageActionMode === 'send_generated_text' && form.enableAiVerification) {
    if (form.selectedAiModelOption === '__custom__' && !form.customAiModel.trim()) throw new Error('请填写自定义模型名')
    if (form.verificationMatchMode === 'keyword' && verificationKeywords.length === 0) throw new Error('请至少填写一个验证关键词')
    if (form.verificationMatchMode === 'regex') {
      if (verificationRegexes.length === 0) throw new Error('请至少填写一个验证正则')
      for (const pattern of verificationRegexes) {
        try {
          new RegExp(pattern, 'i')
        } catch (error) {
          throw new Error(`验证正则无效：${error instanceof Error ? error.message : pattern}`)
        }
      }
    }
    if (form.verificationBotUsernameFilterEnabled && verificationBotUsernames.length === 0) {
      throw new Error('请至少填写一个机器人用户名或 ID')
    }
  }

  const config = {
    account_source_mode: form.accountSourceMode,
    category_id: selectedCategories[0]?.id ?? 0,

    category_name: selectedCategories[0]?.name ?? null,
    category_ids: categoryIds,
    category_names: selectedCategories.map((x) => x.name),
    account_numbers: accountNumbers,
    targets,
    message_action_mode: form.messageActionMode,
    reply_to_message_url: form.messageActionMode === 'send_generated_text' ? form.replyToMessageUrl.trim() || null : null,
    forward_source_urls: forwardSourceUrls,
    forward_mode: form.forwardMode,
    skip_if_last_message_from_self: form.skipIfLastMessageFromSelf,
    dictionary,
    image_dictionary_token: sharedImageDictionaryName ? dictionaryToken(sharedImageDictionaryName) : null,
    message_rules: messageRules.map((rule) => ({
      text: rule.text,
      image_dictionary_token: rule.imageDictionaryName ? dictionaryToken(rule.imageDictionaryName) : null,
    })),
    delay_min_ms: secondsToMilliseconds(form.delayMinSeconds),
    delay_max_ms: secondsToMilliseconds(form.delayMaxSeconds),
    account_mode: form.accountMode,
    account_queue_cursor: Math.max(0, form.accountQueueCursor),
    message_mode: effectiveMessageMode,
    target_mode: form.targetMode,
    max_messages: Math.max(0, form.maxMessages),
    enable_ai_verification: form.messageActionMode === 'send_generated_text' && form.enableAiVerification,
    ai_model: form.messageActionMode === 'send_generated_text' && form.enableAiVerification ? resolveAiModel() : null,
    verification_timeout_seconds: form.enableAiVerification ? form.verificationTimeoutSeconds : 15,
    verification_timeout_as_failure: form.messageActionMode === 'send_generated_text' && form.enableAiVerification && form.verificationTimeoutAsFailure,
    verification_match_mode: normalizeVerificationMode(form.verificationMatchMode),
    verification_keywords: form.messageActionMode === 'send_generated_text' ? verificationKeywords : [],
    verification_regexes: form.messageActionMode === 'send_generated_text' ? verificationRegexes : [],
    verification_bot_username_filter: form.messageActionMode === 'send_generated_text' && form.enableAiVerification && form.verificationBotUsernameFilterEnabled,
    verification_bot_usernames: form.messageActionMode === 'send_generated_text' ? verificationBotUsernames : [],
  }

  return validDraft(Math.max(0, form.maxMessages), config)
}


function buildPrivateCreateDraft(): TaskConfigDraft {
  const form = forms.privateCreate
  const { categoryIds, selectedCategories, accountNumbers } = activeAccountSource(form)
  validateAccountSource(form.accountSourceMode, categoryIds, selectedCategories, accountNumbers)

  if (!form.titleTemplate.trim()) throw new Error('标题模板不能为空')
  validateDelay(form.minDelaySeconds, form.maxDelaySeconds)
  validateAvatar(form.avatarSource, form.fixedAvatarAssetPath, form.avatarDictionaryName)

  const isChannel = form.createType === 'channel'
  const config = {
    account_source_mode: form.accountSourceMode,
    category_ids: categoryIds,

    category_names: selectedCategories.map((x) => x.name),
    account_numbers: accountNumbers,
    create_type: isChannel ? 'channel' : 'group',
    channel_group_id: isChannel && form.channelGroupId > 0 ? form.channelGroupId : null,
    channel_group_name: isChannel && form.channelGroupId > 0 ? channelGroups.value.find((x) => x.id === form.channelGroupId)?.name || null : null,
    group_category_id: !isChannel && form.groupCategoryId > 0 ? form.groupCategoryId : null,
    group_category_name: !isChannel && form.groupCategoryId > 0 ? groupCategories.value.find((x) => x.id === form.groupCategoryId)?.name || null : null,
    system_created_limit: Math.max(1, form.systemCreatedLimit),
    per_account_batch_size: Math.max(1, form.perAccountBatchSize),
    min_delay_seconds: Math.max(0, form.minDelaySeconds),
    max_delay_seconds: Math.max(0, form.maxDelaySeconds),
    jitter_percent: clamp(form.jitterPercent, 0, 100),
    title_template: form.titleTemplate.trim(),
    avatar_source: form.avatarSource,
    fixed_avatar_asset_path: form.avatarSource === 'fixed' ? form.fixedAvatarAssetPath.trim() : null,
    avatar_dictionary_token: form.avatarSource === 'dictionary' ? dictionaryToken(form.avatarDictionaryName) : null,
    asset_scope_id: form.avatarSource === 'fixed' ? form.assetScopeId : null,
  }

  return validDraft(automationTotal(categoryIds, accountNumbers, form.perAccountBatchSize), config)
}

function buildPublicizeDraft(): TaskConfigDraft {
  const form = forms.publicize
  const { categoryIds, selectedCategories, accountNumbers } = activeAccountSource(form)
  validateAccountSource(form.accountSourceMode, categoryIds, selectedCategories, accountNumbers)

  if (!form.titleTemplate.trim()) throw new Error('标题模板不能为空')
  if (!form.usernameTemplate.trim()) throw new Error('公开用户名模板不能为空')
  validateDelay(form.minDelaySeconds, form.maxDelaySeconds)
  validateAvatar(form.avatarSource, form.fixedAvatarAssetPath, form.avatarDictionaryName)

  const isChannel = form.targetType === 'channel'
  const targetChannelGroupId = normalizeOptionalCategoryId(form.targetChannelGroupId)
  const targetGroupCategoryId = normalizeOptionalCategoryId(form.targetGroupCategoryId)
  const config = {
    account_source_mode: form.accountSourceMode,
    category_ids: categoryIds,

    category_names: selectedCategories.map((x) => x.name),
    account_numbers: accountNumbers,
    target_type: isChannel ? 'channel' : 'group',
    channel_group_id: isChannel && form.channelGroupId > 0 ? form.channelGroupId : null,
    channel_group_name: isChannel && form.channelGroupId > 0 ? channelGroups.value.find((x) => x.id === form.channelGroupId)?.name || null : null,
    group_category_id: !isChannel && form.groupCategoryId > 0 ? form.groupCategoryId : null,
    group_category_name: !isChannel && form.groupCategoryId > 0 ? groupCategories.value.find((x) => x.id === form.groupCategoryId)?.name || null : null,
    target_channel_group_id: isChannel ? targetChannelGroupId : null,
    target_channel_group_name: isChannel ? optionalChannelGroupName(targetChannelGroupId) : null,
    target_group_category_id: !isChannel ? targetGroupCategoryId : null,
    target_group_category_name: !isChannel ? optionalGroupCategoryName(targetGroupCategoryId) : null,
    min_system_created_days: Math.max(0, form.minSystemCreatedDays),
    max_public_count: Math.max(1, form.maxPublicCount),
    per_account_batch_size: Math.max(1, form.perAccountBatchSize),
    min_delay_seconds: Math.max(0, form.minDelaySeconds),
    max_delay_seconds: Math.max(0, form.maxDelaySeconds),
    jitter_percent: clamp(form.jitterPercent, 0, 100),
    title_template: form.titleTemplate.trim(),
    description_template: form.descriptionTemplate.trim(),
    username_template: form.usernameTemplate.trim(),
    avatar_source: form.avatarSource,
    fixed_avatar_asset_path: form.avatarSource === 'fixed' ? form.fixedAvatarAssetPath.trim() : null,
    avatar_dictionary_token: form.avatarSource === 'dictionary' ? dictionaryToken(form.avatarDictionaryName) : null,
    asset_scope_id: form.avatarSource === 'fixed' ? form.assetScopeId : null,
  }

  return validDraft(automationTotal(categoryIds, accountNumbers, form.perAccountBatchSize), config)
}

function buildFragmentUsernameDraft(): TaskConfigDraft {
  const form = forms.fragmentUsername
  const { usernames, invalidUsernames } = normalizeFragmentUsernames(form.usernamesText)
  if (invalidUsernames.length > 0) throw new Error(`用户名格式不合法：${invalidUsernames.slice(0, 5).join('、')}`)
  if (usernames.length === 0) throw new Error('请至少填写一个监控用户名')

  const targetGroupIds = normalizedSelectedIds(form.targetGroupIds)
  if (targetGroupIds.length === 0) throw new Error('请至少选择一个目标频道分类')

  const config = {
    Usernames: usernames,
    TargetGroupIds: targetGroupIds,
    CheckIntervalSeconds: clamp(Math.trunc(form.checkIntervalSeconds), 60, 3600),
    QueryDelayMs: clamp(Math.trunc(form.queryDelayMs), 500, 5000),
    DurationHours: clamp(Math.trunc(form.durationHours), 0, 720),
    StartedAtUtc: null,
    AssignedUsernames: [],
    LastCheckTime: null,
    Error: null,
    Canceled: false,
  }

  return validDraft(usernames.length, config)
}

function buildAutoLoginEmailDraft(): TaskConfigDraft {
  const form = forms.autoLoginEmail
  const { categoryIds, selectedCategories, accountNumbers } = activeAccountSource(form)
  validateAccountSource(form.accountSourceMode, categoryIds, selectedCategories, accountNumbers)

  const triggerPhrases = uniqueLines(form.triggerPhrasesText)
  const domains = normalizeEmailDomains(form.domain)
  const config = {
    account_source_mode: form.accountSourceMode,
    category_ids: categoryIds,

    category_names: selectedCategories.map((x) => x.name),
    account_numbers: accountNumbers,
    domain: domains[0] || null,
    domains,
    trigger_days_ago: clamp(form.triggerDaysAgo, 0, 30),
    trigger_window_hours: clamp(form.triggerWindowHours, 1, 336),
    max_system_messages: clamp(form.maxSystemMessages, 20, 1000),
    force: form.force,
    auto_confirm: form.autoConfirm,
    poll_interval_seconds: clamp(form.pollIntervalSeconds, 2, 30),
    poll_timeout_seconds: clamp(form.pollTimeoutSeconds, 10, 600),
    trigger_phrases: triggerPhrases,
  }

  return validDraft(automationTotal(categoryIds, accountNumbers, 1), config)
}


async function uploadAvatar(kind: AutomationKind, file: UploadFile) {
  const raw = file.raw
  if (!raw) return

  const formState = forms[kind]
  formState.uploadingAvatar = true
  try {
    const form = new FormData()
    form.append('scopeId', formState.assetScopeId)
    form.append('file', raw)
    const result = await panelApi.uploadTaskAvatarAsset(form)
    formState.assetScopeId = result.scopeId
    formState.fixedAvatarAssetPath = result.assetPath
    formState.avatarSource = 'fixed'
    ElMessage.success('固定头像已上传')
  } finally {
    formState.uploadingAvatar = false
  }
}

function applyAiModelSelection(model?: string | null) {
  const normalized = (model || '').trim()
  const form = forms.userChatActive
  form.aiModel = normalized
  if (!normalized) {
    form.selectedAiModelOption = '__global__'
    form.customAiModel = ''
    return
  }

  const preset = selectableAiModels.value.find((x) => x.toLowerCase() === normalized.toLowerCase())
  if (preset) {
    form.selectedAiModelOption = preset
    form.customAiModel = ''
    return
  }

  form.selectedAiModelOption = '__custom__'
  form.customAiModel = normalized
}



type AccountSourceForm = {
  accountSourceMode: AccountSourceMode
  categoryIds: number[]
  accountNumbersText: string
}

function activeAccountSource(form: AccountSourceForm) {
  const categoryIds = form.accountSourceMode === 'category' ? normalizedSelectedIds(form.categoryIds) : []
  const selectedCategories = form.accountSourceMode === 'category' ? selectedAccountCategories(categoryIds) : []
  const accountNumbers = form.accountSourceMode === 'number' ? parseAccountNumbers(form.accountNumbersText) : []
  return { categoryIds, selectedCategories, accountNumbers }
}

function validateAccountSource(mode: AccountSourceMode, categoryIds: number[], selectedCategories: AccountCategory[], accountNumbers: number[]) {
  if (mode === 'category') {
    if (categoryIds.length === 0) throw new Error('请选择执行账号分类')
    if (selectedCategories.length === 0) throw new Error('请选择有效的执行账号分类')
    return
  }

  if (accountNumbers.length === 0) throw new Error('请填写账号编号')
  const missing = accountNumbers.filter((x) => !accountIndex.value.byNumber.has(x))
  if (missing.length > 0) throw new Error(`账号编号不存在或不可操作：${missing.map((x) => `#${x}`).join('、')}`)
}

function resolveInitialAccountSourceMode(value: unknown, categoryIds: number[], accountNumbers: number[]): AccountSourceMode {
  if (value === 'category' || value === 'number') return value
  return categoryIds.length > 0 || accountNumbers.length === 0 ? 'category' : 'number'
}


function automationTotal(categoryIds: number[], accountNumbers: number[], perAccountBatchSize: number) {
  // 表单一次只使用一种账号来源，分类和编号已分别去重并校验。
  const count = categoryIds.length
    ? categoryIds.reduce((sum, id) => sum + (accountIndex.value.categoryCounts.get(id) || 0), 0)
    : accountNumbers.length
  return count * Math.max(1, perAccountBatchSize)
}

function selectedOperationAccounts(text: string) {
  const index = accountIndex.value.byNumber
  return parseAccountNumbers(text).sort((a, b) => a - b)
    .map(number => index.get(number))
    .filter((account): account is OperationAccount => account !== undefined)
}

function resolveAiModel() {
  const form = forms.userChatActive
  if (form.selectedAiModelOption === '__global__') return null
  if (form.selectedAiModelOption === '__custom__') return form.customAiModel.trim() || null
  return form.selectedAiModelOption.trim() || null
}

function normalizeEmailDomains(value: unknown) {
  const input = Array.isArray(value) ? value.join('\n') : String(value ?? '')
  const result: string[] = []
  const seen = new Set<string>()
  for (const raw of input.split(/[\s,，;；]+/)) {
    let domain = raw.trim().replace(/^@+/, '')
    if (domain.toLowerCase().startsWith('mailto:')) domain = domain.slice(7)
    const at = domain.lastIndexOf('@')
    if (at >= 0) domain = domain.slice(at + 1)
    domain = domain.trim().replace(/^@+/, '').replace(/\.+$/, '').toLowerCase()
    if (!domain || seen.has(domain)) continue
    seen.add(domain)
    result.push(domain)
  }
  return result
}

function selectedAccountCategories(ids: number[]) {
  const set = new Set(ids)
  return accountCategories.value.filter((x) => set.has(x.id))
}


function validateDelay(min: number, max: number) {
  if (min < 0 || max < 0) throw new Error('间隔不能为负数')
  if (max < min) throw new Error('最大间隔不能小于最小间隔')
}

function validateAvatar(source: AvatarSource, fixedPath: string, dictionaryName: string) {
  if (source === 'fixed' && !fixedPath.trim()) throw new Error('请先上传固定头像')
  if (source === 'dictionary' && !dictionaryName.trim()) throw new Error('请选择图片字典')
}

function categoryLabel(item: AccountCategory) {
  return `${item.name} (${item.accountCount})`
}

function validDraft(total: number, config: unknown): TaskConfigDraft {
  return {
    total: Math.max(0, total),
    config: JSON.stringify(config, null, 2),
    canSubmit: true,
    validationError: null,
  }
}

function invalidDraft(message: string): TaskConfigDraft {
  return { total: 0, config: null, canSubmit: false, validationError: message }
}

function defaultUserChatActiveForm() {
  return {
    accountSourceMode: 'category' as AccountSourceMode,

    categoryIds: [] as number[],
    accountNumbersText: '',
    targetsText: '',
    messageRules: [defaultUserChatActiveMessageRule()],
    bulkRulesText: '',
    messageActionMode: 'send_generated_text' as UserChatActiveMessageActionMode,
    replyToMessageUrl: '',
    forwardSourceUrlsText: '',
    forwardMode: 'with_attribution' as UserChatActiveForwardMode,
    skipIfLastMessageFromSelf: false,
    delayMinSeconds: 15,
    delayMaxSeconds: 45,
    maxMessages: 0,
    accountQueueCursor: 0,
    accountMode: 'random',
    targetMode: 'queue',
    messageMode: 'random',
    enableAiVerification: false,
    aiModel: '',
    selectedAiModelOption: '__global__',
    customAiModel: '',
    verificationTimeoutSeconds: 15,
    verificationTimeoutAsFailure: false,
    verificationMatchMode: 'mention_or_reply',
    verificationKeywordsText: '',
    verificationRegexText: '',
    verificationBotUsernameFilterEnabled: false,
    verificationBotUsernamesText: '',
  }
}

function defaultUserChatActiveMessageRule(text = '', imageDictionaryName = ''): UserChatActiveMessageRuleForm {
  return {
    id: newScopeId(),
    text,
    imageDictionaryName,
  }
}

function addUserChatActiveRule(text = '', imageDictionaryName = '') {
  forms.userChatActive.messageRules.push(defaultUserChatActiveMessageRule(text, imageDictionaryName))
}

function removeUserChatActiveRule(index: number) {
  if (forms.userChatActive.messageRules.length <= 1) return
  forms.userChatActive.messageRules.splice(index, 1)
}

function appendUserChatActiveLineRules() {
  const lines = parseLines(forms.userChatActive.bulkRulesText)
  if (lines.length === 0) {
    ElMessage.warning('请先填写要追加的消息文字')
    return
  }

  const rules = forms.userChatActive.messageRules
  if (rules.length === 1 && !rules[0].text.trim() && !rules[0].imageDictionaryName.trim()) {
    rules.splice(0, 1)
  }

  for (const line of lines) {
    rules.push(defaultUserChatActiveMessageRule(line))
  }
  forms.userChatActive.bulkRulesText = ''
}


function defaultPrivateCreateForm() {
  return {
    categoryIds: [] as number[],
    accountNumbersText: '',
    createType: 'channel',
    channelGroupId: 0,
    groupCategoryId: 0,
    titleTemplate: '',
    systemCreatedLimit: 10,
    perAccountBatchSize: 1,
    minDelaySeconds: 10,
    maxDelaySeconds: 30,
    jitterPercent: 20,
    accountSourceMode: 'category' as AccountSourceMode,

    avatarSource: 'none' as AvatarSource,
    fixedAvatarAssetPath: '',
    avatarDictionaryName: '',
    assetScopeId: newScopeId(),
    uploadingAvatar: false,
  }
}

function defaultPublicizeForm() {
  return {
    categoryIds: [] as number[],
    accountNumbersText: '',
    targetType: 'channel',
    channelGroupId: 0,
    groupCategoryId: 0,
    targetChannelGroupId: -1,
    targetGroupCategoryId: -1,
    titleTemplate: '',
    descriptionTemplate: '',
    usernameTemplate: '',
    minSystemCreatedDays: 0,
    maxPublicCount: 10,
    perAccountBatchSize: 1,
    minDelaySeconds: 10,
    maxDelaySeconds: 30,
    jitterPercent: 20,
    avatarSource: 'none' as AvatarSource,
    accountSourceMode: 'category' as AccountSourceMode,

    fixedAvatarAssetPath: '',
    avatarDictionaryName: '',
    assetScopeId: newScopeId(),
    uploadingAvatar: false,
  }
}

function defaultFragmentUsernameForm() {
  return {
    usernamesText: '',
    targetGroupIds: [] as number[],
    checkIntervalSeconds: 300,
    queryDelayMs: 1500,
    durationHours: 0,
  }
}

function defaultAutoLoginEmailForm() {
  return {
    accountSourceMode: 'category' as AccountSourceMode,

    categoryIds: [] as number[],
    accountNumbersText: '',
    domain: '',
    triggerDaysAgo: 6,
    triggerWindowHours: 24,
    maxSystemMessages: 300,
    force: false,
    autoConfirm: true,
    pollIntervalSeconds: 5,
    pollTimeoutSeconds: 90,
    triggerPhrasesText: '',
  }
}

function readUserChatActiveMessageRules(value: unknown, legacyDictionary: string[], legacyImageDictionaryName: string) {
  const rules: UserChatActiveMessageRuleForm[] = []
  if (Array.isArray(value)) {
    for (const item of value) {
      if (!item || typeof item !== 'object') continue
      const record = item as Record<string, unknown>
      const text = normalizeMultilineText(readString(record.text))
      const imageDictionaryName = extractDictionaryName(readString(record.image_dictionary_token))
      if (text || imageDictionaryName) rules.push(defaultUserChatActiveMessageRule(text, imageDictionaryName))
    }
  }

  if (rules.length > 0) return rules
  if (legacyDictionary.length > 0) return legacyDictionary.map((text) => defaultUserChatActiveMessageRule(text, legacyImageDictionaryName))
  if (legacyImageDictionaryName) return [defaultUserChatActiveMessageRule('', legacyImageDictionaryName)]
  return [defaultUserChatActiveMessageRule()]
}

function normalizeUserChatActiveMessageRules(rules: UserChatActiveMessageRuleForm[]) {
  return rules
    .map((rule) => ({
      text: normalizeMultilineText(rule.text),
      imageDictionaryName: rule.imageDictionaryName.trim(),
    }))
    .filter((rule) => rule.text || rule.imageDictionaryName)
}

function validateUserChatActiveTargetDictionaries(targets: string[]) {
  const available = availableTextDictionaries.value
  for (const target of targets) {
    const tokenName = extractSingleDictionaryTokenName(target)
    if (!tokenName) continue
    if (tokenName.toLowerCase() === 'time') throw new Error('目标字典不能使用内置时间变量 {time}')
    if (!available.has(tokenName.toLowerCase())) throw new Error(`目标字典无效：{${tokenName}} 不是已启用且有内容的文本字典`)
  }
}

function validateUserChatActiveForwardSourceDictionaries(sourceUrls: string[]) {
  const available = availableTextDictionaries.value
  for (const sourceUrl of sourceUrls) {
    const tokenName = extractSingleDictionaryTokenName(sourceUrl)
    if (!tokenName) continue
    if (tokenName.toLowerCase() === 'time') throw new Error('转发来源字典不能使用内置时间变量 {time}')
    if (!available.has(tokenName.toLowerCase())) throw new Error(`转发来源字典无效：{${tokenName}} 不是已启用且有内容的文本字典`)
  }
}

function extractSingleDictionaryTokenName(value: string) {
  const match = value.trim().match(/^\{([a-zA-Z0-9_]+)\}$/)
  return match ? match[1] : ''
}

function sharedRuleImageDictionaryName(rules: Array<{ imageDictionaryName: string }>) {
  const names = Array.from(new Set(rules.map((x) => x.imageDictionaryName.trim())))
  return names.length === 1 && names[0] ? names[0] : ''
}

function normalizeMultilineText(value: string) {
  return value.replace(/\r\n/g, '\n').replace(/\r/g, '\n').trim()
}

function normalizeFragmentUsernames(value: string) {
  const usernames: string[] = []
  const invalidUsernames: string[] = []
  const seen = new Set<string>()

  for (const raw of value.split(/[\s,，;；]+/)) {
    const username = raw.trim().replace(/^@+/, '').toLowerCase()
    if (!username) continue
    if (!/^[a-z][a-z0-9_]{4,31}$/.test(username)) {
      invalidUsernames.push(username)
      continue
    }
    if (!seen.has(username)) {
      seen.add(username)
      usernames.push(username)
    }
  }

  return { usernames, invalidUsernames }
}



function parseLines(value: string) {
  return value.split(/\r?\n/).map((x) => x.trim()).filter(Boolean)
}

function uniqueLines(value: string) {
  return Array.from(new Set(parseLines(value)))
}

function normalizedSelectedIds(values: number[]) {
  return Array.from(new Set(values.map((x) => Number(x)).filter((x) => Number.isFinite(x) && x > 0)))
}

function parseAccountNumbers(value: string) {
  return Array.from(new Set(
    value
      .split(/[\s,，、;；]+/)
      .map((x) => x.trim().replace(/^#+/, ''))
      .filter(Boolean)
      .map((x) => Number(x))
      .filter((x) => Number.isFinite(x) && x > 0)
      .map((x) => Math.trunc(x)),
  ))
}

function formatAccountNumbers(values: number[]) {
  return values.map((x) => `#${x}`).join('\n')
}

function readNumberArray(value: unknown) {
  return Array.isArray(value)
    ? Array.from(new Set(value.map((x) => Number(x)).filter((x) => Number.isFinite(x) && x > 0).map((x) => Math.trunc(x))))
    : []
}

function readOptionalCategoryId(value: unknown) {
  if (value === null || value === undefined) return -1
  const n = Number(value)
  return Number.isFinite(n) ? Math.max(0, Math.trunc(n)) : -1
}

function normalizeOptionalCategoryId(value: number) {
  const n = Number(value)
  if (!Number.isFinite(n) || n < 0) return null
  return Math.trunc(n)
}

function optionalChannelGroupName(id: number | null) {
  if (id === null) return '保持原分组'
  if (id <= 0) return '未分组'
  return channelGroups.value.find((x) => x.id === id)?.name || null
}

function optionalGroupCategoryName(id: number | null) {
  if (id === null) return '保持原分类'
  if (id <= 0) return '未分类'
  return groupCategories.value.find((x) => x.id === id)?.name || null
}

function normalizeIds(value: unknown, fallback = 0) {
  const ids = Array.isArray(value)
    ? value.map((x) => Number(x)).filter((x) => Number.isFinite(x) && x > 0)
    : []
  if (ids.length === 0 && fallback > 0) ids.push(fallback)
  return Array.from(new Set(ids))
}

function readStringArray(value: unknown) {
  return Array.isArray(value) ? value.map((x) => String(x ?? '').trim()).filter(Boolean) : []
}

function readString(value: unknown, fallback = '') {
  return typeof value === 'string' ? value.trim() : fallback
}

function readNumber(value: unknown, fallback = 0) {
  const n = Number(value)
  return Number.isFinite(n) ? n : fallback
}

function readOptionalPositiveNumber(value: unknown) {
  if (value === null || value === undefined) return null
  const n = Number(value)
  return Number.isFinite(n) && n > 0 ? Math.trunc(n) : null
}

function readBoolean(value: unknown) {
  return value === true
}

function secondsToMilliseconds(value: number) {
  return Math.round(Math.max(0, value) * 1000)
}

function millisecondsToSeconds(value: number) {
  return Math.round(Math.max(0, value) / 10) / 100
}

function normalizeMode(value: string) {
  return value.toLowerCase() === 'queue' ? 'queue' : 'random'
}

function isValidMode(value: string) {
  return value === 'random' || value === 'queue'
}

function normalizeMessageActionMode(value: string): UserChatActiveMessageActionMode {
  return value === 'forward_url' ? 'forward_url' : 'send_generated_text'
}

function isValidMessageActionMode(value: string) {
  return value === 'send_generated_text' || value === 'forward_url'
}

function normalizeForwardMode(value: string): UserChatActiveForwardMode {
  return value === 'hide_attribution' ? 'hide_attribution' : 'with_attribution'
}

function isValidForwardMode(value: string) {
  return value === 'with_attribution' || value === 'hide_attribution'
}

function normalizeVerificationMode(value: string) {
  if (value === 'keyword' || value === 'regex') return value
  return 'mention_or_reply'
}

function normalizeObjectType(value: string) {
  return value.toLowerCase() === 'group' ? 'group' : 'channel'
}

function normalizeAvatarSource(value: string): AvatarSource {
  if (value === 'fixed' || value === 'dictionary') return value
  return 'none'
}

function dictionaryToken(name: string) {
  return name.trim() ? `{${name.trim().replace(/[{}]/g, '')}}` : null
}

function extractDictionaryName(token: string) {
  const text = token.trim()
  return text.startsWith('{') && text.endsWith('}') ? text.slice(1, -1) : ''
}

function clamp(value: number, min: number, max: number) {
  return Math.min(max, Math.max(min, value))
}

function newScopeId() {
  if (globalThis.crypto?.randomUUID) return globalThis.crypto.randomUUID().replace(/-/g, '')
  return Math.random().toString(16).slice(2) + Date.now().toString(16)
}

const DelayFields = defineComponent({
  name: 'DelayFields',
  props: {
    minDelay: { type: Number, required: true },
    maxDelay: { type: Number, required: true },
    jitter: { type: Number, required: true },
  },
  emits: ['update:minDelay', 'update:maxDelay', 'update:jitter'],
  setup(props, { emit }) {
    return () => h(ElRow, { gutter: 12 }, () => [
      h(ElCol, { span: 8 }, () => h(ElFormItem, { label: '最小间隔' }, () =>
        h(ElInputNumber, { modelValue: props.minDelay, min: 0, max: 3600, class: 'full', 'onUpdate:modelValue': (v: number | undefined) => emit('update:minDelay', v ?? 0) }),
      )),
      h(ElCol, { span: 8 }, () => h(ElFormItem, { label: '最大间隔' }, () =>
        h(ElInputNumber, { modelValue: props.maxDelay, min: 0, max: 3600, class: 'full', 'onUpdate:modelValue': (v: number | undefined) => emit('update:maxDelay', v ?? 0) }),
      )),
      h(ElCol, { span: 8 }, () => h(ElFormItem, { label: '抖动%' }, () =>
        h(ElInputNumber, { modelValue: props.jitter, min: 0, max: 100, class: 'full', 'onUpdate:modelValue': (v: number | undefined) => emit('update:jitter', v ?? 0) }),
      )),
    ])
  },
})

const AvatarFields = defineComponent({
  name: 'AvatarFields',
  props: {

    avatarSource: { type: String, required: true },
    fixedAvatarAssetPath: { type: String, required: true },
    avatarDictionaryName: { type: String, required: true },

    imageDictionaries: { type: Array<string>, required: true },
    uploading: { type: Boolean, required: true },
  },
  emits: ['update:avatarSource', 'update:avatarDictionaryName', 'upload'],
  setup(props, { emit }) {
    return () => [
      h(ElFormItem, { label: '头像来源' }, () =>
        h(ElRadioGroup, {
          modelValue: props.avatarSource,
          'onUpdate:modelValue': (v: string | number | boolean | undefined) => emit('update:avatarSource', String(v || 'none')),
        }, () => [
          h(ElRadioButton, { label: 'none' }, () => '不设置'),
          h(ElRadioButton, { label: 'fixed' }, () => '固定上传'),
          h(ElRadioButton, { label: 'dictionary' }, () => '图片字典变量'),
        ]),
      ),
      props.avatarSource === 'fixed'
        ? h(ElFormItem, { label: '固定头像' }, () => [
          h(ElUpload, {
            autoUpload: false,
            limit: 1,
            accept: 'image/*',
            showFileList: false,
            onChange: (file: UploadFile) => emit('upload', file),
          }, () => h(ElButton, { loading: props.uploading }, () => props.fixedAvatarAssetPath ? '重新上传头像' : '上传固定头像')),
          props.fixedAvatarAssetPath
            ? h(ElText, { class: 'avatar-path', type: 'info', size: 'small' }, () => `已保存头像：${props.fixedAvatarAssetPath}`)
            : null,
        ])
        : null,
      props.avatarSource === 'dictionary'
        ? h(ElFormItem, { label: '图片字典' }, () =>
          h(ElSelect, {
            modelValue: props.avatarDictionaryName,
            class: 'full',
            placeholder: '请选择图片字典',
            'onUpdate:modelValue': (v: string) => emit('update:avatarDictionaryName', v),
          }, () => [
            h(ElOption, { label: '-- 请选择图片字典 --', value: '' }),
            ...props.imageDictionaries.map((name) => h(ElOption, { key: name, label: name, value: name })),
          ]),
        )
        : null,
    ]
  },
})
</script>

<style scoped>
.full {
  width: 100%;
}

.form-hint {
  margin: -8px 0 14px 96px;
  color: var(--el-text-color-secondary);
  font-size: 12px;
  line-height: 1.5;
}

.form-hint.no-offset {
  margin-left: 0;
}

.task-config-form {
  min-width: 0;
}
.message-rule-section {
  margin-bottom: 14px;
}

.message-rule-toolbar {
  display: flex;
  align-items: flex-start;
  justify-content: space-between;
  gap: 12px;
  margin-bottom: 10px;
}

.message-rule-card {
  padding: 12px 12px 2px;
  margin-bottom: 10px;
  border: 1px solid var(--el-border-color-light);
  border-radius: 8px;
  background: var(--el-fill-color-lighter);
}

.message-rule-card-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  margin-bottom: 8px;
  color: var(--el-text-color-regular);
  font-weight: 600;
}

.form-hint.compact {
  margin-bottom: 0;
}

@media (max-width: 640px) {
  .form-hint {
    margin-left: 0;
  }

  .message-rule-toolbar {
    flex-direction: column;
    align-items: stretch;
  }

  .message-rule-toolbar .el-button {
    width: 100%;
    margin-left: 0;
  }

  :deep(.el-row) {
    row-gap: 0;
  }

  :deep(.el-col) {
    flex: 0 0 100%;
    max-width: 100%;
  }

  :deep(.el-form-item) {
    display: block;
  }

  :deep(.el-form-item__label) {
    justify-content: flex-start;
    width: 100%;
    height: auto;
    margin-bottom: 6px;
    line-height: 1.4;
  }

  :deep(.el-form-item__content) {
    min-width: 0;
    margin-left: 0 !important;
  }

  :deep(.el-radio-group) {
    display: grid;
    grid-template-columns: 1fr;
    width: 100%;
  }

  :deep(.el-radio-button),
  :deep(.el-radio-button__inner) {
    width: 100%;
  }

  :deep(.el-radio-button__inner) {
    white-space: normal;
    line-height: 1.35;
  }
}

.avatar-path {
  display: block;
  margin-top: 8px;
  word-break: break-all;
}
</style>
