using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.C411Torbox.Data;
using Jellyfin.Plugin.C411Torbox.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.C411Torbox.Services;

/// <summary>
/// Pré-demandes : un utilisateur suit un média pour lequel aucun torrent n'existe encore.
/// La recherche est refaite chaque jour (tâche planifiée) et l'utilisateur est prévenu dès qu'un torrent apparaît ;
/// il fait alors sa demande normalement (choix du torrent, validation).
/// </summary>
public class PreRequestService
{
    /// <summary>Pré-demandes en attente par utilisateur (chacune coûte une recherche C411 par jour).</summary>
    public const int MaxWaitingPerUser = 50;

    /// <summary>Pause entre deux recherches de la vérification quotidienne, pour ménager C411.</summary>
    public static readonly TimeSpan DefaultPause = TimeSpan.FromSeconds(2);

    private readonly RequestRepository _repository;
    private readonly ITorrentSearch _search;
    private readonly ILibraryLookup _library;
    private readonly MediaResultCache _media;
    private readonly INotificationService _notifications;
    private readonly IConfigProvider _config;
    private readonly ILogger<PreRequestService> _logger;
    private readonly TimeProvider _time;
    private readonly TimeSpan _pause;

    /// <summary>Une seule vérification à la fois (tâche planifiée lancée à la main pendant l'exécution quotidienne).</summary>
    private readonly SemaphoreSlim _checkLock = new(1, 1);

    /// <summary>Création : le contrôle des doublons et de la limite se fait sous verrou.</summary>
    private readonly object _createLock = new();

    public PreRequestService(
        RequestRepository repository,
        ITorrentSearch search,
        ILibraryLookup library,
        MediaResultCache media,
        INotificationService notifications,
        IConfigProvider config,
        ILogger<PreRequestService> logger)
        : this(repository, search, library, media, notifications, config, logger, TimeProvider.System, DefaultPause)
    {
    }

