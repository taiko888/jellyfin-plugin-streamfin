using System.Globalization;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace StreamFin;

// AniList allows 90 requests a minute and drops to 30 when degraded. A single listing can
// ask about dozens of titles, so every query passes one shared budget, identical queries
// share one request, and a recent copy is served when the budget or AniList runs out.
public sealed class AniListCatalog(SafeHttp http, ILogger<AniListCatalog> logger) : IDisposable
{
    private readonly MemoryCache cache = CacheRegistry.Track("Anime lookups", new(new MemoryCacheOptions { SizeLimit = 4000 }));
    private readonly ConcurrentDictionary<string, Lazy<Task<string>>> inflight = new();
    private readonly RateWindow budget = new(25, TimeSpan.FromMinutes(1));
    // Pages and titles seen before answer at once and refresh behind, while the budget has room.
    private readonly FreshCache<CatalogPage> pages = new(p => p.Items.Count > 0, 1000, failed: ex => Refused(logger, ex), name: "Anime pages");
    private readonly FreshCache<Anime> titles = new(_ => true, 4000, failed: ex => Refused(logger, ex), name: "Anime titles");
    // Typing a search fires a query per pause. Searches get part of the budget and never wait,
    // so browsing a page always has slots left.
    private readonly RateWindow searches = new(15, TimeSpan.FromMinutes(1));
    private const string Fields = "id idMal title { romaji english native } synonyms startDate { year } description(asHtml:false) coverImage { large } bannerImage duration isAdult averageScore genres episodes tags { name rank isMediaSpoiler isAdult } studios { nodes { name isAnimationStudio } } nextAiringEpisode { episode } streamingEpisodes { title thumbnail }";
    // AniList ranks tags by relevance; the strongest few describe a title, the rest are noise.
    private const int MaxTags = 8;
    private static readonly Uri Endpoint = new("https://graphql.anilist.co");
    private static readonly TimeSpan StaleFor = TimeSpan.FromHours(24);
    // ".3" since titles carry score, tags, studios, banner and episode pictures: titles cached without them are fetched again.
    private string Revision => (Plugin.Instance?.Configuration.CacheRevision ?? 0).ToString(CultureInfo.InvariantCulture) + ".5";
    private TimeSpan Lifetime => TimeSpan.FromMinutes(Math.Clamp(Plugin.Instance?.Configuration.MetadataCacheMinutes ?? 60, 1, 1440));
    private TimeSpan TitleLifetime => Lifetime < TimeSpan.FromHours(6) ? TimeSpan.FromHours(6) : Lifetime;
    public static bool IsAllowed(Anime anime, bool hideAdult, bool hideEcchi) =>
        !(hideAdult && anime.IsAdult) && !(hideEcchi && anime.Genres.Contains("Ecchi", StringComparer.OrdinalIgnoreCase));
    public static bool IsAllowed(Anime anime) => IsAllowed(anime,
        Plugin.Instance?.Configuration.HideAdultContent ?? true, Plugin.Instance?.Configuration.HideEcchiContent ?? true);
    public static string PolicyKey => $"{Plugin.Instance?.Configuration.HideAdultContent ?? true}-{Plugin.Instance?.Configuration.HideEcchiContent ?? true}";
    private static string Filters => (Plugin.Instance?.Configuration.HideAdultContent != false ? ",isAdult:false" : "")
        + (Plugin.Instance?.Configuration.HideEcchiContent != false ? ",genre_not_in:[\"Ecchi\"]" : "");

    public static (string Season, int Year) CurrentSeason(DateTime date) =>
        (date.Month switch { <= 3 => "WINTER", <= 6 => "SPRING", <= 9 => "SUMMER", _ => "FALL" }, date.Year);

