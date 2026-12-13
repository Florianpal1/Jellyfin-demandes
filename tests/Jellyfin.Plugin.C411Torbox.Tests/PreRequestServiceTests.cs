using System.Net.Http;
using Jellyfin.Plugin.C411Torbox.Data;
using Jellyfin.Plugin.C411Torbox.Models;
using Jellyfin.Plugin.C411Torbox.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.C411Torbox.Tests;

/// <summary>Pré-demandes : création, vérification quotidienne et notifications, avec une vraie base SQLite.</summary>
public sealed class PreRequestServiceTests : IDisposable
{
    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), "c411torbox-pre-" + Guid.NewGuid().ToString("N") + ".db");
    private readonly FakeConfig _config = new();
    private readonly FakeLibrary _library = new();
    private readonly FakeNotifications _notifications = new();
    private readonly FakeSearch _search = new();
    private readonly MediaResultCache _media = new();
    private readonly ManualTime _time = new() { Now = new DateTimeOffset(2026, 12, 13, 6, 0, 0, TimeSpan.Zero) };
    private readonly RequestRepository _repository;
    private readonly PreRequestService _service;

    public PreRequestServiceTests()
    {
        _repository = new RequestRepository(_dbPath);
        _service = new PreRequestService(
            _repository, _search, _library, _media, _notifications, _config, NullLogger<PreRequestService>.Instance, _time, TimeSpan.Zero);
    }

    public void Dispose()
    {
        foreach (var f in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try
            {
                File.Delete(f);
            }
            catch (IOException)
            {
            }
        }
    }

    private static MediaSearchResult Movie(string name = "Dune 3", string tmdb = "1170608") => new()
    {
        Id = "m",
        Kind = MediaKind.Movie,
        Name = name,
        Year = 2026,
        ImageUrl = "https://image.tmdb.org/dune.jpg",
        ProviderIds = new(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = tmdb, ["Imdb"] = "tt31378509", ["Unknown"] = "x" },
    };

    private static MediaSearchResult Series() => new()
    {
        Id = "s",
        Kind = MediaKind.Series,
        Name = "The Bear",
        ProviderIds = new(StringComparer.OrdinalIgnoreCase) { ["Tvdb"] = "403245" },
    };

    [Fact]
    public void Create_StoresMedia_AndReturnsExistingDuplicate()
    {
        var p = _service.Create(Alice, "alice", Movie(), season: 3, episode: 4);

        Assert.Equal(PreRequestStatus.Waiting, p.Status);
        Assert.Equal(RequestScope.Movie, p.Scope);
        Assert.Null(p.Season);
        Assert.Null(p.Episode);
        Assert.Equal("1170608", p.TmdbId);
        Assert.Equal("tt31378509", p.ImdbId);
        Assert.Null(p.LastCheckedAt);

        var again = _service.Create(Alice, "alice", Movie(), null, null);
        Assert.Equal(p.Id, again.Id);
        Assert.Single(_service.GetByUser(Alice));

        // Un autre utilisateur a sa propre pré-demande.
        Assert.NotEqual(p.Id, _service.Create(Bob, "bob", Movie(), null, null).Id);
    }

    [Fact]
    public void Create_SeriesEpisodeAndSeason_AreDistinct()
    {
        var season = _service.Create(Alice, "alice", Series(), 2, null);
        var episode = _service.Create(Alice, "alice", Series(), 2, 3);

        Assert.Equal(RequestScope.Season, season.Scope);
        Assert.Equal(RequestScope.Episode, episode.Scope);
        Assert.NotEqual(season.Id, episode.Id);
        Assert.Equal("The Bear S02E03", PreRequestService.Describe(episode));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(-1, null)]
    [InlineData(1, 0)]
    public void Create_RejectsInvalidSeasonOrEpisode(int? season, int? episode)
    {
        var ex = Assert.Throws<RequestException>(() => _service.Create(Alice, "alice", Series(), season, episode));
        Assert.Equal(400, ex.StatusCode);
    }

    [Fact]
    public void Create_RefusesMediaAlreadyInLibrary()
    {
        _library.MovieInLibrary = true;
        var ex = Assert.Throws<RequestException>(() => _service.Create(Alice, "alice", Movie(), null, null));
        Assert.Equal(409, ex.StatusCode);
    }

    [Fact]
    public void Create_LimitsWaitingPreRequestsPerUser()
    {
        for (int i = 0; i < PreRequestService.MaxWaitingPerUser; i++)
        {
            _service.Create(Alice, "alice", Movie("Film " + i, i.ToString(System.Globalization.CultureInfo.InvariantCulture)), null, null);
        }

        var ex = Assert.Throws<RequestException>(() => _service.Create(Alice, "alice", Movie("Encore un", "999999"), null, null));
        Assert.Equal(429, ex.StatusCode);
    }

    [Fact]
    public async Task Check_NothingFound_StaysWaiting_WithoutNotification()
    {
        var p = _service.Create(Alice, "alice", Movie(), null, null);
        _search.Responder = _ => new TorrentSearchResponse
        {
            // Torrent mort (aucun seeder, pas en cache) : pas encore utilisable.
            Results = [new TorrentResult { Title = "Dune.3.2026.CAM", Seeders = 0 }],
        };

        var done = await _service.CheckAsync(null, CancellationToken.None);

        Assert.Empty(done);
        var saved = _repository.GetPreRequest(p.Id)!;
        Assert.Equal(PreRequestStatus.Waiting, saved.Status);
        Assert.Equal(_time.Now.UtcDateTime, saved.LastCheckedAt);
        Assert.Empty(_notifications.Sent);
    }

    [Fact]
    public async Task Check_TorrentFound_NotifiesEveryUser_WithOneSearch()
    {
        var a = _service.Create(Alice, "alice", Movie(), null, null);
        var b = _service.Create(Bob, "bob", Movie(), null, null);
        _search.Responder = ctx =>
        {
            Assert.Equal("Dune 3", ctx.Name);
            Assert.Equal("1170608", ctx.ProviderIds["Tmdb"]);
            return new TorrentSearchResponse
            {
                Results =
                [
                    new TorrentResult { Title = "Dune.3.2026.MULTi.2160p", Seeders = 0, IsCachedOnTorbox = true },
                    new TorrentResult { Title = "Dune.3.2026.1080p", Seeders = 12 },
                ],
            };
        };

        var done = await _service.CheckAsync(null, CancellationToken.None);

        Assert.Equal(1, _search.Calls);
        Assert.Equal(2, done.Count);
        var saved = _repository.GetPreRequest(a.Id)!;
        Assert.Equal(PreRequestStatus.Found, saved.Status);
        Assert.Equal(2, saved.FoundCount);
        Assert.Equal("Dune.3.2026.MULTi.2160p", saved.FoundTitle);
        Assert.Equal(_time.Now.UtcDateTime, saved.FoundAt);
        Assert.Equal(PreRequestStatus.Found, _repository.GetPreRequest(b.Id)!.Status);
        Assert.Equal(2, _notifications.Sent.Count);
        Assert.Contains(_notifications.Sent, n => n.UserId == Alice && n.Message.Contains("Dune 3 (2026)", StringComparison.Ordinal)
            && n.Message.Contains("2 torrents trouvés, dont 1 déjà en cache Torbox", StringComparison.Ordinal));
        Assert.Contains(_notifications.Sent, n => n.UserId == Bob);

        // Abouties : plus recherchées.
        await _service.CheckAsync(null, CancellationToken.None);
        Assert.Equal(1, _search.Calls);
    }

    [Fact]
    public async Task Check_MediaArrivedInLibrary_ClosesPreRequest()
    {
        var p = _service.Create(Alice, "alice", Movie(), null, null);
        _search.Responder = _ => new TorrentSearchResponse { AlreadyInLibrary = true };

        await _service.CheckAsync(null, CancellationToken.None);

        Assert.Equal(PreRequestStatus.InLibrary, _repository.GetPreRequest(p.Id)!.Status);
        Assert.Contains("est arrivé dans Jellyfin", Assert.Single(_notifications.Sent).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_SearchError_IsRecorded_AndOthersAreStillChecked()
    {
        var failing = _service.Create(Alice, "alice", Movie("Panne", "1"), null, null);
        var ok = _service.Create(Alice, "alice", Movie("Trouvé", "2"), null, null);
        _search.Responder = ctx => ctx.Name == "Panne"
            ? throw new HttpRequestException("C411 injoignable")
            : new TorrentSearchResponse { Results = [new TorrentResult { Title = "Trouvé.1080p", Seeders = 3 }] };

        await _service.CheckAsync(null, CancellationToken.None);

        var saved = _repository.GetPreRequest(failing.Id)!;
        Assert.Equal(PreRequestStatus.Waiting, saved.Status);
        Assert.Equal("C411 injoignable", saved.LastError);
        Assert.Equal(PreRequestStatus.Found, _repository.GetPreRequest(ok.Id)!.Status);

        // L'erreur est effacée à la recherche suivante réussie.
        _search.Responder = _ => new TorrentSearchResponse();
        await _service.CheckAsync(null, CancellationToken.None);
        Assert.Null(_repository.GetPreRequest(failing.Id)!.LastError);
    }

    [Fact]
    public async Task Check_StopsWhenIndexerIsNotConfigured()
    {
        _service.Create(Alice, "alice", Movie("A", "1"), null, null);
        _service.Create(Alice, "alice", Movie("B", "2"), null, null);
        _search.Responder = _ => throw new InvalidOperationException("Source des torrents non configurée.");

        await _service.CheckAsync(null, CancellationToken.None);

        Assert.Equal(1, _search.Calls);
    }

    [Fact]
    public async Task Check_SeriesEpisode_SearchesSameEpisode()
    {
        _service.Create(Alice, "alice", Series(), 2, 3);
        _search.Responder = ctx =>
        {
            Assert.Equal((MediaKind.Series, 2, 3), (ctx.Kind, ctx.Season, ctx.Episode));
            Assert.Equal(RequestScope.Episode, ctx.Scope);
            return new TorrentSearchResponse();
        };

        await _service.CheckAsync(null, CancellationToken.None);

        Assert.Equal(1, _search.Calls);
    }

    [Fact]
    public void Delete_OnlyOwnerOrAdmin()
    {
        var p = _service.Create(Alice, "alice", Movie(), null, null);

        Assert.Equal(404, Assert.Throws<RequestException>(() => _service.Delete(p.Id, Bob, isAdmin: false)).StatusCode);
        _service.Delete(p.Id, Bob, isAdmin: true);
        Assert.Null(_repository.GetPreRequest(p.Id));
    }

    [Fact]
    public void Open_PutsMediaBackInCache_WithTarget()
    {
        var p = _service.Create(Alice, "alice", Series(), 2, 3);

        var target = _service.Open(p.Id, Alice, isAdmin: false);

        Assert.Equal((2, 3), (target.Season!.Value, target.Episode!.Value));
        var cached = _media.Get(target.Media.Id)!;
        Assert.Equal("The Bear", cached.Name);
        Assert.Equal(MediaKind.Series, cached.Kind);
        Assert.Equal("403245", cached.ProviderIds["Tvdb"]);
        Assert.False(cached.IsFreeText);
        Assert.Throws<RequestException>(() => _service.Open(p.Id, Bob, isAdmin: false));
    }

    [Fact]
    public async Task Purge_RemovesOldFinishedPreRequests_KeepsWaiting()
    {
        _config.Current.RequestRetentionDays = 30;
        var waiting = _service.Create(Alice, "alice", Movie("Attente", "1"), null, null);
        var found = _service.Create(Alice, "alice", Movie("Trouvé", "2"), null, null);
        _search.Responder = ctx => ctx.Name == "Trouvé"
            ? new TorrentSearchResponse { Results = [new TorrentResult { Title = "x", Seeders = 1 }] }
            : new TorrentSearchResponse();
        await _service.CheckAsync(null, CancellationToken.None);

        _time.Now = _time.Now.AddDays(29);
        Assert.Equal(0, _service.Purge());
        _time.Now = _time.Now.AddDays(2);
        Assert.Equal(1, _service.Purge());

        Assert.Null(_repository.GetPreRequest(found.Id));
        Assert.NotNull(_repository.GetPreRequest(waiting.Id));
    }

    [Fact]
    public void Repository_MigratesV5Database()
    {
        var path = Path.Combine(Path.GetTempPath(), "c411torbox-v5-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            _ = new RequestRepository(path);
            using (var conn = new SqliteConnection("Data Source=" + path + ";Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DROP TABLE PreRequests; PRAGMA user_version = 5;";
                cmd.ExecuteNonQuery();
            }

            var repo = new RequestRepository(path);
            var p = repo.InsertPreRequest(new PreRequest { UserId = Alice, MediaTitle = "Dune", Status = PreRequestStatus.Waiting });
            Assert.Equal("Dune", repo.GetPreRequest(p.Id)!.MediaTitle);
        }
        finally
        {
            foreach (var f in new[] { path, path + "-wal", path + "-shm" })
            {
                try
                {
                    File.Delete(f);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    private sealed class FakeSearch : ITorrentSearch
    {
        public Func<TorrentSearchRequest, TorrentSearchResponse> Responder { get; set; } = _ => new TorrentSearchResponse();

        public int Calls { get; private set; }

        public Task<TorrentSearchResponse> SearchAsync(TorrentSearchRequest request, CancellationToken ct)
        {
            Calls++;
            var response = Responder(request);
            response.Results = TorrentSearchService.Sort(response.Results);
            return Task.FromResult(response);
        }
    }
}
