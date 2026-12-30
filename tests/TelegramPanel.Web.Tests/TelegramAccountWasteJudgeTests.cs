using TelegramPanel.Core.Models;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data.Entities;
using TelegramPanel.Web.Services;
using Xunit;

namespace TelegramPanel.Web.Tests;

public sealed class TelegramAccountWasteJudgeTests
{
    [Theory]
    [InlineData("连接失败")]
    [InlineData("连接失败：A task was canceled.")]
    [InlineData("请求超时")]
    [InlineData("刷新失败")]
    [InlineData("创建频道探测失败")]
    [InlineData("无法获取账号资料")]
    [InlineData("已取消")]
    [InlineData("触发限流（FLOOD_WAIT）")]
    [InlineData("代理连接失败，可能是 Session 失效")]
    [InlineData("请求超时，可能是账号受限")]
    [InlineData("Unrestricted")]
    [InlineData("INPUT_USER_DEACTIVATED")]
    [InlineData("创建的测试频道已被删除")]
    [InlineData("账号被封禁")]
    [InlineData("被封禁/停用（PHONE_NUMBER_BANNED）")]
    [InlineData("账号被停用（USER_DEACTIVATED）")]
    [InlineData("Session 失效（AUTH_KEY_UNREGISTERED）")]
    [InlineData("Session 冲突（AUTH_KEY_DUPLICATED）")]
    [InlineData("Session 已被撤销（SESSION_REVOKED）")]
    [InlineData("Session 无法读取（Can't read session block）")]
    [InlineData("账号受限（Restricted）")]
    [InlineData("账号被冻结（FROZEN_METHOD_INVALID）")]
    [InlineData("需要两步验证密码（SESSION_PASSWORD_NEEDED）")]
    [InlineData("账号已注销/被删除")]
    [InlineData(ConfirmedAccountStatus.Banned)]
    [InlineData(ConfirmedAccountStatus.Deleted)]
    public void 瞬时或不确定状态不会判为废号(string summary)
    {
        var status = CreateStatus(summary);

        var isWaste = TelegramAccountWasteJudge.TryGetWasteReason(status, out var reason);

        Assert.False(isWaste);
        Assert.Empty(reason);
        Assert.False(TelegramAccountWasteJudge.IsWaste(status));
    }

    [Fact]
    public void 未恢复登录不能证明账号已被删除()
    {
        var error = new InvalidOperationException("账号未登录或 session 已失效，请重新登录生成新的 session");
        var (summary, details) = AccountTelegramToolsService.MapTelegramException(error);

        Assert.Equal("未恢复登录", summary);
        Assert.False(TelegramAccountWasteJudge.IsWaste(CreateStatus(summary) with { Details = details }));
    }

    [Fact]
    public void 探测失败不能因前一步资料受限而删除账号()
    {
        var status = CreateStatus("创建频道探测失败", CreateProfile(isRestricted: true));
        Assert.False(TelegramAccountWasteJudge.IsWaste(status));
    }

    [Theory]
    [InlineData(401, "USER_DEACTIVATED", ConfirmedAccountStatus.Deleted)]
    [InlineData(401, "USER_DEACTIVATED_BAN", ConfirmedAccountStatus.Banned)]
    [InlineData(400, "PHONE_NUMBER_BANNED", ConfirmedAccountStatus.Banned)]
    public void 仅接受账号复查收到的准确封禁注销错误(int code, string message, string expectedReason)
    {
        var rpc = new TL.RpcException(code, message);
        foreach (var error in new Exception[] { rpc, new AccountTelegramToolsService.TelegramSessionLoadException(rpc) })
        {
            var status = AccountTelegramToolsService.BuildAccountFailureStatus(23, error, DateTime.UtcNow);
            Assert.True(TelegramAccountWasteJudge.TryGetWasteReason(status, out var reason));
            Assert.Equal(expectedReason, reason);
            Assert.Equal(23, status.ConfirmedWasteAccountId);
            Assert.False(TelegramAccountWasteJudge.IsWaste(status with { Ok = true }));
        }
    }