    public async Task<CatalogPage> BrowseAsync(string category, int page, CancellationToken ct, string? search = null)
    {
        if (category is not ("popular" or "season" or "az" or "search") || page is < 1 or > 1000)
            throw new ProviderException("Invalid catalog page.");
        if (category == "search" && (string.IsNullOrWhiteSpace(search) || search.Trim().Length is < 2 or > 100))
            return new CatalogPage([], false);
        var season = CurrentSeason(DateTime.UtcNow);
        var key = $"{PolicyKey}/{category}/{page}/{season}/{search?.Trim().ToLowerInvariant()}";
        if (cache.TryGetValue<CatalogPage>($"{Revision}/{key}", out var found)) return found!;
        var order = category == "search" ? "SEARCH_MATCH" : category == "az" ? "TITLE_ROMAJI" : "POPULARITY_DESC";
        var seasonal = category == "season" ? $",season:{season.Season},seasonYear:{season.Year}" : "";
        var query = "query($page:Int" + (category == "search" ? ",$search:String" : "") + "){Page(page:$page,perPage:30){pageInfo{hasNextPage}media(type:ANIME" + Filters + ",sort:" + order + seasonal + (category == "search" ? ",search:$search" : "") + "){" + Fields + "}}}";
        async Task<CatalogPage> Load(CancellationToken token)
        {
            using var document = await QueryAsync(query, new { page, search = search?.Trim() }, token, category == "search");
            var root = document.RootElement.GetProperty("data").GetProperty("Page");
            var items = root.GetProperty("media").EnumerateArray().Select(Parse).Where(IsAllowed).ToArray();
            foreach (var item in items) Remember(item);
            var result = new CatalogPage(items, root.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
            // Searches are typed a letter at a time; keep them longer so retyping costs nothing.
            Store(key, result, category == "search" ? TimeSpan.FromMinutes(30) : Lifetime);
            return result;
        }
        try { return category == "search" ? await Load(ct) : await pages.GetAsync($"{Revision}/{key}", Lifetime, Load, ct, Spare); }
        catch (Exception ex) when (IsUpstreamFailure(ex) && cache.TryGetValue<CatalogPage>("stale/" + key, out var stale)) { return stale!; }
    }

    public async Task<Anime> GetAsync(int id, CancellationToken ct)
    {
        if (id <= 0) throw new ProviderException("Invalid anime identifier.");
        if (cache.TryGetValue<Anime>($"{Revision}/anime/{id}", out var found)) return found!;
        async Task<Anime> Load(CancellationToken token)
        {
            using var document = await QueryAsync("query($id:Int){Media(id:$id,type:ANIME){" + Fields + "}}", new { id }, token);
            var node = document.RootElement.GetProperty("data").GetProperty("Media");
            if (node.ValueKind != JsonValueKind.Object) throw new ProviderException("This title is unavailable.");
            var anime = Parse(node);
            Remember(anime);
            return anime;
        }
        try { return await titles.GetAsync($"{Revision}/{id}", TitleLifetime, Load, ct, Spare); }
        catch (Exception ex) when (IsUpstreamFailure(ex) && cache.TryGetValue<Anime>("stale/anime/" + id, out var stale)) { return stale!; }
    }

    public Anime? Cached(int id) => cache.TryGetValue<Anime>($"{Revision}/anime/{id}", out var found) || cache.TryGetValue("stale/anime/" + id, out found) ? found : null;

    public async Task PrefetchAsync(IEnumerable<int> ids, CancellationToken ct)
    {
        var missing = ids.Where(id => id > 0 && !cache.TryGetValue($"{Revision}/anime/{id}", out _)).Distinct().ToArray();
        foreach (var chunk in missing.Chunk(50))
        {
            try
            {
                using var document = await QueryAsync("query($ids:[Int]){Page(perPage:50){media(id_in:$ids,type:ANIME){" + Fields + "}}}", new { ids = chunk }, ct);
                foreach (var node in document.RootElement.GetProperty("data").GetProperty("Page").GetProperty("media").EnumerateArray())
                    Remember(Parse(node));
            }
            catch (Exception ex) when (IsUpstreamFailure(ex)) { return; }
        }
    }

    private void Remember(Anime anime) => Store("anime/" + anime.Id, anime, TitleLifetime);
    private void Store<T>(string key, T value, TimeSpan lifetime)
    {
        cache.Set($"{Revision}/{key}", value, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = lifetime });
        cache.Set("stale/" + key, value, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = StaleFor });
    }
    private static bool IsUpstreamFailure(Exception ex) => ex is ProviderException or HttpRequestException or JsonException or TaskCanceledException;

    private async Task<JsonDocument> QueryAsync(string query, object variables, CancellationToken ct, bool search = false)
    {
        if (search && searches.Reserve(DateTime.UtcNow, TimeSpan.Zero) is null)
            throw new RateLimitedException("Too many searches at once. Please pause for a moment.", null);
        var body = JsonSerializer.Serialize(new { query, variables });
        var text = await inflight.GetOrAdd(body, key => new Lazy<Task<string>>(() => SendSharedAsync(key))).Value.WaitAsync(ct);
        var document = JsonDocument.Parse(text);
        if (document.RootElement.TryGetProperty("errors", out _))
        {
            document.Dispose();
            throw new ProviderException("AniList could not load this catalog. Please try again later.");
        }
        return document;
    }

    private async Task<string> SendSharedAsync(string body)
    {
        try { return await SendAsync(body); }
        finally { inflight.TryRemove(body, out _); }
    }

    // Shared by every waiter, so it must not inherit one caller's cancellation.
    private async Task<string> SendAsync(string body)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        for (var attempt = 0; ; attempt++)
        {
            var wait = budget.Reserve(DateTime.UtcNow, TimeSpan.FromSeconds(8))
                ?? throw new RateLimitedException("AniList is busy. Please try again in a minute.", null);
            if (wait > TimeSpan.Zero) await Task.Delay(wait, timeout.Token);
            try { return await http.TextAsync(Endpoint, timeout.Token, body); }
            catch (RateLimitedException ex) when (attempt == 0 && ex.RetryAfter is { } after && after <= TimeSpan.FromSeconds(10))
            {
                logger.LogWarning("AniList returned 429, retrying in {Seconds}s", after.TotalSeconds);
                budget.Exhaust(DateTime.UtcNow, after);
                await Task.Delay(after < TimeSpan.Zero ? TimeSpan.Zero : after, timeout.Token);
            }
            catch (RateLimitedException ex)
            {
                logger.LogWarning("AniList returned 429, pausing catalog requests for {Seconds}s", (ex.RetryAfter ?? TimeSpan.FromMinutes(1)).TotalSeconds);
                budget.Exhaust(DateTime.UtcNow, ex.RetryAfter ?? TimeSpan.FromMinutes(1));
                throw new RateLimitedException("AniList is busy. Please try again in a minute.", ex.RetryAfter);
            }
        }
    }

    public static Anime Parse(JsonElement node)
    {
        static string? Text(JsonElement e, string key) => e.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        static int? Number(JsonElement e, string key) => e.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;
        var title = node.GetProperty("title");
        var aliases = new[] { Text(title, "romaji"), Text(title, "english"), Text(title, "native") }
            .Concat(node.GetProperty("synonyms").EnumerateArray().Select(s => s.GetString()))
            .OfType<string>().Where(s => s.Length > 0).Distinct().ToArray();
        var image = Text(node.GetProperty("coverImage"), "large");
        if (!Uri.TryCreate(image, UriKind.Absolute, out var imageUri) || imageUri.Scheme != "https" || !imageUri.Host.EndsWith(".anilist.co", StringComparison.Ordinal)) image = null;
        // The wide art Jellyfin shows behind a title's page and on episode cards; only from AniList's own image host.
        var banner = Text(node, "bannerImage");
        if (!Uri.TryCreate(banner, UriKind.Absolute, out var bannerUri) || bannerUri.Scheme != "https" || !bannerUri.Host.EndsWith(".anilist.co", StringComparison.Ordinal)) banner = null;
        // Spoiler tags give the plot away and adult tags do not belong on an ordinary title; the rest go by relevance.
        var tags = node.TryGetProperty("tags", out var tagList) && tagList.ValueKind == JsonValueKind.Array
            ? tagList.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.Object && !(t.TryGetProperty("isMediaSpoiler", out var spoiler) && spoiler.ValueKind == JsonValueKind.True)
                && !(t.TryGetProperty("isAdult", out var adult) && adult.ValueKind == JsonValueKind.True))
                .Select(t => (Name: Text(t, "name"), Rank: Number(t, "rank") ?? 0)).Where(t => !string.IsNullOrWhiteSpace(t.Name))
                .OrderByDescending(t => t.Rank).Select(t => t.Name!).Distinct(StringComparer.Ordinal).Take(MaxTags).ToArray()
            : [];
        // AniList lists every company involved; Jellyfin's studio field wants the animation studios.
        var studios = node.TryGetProperty("studios", out var studioList) && studioList.ValueKind == JsonValueKind.Object
            && studioList.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array
            ? nodes.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.Object && n.TryGetProperty("isAnimationStudio", out var animation) && animation.ValueKind == JsonValueKind.True)
                .Select(n => Text(n, "name")).OfType<string>().Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToArray()
            : [];
        // An airing show has episodes up to the next one; a finished show reports its total.
        var next = node.TryGetProperty("nextAiringEpisode", out var airing) && airing.ValueKind == JsonValueKind.Object ? Number(airing, "episode") : null;
        var available = next is > 1 ? next - 1 : next is null ? Number(node, "episodes") : null;
        return new Anime(node.GetProperty("id").GetInt32(), Text(title, "english") ?? Text(title, "romaji") ?? "Unknown anime", aliases,
            Number(node.GetProperty("startDate"), "year"), AnimeGgSource.Clean(Text(node, "description") ?? ""), image,
            Number(node, "duration"), node.GetProperty("isAdult").GetBoolean(), node.GetProperty("genres").EnumerateArray().Select(g => g.GetString()!).ToArray(),
            Number(node, "idMal"), available, Number(node, "averageScore") is > 0 and <= 100 and var score ? score : null, tags, studios, banner,
            EpisodeImages(node));
    }

    // The pictures of each episode that the streaming sites AniList links to publish, by episode number. AniList titles
    // them "Episode 5 - Name". A number listed twice (two seasons mixed in one list) is left out rather than guessed,
    // and so is a picture from any host but the few that serve these; Jellyfin downloads whatever address it is given.
    private static readonly Regex EpisodeTitle = new(@"\A\s*(?:episode|ep\.?)\s*(\d{1,4})(?!\d|\.\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly string[] EpisodeImageHosts = ["crunchyroll.com", "anilist.co", "kitsu.app", "kitsu.io"];
    public static bool IsEpisodeImage(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && EpisodeImageHosts.Any(host => uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith("." + host, StringComparison.OrdinalIgnoreCase));
    public static IReadOnlyDictionary<int, string>? EpisodeImages(JsonElement node)
    {
        static string? Str(JsonElement e, string key) => e.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (!node.TryGetProperty("streamingEpisodes", out var list) || list.ValueKind != JsonValueKind.Array) return null;
        var found = new Dictionary<int, string>();
        var repeated = new HashSet<int>();
        foreach (var entry in list.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || Str(entry, "title") is not { } title) continue;
            Match match;
            try { match = EpisodeTitle.Match(title); }
            catch (RegexMatchTimeoutException) { continue; }
            if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0) continue;
            if (Str(entry, "thumbnail") is not { } url || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsEpisodeImage(uri)) continue;
            if (!found.TryAdd(number, uri.AbsoluteUri)) repeated.Add(number);
        }
        foreach (var number in repeated) found.Remove(number);
        return found.Count > 0 ? found : null;
    }
    // A show's seasons are separate AniList titles joined by prequel and sequel links, while Anime-Sama lists them all under
    // one title. This follows those links (television seasons only, at most MaxSeasonHops titles) so that "Saison 2" can
    // take the pictures of the second title, not the first one's.
    private const int MaxSeasonHops = 8;
    private static string? StringOf(JsonElement e, string key) => e.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public static SeasonEntry ParseSeason(JsonElement node)
    {
        int? Related(string type)
        {
            if (!node.TryGetProperty("relations", out var relations) || relations.ValueKind != JsonValueKind.Object
                || !relations.TryGetProperty("edges", out var edges) || edges.ValueKind != JsonValueKind.Array) return null;
            foreach (var edge in edges.EnumerateArray())
            {
                if (edge.ValueKind != JsonValueKind.Object || StringOf(edge, "relationType") != type
                    || !edge.TryGetProperty("node", out var other) || other.ValueKind != JsonValueKind.Object
                    || StringOf(other, "type") != "ANIME" || StringOf(other, "format") != "TV"
                    || !other.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out var found)) continue;
                return found;
            }
            return null;
        }
        var cover = node.TryGetProperty("coverImage", out var coverNode) && coverNode.ValueKind == JsonValueKind.Object ? StringOf(coverNode, "large") : null;
        if (!Uri.TryCreate(cover, UriKind.Absolute, out var coverUri) || coverUri.Scheme != "https" || !coverUri.Host.EndsWith(".anilist.co", StringComparison.Ordinal)) cover = null;
        int? total = node.TryGetProperty("episodes", out var episodes) && episodes.ValueKind == JsonValueKind.Number && episodes.TryGetInt32(out var n) ? n : null;
        int? mal = node.TryGetProperty("idMal", out var malNumber) && malNumber.ValueKind == JsonValueKind.Number && malNumber.TryGetInt32(out var malId) ? malId : null;
        return new SeasonEntry(node.GetProperty("id").GetInt32(), mal, total, StringOf(node, "status") == "FINISHED", EpisodeImages(node), cover, Related("PREQUEL"), Related("SEQUEL"));
    }

    public async Task<IReadOnlyList<SeasonEntry>> SeasonsAsync(int id, CancellationToken ct)
    {
        if (id <= 0) throw new ProviderException("Invalid anime identifier.");
        if (cache.TryGetValue<IReadOnlyList<SeasonEntry>>($"{Revision}/seasons/{id}", out var known)) return known!;
        var seen = new HashSet<int>();
        async Task<SeasonEntry> Load(int entryId)
        {
            seen.Add(entryId);
            using var document = await QueryAsync("query($id:Int){Media(id:$id,type:ANIME){id idMal episodes status coverImage{large} streamingEpisodes{title thumbnail} relations{edges{relationType node{id type format}}}}}", new { id = entryId }, ct);
            var node = document.RootElement.GetProperty("data").GetProperty("Media");
            if (node.ValueKind != JsonValueKind.Object) throw new ProviderException("This title is unavailable.");
            return ParseSeason(node);
        }
        var current = await Load(id);
        var chain = new List<SeasonEntry> { current };
        for (var entry = current; entry.Prequel is { } before && !seen.Contains(before) && seen.Count < MaxSeasonHops;)
        {
            entry = await Load(before);
            chain.Insert(0, entry);
        }
        for (var entry = current; entry.Sequel is { } after && !seen.Contains(after) && seen.Count < MaxSeasonHops;)
        {
            entry = await Load(after);
            chain.Add(entry);
        }
        IReadOnlyList<SeasonEntry> result = chain;
        Store("seasons/" + id, result, TitleLifetime);
        return result;
    }

    // The cover shown on an Anime-Sama season folder. Unlike the series cover, this belongs to
    // the corresponding entry in the AniList prequel/sequel chain.
    public static string? SeasonCover(IReadOnlyList<SeasonEntry> seasons, int season)
        => season > 0 && season <= seasons.Count ? seasons[season - 1].Cover : null;

    // The title of the numbered season of the show this title belongs to, or none when that season cannot be told with
    // confidence: no such title in the chain, or one whose length is not the length of the season on the site.
    public async Task<SeasonEntry?> SeasonAsync(Anime anime, int season, int count, int last, CancellationToken ct)
    {
        if (season < 1) return null;
        var chain = await SeasonsAsync(anime.Id, ct);
        // Prefer the numbered relation-chain entry. If AniList's chain has an extra split cour or
        // Anime-Sama's season numbering differs, use a unique episode-count match instead of
        // silently assigning the previous season's pictures.
        if (season <= chain.Count && Fits(chain[season - 1], count, last)) return chain[season - 1];
        var matches = chain.Where(entry => Fits(entry, count, last)).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    // A season that AniList counts differently (a split cour, a recap) has another number of episodes than the site's one.
    public static bool Fits(SeasonEntry entry, int count, int last)
        => entry.Episodes is not { } total || (last <= total + 1 && (!entry.Finished || Math.Abs(count - total) <= 1));

    // Refreshing what is already shown waits while fewer than a fifth of the minute's calls are left.
    private bool Spare => budget.Free(DateTime.UtcNow) > 5;
    private static void Refused(ILogger logger, Exception ex) => logger.LogInformation("StreamFin anime: refreshing a page in the background failed ({ErrorType})", ex.GetType().Name);

    public void Dispose()
    {
        pages.Dispose();
        titles.Dispose();
        cache.Dispose();
    }
}

