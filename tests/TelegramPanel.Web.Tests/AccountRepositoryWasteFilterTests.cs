using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TelegramPanel.Core.Models;
using TelegramPanel.Core.Services.Telegram;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;
using TelegramPanel.Data.Repositories;
using Xunit;

namespace TelegramPanel.Web.Tests;

public sealed class AccountRepositoryWasteFilterTests
{
    [Fact]
    public async Task 只看废号排除混合错误和模糊匹配的历史摘要()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        db.Accounts.AddRange(
            Account("8613800000011", "连接失败，可能是 Session 失效"),
            Account("8613800000012", "请求超时，可能是账号受限"),
            Account("8613800000013", "Unrestricted"),
            Account("8613800000014", "INPUT_USER_DEACTIVATED"),
            Account("8613800000015", "测试频道已被删除"),
            Account("8613800000016", "账号已注销/被删除"),
            Account("8613800000017", "账号被封禁/停用"),
            Account("8613800000018", "账号受限（Restricted）"),
            Account("8613800000019", "需要两步验证密码（SESSION_PASSWORD_NEEDED）"),
            Account("8613800000020", "账号被冻结（创建频道接口受限）"));
        var successful = Account("8613800000021", ConfirmedAccountStatus.Deleted);
        successful.TelegramStatusOk = true;
        var undated = Account("8613800000022", ConfirmedAccountStatus.Banned);
        undated.TelegramStatusCheckedAtUtc = null;
        var relogged = Account("8613800000023", ConfirmedAccountStatus.Banned);
        relogged.LastLoginAt = relogged.TelegramStatusCheckedAtUtc!.Value.AddMinutes(1);
        db.Accounts.AddRange(successful, undated, relogged);
        await db.SaveChangesAsync();

        Assert.Empty(await AccountRepository.FilterWaste(db.Accounts).ToListAsync());
        Assert.Equal(0, (await new AccountRepository(db).CountDashboardAsync()).Invalid);
    }

    [Fact]
    public async Task 临时或不确定状态不进入废号筛选且会自动复查()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        db.Accounts.AddRange(
            Account("8613800000001", "连接失败"),
            Account("8613800000002", "请求超时"),
            Account("8613800000003", "刷新失败"),
            Account("8613800000004", "创建频道探测失败"),
            Account("8613800000005", "无法获取账号资料"),
            Account("8613800000006", "Session 失效（AUTH_KEY_UNREGISTERED）"),
            Account("8613800000007", ConfirmedAccountStatus.Banned),
            Account("8613800000008", ConfirmedAccountStatus.Deleted));
        await db.SaveChangesAsync();

        var repository = new AccountRepository(db);
        var (items, total) = await repository.QueryPagedAsync(
            categoryId: null,
            search: null,
            pageIndex: 0,
            pageSize: 20,
            onlyWaste: true);

        Assert.Equal(2, total);
        Assert.Equal(total, (await repository.CountDashboardAsync()).Invalid);
        Assert.Equal(total, (await repository.CountTelegramStatusBucketsAsync()).Banned);
        Assert.Equal([ConfirmedAccountStatus.Deleted, ConfirmedAccountStatus.Banned],
            items.Select(a => a.TelegramStatusSummary).ToArray());

        var refreshItems = await repository.GetTransientFailedStatusAccountsAsync(
            count: 20,
            minAge: TimeSpan.Zero);

        Assert.Equal(
            [
                "8613800000001",
                "8613800000002",
                "8613800000003",
                "8613800000004",
                "8613800000005"
            ],
            refreshItems.Select(account => account.Phone).OrderBy(phone => phone).ToArray());
    }

    private static Account Account(string phone, string summary) => new()
    {
        Phone = phone,
        UserId = long.Parse(phone),
        SessionPath = $"sessions/{phone}.session",
        ApiId = 1,
        ApiHash = "0123456789abcdef0123456789abcdef",
        TelegramStatusOk = false,
        TelegramStatusSummary = summary,
        TelegramStatusCheckedAtUtc = DateTime.UtcNow
    };
}

internal static class WasteAccountFixture
{
    public static async Task<TelegramAccountStatusResult> ConfirmBannedAsync(AppDbContext db, Account account)
    {
        var status = AccountTelegramToolsService.BuildAccountFailureStatus(
            account.Id, new TL.RpcException(401, "USER_DEACTIVATED_BAN"), DateTime.UtcNow);
        account.TelegramStatusOk = status.Ok;
        account.TelegramStatusSummary = status.Summary;
        account.TelegramStatusDetails = status.Details;
        account.TelegramStatusCheckedAtUtc = status.CheckedAtUtc;
        await db.SaveChangesAsync();
        return status;
    }
}