    [Theory]
    [InlineData(400, "INPUT_USER_DEACTIVATED")]
    [InlineData(400, "USER_DEACTIVATED")]
    [InlineData(401, "USER_DEACTIVATED_BAN_EXTRA")]
    [InlineData(401, "AUTH_KEY_UNREGISTERED")]
    [InlineData(401, "SESSION_REVOKED")]
    [InlineData(401, "SESSION_PASSWORD_NEEDED")]
    [InlineData(420, "FROZEN_METHOD_INVALID")]
    [InlineData(420, "FLOOD_WAIT_30")]
    [InlineData(400, "USER_RESTRICTED")]
    public void 其他接口错误和会话问题均保留(int code, string message)
    {
        var status = AccountTelegramToolsService.BuildAccountFailureStatus(23, new TL.RpcException(code, message), DateTime.UtcNow);
        Assert.False(TelegramAccountWasteJudge.IsWaste(status));
    }

    [Fact]
    public void 连接故障中的关键词或嵌套异常不是封禁证据()
    {
        var error = new IOException("代理连接失败：PHONE_NUMBER_BANNED", new TL.RpcException(401, "USER_DEACTIVATED"));
        var status = AccountTelegramToolsService.BuildAccountFailureStatus(23, error, DateTime.UtcNow);
        Assert.False(TelegramAccountWasteJudge.IsWaste(status));
        Assert.False(TelegramAccountWasteJudge.IsWaste(AccountTelegramToolsService.BuildAccountFailureStatus(
            23, new InvalidOperationException("USER_DEACTIVATED_BAN"), DateTime.UtcNow)));
    }

    [Fact]
    public void 超时消息中列举的可能原因不会阻断后台同步()
    {
        var error = new TimeoutException("Telegram 请求超时，可能是 Session 失效、账号受限、网络异常或代理异常");
        var status = AccountTelegramToolsService.BuildAccountFailureStatus(23, error, DateTime.UtcNow);
        var account = new Account { TelegramStatusSummary = status.Summary, TelegramStatusDetails = status.Details };
        Assert.False(DataSyncService.HasUnusableSession(account));
        account.TelegramStatusSummary = "Session 失效（AUTH_KEY_UNREGISTERED）";
        Assert.True(DataSyncService.HasUnusableSession(account));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    [InlineData(2, false)]
    public void 注销资料必须与绑定用户一致(long userId, bool expected)
    {
        var status = AccountTelegramToolsService.BuildDeletedProfileStatus(
            new Account { Id = 23, UserId = userId }, CreateProfile(isDeleted: true), DateTime.UtcNow);
        Assert.Equal(expected, TelegramAccountWasteJudge.IsWaste(status));
    }

    [Fact]
    public void 受限或历史注销资料快照不能单独触发清理()
    {
        Assert.False(TelegramAccountWasteJudge.IsWaste(CreateStatus("正常", CreateProfile(isRestricted: true))));
        Assert.False(TelegramAccountWasteJudge.IsWaste(CreateStatus("连接失败", CreateProfile(isDeleted: true))));
    }

    [Fact]
    public void 空状态不会判为废号()
    {
        Assert.False(TelegramAccountWasteJudge.TryGetWasteReason(null, out var reason));
        Assert.Empty(reason);
    }

    private static TelegramAccountStatusResult CreateStatus(
        string summary,
        TelegramAccountProfile? profile = null) =>
        new(
            Ok: false,
            Summary: summary,
            Details: null,
            CheckedAtUtc: DateTime.UtcNow,
            Profile: profile);

    private static TelegramAccountProfile CreateProfile(
        bool isDeleted = false,
        bool isRestricted = false) =>
        new(
            UserId: 1,
            Phone: null,
            Username: null,
            FirstName: null,
            LastName: null,
            IsDeleted: isDeleted,
            IsScam: false,
            IsFake: false,
            IsRestricted: isRestricted,
            IsVerified: false,
            IsPremium: false);
}
