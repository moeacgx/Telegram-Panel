using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using TelegramPanel.Core.Models;
using TelegramPanel.Data.Entities;

namespace TelegramPanel.Core.Services.Proxy;

public interface IProxyEgressProbeService
{
    Task<EgressProbeResult> ProbePanelAsync(CancellationToken cancellationToken = default);

    Task<EgressProbeResult> ProbeProxyAsync(
        OutboundProxy proxy,
        string stableAccountKey,
        CancellationToken cancellationToken = default);

    Task<EgressProbeResult> ProbeProxyAsync(
        ProxyConnectionOptions options,
        bool requireWarp = false,
        CancellationToken cancellationToken = default);

    Task<EgressProbeResult> ProbeProxyHealthAsync(
        OutboundProxy proxy,
        string stableAccountKey,
        CancellationToken cancellationToken = default) =>
        ProbeProxyAsync(proxy, stableAccountKey, cancellationToken);

    Task<EgressProbeResult> VerifyWarpRouteAsync(OutboundProxy proxy, CancellationToken cancellationToken) =>
        ProbeProxyAsync(proxy, $"telegram_panel_probe_{proxy.Id}", cancellationToken);
}

/// <summary>
/// 手动检测和内置 WARP 巡检使用 Trace，普通代理的后台健康巡检使用轻量 ProbeUrl。
/// </summary>
public sealed class ProxyEgressProbeService : IProxyEgressProbeService
{
    private static readonly Uri GeoLookupBaseUri = new("https://ipwhois.app/json/");
    private static readonly ConcurrentDictionary<string, GeoCacheEntry> GeoCache = new();
    private static readonly object GeoCacheWriteLock = new();
    private static readonly TimeSpan GeoCacheLifetime = TimeSpan.FromHours(6);
    private static readonly TimeSpan GeoFailureCacheLifetime = TimeSpan.FromMinutes(15);
    private readonly IConfiguration? _configuration;
    internal const int MaxGeoCacheEntries = 4096;
    private const int MaxResponseBytes = 256 * 1024;

    public ProxyEgressProbeService(IConfiguration? configuration = null)
    {
        _configuration = configuration;
    }

