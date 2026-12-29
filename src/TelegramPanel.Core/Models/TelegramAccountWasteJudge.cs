using TelegramPanel.Data.Entities;
using TL;

namespace TelegramPanel.Core.Models;

/// <summary>清理只接受当前账号复查时 Telegram 明确返回的封禁或注销证据。</summary>
public static class TelegramAccountWasteJudge
{
    internal static TelegramAccountStatusResult? FromAccountRpcError(int accountId, Exception error, DateTime checkedAtUtc)
    {
        var summary = error switch
        {
            RpcException { Code: 401, Message: "USER_DEACTIVATED" } => ConfirmedAccountStatus.Deleted,
            RpcException { Code: 401, Message: "USER_DEACTIVATED_BAN" }
                or RpcException { Code: 400, Message: "PHONE_NUMBER_BANNED" } => ConfirmedAccountStatus.Banned,
            _ => null
        };
        return summary == null ? null : new TelegramAccountStatusResult(false, summary, error.Message, checkedAtUtc)
        {
            ConfirmedWasteAccountId = accountId
        };
    }

    public static bool IsWaste(TelegramAccountStatusResult? status) => TryGetWasteReason(status, out _);

    public static bool TryGetWasteReason(TelegramAccountStatusResult? status, out string reason)
    {
        reason = string.Empty;
        if (status is not { Ok: false, ConfirmedWasteAccountId: > 0 })
            return false;

        if (status.Summary is not (ConfirmedAccountStatus.Banned or ConfirmedAccountStatus.Deleted))
            return false;

        reason = status.Summary;
        return true;
    }
}
