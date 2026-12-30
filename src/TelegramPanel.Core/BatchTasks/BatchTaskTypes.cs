namespace TelegramPanel.Core.BatchTasks;

/// <summary>
/// 批量任务类型常量（数据库中 BatchTask.TaskType 的取值）。
/// </summary>
public static class BatchTaskTypes
{
    // Bot 任务（现有）
    public const string Invite = "invite";
    public const string SetAdmin = "set_admin";
    public const string BotChannelSetAdminsByAccount = "bot_channel_set_admins_by_account";
    public const string BotSetAdmins = "bot_set_admins";
    public const string BotChannelInviteUsers = "bot_channel_invite_users";
    public const string ExternalApiKick = "external_api_kick";

    // User 任务（新增）
    public const string UserJoinSubscribe = "user_join_subscribe";
    public const string UserChatActive = "user_chat_active";
    public const string ChannelInviteUsers = "channel_invite_users";
    public const string GroupInviteUsers = "group_invite_users";
    public const string ChannelGroupPrivateCreate = "channel_group_private_create";
    public const string OpenApiCreate = "open_api_create";
    public const string ChannelGroupPublicize = "channel_group_publicize";
    public const string AutoChangeLoginEmail = "auto_change_login_email";

    // System 任务（记录到任务中心）
    public const string AccountAutoSync = "account_auto_sync";

}