    public Task<EgressProbeResult> ProbePanelAsync(CancellationToken cancellationToken = default)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(1)
        };
        return ProbeMetadataAsync(
            handler,
            new Uri(ProbeOptions.MetadataUrl),
            requireWarp: false,
            cancellationToken);
    }

    public Task<EgressProbeResult> ProbeProxyAsync(
        OutboundProxy proxy,
        string stableAccountKey,
        CancellationToken cancellationToken = default)
    {
        var options = AccountProxyResolver.BuildConnectionOptions(proxy, stableAccountKey);
        return ProbeProxyAsync(
            options,
            requireWarp: proxy.Kind is OutboundProxyKinds.Warp or OutboundProxyKinds.WireGuardWarp,
            cancellationToken);
    }

    public Task<EgressProbeResult> ProbeProxyAsync(
        ProxyConnectionOptions options,
        bool requireWarp = false,
        CancellationToken cancellationToken = default)
    {
        if (options.Protocol == OutboundProxyProtocols.MtProto)
            return MtProxyProbeFailure();

        return ProbeMetadataAsync(
            CreateProxyHandler(options),
            new Uri(ProbeOptions.MetadataUrl),
            requireWarp,
            cancellationToken);
    }

    public async Task<EgressProbeResult> VerifyWarpRouteAsync(OutboundProxy proxy, CancellationToken cancellationToken)
    {
        // 故障切换只依赖 Trace 和实际 Telegram 连接，地理信息服务超时不能拦住一条可用线路。
        var options = AccountProxyResolver.BuildConnectionOptions(proxy, $"telegram_panel_probe_{proxy.Id}");
        var result = await ProbeMetadataAsync(CreateProxyHandler(options), new Uri(ProbeOptions.MetadataUrl),
            requireWarp: true, cancellationToken, resolveGeo: false);
        return result.Success && result.Ip == proxy.EgressIp
            ? result with { Country = proxy.EgressCountry ?? result.Country, City = proxy.EgressCity, Isp = proxy.EgressIsp }
            : result;
    }

    public Task<EgressProbeResult> ProbeProxyHealthAsync(
        OutboundProxy proxy,
        string stableAccountKey,
        CancellationToken cancellationToken = default)
    {
        var options = AccountProxyResolver.BuildConnectionOptions(proxy, stableAccountKey);
        if (options.Protocol == OutboundProxyProtocols.MtProto)
            return MtProxyProbeFailure();

        return ProbeHealthAsync(
            CreateProxyHandler(options),
            new Uri(ProbeOptions.ProbeUrl),
            cancellationToken);
    }

    private ProxyEgressProbeOptions ProbeOptions =>
        ProxyEgressProbeOptions.From(_configuration);

    private static SocketsHttpHandler CreateProxyHandler(ProxyConnectionOptions options) => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        ConnectCallback = async (context, token) =>
        {
            var tcpClient = await ProxyTcpConnector.ConnectAsync(
                context.DnsEndPoint.Host,
                context.DnsEndPoint.Port,
                options,
                token);
            return tcpClient.GetStream();
        }
    };

    private static Task<EgressProbeResult> MtProxyProbeFailure() =>
        Task.FromResult(new EgressProbeResult(
            false,
            null,
            null,
            null,
            null,
            null,
            null,
            DateTime.UtcNow,
            "MTProxy 仅用于 Telegram MTProto，不能通过 HTTP 请求检测公网 IP"));

    private static async Task<EgressProbeResult> ProbeHealthAsync(
        SocketsHttpHandler handler,
        Uri probeUri,
        CancellationToken cancellationToken)
    {
        var checkedAtUtc = DateTime.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            using (handler)
            using (var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(15)
            })
            using (var request = new HttpRequestMessage(HttpMethod.Get, probeUri))
            {
                request.Headers.UserAgent.ParseAdd("TelegramPanel-EgressProbe/1.0");
                request.Headers.Accept.ParseAdd("*/*");

                using var response = await client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken);
                stopwatch.Stop();
                return new EgressProbeResult(
                    true,
                    null,
                    null,
                    null,
                    null,
                    null,
                    (int)Math.Min(int.MaxValue, stopwatch.ElapsedMilliseconds),
                    checkedAtUtc,
                    null);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            return new EgressProbeResult(
                false,
                null,
                null,
                null,
                null,
                null,
                null,
                checkedAtUtc,
                SanitizeError(ex));
        }
    }

    private static async Task<EgressProbeResult> ProbeMetadataAsync(
        SocketsHttpHandler handler,
        Uri metadataUri,
        bool requireWarp,
        CancellationToken cancellationToken,
        bool resolveGeo = true)
    {
        var checkedAtUtc = DateTime.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            // ResponseHeadersRead 的 HttpClient 超时只覆盖响应头，Trace 正文也要有截止时间。
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            using (handler)
            using (var client = new HttpClient(handler))
            using (var request = new HttpRequestMessage(HttpMethod.Get, metadataUri))
            {
                request.Headers.UserAgent.ParseAdd("TelegramPanel-EgressProbe/1.0");
                request.Headers.Accept.ParseAdd("text/plain");

                using var response = await client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    timeout.Token);
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException($"出口检测返回 HTTP {(int)response.StatusCode}");

                await using var responseStream = await response.Content.ReadAsStreamAsync(timeout.Token);
                var body = await ReadLimitedAsync(responseStream, timeout.Token);
                var values = ParseTrace(body);

                if (!values.TryGetValue("ip", out var ipText)
                    || !IPAddress.TryParse(ipText, out var ip)
                    || !IsPublicAddress(ip))
                {
                    throw new InvalidDataException("出口检测未返回有效的公网 IP");
                }

                values.TryGetValue("loc", out var country);
                values.TryGetValue("warp", out var warpStatus);
                if (requireWarp && warpStatus is not ("on" or "plus"))
                {
                    var status = warpStatus == "off" ? "off" : null;
                    return new EgressProbeResult(false, null, null, null, null, status, null, checkedAtUtc,
                        $"Cloudflare Trace 未报告 WARP 已启用：warp={status ?? "unknown"}");
                }

                var geo = resolveGeo ? await ResolveGeoMetadataAsync(ip, cancellationToken) : null;

                stopwatch.Stop();
                return new EgressProbeResult(
                    true,
                    ip.ToString(),
                    geo?.Country ?? NormalizeOptional(country),
                    geo?.Location,
                    geo?.Isp,
                    NormalizeOptional(warpStatus),
                    (int)Math.Min(int.MaxValue, stopwatch.ElapsedMilliseconds),
                    checkedAtUtc,
                    null);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            return new EgressProbeResult(
                false,
                null,
                null,
                null,
                null,
                null,
                null,
                checkedAtUtc,
                SanitizeError(ex));
        }
    }

    private static async Task<string> ReadLimitedAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var output = new MemoryStream();
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
                break;
            if (output.Length + read > MaxResponseBytes)
                throw new InvalidDataException("出口检测响应超过 256 KiB");
            output.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(output.ToArray());
    }

    private static Dictionary<string, string> ParseTrace(string body)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in body.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = line.IndexOf('=');
            if (separator <= 0)
                continue;
            values[line[..separator].Trim()] = line[(separator + 1)..].Trim();
        }

        return values;
    }

    private static async Task<GeoMetadata?> ResolveGeoMetadataAsync(
        IPAddress ip,
        CancellationToken cancellationToken)
    {
        var key = ip.ToString();
        if (GeoCache.TryGetValue(key, out var cached)
            && DateTime.UtcNow - cached.CachedAtUtc < (cached.Metadata == null
                ? GeoFailureCacheLifetime
                : GeoCacheLifetime))
        {
            return cached.Metadata;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                PooledConnectionLifetime = TimeSpan.FromMinutes(1)
            };
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(8)
            };
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                new Uri(GeoLookupBaseUri, Uri.EscapeDataString(key)));
            request.Headers.UserAgent.ParseAdd("TelegramPanel-EgressProbe/1.0");
            request.Headers.Accept.ParseAdd("application/json");

            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                CacheGeoMetadata(key, null);
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var json = await ReadLimitedAsync(stream, timeout.Token);
            var metadata = ParseGeoMetadata(json, ip);
            CacheGeoMetadata(key, metadata);
            return metadata;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            CacheGeoMetadata(key, null);
            return null;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            CacheGeoMetadata(key, null);
            return null;
        }
    }

    internal static int GeoCacheEntryCount => GeoCache.Count;

    internal static void CacheGeoMetadata(
        string key,
        GeoMetadata? metadata,
        DateTime? cachedAtUtc = null)
    {
        lock (GeoCacheWriteLock)
        {
            GeoCache[key] = new GeoCacheEntry(metadata, cachedAtUtc ?? DateTime.UtcNow);
            if (GeoCache.Count <= MaxGeoCacheEntries)
                return;

            var removeCount = GeoCache.Count - MaxGeoCacheEntries;
            foreach (var candidate in GeoCache
                         .OrderBy(entry => entry.Value.CachedAtUtc)
                         .Take(removeCount))
            {
                GeoCache.TryRemove(candidate.Key, out _);
            }
        }
    }

    internal static GeoMetadata? ParseGeoMetadata(string json, IPAddress expectedIp)
    {
        ArgumentNullException.ThrowIfNull(expectedIp);
        if (string.IsNullOrWhiteSpace(json))
            return null;

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !ReadBoolean(root, "success", fallback: true))
        {
            return null;
        }

        var returnedIp = ReadString(root, "ip");
        if (!IPAddress.TryParse(returnedIp, out var parsedIp)
            || !parsedIp.Equals(expectedIp))
        {
            return null;
        }

        var country = ReadString(root, "country");
        var countryCode = ReadString(root, "country_code");
        if (string.IsNullOrWhiteSpace(country))
            country = countryCode;

        var region = ReadString(root, "region");
        var city = ReadString(root, "city");
        var location = JoinDistinct(region, city);
        var isp = ReadString(root, "isp") ?? ReadString(root, "org");

        country = Limit(country, 100);
        location = Limit(location, 100);
        isp = Limit(isp, 200);
        return country == null && location == null && isp == null
            ? null
            : new GeoMetadata(country, location, isp);
    }

    private static string? ReadString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return NormalizeOptional(value.GetString());
    }

    private static bool ReadBoolean(JsonElement root, string name, bool fallback)
    {
        if (!root.TryGetProperty(name, out var value))
            return fallback;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => fallback
        };
    }

    private static string? JoinDistinct(params string?[] values)
    {
        var normalized = values
            .Select(NormalizeOptional)
            .Where(value => value != null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return normalized.Length == 0 ? null : string.Join(" · ", normalized!);
    }

    private static string? Limit(string? value, int maxLength)
    {
        value = NormalizeOptional(value);
        return value is { Length: > 0 }
            ? value.Length <= maxLength ? value : value[..maxLength]
            : null;
    }

    internal static bool IsPublicAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)
            || address.IsIPv6LinkLocal
            || address.IsIPv6Multicast
            || address.IsIPv6SiteLocal)
        {
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            return (bytes[0] & 0xfe) != 0xfc && !address.Equals(IPAddress.IPv6Any);
        }

        var octets = address.GetAddressBytes();
        if (octets[0] is 0 or 10 or 127 || octets[0] >= 224)
            return false;
        if (octets[0] == 169 && octets[1] == 254)
            return false;
        if (octets[0] == 172 && octets[1] is >= 16 and <= 31)
            return false;
        if (octets[0] == 192 && octets[1] == 168)
            return false;
        if (octets[0] == 100 && octets[1] is >= 64 and <= 127)
            return false;
        if (octets[0] == 198 && octets[1] is 18 or 19)
            return false;
        if (octets[0] == 192 && octets[1] == 0 && octets[2] == 2)
            return false;
        if (octets[0] == 198 && octets[1] == 51 && octets[2] == 100)
            return false;
        if (octets[0] == 203 && octets[1] == 0 && octets[2] == 113)
            return false;
        return true;
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string SanitizeError(Exception exception)
    {
        if (exception is OperationCanceledException or TimeoutException
            || exception.InnerException is OperationCanceledException or TimeoutException)
            return "出口检测超时，请检查代理线路和检测地址的连通性";
        var message = exception.Message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return message.Length <= 500 ? message : message[..500];
    }

    internal sealed record GeoMetadata(string? Country, string? Location, string? Isp);

    private sealed record GeoCacheEntry(GeoMetadata? Metadata, DateTime CachedAtUtc);
}
