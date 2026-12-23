using System.Text.Json;

namespace SteamBuildIdManager.Core.Services;

public sealed record SteamStoreSearchItem(string AppId, string Name, string ImageUrl);

public sealed class SteamStoreSearchException : Exception
{
    public SteamStoreSearchException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Searches the official Steam store endpoint by game name. The result only suggests AppIDs;
/// the authoritative metadata still comes from the existing multi-source BuildID pipeline.
/// </summary>
public sealed class SteamStoreSearchService
{
    public static readonly Uri DefaultEndpoint = new("https://store.steampowered.com/api/storesearch/");
    private static readonly HttpClient SharedClient = new() { Timeout = TimeSpan.FromSeconds(10) };

    private readonly HttpClient _client;
    private readonly Uri _endpoint;
    private readonly TimeSpan _cacheLifetime;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();

    public SteamStoreSearchService(HttpClient? client = null, Uri? endpoint = null,
        TimeSpan? cacheLifetime = null, Func<DateTimeOffset>? utcNow = null)
    {
        _client = client ?? SharedClient;
        _endpoint = endpoint ?? DefaultEndpoint;
        _cacheLifetime = cacheLifetime ?? TimeSpan.FromMinutes(5);
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<IReadOnlyList<SteamStoreSearchItem>> SearchAsync(string term,
        CancellationToken cancellationToken = default)
    {
        var query = (term ?? "").Trim();
        if (query.Length == 0) return Array.Empty<SteamStoreSearchItem>();

        lock (_sync)
        {
            if (_cache.TryGetValue(query, out var cached) && _utcNow() - cached.FetchedAt < _cacheLifetime)
                return cached.Items;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, BuildUri(query));
            request.Headers.UserAgent.ParseAdd("Steam-BuildID-Manager");
            using var response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new SteamStoreSearchException($"Steam 商店搜索失败（HTTP {(int)response.StatusCode}）。");
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var items = Parse(json);
            lock (_sync) _cache[query] = new CacheEntry(items, _utcNow());
            return items;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SteamStoreSearchException("Steam 商店搜索超时，请稍后重试或直接填写 AppID。", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new SteamStoreSearchException("无法连接 Steam 商店搜索接口，请检查网络或直接填写 AppID。", ex);
        }
        catch (JsonException ex)
        {
            throw new SteamStoreSearchException("Steam 商店返回了无法解析的数据，请直接填写 AppID。", ex);
        }
    }

    /// <summary>Keep only real apps (the store endpoint also returns bundles, packages and DLC).</summary>
    public static IReadOnlyList<SteamStoreSearchItem> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array)
            throw new JsonException("商店响应缺少 items 数组。");

        var result = new List<SteamStoreSearchItem>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var type = item.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String
                ? typeElement.GetString()
                : "";
            if (!string.Equals(type, "app", StringComparison.OrdinalIgnoreCase)) continue;
            if (!item.TryGetProperty("id", out var idElement)) continue;
            var idText = idElement.ValueKind == JsonValueKind.Number
                ? idElement.GetRawText()
                : idElement.ValueKind == JsonValueKind.String ? idElement.GetString() ?? "" : "";
            if (!SteamAppInfoService.TryNormalizeAppId(idText, out var appId)) continue;

            var name = item.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
                ? nameElement.GetString() ?? ""
                : "";
            if (string.IsNullOrWhiteSpace(name)) continue;

            var image = item.TryGetProperty("tiny_image", out var imageElement)
                        && imageElement.ValueKind == JsonValueKind.String
                ? imageElement.GetString() ?? ""
                : "";
            result.Add(new SteamStoreSearchItem(appId, name.Trim(), image));
            if (result.Count >= 10) break;
        }

        return result;
    }

    public Uri BuildUri(string term)
    {
        var builder = new UriBuilder(_endpoint);
        var existing = builder.Query.TrimStart('?');
        var query = "term=" + Uri.EscapeDataString(term.Trim()) + "&l=schinese&cc=CN";
        builder.Query = existing.Length > 0 ? existing + "&" + query : query;
        return builder.Uri;
    }

    private sealed record CacheEntry(IReadOnlyList<SteamStoreSearchItem> Items, DateTimeOffset FetchedAt);
}