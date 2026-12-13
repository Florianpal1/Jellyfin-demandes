using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Jellyfin.Plugin.C411Torbox.Models;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.C411Torbox.Data;

/// <summary>Stockage SQLite des demandes et des notifications.</summary>
public class RequestRepository
{
    private const int SchemaVersion = 6;

    private static readonly RequestStatus[] ActiveStatuses =
    [
        RequestStatus.Pending,
        RequestStatus.Approved,
        RequestStatus.AutoApproved,
        RequestStatus.SentToTorbox,
        RequestStatus.DownloadingOnTorbox,
        RequestStatus.CompletedOnTorbox,
        RequestStatus.Importing,
        RequestStatus.Imported,
        RequestStatus.ImportFailed,
    ];

    private readonly string _connectionString;
    private readonly object _writeLock = new();

    public RequestRepository(string databasePath)
    {
        var dir = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
        }.ToString();
        Migrate();
    }

    public MediaRequest Insert(MediaRequest r)
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Requests (UserId, UserName, CreatedAt, UpdatedAt, MediaKind, Scope, MediaTitle, Year, TmdbId, ImdbId, TvdbId, BookIds,
                    PosterUrl, Season, Episode, TorrentTitle, SizeBytes, Seeders, Leechers, InfoHash, ProwlarrGuid, MagnetUrl, DownloadUrl,
                    WasCachedOnTorbox, AutoApprovalReason, Status, ReviewedBy, ReviewedAt, RejectReason, TorboxTorrentId, TorboxProgress, LastError, EpisodesInLibraryAtRequest,
                    ReplaceItemId, ReplacedFiles)
                VALUES ($UserId, $UserName, $CreatedAt, $UpdatedAt, $MediaKind, $Scope, $MediaTitle, $Year, $TmdbId, $ImdbId, $TvdbId, $BookIds,
                    $PosterUrl, $Season, $Episode, $TorrentTitle, $SizeBytes, $Seeders, $Leechers, $InfoHash, $ProwlarrGuid, $MagnetUrl, $DownloadUrl,
                    $WasCachedOnTorbox, $AutoApprovalReason, $Status, $ReviewedBy, $ReviewedAt, $RejectReason, $TorboxTorrentId, $TorboxProgress, $LastError, $EpisodesInLibraryAtRequest,
                    $ReplaceItemId, $ReplacedFiles);
                SELECT last_insert_rowid();
                """;
            r.CreatedAt = r.CreatedAt == default ? DateTime.UtcNow : r.CreatedAt;
            r.UpdatedAt = r.CreatedAt;
            BindRequest(cmd, r);
            r.Id = (long)cmd.ExecuteScalar()!;
            return r;
        }
    }

    public void Update(MediaRequest r)
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE Requests SET UpdatedAt=$UpdatedAt, TorrentTitle=$TorrentTitle, SizeBytes=$SizeBytes, Seeders=$Seeders, Leechers=$Leechers,
                    ProwlarrGuid=$ProwlarrGuid, WasCachedOnTorbox=$WasCachedOnTorbox, InfoHash=$InfoHash, MagnetUrl=$MagnetUrl, DownloadUrl=$DownloadUrl,
                    AutoApprovalReason=$AutoApprovalReason, Status=$Status, ReviewedBy=$ReviewedBy, ReviewedAt=$ReviewedAt, RejectReason=$RejectReason,
                    TorboxTorrentId=$TorboxTorrentId, TorboxProgress=$TorboxProgress, LastError=$LastError,
                    ImportProgress=$ImportProgress, ImportedPath=$ImportedPath, MissingOnTorboxSince=$MissingOnTorboxSince,
                    ImportAttempts=$ImportAttempts, RetryImportAfter=$RetryImportAfter, StaleNotifiedAt=$StaleNotifiedAt
                WHERE Id=$Id;
                """;
            r.UpdatedAt = DateTime.UtcNow;
            BindRequest(cmd, r);
            cmd.Parameters.AddWithValue("$Id", r.Id);
            cmd.ExecuteNonQuery();
        }
    }

    public MediaRequest? Get(long id)
        => QueryRequests("WHERE Id = $p0", id).FirstOrDefault();

    public IReadOnlyList<MediaRequest> GetByUser(Guid userId, int limit = 200)
        => QueryRequests("WHERE UserId = $p0 ORDER BY CreatedAt DESC LIMIT $p1", userId.ToString("N"), limit);

    public IReadOnlyList<MediaRequest> GetAll(RequestStatus? status, int limit = 500)
        => status is null
            ? QueryRequests("ORDER BY CreatedAt DESC LIMIT $p0", limit)
            : QueryRequests("WHERE Status = $p0 ORDER BY CreatedAt DESC LIMIT $p1", status.Value.ToString(), limit);

    /// <summary>Demandes en cours (ni refusées, ni annulées, ni échouées, ni disponibles).</summary>
    public IReadOnlyList<MediaRequest> GetActive()
        => QueryRequests("WHERE Status IN (" + string.Join(",", ActiveStatuses.Select(s => "'" + s + "'")) + ") ORDER BY CreatedAt");

    public IReadOnlyList<MediaRequest> GetActiveByHash(string infoHash)
        => GetActive().Where(r => string.Equals(r.InfoHash, infoHash, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>
    /// Ménage : supprime les demandes terminées (disponibles, refusées, annulées) et les notifications lues
    /// plus anciennes que les dates données. Les demandes en cours ou en échec sont toujours gardées.
    /// </summary>
    public (int Requests, int Notifications) Purge(DateTime requestsBefore, DateTime notificationsBefore)
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM Requests WHERE Status IN ('Available', 'Rejected', 'Cancelled') AND UpdatedAt < $r;";
            cmd.Parameters.AddWithValue("$r", ToDb(requestsBefore));
            int requests = cmd.ExecuteNonQuery();

            cmd.Parameters.Clear();
            cmd.CommandText = "DELETE FROM Notifications WHERE ReadAt IS NOT NULL AND CreatedAt < $n;";
            cmd.Parameters.AddWithValue("$n", ToDb(notificationsBefore));
            int notifications = cmd.ExecuteNonQuery();
            return (requests, notifications);
        }
    }

    public Notification AddNotification(Notification n)
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Notifications (UserId, RequestId, Message, CreatedAt) VALUES ($UserId, $RequestId, $Message, $CreatedAt);
                SELECT last_insert_rowid();
                """;
            n.CreatedAt = n.CreatedAt == default ? DateTime.UtcNow : n.CreatedAt;
            cmd.Parameters.AddWithValue("$UserId", (object?)n.UserId?.ToString("N") ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$RequestId", (object?)n.RequestId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$Message", n.Message);
            cmd.Parameters.AddWithValue("$CreatedAt", ToDb(n.CreatedAt));
            n.Id = (long)cmd.ExecuteScalar()!;
            return n;
        }
    }

    /// <summary>Notifications de l'utilisateur, plus celles destinées aux admins s'il l'est.</summary>
    public IReadOnlyList<Notification> GetNotifications(Guid userId, bool isAdmin, int limit = 100)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, UserId, RequestId, Message, CreatedAt, ReadAt FROM Notifications WHERE UserId = $u"
            + (isAdmin ? " OR UserId IS NULL" : string.Empty)
            + " ORDER BY CreatedAt DESC, Id DESC LIMIT $l";
        cmd.Parameters.AddWithValue("$u", userId.ToString("N"));
        cmd.Parameters.AddWithValue("$l", limit);
        using var reader = cmd.ExecuteReader();
        var list = new List<Notification>();
        while (reader.Read())
        {
            list.Add(new Notification
            {
                Id = reader.GetInt64(0),
                UserId = reader.IsDBNull(1) ? null : Guid.Parse(reader.GetString(1)),
                RequestId = reader.IsDBNull(2) ? null : reader.GetInt64(2),
                Message = reader.GetString(3),
                CreatedAt = FromDb(reader.GetString(4)),
                ReadAt = reader.IsDBNull(5) ? null : FromDb(reader.GetString(5)),
            });
        }

        return list;
    }

    /// <summary>
    /// Marque comme lues les notifications visibles par l'utilisateur.
    /// Les notifications « admins » (UserId nul) sont partagées : un admin qui les lit les marque pour tous.
    /// </summary>
    public void MarkNotificationsRead(Guid userId, bool isAdmin)
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE Notifications SET ReadAt = $now WHERE ReadAt IS NULL AND (UserId = $u"
                + (isAdmin ? " OR UserId IS NULL" : string.Empty) + ")";
            cmd.Parameters.AddWithValue("$now", ToDb(DateTime.UtcNow));
            cmd.Parameters.AddWithValue("$u", userId.ToString("N"));
            cmd.ExecuteNonQuery();
        }
    }

    public PreRequest InsertPreRequest(PreRequest p)
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO PreRequests (UserId, UserName, CreatedAt, MediaKind, Scope, MediaTitle, Year, TmdbId, ImdbId, TvdbId, BookIds, PosterUrl,
                    Season, Episode, Status, LastCheckedAt, FoundAt, FoundCount, FoundTitle, LastError)
                VALUES ($UserId, $UserName, $CreatedAt, $MediaKind, $Scope, $MediaTitle, $Year, $TmdbId, $ImdbId, $TvdbId, $BookIds, $PosterUrl,
                    $Season, $Episode, $Status, $LastCheckedAt, $FoundAt, $FoundCount, $FoundTitle, $LastError);
                SELECT last_insert_rowid();
                """;
            p.CreatedAt = p.CreatedAt == default ? DateTime.UtcNow : p.CreatedAt;
            BindPreRequest(cmd, p);
            p.Id = (long)cmd.ExecuteScalar()!;
            return p;
        }
    }

    /// <summary>Enregistre le résultat d'une vérification (statut et trouvailles ; le média ne change jamais).</summary>
    public void UpdatePreRequest(PreRequest p)
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE PreRequests SET Status=$Status, LastCheckedAt=$LastCheckedAt, FoundAt=$FoundAt, FoundCount=$FoundCount,
                    FoundTitle=$FoundTitle, LastError=$LastError
                WHERE Id=$Id;
                """;
            BindPreRequest(cmd, p);
            cmd.Parameters.AddWithValue("$Id", p.Id);
            cmd.ExecuteNonQuery();
        }
    }

    public PreRequest? GetPreRequest(long id)
        => QueryPreRequests("WHERE Id = $p0", id).FirstOrDefault();

    public IReadOnlyList<PreRequest> GetPreRequestsByUser(Guid userId)
        => QueryPreRequests("WHERE UserId = $p0 ORDER BY CreatedAt DESC, Id DESC", userId.ToString("N"));

    public IReadOnlyList<PreRequest> GetPreRequests(PreRequestStatus? status)
        => status is null
            ? QueryPreRequests("ORDER BY CreatedAt, Id")
            : QueryPreRequests("WHERE Status = $p0 ORDER BY CreatedAt, Id", status.Value.ToString());

    public bool DeletePreRequest(long id)
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM PreRequests WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>Supprime les pré-demandes abouties (torrent trouvé, média arrivé) avant la date donnée. Celles en attente sont gardées.</summary>
    public int PurgePreRequests(DateTime before)
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM PreRequests WHERE Status <> 'Waiting' AND FoundAt < $b;";
            cmd.Parameters.AddWithValue("$b", ToDb(before));
            return cmd.ExecuteNonQuery();
        }
    }

    private static void BindPreRequest(SqliteCommand cmd, PreRequest p)
    {
        void Add(string name, object? value) => cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        Add("$UserId", p.UserId.ToString("N"));
        Add("$UserName", p.UserName);
        Add("$CreatedAt", ToDb(p.CreatedAt));
        Add("$MediaKind", p.MediaKind.ToString());
        Add("$Scope", p.Scope.ToString());
        Add("$MediaTitle", p.MediaTitle);
        Add("$Year", p.Year);
        Add("$TmdbId", p.TmdbId);
        Add("$ImdbId", p.ImdbId);
        Add("$TvdbId", p.TvdbId);
        Add("$BookIds", p.BookIds);
        Add("$PosterUrl", p.PosterUrl);
        Add("$Season", p.Season);
        Add("$Episode", p.Episode);
        Add("$Status", p.Status.ToString());
        Add("$LastCheckedAt", p.LastCheckedAt is null ? null : ToDb(p.LastCheckedAt.Value));
        Add("$FoundAt", p.FoundAt is null ? null : ToDb(p.FoundAt.Value));
        Add("$FoundCount", p.FoundCount);
        Add("$FoundTitle", p.FoundTitle);
        Add("$LastError", p.LastError);
    }

    private IReadOnlyList<PreRequest> QueryPreRequests(string whereAndOrder, params object[] args)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM PreRequests " + whereAndOrder;
        for (int i = 0; i < args.Length; i++)
        {
            cmd.Parameters.AddWithValue("$p" + i.ToString(CultureInfo.InvariantCulture), args[i]);
        }

        using var reader = cmd.ExecuteReader();
        var list = new List<PreRequest>();
        while (reader.Read())
        {
            string? S(string col) => reader[col] is string v ? v : null;
            long? L(string col) => reader[col] is long v ? v : null;
            list.Add(new PreRequest
            {
                Id = (long)reader["Id"],
                UserId = Guid.Parse((string)reader["UserId"]),
                UserName = S("UserName") ?? string.Empty,
                CreatedAt = FromDb((string)reader["CreatedAt"]),
                MediaKind = Enum.Parse<MediaKind>((string)reader["MediaKind"]),
                Scope = Enum.Parse<RequestScope>((string)reader["Scope"]),
                MediaTitle = S("MediaTitle") ?? string.Empty,
                Year = (int?)L("Year"),
                TmdbId = S("TmdbId"),
                ImdbId = S("ImdbId"),
                TvdbId = S("TvdbId"),
                BookIds = S("BookIds"),
                PosterUrl = S("PosterUrl"),
                Season = (int?)L("Season"),
                Episode = (int?)L("Episode"),
                Status = Enum.Parse<PreRequestStatus>((string)reader["Status"]),
                LastCheckedAt = S("LastCheckedAt") is { } lc ? FromDb(lc) : null,
                FoundAt = S("FoundAt") is { } fa ? FromDb(fa) : null,
                FoundCount = (int)(L("FoundCount") ?? 0),
                FoundTitle = S("FoundTitle"),
                LastError = S("LastError"),
            });
        }

        return list;
    }

    private static void BindRequest(SqliteCommand cmd, MediaRequest r)
    {
        void Add(string name, object? value) => cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        Add("$UserId", r.UserId.ToString("N"));
        Add("$UserName", r.UserName);
        Add("$CreatedAt", ToDb(r.CreatedAt));
        Add("$UpdatedAt", ToDb(r.UpdatedAt));
        Add("$MediaKind", r.MediaKind.ToString());
        Add("$Scope", r.Scope.ToString());
        Add("$MediaTitle", r.MediaTitle);
        Add("$Year", r.Year);
        Add("$TmdbId", r.TmdbId);
        Add("$ImdbId", r.ImdbId);
        Add("$TvdbId", r.TvdbId);
        Add("$BookIds", r.BookIds);
        Add("$PosterUrl", r.PosterUrl);
        Add("$Season", r.Season);
        Add("$Episode", r.Episode);
        Add("$TorrentTitle", r.TorrentTitle);
        Add("$SizeBytes", r.SizeBytes);
        Add("$Seeders", r.Seeders);
        Add("$Leechers", r.Leechers);
        Add("$InfoHash", r.InfoHash);
        Add("$ProwlarrGuid", r.ProwlarrGuid);
        Add("$MagnetUrl", r.MagnetUrl);
        Add("$DownloadUrl", r.DownloadUrl);
        Add("$WasCachedOnTorbox", r.WasCachedOnTorbox ? 1 : 0);
        Add("$AutoApprovalReason", r.AutoApprovalReason.ToString());
        Add("$Status", r.Status.ToString());
        Add("$ReviewedBy", r.ReviewedBy);
        Add("$ReviewedAt", r.ReviewedAt is null ? null : ToDb(r.ReviewedAt.Value));
        Add("$RejectReason", r.RejectReason);
        Add("$TorboxTorrentId", r.TorboxTorrentId);
        Add("$TorboxProgress", r.TorboxProgress);
        Add("$LastError", r.LastError);
        Add("$EpisodesInLibraryAtRequest", r.EpisodesInLibraryAtRequest);
        Add("$ImportProgress", r.ImportProgress);
        Add("$ImportedPath", r.ImportedPath);
        Add("$MissingOnTorboxSince", r.MissingOnTorboxSince is null ? null : ToDb(r.MissingOnTorboxSince.Value));
        Add("$ImportAttempts", r.ImportAttempts);
        Add("$RetryImportAfter", r.RetryImportAfter is null ? null : ToDb(r.RetryImportAfter.Value));
        Add("$StaleNotifiedAt", r.StaleNotifiedAt is null ? null : ToDb(r.StaleNotifiedAt.Value));
        Add("$ReplaceItemId", r.ReplaceItemId);
        Add("$ReplacedFiles", r.ReplacedFiles);
    }

    private static string ToDb(DateTime d) => d.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTime FromDb(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private IReadOnlyList<MediaRequest> QueryRequests(string whereAndOrder, params object[] args)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Requests " + whereAndOrder;
        for (int i = 0; i < args.Length; i++)
        {
            cmd.Parameters.AddWithValue("$p" + i.ToString(CultureInfo.InvariantCulture), args[i]);
        }

        using var reader = cmd.ExecuteReader();
        var list = new List<MediaRequest>();
        while (reader.Read())
        {
            string? S(string col) => reader[col] is string v ? v : null;
            long? L(string col) => reader[col] is long v ? v : null;
            list.Add(new MediaRequest
            {
                Id = (long)reader["Id"],
                UserId = Guid.Parse((string)reader["UserId"]),
                UserName = S("UserName") ?? string.Empty,
                CreatedAt = FromDb((string)reader["CreatedAt"]),
                UpdatedAt = FromDb((string)reader["UpdatedAt"]),
                MediaKind = Enum.Parse<MediaKind>((string)reader["MediaKind"]),
                Scope = Enum.Parse<RequestScope>((string)reader["Scope"]),
                MediaTitle = S("MediaTitle") ?? string.Empty,
                Year = (int?)L("Year"),
                TmdbId = S("TmdbId"),
                ImdbId = S("ImdbId"),
                TvdbId = S("TvdbId"),
                BookIds = S("BookIds"),
                PosterUrl = S("PosterUrl"),
                Season = (int?)L("Season"),
                Episode = (int?)L("Episode"),
                TorrentTitle = S("TorrentTitle") ?? string.Empty,
                SizeBytes = L("SizeBytes") ?? 0,
                Seeders = (int)(L("Seeders") ?? 0),
                Leechers = (int)(L("Leechers") ?? 0),
                InfoHash = S("InfoHash"),
                ProwlarrGuid = S("ProwlarrGuid"),
                MagnetUrl = S("MagnetUrl"),
                DownloadUrl = S("DownloadUrl"),
                WasCachedOnTorbox = L("WasCachedOnTorbox") == 1,
                AutoApprovalReason = Enum.Parse<AutoApprovalReason>(S("AutoApprovalReason") ?? nameof(AutoApprovalReason.None)),
                Status = Enum.Parse<RequestStatus>((string)reader["Status"]),
                ReviewedBy = S("ReviewedBy"),
                ReviewedAt = S("ReviewedAt") is { } ra ? FromDb(ra) : null,
                RejectReason = S("RejectReason"),
                TorboxTorrentId = L("TorboxTorrentId"),
                TorboxProgress = reader["TorboxProgress"] is double p ? p : null,
                LastError = S("LastError"),
                EpisodesInLibraryAtRequest = (int)(L("EpisodesInLibraryAtRequest") ?? 0),
                ImportProgress = reader["ImportProgress"] is double ip ? ip : null,
                ImportedPath = S("ImportedPath"),
                MissingOnTorboxSince = S("MissingOnTorboxSince") is { } ms ? FromDb(ms) : null,
                ImportAttempts = (int)(L("ImportAttempts") ?? 0),
                RetryImportAfter = S("RetryImportAfter") is { } ria ? FromDb(ria) : null,
                StaleNotifiedAt = S("StaleNotifiedAt") is { } sn ? FromDb(sn) : null,
                ReplaceItemId = S("ReplaceItemId"),
                ReplacedFiles = S("ReplacedFiles"),
            });
        }

        return list;
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void Migrate()
    {
        lock (_writeLock)
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode = WAL;";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "PRAGMA user_version;";
            var version = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            if (version >= SchemaVersion)
            {
                return;
            }

            using var tx = conn.BeginTransaction();
            if (version < 1)
            {
                CreateSchemaV1(conn, tx);
            }

            // v2 : import automatique des fichiers vers le NAS.
            if (version < 2)
            {
                using var v2 = conn.CreateCommand();
                v2.Transaction = tx;
                v2.CommandText = """
                    ALTER TABLE Requests ADD COLUMN ImportProgress REAL NULL;
                    ALTER TABLE Requests ADD COLUMN ImportedPath TEXT NULL;
                    """;
                v2.ExecuteNonQuery();
            }

            // v3 : livres (identifiants Google Books / Comic Vine / ISBN).
            if (version < 3)
            {
                using var v3 = conn.CreateCommand();
                v3.Transaction = tx;
                v3.CommandText = "ALTER TABLE Requests ADD COLUMN BookIds TEXT NULL;";
                v3.ExecuteNonQuery();
            }

            // v4 : torrent disparu de Torbox, nouvelles tentatives de rangement, demandes qui stagnent.
            if (version < 4)
            {
                using var v4 = conn.CreateCommand();
                v4.Transaction = tx;
                v4.CommandText = """
                    ALTER TABLE Requests ADD COLUMN MissingOnTorboxSince TEXT NULL;
                    ALTER TABLE Requests ADD COLUMN ImportAttempts INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE Requests ADD COLUMN RetryImportAfter TEXT NULL;
                    ALTER TABLE Requests ADD COLUMN StaleNotifiedAt TEXT NULL;
                    """;
                v4.ExecuteNonQuery();
            }

            // v5 : remplacement d'un média de la bibliothèque (page « Médias » des administrateurs).
            if (version < 5)
            {
                using var v5 = conn.CreateCommand();
                v5.Transaction = tx;
                v5.CommandText = """
                    ALTER TABLE Requests ADD COLUMN ReplaceItemId TEXT NULL;
                    ALTER TABLE Requests ADD COLUMN ReplacedFiles TEXT NULL;
                    """;
                v5.ExecuteNonQuery();
            }

            // v6 : pré-demandes (média sans torrent, recherche refaite chaque jour).
            using var v6 = conn.CreateCommand();
            v6.Transaction = tx;
            v6.CommandText = """
                CREATE TABLE IF NOT EXISTS PreRequests (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    UserId TEXT NOT NULL,
                    UserName TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    MediaKind TEXT NOT NULL,
                    Scope TEXT NOT NULL,
                    MediaTitle TEXT NOT NULL,
                    Year INTEGER NULL,
                    TmdbId TEXT NULL,
                    ImdbId TEXT NULL,
                    TvdbId TEXT NULL,
                    BookIds TEXT NULL,
                    PosterUrl TEXT NULL,
                    Season INTEGER NULL,
                    Episode INTEGER NULL,
                    Status TEXT NOT NULL,
                    LastCheckedAt TEXT NULL,
                    FoundAt TEXT NULL,
                    FoundCount INTEGER NOT NULL DEFAULT 0,
                    FoundTitle TEXT NULL,
                    LastError TEXT NULL
                );
                CREATE INDEX IF NOT EXISTS IX_PreRequests_UserId ON PreRequests (UserId);
                CREATE INDEX IF NOT EXISTS IX_PreRequests_Status ON PreRequests (Status);
                PRAGMA user_version = 6;
                """;
            v6.ExecuteNonQuery();
            tx.Commit();
        }
    }

    private static void CreateSchemaV1(SqliteConnection conn, SqliteTransaction tx)
    {
        using var create = conn.CreateCommand();
        create.Transaction = tx;
        create.CommandText = """
                CREATE TABLE IF NOT EXISTS Requests (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    UserId TEXT NOT NULL,
                    UserName TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL,
                    MediaKind TEXT NOT NULL,
                    Scope TEXT NOT NULL,
                    MediaTitle TEXT NOT NULL,
                    Year INTEGER NULL,
                    TmdbId TEXT NULL,
                    ImdbId TEXT NULL,
                    TvdbId TEXT NULL,
                    PosterUrl TEXT NULL,
                    Season INTEGER NULL,
                    Episode INTEGER NULL,
                    TorrentTitle TEXT NOT NULL,
                    SizeBytes INTEGER NOT NULL,
                    Seeders INTEGER NOT NULL,
                    Leechers INTEGER NOT NULL,
                    InfoHash TEXT NULL,
                    ProwlarrGuid TEXT NULL,
                    MagnetUrl TEXT NULL,
                    DownloadUrl TEXT NULL,
                    WasCachedOnTorbox INTEGER NOT NULL,
                    AutoApprovalReason TEXT NOT NULL,
                    Status TEXT NOT NULL,
                    ReviewedBy TEXT NULL,
                    ReviewedAt TEXT NULL,
                    RejectReason TEXT NULL,
                    TorboxTorrentId INTEGER NULL,
                    TorboxProgress REAL NULL,
                    LastError TEXT NULL,
                    EpisodesInLibraryAtRequest INTEGER NOT NULL DEFAULT 0
                );
                CREATE INDEX IF NOT EXISTS IX_Requests_UserId ON Requests (UserId);
                CREATE INDEX IF NOT EXISTS IX_Requests_Status ON Requests (Status);
                CREATE INDEX IF NOT EXISTS IX_Requests_InfoHash ON Requests (InfoHash);
                CREATE TABLE IF NOT EXISTS Notifications (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    UserId TEXT NULL,
                    RequestId INTEGER NULL,
                    Message TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    ReadAt TEXT NULL
                );
                CREATE INDEX IF NOT EXISTS IX_Notifications_UserId ON Notifications (UserId);
                """;
        create.ExecuteNonQuery();
    }
}
