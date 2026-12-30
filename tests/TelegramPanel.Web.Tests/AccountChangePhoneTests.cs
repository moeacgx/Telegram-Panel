using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;
using TL;
using Xunit;

namespace TelegramPanel.Web.Tests;

public sealed class AccountChangePhoneTests : IDisposable
{
    private const string Original = "12025550101";
    private const string Target = "8613800138000";
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly ServiceProvider _provider;
    private readonly AccountChangePhoneService _service;

    public AccountChangePhoneTests()
    {
        _connection.Open();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection));
        services.AddSingleton<AccountChangePhoneService>();
        _provider = services.BuildServiceProvider();
        _service = _provider.GetRequiredService<AccountChangePhoneService>();
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        db.Accounts.AddRange(new Account
        {
            Id = 1, UserId = 42, Phone = Original, SessionPath = "sessions/12025550101.session",
            DeviceProfileKey = "android", DeviceProfileSnapshot = "{\"model\":\"test\"}", ApiId = 123, ApiHash = "original"
        }, new Account { Id = 2, Phone = "12025550102", SessionPath = "2.session", ApiHash = "other" });
        db.SaveChanges();
    }

    public void Dispose()
    {
        _provider.Dispose();
        _connection.Dispose();
    }

    private Account ReadAccount()
    {
        using var scope = _provider.CreateScope();
        return scope.ServiceProvider.GetRequiredService<AppDbContext>().Accounts.Single(x => x.Id == 1);
    }

    private static Task<Auth_SentCodeBase> Sent(string hash = "first") => Task.FromResult<Auth_SentCodeBase>(
        new Auth_SentCode
        {
            flags = Auth_SentCode.Flags.has_next_type | Auth_SentCode.Flags.has_timeout,
            type = new Auth_SentCodeTypeSms(), phone_code_hash = hash, timeout = 45, next_type = Auth_CodeType.Call
        });

    [Theory]
    [InlineData(null, "填写")]
    [InlineData("   ", "填写")]
    [InlineData("+123", "格式")]
    [InlineData("+1234567890123456", "格式")]
    [InlineData("+012345678", "格式")]
    [InlineData("+12345678abc", "格式")]
    [InlineData("+1 (202) 555-0101", "相同")]
    [InlineData("+1 202 555 0102", "占用")]
    public async Task 发码前拒绝无效同号和已占用号码(string? phone, string error)
    {
        var calls = 0;
        var result = await _service.SendAsync(1, phone, _ => { calls++; return Sent(); });
        Assert.False(result.Success);
        Assert.Contains(error, result.Message);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("+86 138-0013-8001", "8613800138001")]
    [InlineData(null, Target)]
    public async Task 重发使用原哈希并用新哈希确认且只更新手机号(string? returned, string expected)
    {
        var original = ReadAccount();
        string? sentNumber = null;
        var sent = await _service.SendAsync(1, "+86 138-0013-8000", phone =>
        {
            sentNumber = phone;
            return Sent();
        });
        Assert.Equal(Target, sentNumber);
        Assert.True(sent.Success, sent.Message);
        Assert.False(sent.Changed);
        Assert.Equal("短信", sent.CodeDeliverySummary);
        Assert.Equal("语音电话", sent.NextCodeDeliverySummary);
        Assert.Equal(45, sent.TimeoutSeconds);
        var resent = await _service.ResendAsync(1, (phone, hash) =>
        {
            Assert.Equal((Target, "first"), (phone, hash));
            return Task.FromResult<Auth_SentCodeBase>(new Auth_SentCode
            {
                type = new Auth_SentCodeTypeApp(), phone_code_hash = "second", timeout = 20
            });
        });
        Assert.True(resent.Success, resent.Message);
        Assert.Equal("Telegram App", resent.CodeDeliverySummary);
        Assert.Null(resent.NextCodeDeliverySummary);
        Assert.Equal(20, resent.TimeoutSeconds);
        Assert.Equal(Original, ReadAccount().Phone);
        var confirmed = await _service.ConfirmAsync(1, " 01234 ", (phone, hash, code) =>
        {
            Assert.Equal((Target, "second", "01234"), (phone, hash, code));
            return Task.FromResult<UserBase>(new User { id = 42, phone = returned });
        });
        Assert.True(confirmed.Changed, confirmed.Message);
        Assert.Equal(expected, confirmed.Phone);
        Assert.Equal("+86 " + expected[2..], confirmed.DisplayPhone);
        var saved = ReadAccount();
        Assert.Equal(expected, saved.Phone);
        Assert.Equal(original.SessionPath, saved.SessionPath);
        Assert.Equal(original.DeviceProfileKey, saved.DeviceProfileKey);
        Assert.Equal(original.DeviceProfileSnapshot, saved.DeviceProfileSnapshot);
        Assert.Equal(original.ApiId, saved.ApiId);
        Assert.Equal(original.ApiHash, saved.ApiHash);
        Assert.Equal(original.LastSyncAt, saved.LastSyncAt);
        Assert.False((await _service.ResendAsync(1, (_, _) => Sent())).Success);
    }

    [Fact]
    public async Task 旧账号未分配编号时换号只写手机号()
    {
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Accounts.Where(x => x.Id == 1).ExecuteUpdateAsync(s => s.SetProperty(x => x.DisplayNumber, 0));
        await _service.SendAsync(1, Target, _ => Sent());
        var result = await _service.ConfirmAsync(1, "12345", (_, _, _) => Task.FromResult<UserBase>(new User { phone = Target }));
        Assert.True(result.Changed, result.Message);
        var saved = ReadAccount();
        Assert.Equal(Target, saved.Phone);
        Assert.Equal(0, saved.DisplayNumber);
    }

    [Fact]
    public async Task 取消远端过期仍清理且重复取消无副作用()
    {
        await _service.SendAsync(1, Target, _ => Sent());
        var calls = new List<(string, string)>();
        Task Cancel(string phone, string hash)
        {
            calls.Add((phone, hash));
            throw new RpcException(400, "PHONE_CODE_EXPIRED");
        }
        await _service.CancelAsync(1, Cancel);
        await _service.CancelAsync(1, Cancel);
        Assert.Equal((Target, "first"), Assert.Single(calls));
        Assert.False((await _service.ResendAsync(1, (_, _) => Sent())).Success);
        var result = await _service.ConfirmAsync(1, "12345", (_, _, _) => Task.FromResult<UserBase>(new User()));
        Assert.Contains("没有待确认", result.Message);
        Assert.Equal(Original, ReadAccount().Phone);
    }

    [Fact]
    public async Task 错码可重试且确认前再次拦截新增占用()
    {
        await _service.SendAsync(1, Target, _ => Sent());
        var failed = await _service.ConfirmAsync(1, "123", (_, _, _) => throw new RpcException(400, "PHONE_CODE_INVALID"));
        Assert.Contains("验证码错误", failed.Message);
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Accounts.Where(x => x.Id == 2).ExecuteUpdateAsync(s => s.SetProperty(x => x.Phone, Target));
        var conflict = await _service.ConfirmAsync(1, "456", (_, _, _) => throw new Exception());
        Assert.Contains("占用", conflict.Message);
        Assert.Equal(Original, ReadAccount().Phone);
    }

    [Theory]
    [InlineData(42, Target, true)]
    [InlineData(42, Original, false)]
    [InlineData(43, Target, false)]
    public async Task 免验证码只接受本账号及目标号码(long id, string phone, bool changed)
    {
        var result = await _service.SendAsync(1, Target, _ => Task.FromResult<Auth_SentCodeBase>(
            new Auth_SentCodeSuccess { authorization = new Auth_Authorization { user = new User { id = id, phone = phone } } }));
        Assert.Equal(changed, result.Changed);
        Assert.Equal(changed ? Target : Original, ReadAccount().Phone);
        Assert.False((await _service.ResendAsync(1, (_, _) => Sent())).Success);
    }

    [Theory]
    [InlineData("FRESH_CHANGE_PHONE_FORBIDDEN", "24 小时")]
    [InlineData("PHONE_NUMBER_OCCUPIED", "已注册")]
    [InlineData("PHONE_NUMBER_BANNED", "封禁")]
    [InlineData("PHONE_NUMBER_INVALID", "区号")]
    [InlineData("PHONE_CODE_INVALID", "验证码错误")]
    [InlineData("PHONE_CODE_EXPIRED", "过期")]
    [InlineData("PHONE_CODE_EMPTY", "填写验证码")]
    [InlineData("FLOOD_WAIT_45", "45 秒")]
    [InlineData("SEND_CODE_UNAVAILABLE", "无法发送")]
    public void 换号错误提供中文提示(string error, string message) =>
        Assert.Contains(message, AccountChangePhoneService.Translate(new RpcException(400, error)));
}
