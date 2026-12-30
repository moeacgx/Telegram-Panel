using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TelegramPanel.Core.Utils;
using TelegramPanel.Data;
using TelegramPanel.Data.Entities;
using TL;

namespace TelegramPanel.Core.Services.Telegram;

public sealed record ChangePhoneResult(bool Success, string? Message, string? Phone = null,
    string? DisplayPhone = null, bool Changed = false, string? CodeDeliverySummary = null,
    string? NextCodeDeliverySummary = null, int TimeoutSeconds = 0);

public sealed class AccountChangePhoneService(IServiceScopeFactory scopes, IMemoryCache cache,
    ILogger<AccountChangePhoneService> logger)
{
    private sealed record Pending(string NewPhone, string PhoneCodeHash, string CodeDeliverySummary,
        string? NextCodeDeliverySummary, int TimeoutSeconds, DateTime CreatedAtUtc);

    private readonly ConcurrentDictionary<int, SemaphoreSlim> _gates = new();
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
    private static (Type, int) Key(int id) => (typeof(Pending), id);

    internal Task<ChangePhoneResult> SendAsync(int id, string? phone, Func<string, Task<Auth_SentCodeBase>> send,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(phone))
            return Task.FromResult(new ChangePhoneResult(false, "请填写新手机号"));
        var input = phone.Trim();
        if (input.StartsWith('+')) input = input[1..];
        var number = PhoneNumberFormatter.NormalizeToDigits(phone);
        if (number.Length is < 7 or > 15 || number[0] == '0' ||
            input.Any(c => !char.IsAsciiDigit(c) && c is not (' ' or '-' or '(' or ')')))
            return Task.FromResult(new ChangePhoneResult(false, "手机号格式无效，请填写含国际区号的 7 至 15 位号码"));

        return RunAsync(id, async (db, _) =>
        {
            var account = await CheckPhoneAsync(db, id, number, token);
            var sent = await send(number);
            return await HandleSentAsync(db, account, number, sent);
        }, token);
    }

    internal Task<ChangePhoneResult> ResendAsync(int id, Func<string, string, Task<Auth_SentCodeBase>> resend,
        CancellationToken token = default) => RunAsync(id, async (db, pending) =>
    {
        if (pending == null) return MissingCode();
        var account = await CheckPhoneAsync(db, id, pending.NewPhone, token);
        var sent = await resend(pending.NewPhone, pending.PhoneCodeHash);
        return await HandleSentAsync(db, account, pending.NewPhone, sent);
    }, token);

    internal Task<ChangePhoneResult> ConfirmAsync(int id, string? code, Func<string, string, string, Task<UserBase>> confirm,
        CancellationToken token = default) => RunAsync(id, async (db, pending) =>
    {
        if (pending == null) return MissingCode();
        if (string.IsNullOrWhiteSpace(code)) return new(false, "请填写验证码");
        var account = await CheckPhoneAsync(db, id, pending.NewPhone, token);
        var user = await confirm(pending.NewPhone, pending.PhoneCodeHash, code.Trim());
        var phone = PhoneNumberFormatter.NormalizeToDigits((user as User)?.phone);
        return await SaveAsync(db, account, phone.Length == 0 ? pending.NewPhone : phone);
    }, token);

    internal async Task CancelAsync(int id, Func<string, string, Task> cancel)
    {
        var gate = _gates.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            if (cache.Get<Pending>(Key(id)) is not { } pending) return;
            cache.Remove(Key(id));
            await cancel(pending.NewPhone, pending.PhoneCodeHash);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "账号 {AccountId} 本地换号验证已取消，Telegram 未确认取消", id);
        }
        finally { gate.Release(); }
    }

    private async Task<ChangePhoneResult> RunAsync(int id, Func<AppDbContext, Pending?, Task<ChangePhoneResult>> action,
        CancellationToken token)
    {
        var gate = _gates.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token);
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await action(db, cache.Get<Pending>(Key(id)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ex.GetBaseException().Message == "PHONE_CODE_EXPIRED") cache.Remove(Key(id));
            return new(false, Translate(ex));
        }
        finally { gate.Release(); }
    }

    private static ChangePhoneResult MissingCode() => new(false, "没有待确认的换号请求或验证码已过期，请返回重新发码");

    private static async Task<Account> CheckPhoneAsync(AppDbContext db, int id, string number, CancellationToken token)
    {
        var account = await db.Accounts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, token)
            ?? throw new InvalidOperationException("账号不存在");
        if (PhoneNumberFormatter.NormalizeToDigits(account.Phone) == number)
            throw new InvalidOperationException("新手机号不能与当前手机号相同");
        if (await db.Accounts.AnyAsync(x => x.Id != id && x.Phone == number, token))
            throw new InvalidOperationException("新手机号已被面板中的其他账号占用");
        return account;
    }

    private async Task<ChangePhoneResult> HandleSentAsync(AppDbContext db, Account account, string number, Auth_SentCodeBase sent)
    {
        cache.Remove(Key(account.Id));
        if (sent is Auth_SentCodeSuccess success)
        {
            // 免验证码响应没有 hash，只有返回用户明确匹配本账号及目标号码时才落库。
            if (success.authorization is Auth_Authorization { user: User user } && user.id == account.UserId &&
                PhoneNumberFormatter.NormalizeToDigits(user.phone) == number)
                return await SaveAsync(db, account, number);
            return new(false, "Telegram 未返回可核实的新号码，请在官方客户端核对当前手机号");
        }
        if (sent is not Auth_SentCode code || string.IsNullOrWhiteSpace(code.phone_code_hash))
            return new(false, "Telegram 未提供可用的验证码，请在官方客户端检查收码要求");
        if (code.type is Auth_SentCodeTypeSetUpEmailRequired)
            return new(false, "Telegram 要求先设置登录邮箱，请在官方客户端完成设置后再试");

        var delivery = code.type switch
        {
            Auth_SentCodeTypeMissedCall => "未接来电",
            Auth_SentCodeTypeFragmentSms => "Fragment 短信",
            Auth_SentCodeTypeApp => "Telegram App",
            Auth_SentCodeTypeSms or Auth_SentCodeTypeFirebaseSms => "短信",
            Auth_SentCodeTypeSmsWord => "短信单词",
            Auth_SentCodeTypeSmsPhrase => "短信短语",
            Auth_SentCodeTypeCall => "语音电话",
            Auth_SentCodeTypeFlashCall => "闪拨电话",
            Auth_SentCodeTypeEmailCode email => $"邮件 {email.email_pattern}",
            _ => "请查看 Telegram 提示"
        };
        var next = !code.flags.HasFlag(Auth_SentCode.Flags.has_next_type) ? null : code.next_type switch
        {
            Auth_CodeType.Sms => "短信",
            Auth_CodeType.Call => "语音电话",
            Auth_CodeType.FlashCall => "闪拨电话",
            Auth_CodeType.MissedCall => "未接来电",
            Auth_CodeType.FragmentSms => "Fragment 短信",
            _ => null
        };
        var pending = new Pending(number, code.phone_code_hash, delivery, next, Math.Max(0, code.timeout), DateTime.UtcNow);
        cache.Set(Key(account.Id), pending, pending.CreatedAtUtc + Lifetime);
        return new(true, null, number, PhoneNumberFormatter.FormatWithCountryCode(number),
            CodeDeliverySummary: pending.CodeDeliverySummary, NextCodeDeliverySummary: pending.NextCodeDeliverySummary,
            TimeoutSeconds: pending.TimeoutSeconds);
    }

    private async Task<ChangePhoneResult> SaveAsync(AppDbContext db, Account account, string phone)
    {
        // Telegram 已确认，浏览器断开也要保存。只更新手机号，避免触发旧账号自动补编号。
        cache.Remove(Key(account.Id));
        try
        {
            var updated = await db.Accounts.Where(x => x.Id == account.Id && x.UserId == account.UserId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Phone, phone), CancellationToken.None);
            if (updated == 0) return new(false, "Telegram 已更换手机号，但原账号已不存在，请核对面板账号");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "账号 {AccountId} 在 Telegram 换号后保存失败", account.Id);
            return new(false, "Telegram 已更换手机号，但面板保存失败，请核对号码占用和数据库状态，勿重复换绑");
        }
        return new(true, "手机号已更换", phone, PhoneNumberFormatter.FormatWithCountryCode(phone), Changed: true);
    }

    internal static string Translate(Exception error)
    {
        var cause = error.GetBaseException();
        if (cause is RpcException rpc && TelegramRpcErrorTranslator.IsFloodWait(rpc))
            return TelegramRpcErrorTranslator.FloodWaitMessage("更换手机号", rpc);
        return cause.Message switch
        {
            "FRESH_CHANGE_PHONE_FORBIDDEN" => "新登录会话 24 小时内禁止更换手机号，请稍后再试",
            "PHONE_NUMBER_OCCUPIED" => "新手机号已注册其他 Telegram 账号",
            "PHONE_NUMBER_BANNED" => "新手机号已被 Telegram 封禁",
            "PHONE_NUMBER_INVALID" => "新手机号无效，请检查国际区号和号码",
            "PHONE_CODE_INVALID" => "验证码错误，请输入最新收到的验证码",
            "PHONE_CODE_EXPIRED" => "验证码已过期，请返回重新发码",
            "PHONE_CODE_EMPTY" => "请填写验证码",
            "SEND_CODE_UNAVAILABLE" => "Telegram 暂时无法发送验证码，请稍后再试",
            _ when error is InvalidOperationException => error.Message,
            _ => AccountTelegramToolsService.MapTelegramException(error).summary
        };
    }
}
