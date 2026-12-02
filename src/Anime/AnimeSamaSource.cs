using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace StreamFin;

// Anime-Sama: French-language anime, either Japanese audio with French subtitles (VOSTFR, subtitles burned into the
// video) or French dub (VF). Two sources share this class: "animesama" (VOSTFR) and "animesamavf" (VF), so each keeps
// its own episode keys, watch state and place in the provider list.
//
// How the site is read (parse data only, never evaluate scripts):
//   /catalogue/<slug>/                       the title page; its panneauAnime("Saison 1", "saison1/vostfr") calls list the seasons
//   /catalogue/<slug>/<season>/<lang>/episodes.js   var eps1 = [...], var eps2 = [...]: one array of player URLs per
//                                            player, the Nth entry of every array being episode N
// Anime-Sama changes its domain regularly, so the address is a setting (Configuration.AnimeSamaUrl).
public sealed class AnimeSamaSource(SafeHttp http, string language) : IAnimeSource
{
    public const string VostfrId = "animesama";
    public const string VfId = "animesamavf";
    public const string DefaultUrl = "https://anime-sama.to/";

    public string Id => IsVf ? VfId : VostfrId;
    public string Name => IsVf ? "Anime-Sama (VF)" : "Anime-Sama (VOSTFR)";
    private bool IsVf => language == "vf";

    public static bool IsAnimeSama(string provider) => provider is VostfrId or VfId;

    // What the person hears and reads, for the episode list and the player's title.
    public static string Describe(string provider) => provider == VfId
        ? "Version française (doublage VF)"
        : "Audio japonais · sous-titres français (incrustés dans la vidéo)";