public sealed record SeasonEntry(int Id, int? MalId, int? Episodes, bool Finished, IReadOnlyDictionary<int, string>? Images, string? Cover, int? Prequel, int? Sequel);

// A sliding window of request slots. Reserve hands out the next free slot and reports how
// long the caller must wait for it, or null without reserving when that exceeds maxWait.
// Slots are handed out in time order, so the list stays sorted.
public sealed class RateWindow(int limit, TimeSpan window)
{
    private readonly List<DateTime> slots = [];
    private DateTime blockedUntil;
    public TimeSpan? Reserve(DateTime now, TimeSpan maxWait)
    {
        lock (slots)
        {
            slots.RemoveAll(slot => slot <= now - window);
            var start = blockedUntil > now ? blockedUntil : now;
            if (slots.Count > 0 && slots[^1] > start) start = slots[^1];
            if (slots.Count >= limit && slots[^limit] + window > start) start = slots[^limit] + window;
            if (start - now > maxWait) return null;
            slots.Add(start);
            return start - now;
        }
    }
    // Slots still free in the current window, for work that is nice to have but must not crowd out the rest.
    public int Free(DateTime now)
    {
        lock (slots)
        {
            if (blockedUntil > now) return 0;
            return limit - slots.Count(slot => slot > now - window);
        }
    }
    public void Exhaust(DateTime now, TimeSpan duration)
    {
        lock (slots) { if (now + duration > blockedUntil) blockedUntil = now + duration; }
    }
}
