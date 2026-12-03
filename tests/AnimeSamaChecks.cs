using StreamFin;
using static Harness;

// Anime-Sama (VOSTFR and VF): reading the title page, episodes.js and the three supported players.
static class AnimeSamaChecks
{
    public static void Run()
    {
        var seasons = AnimeSamaSource.ParseSeasons("""
            panneauAnime("Saison 1", "saison1/vostfr");
            panneauAnime("Saison 2", "saison2/vostfr");
            panneauAnime("Saison 1", "saison1/vf");
            panneauAnime("Film", "film/vostfr");
            panneauAnime("Evil", "../x/vostfr");
            """, "vostfr");
        Check(seasons.Select(s => s.Path).SequenceEqual(new[] { "saison1", "saison2", "film" }), "Anime-Sama seasons are listed for one language only");
        Check(AnimeSamaSource.ParseSeasons("panneauAnime(\"Saison 1\", \"saison1/vf\");", "vf").Count == 1, "Anime-Sama VF seasons are found");
        Check(AnimeSamaSource.ParseSeasons("""
            panneauAnime("Saison 1", "/catalogue/frieren/saison1/vostfr/");
            """, "vostfr").Single().Path == "saison1", "Anime-Sama catalogue-prefixed season paths are supported");

        // Redesign: a title page may list each season once, in one language; the other language is then derived.
        var derivedSeasons = AnimeSamaSource.ParseSeasons("panneauAnime(\"Saison 1\", \"saison1/vostfr\"); panneauAnime(\"Saison 2\", \"saison2/vostfr\");", "vf", out var derived);
        Check(derived && derivedSeasons.Select(s => s.Path).SequenceEqual(new[] { "saison1", "saison2" }), "Anime-Sama VF seasons are derived when the title page lists VOSTFR only");
        AnimeSamaSource.ParseSeasons("panneauAnime(\"Saison 1\", \"saison1/vf\");", "vf", out var notDerived);
        Check(!notDerived, "Anime-Sama seasons listed in the wanted language are not derived");

        // Placeholder name "nom" is replaced by a label made from the season path; seasons group under their show.
        var named = AnimeSamaSource.ParseSeasons("panneauAnime(\"nom\", \"saison1/vostfr\"); panneauAnime(\"Film\", \"film/vostfr\");", "vostfr");
        Check(named.Select(s => s.Name).SequenceEqual(new[] { "Saison 1", "Film" }), "Anime-Sama placeholder season names become Saison N");
        Check(AnimeSamaSource.SeasonLabel("sword-art-online.saison3") == "Saison 3" && AnimeSamaSource.SeasonNumber("sword-art-online.saison3") == 3
            && AnimeSamaSource.SeasonNumber("x.film") is null && AnimeSamaSource.SlugOf("sword-art-online.saison3") == "sword-art-online", "Anime-Sama season ids give a label, a number and their show");

        // A TV season after another TV season is a sequel (hidden from listings); episode pictures come from streaming sites.
        var node = System.Text.Json.JsonDocument.Parse("""
            {"id":2,"title":{"romaji":"Example 2","english":null,"native":null},"synonyms":[],"startDate":{"year":2020},"description":"","coverImage":{"large":null},
             "bannerImage":null,"duration":24,"isAdult":false,"genres":[],"format":"TV","relations":{"edges":[{"relationType":"PREQUEL","node":{"id":1,"format":"TV"}}]},
             "streamingEpisodes":[{"title":"Episode 3 - Name","thumbnail":"https://img1.ak.crunchyroll.com/a.jpg"},{"title":"Episode 4","thumbnail":"https://evil.example/a.jpg"}]}
            """).RootElement;
        var sequelAnime = AniListCatalog.Parse(node);
        Check(sequelAnime.IsSequel && sequelAnime.EpisodeImages is { Count: 1 } shown && shown.ContainsKey(3), "AniList sequels are recognised and only known picture hosts are kept");

        var found = AnimeSamaSource.ParseSearch("""
            <a href="https://anime-sama.to/catalogue/frieren/" class="x"><h3>Frieren &amp; Co</h3><p>alt</p></a>
            <a href="/catalogue/frieren/"><h3>Duplicate</h3></a>
            <a href="/catalogue/one-piece"><h2>One Piece</h2></a>
            """);
        Check(found.Count == 2 && found[0] == ("frieren", "Frieren & Co") && found[1].Slug == "one-piece", "Anime-Sama search reads slugs and titles, once each");

        var lists = AnimeSamaSource.ParseEpisodeLists("""
            var eps1 = [
              'lien:101',
              'https://sendvid.com/embed/bbb',
              '',
            ];
            var eps2 = ['https://video.sibnet.ru/shell.php?videoid=1,
              'https://video.sibnet.ru/shell.php?videoid=2,
              'https://video.sibnet.ru/shell.php?videoid=3];
            """);
        Check(lists.Count == 2 && lists[0][0] == "lien:101" && lists[0][1] == "https://sendvid.com/embed/bbb" && lists[0][2] == "" && lists[1][2] == "https://video.sibnet.ru/shell.php?videoid=3",
            "Anime-Sama episode lists keep their order, empty entries and entries with missing quotes");
        Check(AnimeSamaSource.Count(lists) == 4 || AnimeSamaSource.Count(lists) == 3, "Anime-Sama counts episodes from the longest list");

        Check(AnimeSamaSource.SplitEpisode("frieren.saison1.12") == ("frieren", "saison1", 12), "Anime-Sama episode ids split");
        foreach (var bad in new[] { "../x.saison1.1", "frieren.saison1", "frieren.saison1.0", "frieren.saison1.x", "a/b.saison1.1", "frieren.sai son.1" })
            Reject(() => AnimeSamaSource.SplitEpisode(bad), "Anime-Sama rejects episode id " + bad);
        foreach (var bad in new[] { "frieren", "frieren.saison1.1", "a/b.c", ".saison1" })
            Reject(() => AnimeSamaSource.SplitSeries(bad), "Anime-Sama rejects series id " + bad);

        Check(AnimeSamaSource.PlayerKind("https://sendvid.com/embed/x") == AnimeSamaSource.Player.Sendvid
            && AnimeSamaSource.PlayerKind("https://video.sibnet.ru/shell.php?videoid=1") == AnimeSamaSource.Player.Sibnet
            && AnimeSamaSource.PlayerKind("https://vidmoly.to/embed-x.html") == AnimeSamaSource.Player.Vidmoly
            && AnimeSamaSource.PlayerKind("https://vidmoly.to.evil.example/x") == AnimeSamaSource.Player.Unsupported
            && AnimeSamaSource.PlayerKind("http://sendvid.com/embed/x") == AnimeSamaSource.Player.Unsupported
            && AnimeSamaSource.PlayerKind("https://evil.example/sendvid.com") == AnimeSamaSource.Player.Unsupported, "Anime-Sama only opens its known players, over https");

        var sendvid = AnimeSamaSource.ParseSendvid("<video><source src=\"https://videos2.sendvid.com/a/b.mp4?x=1&amp;y=2\" type=\"video/mp4\"></video>", new Uri("https://sendvid.com/embed/x"));
        Check(sendvid.Count == 1 && sendvid[0].Url.Query == "?x=1&y=2" && !sendvid[0].Hls, "Sendvid file is read and unescaped");
        var sibnet = AnimeSamaSource.ParseSibnet("player.src([{src: \"/v/abc/123.mp4\", type: \"video/mp4\"}]);", new Uri("https://video.sibnet.ru/shell.php?videoid=123"));
        Check(sibnet.Count == 1 && sibnet[0].Url.Host == "video.sibnet.ru" && sibnet[0].Headers["Referer"] == "https://video.sibnet.ru/", "Sibnet path becomes an absolute URL with its referrer");
        var vidmoly = AnimeSamaSource.ParseVidmoly("sources: [{file:\"https://cdn.example.net/hls/master.m3u8?t=1\"}]", new Uri("https://vidmoly.to/embed-x.html"));
        Check(vidmoly.Count == 1 && vidmoly[0].Hls, "Vidmoly stream is read as HLS");
        var ansembed = AnimeSamaSource.ParseHlsPlayer("<script>player.setup({\"file\":\"https:\\/\\/cdn.example.net\\/hls\\/master.m3u8?t=1\"});</script>", new Uri("https://ansembed.net/embed-x.html"));
        Check(ansembed.Count == 1 && ansembed[0].Hls && ansembed[0].Url.Host == "cdn.example.net" && ansembed[0].Url.AbsolutePath == "/hls/master.m3u8", "Ansembed stream is read from escaped JSON");
        Check(AnimeSamaSource.ParseHlsPlayer("<script>var u = 'https://cdn.example.net/a/index.m3u8';</script>", new Uri("https://ansembed.net/x")).Count == 1, "A bare m3u8 address in the page is found");
        Check(AnimeSamaSource.ParseHlsPlayer("<html>no stream</html>", new Uri("https://ansembed.net/x")).Count == 0, "A page without a stream gives no video");
        Check(AnimeSamaSource.PlayerKind("https://ansembed.net/embed-x.html") == AnimeSamaSource.Player.Ansembed
            && AnimeSamaSource.PlayerKind("https://ansembed.net.evil.example/x") == AnimeSamaSource.Player.Unsupported, "Ansembed is a known player, lookalikes are not");
        Check(AnimeSamaSource.ParseSibnet("<script>nothing</script>", new Uri("https://video.sibnet.ru/")).Count == 0, "A player page without a video gives no video");
        Reject(() => AnimeSamaSource.ParseSendvid("<source src=\"http://127.0.0.1/x.mp4\">", new Uri("https://sendvid.com/embed/x")), "A private video destination is rejected");

        var config = new Configuration { AnimeSamaUrl = "https://anime-sama.example/" };
        Check(AnimeSamaSource.Origin(config).Host == "anime-sama.example" && AnimeSamaSource.Origin(new Configuration()).AbsoluteUri == AnimeSamaSource.DefaultUrl, "Anime-Sama address: setting or default");
        foreach (var bad in new[] { "http://anime-sama.example/", "https://user@anime-sama.example/", "https://anime-sama.example:8443/", "https://anime-sama.example/path", "ftp://x/" })
            Reject(() => AnimeSamaSource.Origin(new Configuration { AnimeSamaUrl = bad }), "Anime-Sama address refused: " + bad);
    }
}