    public static Uri Origin(Configuration? config = null)
    {
        var text = (config ?? Plugin.Instance?.Configuration)?.AnimeSamaUrl?.Trim();
        if (string.IsNullOrEmpty(text)) return new(DefaultUrl);
        if (!Uri.TryCreate(text.EndsWith('/') ? text : text + "/", UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0 || !uri.IsDefaultPort || uri.AbsolutePath != "/")
            throw new ProviderException("L'adresse d'Anime-Sama indiquée dans les réglages est invalide (https://exemple.tld/ attendu).");
        return uri;
    }

    private static MatchCollection Matches(string text, string pattern) => Regex.Matches(text, pattern,
        RegexOptions.Singleline | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    public static void ValidateSlug(string slug)
    {
        if (!Regex.IsMatch(slug, @"\A[a-z0-9][a-z0-9-]{0,119}\z", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            throw new ProviderException("Identifiant Anime-Sama invalide.");
    }

    public static void ValidateSeason(string season)
    {
        if (!Regex.IsMatch(season, @"\A[a-z0-9][a-z0-9-]{0,39}\z", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            throw new ProviderException("Identifiant de saison Anime-Sama invalide.");
    }

    // Ids hold no '/': the channel builds its folder paths from them. "slug.season" is a season, "slug.season.N" an episode.
    public static (string Slug, string Season) SplitSeries(string id)
    {
        var parts = id.Split('.');
        if (parts.Length != 2) throw new ProviderException("Identifiant Anime-Sama invalide.");
        ValidateSlug(parts[0]);
        ValidateSeason(parts[1]);
        return (parts[0], parts[1]);
    }

    public static (string Slug, string Season, int Number) SplitEpisode(string id)
    {
        var parts = id.Split('.');
        if (parts.Length != 3 || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number is < 1 or > 5000)
            throw new ProviderException("Identifiant d'épisode Anime-Sama invalide.");
        ValidateSlug(parts[0]);
        ValidateSeason(parts[1]);
        return (parts[0], parts[1], number);
    }

    // ---- search ---------------------------------------------------------------------------------------------

    public async Task<IReadOnlyList<SourceTitle>> SearchAsync(string title, CancellationToken ct)
    {
        var origin = Origin();
        var found = new List<(string Slug, string Name)>();
        try
        {
            // The site's own search box posts the query here and gets back a list of result cards.
            var html = await http.TextAsync(new Uri(origin, "template-php/defaut/fetch.php"), ct, open: true,
                form: new Dictionary<string, string> { ["query"] = title }, headers: new Dictionary<string, string> { ["Referer"] = origin.AbsoluteUri });
            found.AddRange(ParseSearch(html));
        }
        catch (Exception ex) when (ex is ProviderException or HttpRequestException) { /* try the catalogue page below */ }
        if (found.Count == 0)
            found.AddRange(ParseSearch(await http.TextAsync(new Uri(origin, "catalogue/?search=" + Uri.EscapeDataString(title)), ct, open: true)));
        var slugs = found.DistinctBy(f => f.Slug).Take(6).ToArray();
        // One page per candidate for its seasons; a few at once is polite enough.
        async Task<IReadOnlyList<(string Name, string Path)>> SeasonsOf(string slug)
        {
            try
            {
                var listed = ParseSeasons(await http.TextAsync(new Uri(origin, $"catalogue/{slug}/"), ct, open: true), language, out var derived);
                if (!derived) return listed;
                // The title page does not list this language: keep only the seasons whose page really has players in it.
                var checks = await Task.WhenAll(listed.Select(async candidate =>
                {
                    try { await SeasonAsync(slug, candidate.Path, ct); return true; }
                    catch (Exception ex) when (ex is ProviderException or HttpRequestException) { return false; }
                }));
                return listed.Where((_, i) => checks[i]).ToArray();
            }
            catch (Exception ex) when (ex is ProviderException or HttpRequestException) { return Array.Empty<(string Name, string Path)>(); }
        }
        var seasons = await Task.WhenAll(slugs.Select(f => SeasonsOf(f.Slug)));
        var results = new List<SourceTitle>();
        for (var i = 0; i < slugs.Length; i++)
            foreach (var season in seasons[i])
                // The first season carries the plain title so it is recognised as the exact match for the show;
                // later seasons, films and OAVs keep their own name and are not offered as extra "seasons" of it.
                results.Add(new($"{slugs[i].Slug}.{season.Path}", seasons[i].Count == 1 || IsFirstSeason(season, seasons[i]) ? slugs[i].Name : $"{slugs[i].Name} {season.Name}"));
        return results;
    }

    // "slug.saison3" -> "slug"
    public static string SlugOf(string seriesId) => seriesId.Split('.')[0];

    // "saison3" -> "Saison 3", "film" -> "Film", "oav" -> "OAV", "saison-1-kai" -> "Saison 1 Kai".
    public static string LabelFromPath(string path)
    {
        var m = Regex.Match(path, @"\Asaison-?([0-9]+)\z", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (m.Success) return "Saison " + m.Groups[1].Value;
        var words = path.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(w => w.Length <= 3 && w.All(char.IsLetter) && w.Equals("oav", StringComparison.OrdinalIgnoreCase) ? w.ToUpperInvariant() : char.ToUpperInvariant(w[0]) + w[1..]);
        return string.Join(' ', words);
    }
    // The label of a season from its id ("slug.saison3").
    public static string SeasonLabel(string seriesId) => LabelFromPath(seriesId.Contains('.') ? seriesId[(seriesId.IndexOf('.') + 1)..] : seriesId);
    // 3 for "slug.saison3"; null for films, OAVs and the like.
    public static int? SeasonNumber(string seriesId)
    {
        var m = Regex.Match(seriesId, @"\.saison-?([0-9]+)\z", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : null;
    }

    private static bool IsFirstSeason((string Name, string Path) season, IReadOnlyList<(string Name, string Path)> all)
        => season.Path.Equals("saison1", StringComparison.OrdinalIgnoreCase)
           || (all.Count > 0 && all[0] == season && !all.Any(s => s.Path.Equals("saison1", StringComparison.OrdinalIgnoreCase)) && Regex.IsMatch(season.Path, @"\Asaison[0-9]+\z", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)));

    public static IReadOnlyList<(string Slug, string Name)> ParseSearch(string html) => Matches(html,
        @"<a\b[^>]*href=""[^""]*?/catalogue/([a-z0-9][a-z0-9-]*)/?""[^>]*>(.*?)</a>")
        .Select(m =>
        {
            var heading = Matches(m.Groups[2].Value, @"<h[1-4]\b[^>]*>(.*?)</h[1-4]>").FirstOrDefault()?.Groups[1].Value;
            return (Slug: m.Groups[1].Value, Name: AnimeGgSource.Clean(heading ?? m.Groups[2].Value));
        })
        .Where(r => r.Name.Length > 0 && r.Slug.Length <= 120)
        .DistinctBy(r => r.Slug).ToArray();

    // The seasons a title page offers in one language: panneauAnime("Saison 1", "saison1/vostfr");
    public static IReadOnlyList<(string Name, string Path)> ParseSeasons(string html, string language) => ParseSeasons(html, language, out _);

    // Since the autumn 2026 redesign a title page may list each season once (in one language only) and leave the
    // VOSTFR/VF switch to the season page. When the page lists nothing in the wanted language, the seasons of the
    // other language are returned with `derived` set: the caller must check that the season page really exists.
    public static IReadOnlyList<(string Name, string Path)> ParseSeasons(string html, string language, out bool derived)
    {
        var exact = new List<(string Name, string Path)>();
        var other = new List<(string Name, string Path)>();
        foreach (Match m in Matches(html, @"panneauAnime\(\s*[""']([^""']*)[""']\s*,\s*[""']([^""']*)[""']\s*\)"))
        {
            var target = m.Groups[2].Value.Trim();
            // The site has used relative paths, catalogue-prefixed paths and full URLs.
            if (Uri.TryCreate(target, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https")
                target = absolute.AbsolutePath;
            var parts = target.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 3 && parts[0].Equals("catalogue", StringComparison.OrdinalIgnoreCase))
                parts = parts[2..];
            if (parts.Length != 2) continue;
            var seasonPath = parts[0];
            if (!Regex.IsMatch(seasonPath, @"\A[a-z0-9][a-z0-9-]{0,39}\z", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1))) continue;
            var name = AnimeGgSource.Clean(m.Groups[1].Value);
            // Some pages pass the placeholder "nom" (the name of the script's own parameter) instead of a real name.
            if (name.Length == 0 || name.Equals("nom", StringComparison.OrdinalIgnoreCase)) name = LabelFromPath(seasonPath);
            if (name.Length == 0) continue;
            // VF is also published as vf1 / vf2 on some titles: the plain "vf" page is the one this source reads.
            var lang = parts[^1];
            var item = (name, seasonPath.ToLowerInvariant());
            if (lang.Equals(language, StringComparison.OrdinalIgnoreCase)) exact.Add(item);
            else if (Regex.IsMatch(lang, @"\A(vostfr|vf[0-9]?)\z", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1))) other.Add(item);
        }
        derived = exact.Count == 0 && other.Count > 0;
        return (derived ? other : exact).DistinctBy(s => s.Path).ToArray();
    }

    // ---- episodes -------------------------------------------------------------------------------------------

    private sealed record SeasonData(Uri Page, string Token, IReadOnlyList<IReadOnlyList<string>> Players);

    // Since 12/11/2026 Anime-Sama no longer publishes episodes.js. The season page now
    // contains eps1/eps2 arrays with lien:<id> references and an epsJeton used by /api/lien.php.
    private async Task<SeasonData> SeasonAsync(string slug, string season, CancellationToken ct)
    {
        var origin = Origin();
        var page = new Uri(origin, $"catalogue/{slug}/{season}/{language}/");
        var html = await http.TextAsync(page, ct, open: true,
            headers: new Dictionary<string, string> { ["Referer"] = origin.AbsoluteUri });
        var token = Matches(html, @"\bepsJeton\s*=\s*['""]([^'""]+)['""]").FirstOrDefault()?.Groups[1].Value;
        if (string.IsNullOrWhiteSpace(token))
            throw new ProviderException("Anime-Sama : jeton de saison introuvable. La page a peut-être changé.");
        var players = ParseEpisodeLists(html);
        if (players.Count == 0)
            throw new ProviderException("Anime-Sama : aucune liste de lecteurs trouvée sur la page de saison.");
        return new(page, token, players);
    }

    private async Task<string?> ResolveLinkAsync(SeasonData season, string id, CancellationToken ct)
    {
        var endpoint = new Uri(season.Page, "/api/lien.php?j=" + Uri.EscapeDataString(season.Token) + "&l=" + Uri.EscapeDataString(id));
        var headers = new Dictionary<string, string>
        {
            ["Referer"] = season.Page.AbsoluteUri,
            ["Accept"] = "*/*",
            ["Sec-Fetch-Dest"] = "empty",
            ["Sec-Fetch-Mode"] = "cors",
            ["Sec-Fetch-Site"] = "same-origin"
        };
        var body = await http.TextAsync(endpoint, ct, open: true, headers: headers);
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.TryGetProperty("u", out var url) && url.ValueKind == JsonValueKind.String)
            {
                var value = url.GetString()?.Trim();
                if (!string.IsNullOrEmpty(value))
                {
                    var uri = new Uri(value);
                    SafeHttp.ValidateOpen(uri);
                    if (uri.Scheme != Uri.UriSchemeHttps) throw new ProviderException("Anime-Sama a renvoyé une adresse vidéo non sécurisée.");
                    return value;
                }
            }
            var error = json.RootElement.TryGetProperty("erreur", out var reason) ? reason.GetString() : null;
            throw new ProviderException(error switch
            {
                "jeton" or "expire" => "Jeton Anime-Sama expiré ; recharge la saison puis réessaie.",
                "trop" => "Limite de demandes Anime-Sama atteinte. Réessaie dans quelques minutes.",
                "absent" => "Ce lecteur n'est plus disponible sur Anime-Sama.",
                _ => "Anime-Sama n'a pas fourni d'adresse vidéo."
            });
        }
        catch (JsonException)
        {
            throw new ProviderException("Réponse invalide de l'API des lecteurs Anime-Sama.");
        }
    }

    private static bool IsPlayerRef(string entry) =>
        entry.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || entry.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || entry.StartsWith("lien:", StringComparison.OrdinalIgnoreCase);

    // var eps1 = ['url', 'url', ...]; The closing quotes are sometimes missing and some entries empty, so the body is
    // split on commas and an empty entry keeps its place: the Nth entry is always episode N.
    public static IReadOnlyList<IReadOnlyList<string>> ParseEpisodeLists(string script) => Matches(script, @"\bvar\s+eps\d+\s*=\s*\[(.*?)\]\s*;?")
        .Select(m => (IReadOnlyList<string>)m.Groups[1].Value.Split(',').Select(e => e.Trim().Trim('\'', '"', ' ', '\r', '\n', '\t')).ToArray())
        .ToArray();

    public async Task<IReadOnlyList<SourceEpisode>> EpisodesAsync(string seriesId, Anime anime, CancellationToken ct)
    {
        var (slug, season) = SplitSeries(seriesId);
        var data = await SeasonAsync(slug, season, ct);
        var count = Count(data.Players);
        if (count == 0) throw new ProviderException("Aucun épisode trouvé sur Anime-Sama pour ce titre.");
        return Enumerable.Range(1, count)
            .Select(n => new SourceEpisode($"{slug}.{season}.{n}", n, "Épisode " + n.ToString(CultureInfo.InvariantCulture)))
            .Where(e => data.Players.Any(p => p.Count >= e.Number && IsPlayerRef(p[(int)e.Number - 1]))).ToArray();
    }

    public static int Count(IReadOnlyList<IReadOnlyList<string>> players) => players.Count == 0 ? 0 : Math.Min(players.Max(p => p.Count), 5000);

    // ---- video ----------------------------------------------------------------------------------------------

    public async Task<IReadOnlyList<ResolvedVideo>> ResolveAsync(string episodeId, CancellationToken ct)
    {
        var (slug, season, number) = SplitEpisode(episodeId);
        var data = await SeasonAsync(slug, season, ct);
        var references = data.Players.Where(p => p.Count >= number && IsPlayerRef(p[number - 1]))
            .Select(p => p[number - 1]).Distinct().ToArray();
        if (references.Length == 0) throw new ProviderException("Anime-Sama n'a pas cet épisode.");
        var failures = new List<string>();
        var embeds = new List<string>();
        foreach (var reference in references)
        {
            if (reference.StartsWith("lien:", StringComparison.OrdinalIgnoreCase))
            {
                var linkId = reference[5..].Trim();
                if (!Regex.IsMatch(linkId, @"\A[0-9]+\z", RegexOptions.None, TimeSpan.FromSeconds(1))) continue;
                try
                {
                    var resolved = await ResolveLinkAsync(data, linkId, ct);
                    if (!string.IsNullOrWhiteSpace(resolved)) embeds.Add(resolved);
                }
                catch (ProviderException ex)
                {
                    failures.Add(ex.Message);
                    if (ex.Message.Contains("Jeton Anime-Sama", StringComparison.OrdinalIgnoreCase)
                        || ex.Message.Contains("Limite de demandes Anime-Sama", StringComparison.OrdinalIgnoreCase))
                        break;
                }
            }
            else embeds.Add(reference);
        }
        if (embeds.Count == 0)
            throw new ProviderException(failures.Count > 0 ? string.Join(" ", failures.Distinct()) : "Anime-Sama n'a pas de lecteur disponible pour cet épisode.");
        var candidates = embeds.Distinct().Select(e => (Url: e, Kind: PlayerKind(e))).ToArray();
        foreach (var embed in candidates.Where(e => e.Kind != Player.Unsupported).OrderBy(e => e.Kind))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var uri = new Uri(embed.Url);
                SafeHttp.ValidateOpen(uri);
                var headers = new Dictionary<string, string> { ["Referer"] = uri.GetLeftPart(UriPartial.Authority) + "/" };
                var page = await http.TextAsync(uri, ct, open: true, headers: headers);
                var videos = embed.Kind switch
                {
                    Player.Sendvid => ParseSendvid(page, uri),
                    Player.Sibnet => ParseSibnet(page, uri),
                    _ => ParseHlsPlayer(page, uri)
                };
                if (videos.Count > 0) return videos;
                failures.Add($"{uri.IdnHost} n'a renvoyé aucune vidéo.");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is ProviderException or HttpRequestException or UriFormatException or RegexMatchTimeoutException)
            {
                failures.Add(ex is ProviderException ? ex.Message : "lecteur injoignable");
            }
        }
        // Say which players the site offered, so a new one is easy to spot in the settings page.
        var unsupported = candidates.Where(e => e.Kind == Player.Unsupported)
            .Select(e => Uri.TryCreate(e.Url, UriKind.Absolute, out var u) ? u.IdnHost : "adresse invalide").Distinct().Take(6).ToArray();
        var detail = unsupported.Length > 0 ? " Lecteurs non pris en charge proposés par le site : " + string.Join(", ", unsupported) + "." : "";
        throw new ProviderException(failures.Count > 0 ? "Aucun lecteur n'a répondu : " + string.Join(" ", failures.Distinct()) + detail
            : "Anime-Sama ne propose pour cet épisode aucun lecteur pris en charge (Ansembed, Vidmoly, Sendvid, Sibnet)." + detail);
    }

    public enum Player { Ansembed, Vidmoly, Sendvid, Sibnet, Unsupported }

    public static Player PlayerKind(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return Player.Unsupported;
        var host = uri.IdnHost.ToLowerInvariant();
        if (host is "sendvid.com" or "www.sendvid.com") return Player.Sendvid;
        if (host is "video.sibnet.ru") return Player.Sibnet;
        if (host is "ansembed.net" or "www.ansembed.net") return Player.Ansembed;
        if (host.StartsWith("vidmoly.", StringComparison.Ordinal) && host.Split('.').Length == 2 && host.Split('.')[1] is "to" or "net" or "biz" or "me") return Player.Vidmoly;
        return Player.Unsupported;
    }

    private static Uri Media(string value, Uri baseUri)
    {
        if (!Uri.TryCreate(baseUri, WebUtility.HtmlDecode(value.Replace("\\/", "/")), out var url)) throw new ProviderException("Adresse vidéo invalide.");
        SafeHttp.ValidateOpen(url);
        if (url.Scheme != Uri.UriSchemeHttps) throw new ProviderException("Adresse vidéo non sécurisée.");
        return url;
    }

    public static IReadOnlyList<ResolvedVideo> ParseSendvid(string html, Uri embed)
    {
        var src = Matches(html, @"<source\b[^>]*\bsrc\s*=\s*[""']([^""']+)[""']").FirstOrDefault()?.Groups[1].Value
            ?? Matches(html, @"<meta\b[^>]*property\s*=\s*[""']og:video(?::secure_url)?[""'][^>]*content\s*=\s*[""']([^""']+)[""']").FirstOrDefault()?.Groups[1].Value;
        if (src is null) return [];
        return [new ResolvedVideo(Media(src, embed), "source", new Dictionary<string, string> { ["Referer"] = "https://sendvid.com/" }, false)];
    }

    public static IReadOnlyList<ResolvedVideo> ParseSibnet(string html, Uri embed)
    {
        var src = Matches(html, @"player\.src\(\s*\[\s*\{\s*src\s*:\s*[""']([^""']+)[""']").FirstOrDefault()?.Groups[1].Value;
        if (src is null) return [];
        return [new ResolvedVideo(Media(src, embed), "source", new Dictionary<string, string> { ["Referer"] = "https://video.sibnet.ru/" }, false)];
    }

    // Vidmoly and ansembed (its own player) put the stream in the page: file:"https://.../master.m3u8", "file":"..."
    // or a bare .m3u8 address in the script. Slashes may be escaped.
    public static IReadOnlyList<ResolvedVideo> ParseHlsPlayer(string html, Uri embed)
    {
        var src = Matches(html, @"\b(?:file|src|source)[""']?\s*[:=]\s*[""']([^""']+\.m3u8[^""']*)[""']").FirstOrDefault()?.Groups[1].Value
            ?? Matches(html, @"https?:(?:\\?/){2}[^\s""'<>]+?\.m3u8[^\s""'<>]*").FirstOrDefault()?.Value;
        if (src is null) return [];
        if (src.StartsWith("//", StringComparison.Ordinal)) src = "https:" + src;
        return [new ResolvedVideo(Media(src, embed), "jusqu'à 1080p", new Dictionary<string, string> { ["Referer"] = embed.GetLeftPart(UriPartial.Authority) + "/" }, false, Hls: true)];
    }

    public static IReadOnlyList<ResolvedVideo> ParseVidmoly(string html, Uri embed) => ParseHlsPlayer(html, embed);
}
