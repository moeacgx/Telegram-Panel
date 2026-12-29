<template>
  <ListActionMenu
    :label="batch ? '批量操作' : undefined"
    :title="batch ? '已选 ' + rows.length + ' 个频道' : rows[0].title"
    :disabled="disabled"
  >
    <li class="menu-group" role="presentation">频道管理</li>
    <el-dropdown-item v-if="!batch" :icon="InfoFilled" @click="run('detail')">查看详情</el-dropdown-item>
    <el-dropdown-item :icon="CircleCheck" :disabled="!rows.length" @click="run('status')">检测状态</el-dropdown-item>
    <el-dropdown-item v-if="!batch" :icon="Link" @click="run('copy')">复制链接</el-dropdown-item>
    <el-dropdown-item v-if="!batch" :icon="Edit" @click="run('edit')">编辑频道</el-dropdown-item>
    <el-dropdown-item :icon="Download" :disabled="!rows.length" @click="run('export')">导出邀请</el-dropdown-item>
    <el-dropdown-item :icon="CollectionTag" :disabled="!rows.length" @click="run('category')">设置分类</el-dropdown-item>
    <li class="menu-group" role="presentation">成员与权限</li>
    <el-dropdown-item :icon="UserFilled" :disabled="!rows.length" @click="run('account')">设置管理员（账号执行）</el-dropdown-item>
    <el-dropdown-item :icon="UserFilled" :disabled="!rows.length" @click="run('bot')">设置管理员（机器人/ID）</el-dropdown-item>
    <el-dropdown-item :icon="User" :disabled="!rows.length" @click="run('invite')">邀请成员</el-dropdown-item>
    <li class="menu-group" role="presentation">移除</li>
    <el-dropdown-item class="danger" :icon="Remove" :disabled="!rows.length" @click="run('ban')">踢出用户</el-dropdown-item>
    <el-dropdown-item class="danger" :icon="Delete" :disabled="!rows.length" @click="run('delete')">删除频道</el-dropdown-item>
  </ListActionMenu>
</template>

<script lang="ts">
export type BotChannelAction = 'detail' | 'status' | 'copy' | 'edit' | 'export' | 'category'
  | 'account' | 'bot' | 'invite' | 'ban' | 'delete'
</script>

<script setup lang="ts">
import { CircleCheck, CollectionTag, Delete, Download, Edit, InfoFilled, Link, Remove, User, UserFilled } from '@element-plus/icons-vue'
import type { BotChannelListItem } from '@/api/types'
import ListActionMenu from '@/components/ListActionMenu.vue'

const props = defineProps<{ rows: BotChannelListItem[]; batch?: boolean; disabled?: boolean }>()
const emit = defineEmits<{ action: [action: BotChannelAction, rows: BotChannelListItem[]] }>()

function run(action: BotChannelAction) {
  emit('action', action, [...props.rows])
}
</script>