    internal PreRequestService(
        RequestRepository repository,
        ITorrentSearch search,
        ILibraryLookup library,
        MediaResultCache media,
        INotificationService notifications,
        IConfigProvider config,
        ILogger<PreRequestService> logger,
        TimeProvider time,
        TimeSpan pause)
    {
        _repository = repository;
        _search = search;
        _library = library;
        _media = media;
        _notifications = notifications;
        _config = config;
        _logger = logger;
        _time = time;
        _pause = pause;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public static string Describe(PreRequest p) => p.Scope switch
    {
        RequestScope.Movie or RequestScope.Book => p.Year.HasValue ? string.Create(CultureInfo.InvariantCulture, $"{p.MediaTitle} ({p.Year})") : p.MediaTitle,
        RequestScope.Episode => string.Create(CultureInfo.InvariantCulture, $"{p.MediaTitle} S{p.Season:00}E{p.Episode:00}"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{p.MediaTitle} saison {p.Season}"),
    };

    /// <summary>
    /// Crée une pré-demande pour une fiche du cache serveur (saison / épisode seuls fournis par le navigateur).
    /// Une pré-demande identique encore en attente est renvoyée telle quelle.
    /// </summary>
    public PreRequest Create(Guid userId, string userName, MediaSearchResult media, int? season, int? episode)
    {
        var ctx = TorrentSearchRequest.From(media, season, episode);
        if (ctx.Kind == MediaKind.Series)
        {
            if (ctx.Season is null or < 0 or > 200 || ctx.Episode is < 1 or > 2000)
            {
                throw new RequestException("Numéro de saison ou d'épisode invalide.");
            }
        }
        else
        {
            ctx.Season = null;
            ctx.Episode = null;
        }

        var ids = LibraryLookup.FilterIds(ctx.ProviderIds);
        var bookIds = LibraryLookup.FilterBookIds(ctx.ProviderIds);
        bool inLibrary = ctx.Scope switch
        {
            RequestScope.Movie => _library.IsMovieInLibrary(ids),
            RequestScope.Episode => _library.CountEpisodes(ids, ctx.Season!.Value, ctx.Episode) > 0,
            RequestScope.Book => _library.IsBookInLibrary(bookIds),
            _ => false,
        };
        if (inLibrary)
        {
            throw new RequestException("Ce média est déjà dans la bibliothèque.", 409);
        }

        var candidate = new PreRequest
        {
            UserId = userId,
            UserName = userName,
            CreatedAt = Now,
            MediaKind = ctx.Kind,
            Scope = ctx.Scope,
            MediaTitle = ctx.Name,
            Year = ctx.Year,
            TmdbId = ids.GetValueOrDefault("Tmdb"),
            ImdbId = ids.GetValueOrDefault("Imdb"),
            TvdbId = ids.GetValueOrDefault("Tvdb"),
            BookIds = RequestService.FormatBookIds(bookIds),
            PosterUrl = ctx.ImageUrl,
            Season = ctx.Season,
            Episode = ctx.Episode,
            Status = PreRequestStatus.Waiting,
        };

        lock (_createLock)
        {
            var waiting = _repository.GetPreRequestsByUser(userId).Where(p => p.Status == PreRequestStatus.Waiting).ToList();
            var key = KeyOf(candidate);
            if (waiting.FirstOrDefault(p => KeyOf(p) == key) is { } existing)
            {
                return existing;
            }

            if (waiting.Count >= MaxWaitingPerUser)
            {
                throw new RequestException(
                    string.Create(CultureInfo.InvariantCulture, $"Vous avez déjà {MaxWaitingPerUser} pré-demandes en attente : supprimez-en avant d'en ajouter."),
                    429);
            }

            return _repository.InsertPreRequest(candidate);
        }
    }

    /// <summary>Pré-demandes de l'utilisateur, les plus récentes d'abord.</summary>
    public IReadOnlyList<PreRequest> GetByUser(Guid userId) => _repository.GetPreRequestsByUser(userId);

    /// <summary>Supprime une pré-demande (la sienne, ou n'importe laquelle pour un administrateur).</summary>
    public void Delete(long id, Guid userId, bool isAdmin)
    {
        var p = GetOwned(id, userId, isAdmin);
        _repository.DeletePreRequest(p.Id);
    }

    /// <summary>
    /// Fiche à rouvrir dans la recherche pour voir les torrents d'une pré-demande : remise dans le cache serveur
    /// (identifiant opaque neuf), avec la saison et l'épisode visés.
    /// </summary>
    public PreRequestTarget Open(long id, Guid userId, bool isAdmin)
    {
        var p = GetOwned(id, userId, isAdmin);
        var ids = RequestService.ProviderIdsOf(p.TmdbId, p.ImdbId, p.TvdbId, p.BookIds);
        var media = new MediaSearchResult
        {
            Kind = p.MediaKind,
            Name = p.MediaTitle,
            Year = p.Year,
            ImageUrl = p.PosterUrl,
            ProviderIds = ids,
            IsFreeText = ids.Count == 0,
        };
        media.Id = _media.Add(media);
        return new PreRequestTarget { Media = media, Season = p.Season, Episode = p.Episode };
    }

    /// <summary>
    /// Vérification quotidienne : relance la recherche de chaque pré-demande en attente (une seule recherche pour
    /// plusieurs utilisateurs qui suivent le même média) et prévient les utilisateurs dont le torrent est apparu.
    /// Renvoie les pré-demandes abouties (torrent trouvé ou média arrivé dans la bibliothèque).
    /// </summary>
    public async Task<IReadOnlyList<PreRequest>> CheckAsync(IProgress<double>? progress, CancellationToken ct)
    {
        if (!await _checkLock.WaitAsync(0, ct).ConfigureAwait(false))
        {
            _logger.LogInformation("Vérification des pré-demandes déjà en cours");
            return Array.Empty<PreRequest>();
        }

        try
        {
            var groups = _repository.GetPreRequests(PreRequestStatus.Waiting).GroupBy(KeyOf).Select(g => g.ToList()).ToList();
            var done = new List<PreRequest>();
            for (int i = 0; i < groups.Count; i++)
            {
                if (i > 0 && _pause > TimeSpan.Zero)
                {
                    await Task.Delay(_pause, _time, ct).ConfigureAwait(false);
                }

                if (!await CheckGroupAsync(groups[i], done, ct).ConfigureAwait(false))
                {
                    break;
                }

                progress?.Report(100d * (i + 1) / groups.Count);
            }

            return done;
        }
        finally
        {
            _checkLock.Release();
        }
    }

    /// <summary>Supprime les pré-demandes abouties depuis plus longtemps que la durée de conservation des demandes.</summary>
    public int Purge()
    {
        var days = _config.Current.RequestRetentionDays;
        if (days <= 0)
        {
            return 0;
        }

        var count = _repository.PurgePreRequests(Now.AddDays(-days));
        if (count > 0)
        {
            _logger.LogInformation("Ménage : {Count} pré-demande(s) aboutie(s) supprimée(s)", count);
        }

        return count;
    }

    /// <summary>Même média visé (type, identifiants, titre, saison, épisode).</summary>
    internal static string KeyOf(PreRequest p) => string.Join(
        "|",
        p.MediaKind,
        p.Scope,
        p.TmdbId,
        p.ImdbId,
        p.TvdbId,
        p.BookIds,
        p.MediaTitle.Trim().ToUpperInvariant(),
        p.Year?.ToString(CultureInfo.InvariantCulture),
        p.Season?.ToString(CultureInfo.InvariantCulture),
        p.Episode?.ToString(CultureInfo.InvariantCulture));

    /// <summary>Un torrent utilisable : en cache Torbox, ou avec au moins un seeder.</summary>
    internal static bool IsUsable(TorrentResult r) => r.IsCachedOnTorbox || r.Seeders > 0;

    private PreRequest GetOwned(long id, Guid userId, bool isAdmin)
        => _repository.GetPreRequest(id) is { } p && (isAdmin || p.UserId == userId)
            ? p
            : throw new RequestException("Pré-demande introuvable.", 404);

    /// <summary>Recherche pour un groupe de pré-demandes identiques. Renvoie false s'il faut arrêter (source non configurée).</summary>
    private async Task<bool> CheckGroupAsync(List<PreRequest> group, List<PreRequest> done, CancellationToken ct)
    {
        var first = group[0];
        var ctx = new TorrentSearchRequest
        {
            Kind = first.MediaKind,
            Name = first.MediaTitle,
            Year = first.Year,
            ImageUrl = first.PosterUrl,
            ProviderIds = RequestService.ProviderIdsOf(first.TmdbId, first.ImdbId, first.TvdbId, first.BookIds),
            Season = first.Season,
            Episode = first.Episode,
        };

        TorrentSearchResponse response;
        try
        {
            response = await _search.SearchAsync(ctx, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            // Source des torrents non configurée : inutile d'essayer les suivantes.
            _logger.LogWarning(ex, "Vérification des pré-demandes impossible");
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TorboxException or ArgumentException
            || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Recherche de la pré-demande « {Media} » en échec", Describe(first));
            var error = ex is TaskCanceledException ? "C411 ou Torbox n'a pas répondu à temps." : ex.Message;
            foreach (var p in group)
            {
                p.LastCheckedAt = Now;
                p.LastError = error;
                _repository.UpdatePreRequest(p);
            }

            return true;
        }

        var usable = response.Results.Where(IsUsable).ToList();
        var now = Now;
        foreach (var p in group)
        {
            // Supprimée pendant la recherche : ni mise à jour, ni notification.
            if (_repository.GetPreRequest(p.Id) is not { Status: PreRequestStatus.Waiting })
            {
                continue;
            }

            p.LastCheckedAt = now;
            p.LastError = null;
            string? message = null;
            if (response.AlreadyInLibrary)
            {
                p.Status = PreRequestStatus.InLibrary;
                p.FoundAt = now;
                message = $"« {Describe(p)} » est arrivé dans Jellyfin : votre pré-demande est close.";
            }
            else if (usable.Count > 0)
            {
                p.Status = PreRequestStatus.Found;
                p.FoundAt = now;
                p.FoundCount = usable.Count;
                p.FoundTitle = usable[0].Title;
                var cached = usable.Count(r => r.IsCachedOnTorbox);
                var count = usable.Count == 1 ? "1 torrent trouvé" : string.Create(CultureInfo.InvariantCulture, $"{usable.Count} torrents trouvés");
                var cachedText = cached > 0 ? string.Create(CultureInfo.InvariantCulture, $", dont {cached} déjà en cache Torbox") : string.Empty;
                message = $"Torrent disponible pour « {Describe(p)} » ({count}{cachedText}) : faites votre demande depuis l'onglet « Mes demandes ».";
            }

            _repository.UpdatePreRequest(p);
            if (message is not null)
            {
                done.Add(p);
                try
                {
                    await _notifications.NotifyUserAsync(p.UserId, message, null, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Notification de la pré-demande {Id} impossible", p.Id);
                }
            }
        }

        return true;
    }
}
