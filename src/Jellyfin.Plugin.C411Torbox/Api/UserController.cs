using System;
using System.ComponentModel.DataAnnotations;
using System.Net.Http;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.C411Torbox.Data;
using Jellyfin.Plugin.C411Torbox.Models;
using Jellyfin.Plugin.C411Torbox.Services;
using Jellyfin.Plugin.C411Torbox.Services.Import;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.C411Torbox.Api;

/// <summary>Endpoints accessibles à tout utilisateur Jellyfin connecté.</summary>
[ApiController]
[Authorize]
[Route("C411Torbox")]
public class UserController : C411TorboxControllerBase
{
    private readonly MetadataSearchService _metadata;
    private readonly TorrentSearchService _search;
    private readonly RequestService _requests;
    private readonly RequestRepository _repository;
    private readonly SearchRateLimiter _rateLimiter;
    private readonly IEpisodeTitleProvider _episodes;
    private readonly ILibraryLookup _library;
    private readonly CachedCatalogService _catalog;
    private readonly PreRequestService _preRequests;
    private readonly ILogger<UserController> _logger;

    public UserController(
        MetadataSearchService metadata,
        TorrentSearchService search,
        RequestService requests,
        RequestRepository repository,
        SearchRateLimiter rateLimiter,
        IEpisodeTitleProvider episodes,
        ILibraryLookup library,
        CachedCatalogService catalog,
        PreRequestService preRequests,
        ILogger<UserController> logger)
    {
        _metadata = metadata;
        _search = search;
        _requests = requests;
        _repository = repository;
        _rateLimiter = rateLimiter;
        _episodes = episodes;
        _library = library;
        _catalog = catalog;
        _preRequests = preRequests;
        _logger = logger;
    }

    /// <summary>
    /// Dernières sorties C411 déjà en cache Torbox, regroupées par film ou série (page « En cache »).
    /// Catalogue commun gardé 30 min ; <paramref name="refresh"/> compte comme une recherche.
    /// </summary>
    [HttpGet("Catalog")]
    public async Task<ActionResult> Catalog([FromQuery] MediaKind kind = MediaKind.Movie, [FromQuery] bool refresh = false, CancellationToken ct = default)
    {
        if (kind is not (MediaKind.Movie or MediaKind.Series))
        {
            return ErrorResult(StatusCodes.Status400BadRequest, "Seuls les films et les séries ont une page « En cache ».");
        }

        if (refresh && !_rateLimiter.TryAcquire(CurrentUserId))
        {
            return ErrorResult(StatusCodes.Status429TooManyRequests, "Trop de recherches : patientez une minute.");
        }

        try
        {
            return JsonOk(await _catalog.GetAsync(kind, refresh, ct).ConfigureAwait(false));
        }
        catch (InvalidOperationException ex)
        {
            return ErrorResult(StatusCodes.Status503ServiceUnavailable, ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or TorboxException)
        {
            _logger.LogWarning(ex, "Page « En cache » en échec");
            return ErrorResult(StatusCodes.Status502BadGateway, ex.Message);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return ErrorResult(StatusCodes.Status504GatewayTimeout, "C411 ou Torbox n'a pas répondu à temps.");
        }
    }

    [HttpGet("Me")]
    public ActionResult Me()
        => JsonOk(new CurrentUserInfo { UserId = CurrentUserId, Name = CurrentUserName, IsAdmin = IsAdmin });

    /// <summary>Recherche de fiches films / séries / livres.</summary>
    [HttpGet("Media/Search")]
    public async Task<ActionResult> SearchMedia([FromQuery, Required] string query, [FromQuery] MediaKind kind, [FromQuery] int? year, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 200)
        {
            return ErrorResult(StatusCodes.Status400BadRequest, "Recherche invalide.");
        }

        if (year is < 1800 or > 2200)
        {
            return ErrorResult(StatusCodes.Status400BadRequest, "Année invalide.");
        }

        return JsonOk(await _metadata.SearchAsync(query.Trim(), kind, year, ct).ConfigureAwait(false));
    }

