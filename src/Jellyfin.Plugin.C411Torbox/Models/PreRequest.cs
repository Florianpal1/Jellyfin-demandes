using System;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.C411Torbox.Models;

[JsonConverter(typeof(JsonStringEnumConverter<PreRequestStatus>))]
public enum PreRequestStatus
{
    /// <summary>Aucun torrent pour l'instant : recherche refaite chaque jour.</summary>
    Waiting,

    /// <summary>Au moins un torrent a été trouvé : l'utilisateur a été prévenu et peut faire sa demande.</summary>
    Found,

    /// <summary>Le média est arrivé dans la bibliothèque avant qu'un torrent soit trouvé.</summary>
    InLibrary,
}

/// <summary>
/// Pré-demande : un média (film, saison, épisode ou livre) pour lequel aucun torrent n'existe encore.
/// La recherche est refaite chaque jour et l'utilisateur est prévenu dès qu'un torrent apparaît.
/// </summary>
public class PreRequest
{
    public long Id { get; set; }

    public Guid UserId { get; set; }

    public string UserName { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }

    public MediaKind MediaKind { get; set; }

    public RequestScope Scope { get; set; }

    public string MediaTitle { get; set; } = string.Empty;

    public int? Year { get; set; }

    public string? TmdbId { get; set; }

    public string? ImdbId { get; set; }

    public string? TvdbId { get; set; }

    /// <summary>Identifiants des livres, au format « Nom=valeur;Nom=valeur ».</summary>
    public string? BookIds { get; set; }

    public string? PosterUrl { get; set; }

    public int? Season { get; set; }

    public int? Episode { get; set; }

    public PreRequestStatus Status { get; set; }

    /// <summary>Dernière recherche faite (null : pas encore vérifiée).</summary>
    public DateTime? LastCheckedAt { get; set; }

    /// <summary>Date à laquelle un torrent a été trouvé (ou le média est arrivé dans la bibliothèque).</summary>
    public DateTime? FoundAt { get; set; }

    /// <summary>Nombre de torrents trouvés.</summary>
    public int FoundCount { get; set; }

    /// <summary>Meilleur torrent trouvé (en cache Torbox d'abord, puis le plus seedé).</summary>
    public string? FoundTitle { get; set; }

    /// <summary>Dernière erreur de recherche (indexeur ou Torbox injoignable), effacée à la recherche suivante réussie.</summary>
    public string? LastError { get; set; }
}

/// <summary>Pré-demande envoyée par le navigateur : la fiche n'est référencée que par son identifiant.</summary>
public class CreatePreRequestBody
{
    public string MediaId { get; set; } = string.Empty;

    public int? Season { get; set; }

    public int? Episode { get; set; }
}

/// <summary>Fiche à rouvrir pour voir les torrents d'une pré-demande (et saison / épisode visés).</summary>
public class PreRequestTarget
{
    public MediaSearchResult Media { get; set; } = new();

    public int? Season { get; set; }

    public int? Episode { get; set; }
}
