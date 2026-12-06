using System.Text.Json;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Entities;
using StreamFin;
using static Harness;

// Ratings, genres, studios, tags, people and pictures from AniList and TMDB, and their update on saved items.
static class MetadataChecks
{
    public static void Run()
    {
        using var anilist = JsonDocument.Parse("""
            {"id":20,"idMal":20,"title":{"romaji":"Naruto","english":"Naruto","native":null},"synonyms":[],"startDate":{"year":2002},
             "description":"Ninja.","coverImage":{"large":"https://s4.anilist.co/c.jpg"},"bannerImage":"https://s4.anilist.co/b.jpg","duration":23,
             "isAdult":false,"averageScore":79,"genres":["Action"],"episodes":220,"nextAiringEpisode":null,
             "tags":[{"name":"Ninja","rank":95,"isMediaSpoiler":false},{"name":"Twist","rank":99,"isMediaSpoiler":true},{"name":"Shounen","rank":90,"isMediaSpoiler":false}],
             "studios":{"nodes":[{"name":"Pierrot","isAnimationStudio":true},{"name":"TV Tokyo","isAnimationStudio":false}]}}
            """);
        var naruto = AniListCatalog.Parse(anilist.RootElement);
        Check(ChannelMetadata.MergeIds(new Dictionary<string, string> { ["Imdb"] = "tt0137523", ["Tmdb"] = "1" }, new Dictionary<string, string> { ["tmdb"] = "550", ["Custom"] = "x" })
                is { Count: 3 } merged && merged["Imdb"] == "tt0137523" && merged["Tmdb"] == "550" && merged["Custom"] == "x",
            "a search keeps the ids a title was described with and updates its own");
        Check(naruto is { AverageScore: 79, Banner: "https://s4.anilist.co/b.jpg", MalId: 20 } && naruto.Tags!.SequenceEqual(["Ninja", "Shounen"]) && naruto.Studios!.SequenceEqual(["Pierrot"]),
            "AniList gives score, banner, the strongest non-spoiler tags and the animation studios");
        using var foreign = JsonDocument.Parse(anilist.RootElement.GetRawText().Replace("https://s4.anilist.co/b.jpg", "https://evil.example/b.jpg"));
        Check(AniListCatalog.Parse(foreign.RootElement).Banner is null, "a banner from anywhere but AniList's own images is dropped");
        using var streaming = JsonDocument.Parse("""
            {"streamingEpisodes":[
              {"title":"Episode 1 - Start","thumbnail":"https://img1.ak.crunchyroll.com/i/1.jpg"},
              {"title":"Episode 2 - Next","thumbnail":"https://evil.example/2.jpg"},
              {"title":"Episode 3 - Plain http","thumbnail":"http://img1.ak.crunchyroll.com/3.jpg"},
              {"title":"Episode 4 - One","thumbnail":"https://img1.ak.crunchyroll.com/4a.jpg"},
              {"title":"Episode 4 - Two","thumbnail":"https://img1.ak.crunchyroll.com/4b.jpg"},
              {"title":"Episode 5.5 - Recap","thumbnail":"https://img1.ak.crunchyroll.com/55.jpg"},
              {"title":"Ep. 6","thumbnail":"https://s4.anilist.co/6.jpg"},
              {"title":"Special","thumbnail":"https://img1.ak.crunchyroll.com/s.jpg"},
              {"title":"Episode 7","thumbnail":null}]}
            """);
        var shots = AniListCatalog.EpisodeImages(streaming.RootElement);
        Check(shots is { Count: 2 } && shots[1] == "https://img1.ak.crunchyroll.com/i/1.jpg" && shots[6] == "https://s4.anilist.co/6.jpg",
            "episode pictures are kept by number; foreign hosts, plain http, repeated numbers, fractions and untitled entries are dropped");
        using var seasonNode = JsonDocument.Parse("""
            {"id":2,"episodes":13,"status":"FINISHED","coverImage":{"large":"https://s4.anilist.co/s2-cover.jpg"},"streamingEpisodes":[{"title":"Episode 1","thumbnail":"https://img1.ak.crunchyroll.com/i/s2.jpg"}],
             "relations":{"edges":[
               {"relationType":"PREQUEL","node":{"id":1,"type":"ANIME","format":"TV"}},
               {"relationType":"SEQUEL","node":{"id":9,"type":"ANIME","format":"MOVIE"}},
               {"relationType":"SEQUEL","node":{"id":3,"type":"ANIME","format":"TV"}}]}}
            """);
        var seasonEntry = AniListCatalog.ParseSeason(seasonNode.RootElement);
        Check(seasonEntry is { Id: 2, Episodes: 13, Finished: true, Prequel: 1, Sequel: 3, Cover: "https://s4.anilist.co/s2-cover.jpg" } && seasonEntry.Images![1].EndsWith("s2.jpg"),
            "a season knows its television prequel and sequel (not a film) and its own episode pictures");
        var seasonOne = seasonEntry with { Id = 1, Cover = "https://s4.anilist.co/s1-cover.jpg" };
        var seasonThree = seasonEntry with { Id = 3, Cover = "https://s4.anilist.co/s3-cover.jpg" };
        Check(AniListCatalog.SeasonCover([seasonOne, seasonEntry, seasonThree], 1) == "https://s4.anilist.co/s1-cover.jpg"
            && AniListCatalog.SeasonCover([seasonOne, seasonEntry, seasonThree], 2) == "https://s4.anilist.co/s2-cover.jpg"
            && AniListCatalog.SeasonCover([seasonOne, seasonEntry, seasonThree], 3) == "https://s4.anilist.co/s3-cover.jpg"
            && AniListCatalog.SeasonCover([seasonOne, seasonEntry, seasonThree], 4) is null,
            "Anime-Sama season folders receive their own AniList season cover instead of the same series poster");
        Check(AniListCatalog.Fits(seasonEntry, 13, 13) && AniListCatalog.Fits(seasonEntry, 12, 12) && !AniListCatalog.Fits(seasonEntry, 25, 25),
            "a season's pictures are used only when the site's season has about as many episodes");
        using var kitsuMapping = JsonDocument.Parse("""{"data":[{"id":"1","type":"mappings"}],"included":[{"id":"../x","type":"anime"},{"id":"11061","type":"anime"}]}""");
        Check(KitsuCatalog.ParseMapping(kitsuMapping.RootElement) == "11061" && KitsuCatalog.ParseMapping(JsonDocument.Parse("""{"data":[]}""").RootElement) is null,
            "a Kitsu mapping gives the number of its anime, and only digits go into a path");
        using var kitsuPage = JsonDocument.Parse("""
            {"data":[
              {"attributes":{"number":1,"thumbnail":{"original":"https://media.kitsu.app/episodes/thumbnails/1/original.jpg"}}},
              {"attributes":{"number":2,"thumbnail":{"original":"https://evil.example/2.jpg"}}},
              {"attributes":{"number":3,"thumbnail":null}},
              {"attributes":{"number":4,"thumbnail":{"original":"https://media.kitsu.app/4a.jpg"}}},
              {"attributes":{"number":4,"thumbnail":{"original":"https://media.kitsu.app/4b.jpg"}}},
              {"attributes":{"number":null,"thumbnail":{"original":"https://media.kitsu.app/n.jpg"}}}]}
            """);
        var kitsuFound = new Dictionary<int, string>();
        var kitsuRepeated = new HashSet<int>();
        Check(KitsuCatalog.ParseEpisodes(kitsuPage.RootElement, kitsuFound, kitsuRepeated) == 6 && kitsuFound.Count == 2 && kitsuFound[1].EndsWith("/original.jpg") && kitsuRepeated.SetEquals([4]),
            "Kitsu episode pictures are kept by number from Kitsu's own hosts; foreign hosts, missing pictures and numbers are dropped and a repeated number is flagged");
        using var none = JsonDocument.Parse("""{"streamingEpisodes":[]}""");
        Check(AniListCatalog.EpisodeImages(none.RootElement) is null && naruto.EpisodeImages is null, "a title without episode pictures has none");
        var series = new ChannelItemInfo { Id = "title/popular/20", ProviderIds = new() { ["Custom"] = "anifin-series-20" } };
        AnimeChannel.Describe(naruto, series);
        Check(series.CommunityRating == 7.9f && series.Studios.SequenceEqual(["Pierrot"]) && series.Tags.SequenceEqual(["StreamFin", "Ninja", "Shounen"])
            && series.ProviderIds["AniList"] == "20" && series.ProviderIds["MyAnimeList"] == "20" && series.ProviderIds["Custom"] == "anifin-series-20"
            && ArtworkStore.Get("title/popular/20")?.Backdrop == "https://s4.anilist.co/b.jpg", "an anime series gets rating, studios, tags, ids and its banner, and keeps its progress id");

        using var listed = JsonDocument.Parse("""{"id":27205,"title":"Inception","release_date":"2010-07-15","overview":"Dreams.","poster_path":"/p.jpg","backdrop_path":"/b.jpg","vote_average":8.369,"genre_ids":[28,878,99999]}""");
        var inception = TmdbCatalog.Parse(listed.RootElement, FilmKind.Movie)!;
        Check(inception is { Premiere.Year: 2010, Backdrop: "https://image.tmdb.org/t/p/w1280/b.jpg" } && TmdbCatalog.Rating(inception) == 8.4f
            && TmdbCatalog.Genres(inception).SequenceEqual(["Action", "Science Fiction"]), "a TMDB listing gives rating, premiere, backdrop and named genres (unknown ids dropped)");
        Check(TmdbCatalog.Rating(inception with { Vote = 0 }) is null, "an unrated title has no rating rather than zero");
        using var movie = JsonDocument.Parse("""
            {"genres":[{"id":28,"name":"Action"}],"production_companies":[{"name":"Legendary"},{"name":"Syncopy"}],
             "external_ids":{"imdb_id":"tt1375666"},
             "credits":{"cast":[{"name":"Leonardo DiCaprio","character":"Cobb","profile_path":"/l.jpg"},{"name":"Elliot Page","character":"Ariadne"}],
                        "crew":[{"name":"Christopher Nolan","job":"Director","profile_path":"/n.jpg"},{"name":"Hans Zimmer","job":"Original Music Composer"}]},
             "release_dates":{"results":[{"iso_3166_1":"DE","release_dates":[{"certification":"12"}]},{"iso_3166_1":"US","release_dates":[{"certification":""},{"certification":"PG-13"}]}]},
             "backdrop_path":"/wide.jpg","images":{"logos":[{"file_path":"/de.png","iso_639_1":"de","vote_average":9},{"file_path":"/en.png","iso_639_1":"en","vote_average":5}]}}
            """);
        var details = TmdbCatalog.Details(movie.RootElement, FilmKind.Movie);
        Check(details is { ImdbId: "tt1375666", Certification: "PG-13", Logo: "https://image.tmdb.org/t/p/w500/en.png" } && details.Studios.SequenceEqual(["Legendary", "Syncopy"])
            && details.Cast is [{ Name: "Leonardo DiCaprio", Role: "Cobb", Photo: "https://image.tmdb.org/t/p/w185/l.jpg" }, { Photo: null }]
            && details.Directors is [{ Name: "Christopher Nolan" }], "movie details give IMDb id, US rating, studios, cast with roles and faces, director and the English logo");
        using var show = JsonDocument.Parse("""
            {"networks":[{"name":"AMC"}],"created_by":[{"name":"Vince Gilligan"}],"external_ids":{"imdb_id":"tt0903747"},
             "aggregate_credits":{"cast":[{"name":"Bryan Cranston","roles":[{"character":"Walter White"}]}]},
             "content_ratings":{"results":[{"iso_3166_1":"US","rating":"TV-MA"}]}}
            """);
        var bad = TmdbCatalog.Details(show.RootElement, FilmKind.Tv);
        Check(bad is { Certification: "TV-MA", Cast: [{ Role: "Walter White" }], Directors: [{ Name: "Vince Gilligan", Role: "Creator" }] } && bad.Studios.SequenceEqual(["AMC"]),
            "show details give the network, creator, first role of each actor and the TV rating");
        var item = new ChannelItemInfo { Id = "movie/popular/27205", ProviderIds = new() };
        FilmChannel.Describe(inception, details, item);
        Check(item is { CommunityRating: 8.4f, OfficialRating: "PG-13" } && item.ProviderIds["Imdb"] == "tt1375666" && item.People.Count == 3
            && item.People.Count(p => p.Type == Jellyfin.Data.Enums.PersonKind.Director) == 1 && ArtworkStore.Get(item.Id)?.Logo == "https://image.tmdb.org/t/p/w500/en.png",
            "a movie gets rating, age rating, IMDb id, people and its logo");

        var saved = new MediaBrowser.Controller.Entities.Movies.Movie { Tags = ["StreamFin", "Streamable"] };
        saved.ProviderIds["Custom"] = "streamfin-movie-27205";
        var localBackdrop = Path.Combine(Path.GetTempPath(), "streamfin-test-backdrop.jpg");
        var changed = ChannelMetadata.Plan(saved, item, new Artwork(Backdrop: localBackdrop, Logo: "http://insecure.example/logo.png"));
        Check(changed, "metadata: saved movie reports changes");
        Check(saved.CommunityRating == 8.4f, "metadata: community rating copied");
        Check(saved.OfficialRating == "PG-13", "metadata: official rating copied");
        Check(saved.Genres.SequenceEqual(["Action"]), "metadata: genres copied");
        Check(saved.Tags.Contains("Streamable"), "metadata: existing tags preserved");
        Check(saved.ProviderIds.TryGetValue("Imdb", out var imdb) && imdb == "tt1375666", "metadata: IMDb id copied");
        Check(saved.ProviderIds.TryGetValue("Custom", out var custom) && custom == "streamfin-movie-27205", "metadata: custom id preserved");
        Check(saved.GetImages(ImageType.Backdrop).Any(), "metadata: local backdrop stored");
        Check(!saved.HasImage(ImageType.Logo), "metadata: remote HTTP logo rejected");
        Check(saved.GetImageInfo(ImageType.Thumb, 0)?.Path == localBackdrop, "metadata: local backdrop is also used as the thumbnail");
        Check(!ChannelMetadata.AddImage(saved, ImageType.Thumb, "https://image.tmdb.org/t/p/w1280/remote.jpg"), "metadata: remote HTTPS image rejected");
        Check(saved.GetImageInfo(ImageType.Thumb, 0)?.Path == localBackdrop, "metadata: remote thumbnail does not replace the local thumbnail");
        Check(!ChannelMetadata.Plan(saved, item, new Artwork(Backdrop: "https://image.tmdb.org/t/p/w1280/other.jpg")), "a second pass changes nothing and keeps the first backdrop");
        Check(ChannelMetadata.TypeFor(new ChannelItemInfo { Type = ChannelItemType.Folder, FolderType = ChannelFolderType.Season }) == typeof(MediaBrowser.Controller.Entities.TV.Season)
            && ChannelMetadata.TypeFor(new ChannelItemInfo { Type = ChannelItemType.Media, ContentType = ChannelMediaContentType.Movie }) == typeof(MediaBrowser.Controller.Entities.Movies.Movie),
            "saved items are found by the same type Jellyfin created them as");
    }
}