    /// <summary>Épisodes d'une saison d'une série (fiche du cache serveur), avec ceux déjà présents dans la bibliothèque.</summary>
    [HttpGet("Media/Episodes")]
    public async Task<ActionResult> SeasonEpisodes([FromQuery, Required] string mediaId, [FromQuery] int season, CancellationToken ct)
    {
        var media = _metadata.Get(mediaId ?? string.Empty);
        if (media is null)
        {
            return ErrorResult(StatusCodes.Status410Gone, "Cette fiche a expiré : relancez la recherche du titre.");
        }

        if (media.Kind != MediaKind.Series || season is < 0 or > 200)
        {
            return ErrorResult(StatusCodes.Status400BadRequest, "Saison invalide.");
        }

        var ids = LibraryLookup.FilterIds(media.ProviderIds);
        var episodes = await _episodes.GetSeasonEpisodesAsync(ids, season, ct).ConfigureAwait(false);
        var present = _library.GetEpisodeNumbers(ids, season);
        return JsonOk(episodes.Select(e => new EpisodeListItem { Episode = e.Episode, Title = e.Title, InLibrary = present.Contains(e.Episode) }));
    }

    /// <summary>Recherche des torrents C411 pour un média (film, saison, épisode ou livre).</summary>
    [HttpPost("Torrents/Search")]
    public async Task<ActionResult> SearchTorrents([FromBody] TorrentSearchBody body, CancellationToken ct)
    {
        // Fiche relue côté serveur : titre, identifiants et type ne sont jamais fournis par le navigateur.
        var media = _metadata.Get(body.MediaId ?? string.Empty);
        if (media is null)
        {
            return ErrorResult(StatusCodes.Status410Gone, "Cette fiche a expiré : relancez la recherche du titre.");
        }

        if (!_rateLimiter.TryAcquire(CurrentUserId))
        {
            return ErrorResult(StatusCodes.Status429TooManyRequests, "Trop de recherches : patientez une minute.");
        }

        try
        {
            return JsonOk(await _search.SearchAsync(TorrentSearchRequest.From(media, body.Season, body.Episode), ct).ConfigureAwait(false));
        }
        catch (ArgumentException ex)
        {
            return ErrorResult(StatusCodes.Status400BadRequest, ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return ErrorResult(StatusCodes.Status503ServiceUnavailable, ex.Message);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Recherche de torrents en échec");
            return ErrorResult(StatusCodes.Status502BadGateway, ex.Message);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return ErrorResult(StatusCodes.Status504GatewayTimeout, "Prowlarr ou Torbox n'a pas répondu à temps.");
        }
    }

    [HttpPost("Requests")]
    public async Task<ActionResult> CreateRequest([FromBody] CreateRequestBody body, CancellationToken ct)
    {
        if (!IsRealUser)
        {
            return ErrorResult(StatusCodes.Status403Forbidden, "Une demande doit être faite par un utilisateur connecté.");
        }

        try
        {
            var request = await _requests.CreateAsync(CurrentUserId, CurrentUserName, body.ResultId, ct).ConfigureAwait(false);
            return JsonOk(request);
        }
        catch (RequestException ex)
        {
            return ErrorResult(ex.StatusCode, ex.Message);
        }
        catch (Exception ex) when (ex is TorboxException or HttpRequestException)
        {
            _logger.LogWarning(ex, "Création de demande en échec");
            return ErrorResult(StatusCodes.Status502BadGateway, ex.Message);
        }
    }

    /// <summary>Annule une de mes demandes tant qu'elle n'est pas partie sur Torbox (en attente ou en échec).</summary>
    [HttpPost("Requests/{id}/Cancel")]
    public async Task<ActionResult> CancelMyRequest([FromRoute] long id, CancellationToken ct)
    {
        if (!IsRealUser)
        {
            return ErrorResult(StatusCodes.Status403Forbidden, "Une demande doit être annulée par un utilisateur connecté.");
        }

        try
        {
            return JsonOk(await _requests.CancelAsync(id, CurrentUserId, CurrentUserName, deleteFromTorbox: false, ct).ConfigureAwait(false));
        }
        catch (RequestException ex)
        {
            return ErrorResult(ex.StatusCode, ex.Message);
        }
    }

    /// <summary>
    /// Autres torrents du même média qu'une demande en attente (la mienne, ou toute demande pour un admin),
    /// sans le torrent actuel : pour en changer avant la validation.
    /// </summary>
    [HttpPost("Requests/{id}/Alternatives")]
    public async Task<ActionResult> Alternatives([FromRoute] long id, CancellationToken ct)
    {
        MediaRequest request;
        try
        {
            request = _requests.GetChangeableRequest(id, CurrentUserId, IsAdmin);
        }
        catch (RequestException ex)
        {
            return ErrorResult(ex.StatusCode, ex.Message);
        }

        if (!_rateLimiter.TryAcquire(CurrentUserId))
        {
            return ErrorResult(StatusCodes.Status429TooManyRequests, "Trop de recherches : patientez une minute.");
        }

        try
        {
            var response = await _search.SearchAsync(RequestService.SearchContextOf(request), ct).ConfigureAwait(false);
            response.Results = response.Results
                .Where(r => r.InfoHash is null || !string.Equals(r.InfoHash, request.InfoHash, StringComparison.OrdinalIgnoreCase))
                .ToList();
            return JsonOk(response);
        }
        catch (ArgumentException ex)
        {
            return ErrorResult(StatusCodes.Status400BadRequest, ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return ErrorResult(StatusCodes.Status503ServiceUnavailable, ex.Message);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Recherche de torrents de remplacement en échec");
            return ErrorResult(StatusCodes.Status502BadGateway, ex.Message);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return ErrorResult(StatusCodes.Status504GatewayTimeout, "Prowlarr ou Torbox n'a pas répondu à temps.");
        }
    }

    /// <summary>Remplace le torrent d'une demande en attente par un résultat de <see cref="Alternatives"/>.</summary>
    [HttpPost("Requests/{id}/Torrent")]
    public async Task<ActionResult> ChangeTorrent([FromRoute] long id, [FromBody] CreateRequestBody body, CancellationToken ct)
    {
        if (!IsRealUser)
        {
            return ErrorResult(StatusCodes.Status403Forbidden, "Une demande doit être modifiée par un utilisateur connecté.");
        }

        try
        {
            return JsonOk(await _requests.ChangeTorrentAsync(id, CurrentUserId, CurrentUserName, IsAdmin, body.ResultId, ct).ConfigureAwait(false));
        }
        catch (RequestException ex)
        {
            return ErrorResult(ex.StatusCode, ex.Message);
        }
    }

    [HttpGet("Requests/Mine")]
    public ActionResult MyRequests() => JsonOk(_repository.GetByUser(CurrentUserId));

    /// <summary>Met à jour les statuts (Torbox, bibliothèque) sans attendre la tâche planifiée, puis renvoie mes demandes.</summary>
    [HttpPost("Requests/Mine/Refresh")]
    public async Task<ActionResult> RefreshMyRequests(CancellationToken ct)
    {
        await _requests.RefreshNowAsync(ct).ConfigureAwait(false);
        return JsonOk(_repository.GetByUser(CurrentUserId));
    }

    /// <summary>
    /// Pré-demande : être prévenu quand un torrent apparaîtra pour ce média (recherche refaite chaque jour à 6 h).
    /// La fiche est relue côté serveur ; seules la saison et l'épisode viennent du navigateur.
    /// </summary>
    [HttpPost("PreRequests")]
    public ActionResult CreatePreRequest([FromBody] CreatePreRequestBody body)
    {
        if (!IsRealUser)
        {
            return ErrorResult(StatusCodes.Status403Forbidden, "Une pré-demande doit être faite par un utilisateur connecté.");
        }

        var media = _metadata.Get(body.MediaId ?? string.Empty);
        if (media is null)
        {
            return ErrorResult(StatusCodes.Status410Gone, "Cette fiche a expiré : relancez la recherche du titre.");
        }

        try
        {
            return JsonOk(_preRequests.Create(CurrentUserId, CurrentUserName, media, body.Season, body.Episode));
        }
        catch (RequestException ex)
        {
            return ErrorResult(ex.StatusCode, ex.Message);
        }
    }

    [HttpGet("PreRequests/Mine")]
    public ActionResult MyPreRequests() => JsonOk(_preRequests.GetByUser(CurrentUserId));

    [HttpDelete("PreRequests/{id}")]
    public ActionResult DeletePreRequest([FromRoute] long id)
    {
        try
        {
            _preRequests.Delete(id, CurrentUserId, IsAdmin);
            return NoContent();
        }
        catch (RequestException ex)
        {
            return ErrorResult(ex.StatusCode, ex.Message);
        }
    }

    /// <summary>Fiche d'une pré-demande remise dans le cache serveur, pour chercher ses torrents et faire la demande.</summary>
    [HttpPost("PreRequests/{id}/Open")]
    public ActionResult OpenPreRequest([FromRoute] long id)
    {
        try
        {
            return JsonOk(_preRequests.Open(id, CurrentUserId, IsAdmin));
        }
        catch (RequestException ex)
        {
            return ErrorResult(ex.StatusCode, ex.Message);
        }
    }

    [HttpGet("Notifications")]
    public ActionResult Notifications() => JsonOk(_repository.GetNotifications(CurrentUserId, IsAdmin));

    [HttpPost("Notifications/Read")]
    public ActionResult MarkNotificationsRead()
    {
        _repository.MarkNotificationsRead(CurrentUserId, IsAdmin);
        return NoContent();
    }
}
