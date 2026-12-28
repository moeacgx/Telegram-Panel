using Microsoft.Extensions.Configuration;

namespace TelegramPanel.Core.Services.Telegram;

internal static class AccountOnlineMode
{
    internal const string OnDemand = "onDemand";
    internal const string Resident = "resident";

    internal static string Read(IConfiguration configuration) =>
        configuration["Telegram:AccountOnlineMode"] == Resident ? Resident : OnDemand;
}
