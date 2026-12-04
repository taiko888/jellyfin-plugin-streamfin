using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace StreamFin;

// Kitsu publishes a picture for many episodes AniList has none for. It is free and needs no key; it finds a title by its
// MyAnimeList number, which every AniList title and season carries, and lists its episodes twenty at a time. Only what
// AniList lacks is asked of it, answers are kept for hours, and its own request budget keeps it a polite client.
public sealed class KitsuCatalog(SafeHttp http, ILogger<KitsuCatalog> logger) : IDisposable
{
    private static readonly Uri Api = new("https://kitsu.app/api/edge/");
    private static readonly IReadOnlyDictionary<string, string> JsonApi = new Dictionary<string, string> { ["Accept"] = "application/vnd.api+json" };
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(12);
    // Kitsu serves at most twenty episodes a page; ten pages cover 200 episodes, beyond which the banner stands in.
    private const int PageSize = 20;
    private const int MaxPages = 10;
    private readonly RateWindow budget = new(20, TimeSpan.FromMinutes(1));
    private readonly FreshCache<IReadOnlyDictionary<int, string>> pictures = new(_ => true, 500,
        failed: ex => logger.LogInformation("StreamFin anime: refreshing Kitsu episode pictures failed ({ErrorType})", ex.GetType().Name), name: "Kitsu episode pictures");
    private static string Revision => (Plugin.Instance?.Configuration.CacheRevision ?? 0).ToString(CultureInfo.InvariantCulture);

    // The pictures by episode number of the title with this MyAnimeList number, as far as episode "last" is listed.
    public Task<IReadOnlyDictionary<int, string>> EpisodeImagesAsync(int malId, int last, CancellationToken ct)
    {
        if (malId <= 0) return Task.FromResult<IReadOnlyDictionary<int, string>>(new Dictionary<int, string>());
        var pages = Math.Clamp((Math.Max(last, 1) + PageSize - 1) / PageSize, 1, MaxPages);
        return pictures.GetAsync($"{Revision}/{malId}/{pages}", Lifetime, token => LoadAsync(malId, pages, token), ct);
    }

    private async Task<IReadOnlyDictionary<int, string>> LoadAsync(int malId, int pages, CancellationToken ct)
    {
        var found = new Dictionary<int, string>();
        using var mapping = await GetAsync($"mappings?filter[externalSite]=myanimelist%2Fanime&filter[externalId]={malId.ToString(CultureInfo.InvariantCulture)}&include=item", ct);
        if (ParseMapping(mapping.RootElement) is not { } id) return found;
        var repeated = new HashSet<int>();
        for (var page = 0; page < pages; page++)
        {
            using var document = await GetAsync($"anime/{id}/episodes?page[limit]={PageSize}&page[offset]={page * PageSize}&sort=number", ct);
            if (ParseEpisodes(document.RootElement, found, repeated) < PageSize) break;
        }
        // A number listed twice is ambiguous: left out rather than guessed.
        foreach (var number in repeated) found.Remove(number);
        return found;
    }

    private async Task<JsonDocument> GetAsync(string path, CancellationToken ct)
    {
        var wait = budget.Reserve(DateTime.UtcNow, TimeSpan.FromSeconds(5))
            ?? throw new RateLimitedException("Kitsu is busy. Please try again in a minute.", null);
        if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
        try { return JsonDocument.Parse(await http.TextAsync(new Uri(Api, path), ct, headers: JsonApi, limit: TimeSpan.FromSeconds(10))); }
        catch (RateLimitedException ex)
        {
            budget.Exhaust(DateTime.UtcNow, ex.RetryAfter ?? TimeSpan.FromMinutes(1));
            throw;
        }
    }

    private static string? StringOf(JsonElement e, string key) => e.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // The Kitsu number of the anime a mapping points to (the answer asks for it to be included); digits only, since it
    // goes into a path.
    public static string? ParseMapping(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("included", out var included) || included.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in included.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Object && StringOf(item, "type") == "anime" && StringOf(item, "id") is { Length: > 0 and <= 9 } id && id.All(c => c is >= '0' and <= '9')) return id;
        return null;
    }

    // Adds the pictures of one page of episodes by number; says how many episodes the page held, which tells whether
    // another page follows. Only pictures from Kitsu's own image hosts are kept.
    public static int ParseEpisodes(JsonElement root, IDictionary<int, string> found, ISet<int> repeated)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return 0;
        var count = 0;
        foreach (var episode in data.EnumerateArray())
        {
            count++;
            if (episode.ValueKind != JsonValueKind.Object || !episode.TryGetProperty("attributes", out var attributes) || attributes.ValueKind != JsonValueKind.Object
                || !attributes.TryGetProperty("number", out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number) || number <= 0
                || !attributes.TryGetProperty("thumbnail", out var thumbnail) || thumbnail.ValueKind != JsonValueKind.Object
                || StringOf(thumbnail, "original") is not { } url || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || !AniListCatalog.IsEpisodeImage(uri)) continue;
            if (!found.TryAdd(number, uri.AbsoluteUri)) repeated.Add(number);
        }
        return count;
    }

    public void Dispose() => pictures.Dispose();
}
