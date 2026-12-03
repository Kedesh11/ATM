using AtmLogAgent.Core.Interfaces;
using AtmLogAgent.Core.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AtmLogAgent.Core.Services;

/// <summary>
/// Tampon local persistant basé sur SQLite.
/// Garantit la durabilité des logs en cas de coupure réseau ou de crash de l'agent.
/// Toutes les données sensibles sont chiffrées avant d'être écrites.
/// La base SQLite est en mode WAL (Write-Ahead Logging) pour la performance et la sécurité.
/// </summary>
public sealed class LocalBufferService : IBufferService, IAsyncDisposable
{
    private readonly AgentConfiguration _config;
    private readonly IEncryptionService _encryption;
    private readonly ILogger<LocalBufferService> _logger;
    private readonly string _dbPath;
    private readonly SemaphoreSlim _dbLock = new(1, 1);
    private bool _initialized;

    // ── Capacité ──────────────────────────────────────────────────────────────
    private readonly SemaphoreSlim _evalLock = new(1, 1);
    private long _nextEvaluationTick;
    private volatile int _capacityState;   // BufferCapacityState

    public BufferCapacityState CapacityState => (BufferCapacityState)_capacityState;
    public event EventHandler<BufferCapacityState>? CapacityStateChanged;

    /// <summary>Délai minimal entre deux mesures de capacité (évite de solliciter la base à chaque ligne).</summary>
    public TimeSpan CapacityCheckInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Espace disque libre du volume du tampon. Remplaçable (tests).</summary>
    public Func<long> FreeDiskBytesProvider { get; set; }

    private long FreeDiskBytes()
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(_dbPath));
            return string.IsNullOrEmpty(root) ? long.MaxValue : new DriveInfo(root).AvailableFreeSpace;
        }
        catch { return long.MaxValue; }   // volume non mesurable : on ne bloque pas sur une mesure impossible
    }

    public LocalBufferService(
        IOptions<AgentConfiguration> config,
        IEncryptionService encryption,
        ILogger<LocalBufferService> logger)
    {
        _config = config.Value;
        _encryption = encryption;
        _logger = logger;
        var baseDir = Environment.GetEnvironmentVariable("ATMAGENT_DATA_DIR") 
            ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            
        _dbPath = Path.Combine(baseDir, "AtmLogAgent", "buffer.db");
        FreeDiskBytesProvider = FreeDiskBytes;
    }

    /// <summary>
    /// Recalcule le préfixe (BANQUE/PAYS/PROVINCE/VILLE/AGENCE/ATM) d'un chemin distant mis en file
    /// d'attente avant un changement d'identité ou de hiérarchie. Le chemin est stocké à l'écriture :
    /// sans cela, les entrées en attente repartiraient vers l'ancienne arborescence au redémarrage.
    /// La partie finale AAAA/MM/JJ/fichier est conservée.
    /// </summary>
    public static string RebaseRemotePath(string remotePath, string basePath)
    {
        var parts = remotePath.Split('/');
        if (parts.Length < 4) return remotePath;

        var tail = parts[^4..];
        if (tail[0].Length != 4 || !tail[0].All(char.IsDigit)) return remotePath;   // pas AAAA/MM/JJ/fichier

        return basePath + "/" + string.Join("/", tail);
    }

    private string RebaseRemotePath(string remotePath) =>
        RebaseRemotePath(remotePath, _config.Atm.GetBasePath());

    // ──────────────────────────────────────────────
    // Initialisation
    // ──────────────────────────────────────────────

    public async Task EnsureInitializedAsync(CancellationToken ct = default)
    {
        if (_initialized) return;

        await _dbLock.WaitAsync(ct);
        try
        {
            if (_initialized) return;
            Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);
            await using var conn = CreateConnection();
            await conn.OpenAsync(ct);
            await CreateSchemaAsync(conn, ct);
            _initialized = true;
            _logger.LogInformation("Local buffer initialized at {Path}", _dbPath);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    // ──────────────────────────────────────────────
    // Entrées de log (temps réel)
    // ──────────────────────────────────────────────

    public async Task EnqueueAsync(LogEntry entry, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);

        // Chiffrer le contenu du log avant stockage local
        var encryptedContent = _encryption.EncryptString(entry.Content);

        await ExecuteAsync(async (conn, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO log_entries
                    (id, atm_id, source_file_path, content_encrypted, format,
                     captured_utc, log_timestamp_utc, remote_path, checksum, status, retry_count)
                VALUES
                    (@id, @atm, @src, @content, @fmt,
                     @cap, @ts, @rmt, @chk, @status, 0)
                """;
            cmd.Parameters.AddWithValue("@id", entry.Id.ToString());
            cmd.Parameters.AddWithValue("@atm", entry.AtmId);
            cmd.Parameters.AddWithValue("@src", entry.SourceFilePath);
            cmd.Parameters.AddWithValue("@content", encryptedContent);
            cmd.Parameters.AddWithValue("@fmt", (int)entry.Format);
            cmd.Parameters.AddWithValue("@cap", entry.CapturedUtc.ToString("O"));
            cmd.Parameters.AddWithValue("@ts", (object?)entry.LogTimestamp?.ToString("O") ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@rmt", (object?)entry.RemotePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@chk", (object?)entry.Checksum ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@status", (int)TransmissionStatus.Pending);
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    // ──────────────────────────────────────────────
    // Garanties exactement-une-fois
    // ──────────────────────────────────────────────

    public async Task EnqueueBatchAsync(
        IReadOnlyList<LogEntry> entries, string sourceFilePath, long newPosition, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);

        // Chiffrement hors transaction : la transaction reste courte
        var encrypted = entries.Select(e => _encryption.EncryptString(e.Content)).ToList();

        await ExecuteTxAsync(async (conn, tx, ct) =>
        {
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO log_entries
                        (id, atm_id, source_file_path, content_encrypted, format,
                         captured_utc, log_timestamp_utc, remote_path, checksum, status, retry_count)
                    VALUES
                        (@id, @atm, @src, @content, @fmt,
                         @cap, @ts, @rmt, @chk, @status, 0)
                    """;
                cmd.Parameters.AddWithValue("@id", entry.Id.ToString());
                cmd.Parameters.AddWithValue("@atm", entry.AtmId);
                cmd.Parameters.AddWithValue("@src", entry.SourceFilePath);
                cmd.Parameters.AddWithValue("@content", encrypted[i]);
                cmd.Parameters.AddWithValue("@fmt", (int)entry.Format);
                cmd.Parameters.AddWithValue("@cap", entry.CapturedUtc.ToString("O"));
                cmd.Parameters.AddWithValue("@ts", (object?)entry.LogTimestamp?.ToString("O") ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@rmt", (object?)entry.RemotePath ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@chk", (object?)entry.Checksum ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@status", (int)TransmissionStatus.Pending);
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await using var pos = conn.CreateCommand();
            pos.Transaction = tx;
            pos.CommandText = """
                INSERT INTO file_positions (path, position) VALUES (@p, @pos)
                ON CONFLICT(path) DO UPDATE SET position = excluded.position
                """;
            pos.Parameters.AddWithValue("@p", sourceFilePath);
            pos.Parameters.AddWithValue("@pos", newPosition);
            await pos.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    public async Task<IReadOnlyDictionary<string, long>> LoadFilePositionsAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        var result = new Dictionary<string, long>();
        await ExecuteAsync(async (conn, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT path, position FROM file_positions";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                result[reader.GetString(0)] = reader.GetInt64(1);
        }, ct);
        return result;
    }

    public void ReplaceFilePositions(IReadOnlyDictionary<string, long?> changes)
    {
        if (changes.Count == 0) return;
        EnsureInitializedAsync().GetAwaiter().GetResult();

        // Appelé depuis un handler de renommage (rare, très court) : écriture synchrone assumée.
        _dbLock.Wait();
        try
        {
            using var conn = CreateConnection();
            conn.Open();
            using (var pragma = conn.CreateCommand())
            {
                pragma.CommandText = "PRAGMA synchronous=FULL;";
                pragma.ExecuteNonQuery();
            }
            using var tx = conn.BeginTransaction();
            foreach (var (path, position) in changes)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                if (position is null)
                {
                    cmd.CommandText = "DELETE FROM file_positions WHERE path = @p";
                }
                else
                {
                    cmd.CommandText = """
                        INSERT INTO file_positions (path, position) VALUES (@p, @pos)
                        ON CONFLICT(path) DO UPDATE SET position = excluded.position
                        """;
                    cmd.Parameters.AddWithValue("@pos", position.Value);
                }
                cmd.Parameters.AddWithValue("@p", path);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task<long?> GetRemoteCommittedBytesAsync(string remotePath, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        long? result = null;
        await ExecuteAsync(async (conn, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT committed_bytes FROM remote_streams WHERE remote_path = @p";
            cmd.Parameters.AddWithValue("@p", remotePath);
            var value = await cmd.ExecuteScalarAsync(ct);
            if (value is not null && value != DBNull.Value) result = Convert.ToInt64(value);
        }, ct);
        return result;
    }

    public async Task InitRemoteStreamAsync(string remotePath, long committedBytes, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await ExecuteAsync(async (conn, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO remote_streams (remote_path, committed_bytes) VALUES (@p, @b)
                """;
            cmd.Parameters.AddWithValue("@p", remotePath);
            cmd.Parameters.AddWithValue("@b", committedBytes);
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    public async Task CompleteBatchAsync(
        string remotePath, IReadOnlyList<Guid> entryIds, long newCommittedBytes, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await ExecuteTxAsync(async (conn, tx, ct) =>
        {
            foreach (var id in entryIds)
            {
                await using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = "UPDATE log_entries SET status = @done WHERE id = @id";
                upd.Parameters.AddWithValue("@done", (int)TransmissionStatus.Completed);
                upd.Parameters.AddWithValue("@id", id.ToString());
                await upd.ExecuteNonQueryAsync(ct);
            }

            await using var off = conn.CreateCommand();
            off.Transaction = tx;
            off.CommandText = """
                INSERT INTO remote_streams (remote_path, committed_bytes) VALUES (@p, @b)
                ON CONFLICT(remote_path) DO UPDATE SET committed_bytes = excluded.committed_bytes
                """;
            off.Parameters.AddWithValue("@p", remotePath);
            off.Parameters.AddWithValue("@b", newCommittedBytes);
            await off.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    public async Task EnqueueFileAsync(FileSyncRecord record, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);

        await ExecuteAsync(async (conn, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO file_sync_records
                    (id, atm_id, local_path, remote_path, file_size_bytes,
                     local_checksum, scheduled_utc, status, compressed, retry_count)
                VALUES
                    (@id, @atm, @local, @remote, @size,
                     @chk, @sched, @status, @comp, 0)
                """;
            cmd.Parameters.AddWithValue("@id", record.Id.ToString());
            cmd.Parameters.AddWithValue("@atm", record.AtmId);
            cmd.Parameters.AddWithValue("@local", record.LocalPath);
            cmd.Parameters.AddWithValue("@remote", record.RemotePath);
            cmd.Parameters.AddWithValue("@size", record.FileSizeBytes);
            cmd.Parameters.AddWithValue("@chk", (object?)record.LocalChecksum ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@sched", record.ScheduledUtc.ToString("O"));
            cmd.Parameters.AddWithValue("@status", (int)TransmissionStatus.Pending);
            cmd.Parameters.AddWithValue("@comp", record.Compressed ? 1 : 0);
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    public async Task<IReadOnlyList<LogEntry>> DequeuePendingEntriesAsync(int maxCount, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        var results = new List<LogEntry>();
        var undecryptable = new List<string>();

        await ExecuteAsync(async (conn, ct) =>
        {
            await using (var cmd = conn.CreateCommand())
            {
            cmd.CommandText = """
                SELECT id, atm_id, source_file_path, content_encrypted, format,
                       captured_utc, log_timestamp_utc, remote_path, checksum, retry_count, status
                FROM log_entries
                WHERE status IN (@pending, @failed)
                ORDER BY rowid ASC
                LIMIT @limit
                """;
            cmd.Parameters.AddWithValue("@pending", (int)TransmissionStatus.Pending);
            cmd.Parameters.AddWithValue("@failed", (int)TransmissionStatus.Failed);
            cmd.Parameters.AddWithValue("@limit", maxCount);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var encryptedContent = reader.GetString(3);
                string decryptedContent;
                try
                {
                    decryptedContent = _encryption.DecryptString(encryptedContent);
                }
                catch (System.Security.Cryptography.CryptographicException)
                {
                    // Entrée chiffrée avec une clé qui n'existe plus : illisible à jamais.
                    // On l'écarte au lieu de faire échouer (et boucler) toute la transmission.
                    undecryptable.Add(reader.GetString(0));
                    continue;
                }

                results.Add(new LogEntry
                {
                    Id = Guid.Parse(reader.GetString(0)),
                    AtmId = reader.GetString(1),
                    SourceFilePath = reader.GetString(2),
                    Content = decryptedContent,
                    Format = (LogFormat)reader.GetInt32(4),
                    CapturedUtc = DateTime.Parse(reader.GetString(5)),
                    LogTimestamp = reader.IsDBNull(6) ? null : DateTime.Parse(reader.GetString(6)),
                    RemotePath = reader.IsDBNull(7) ? null : RebaseRemotePath(reader.GetString(7)),
                    Checksum = reader.IsDBNull(8) ? null : reader.GetString(8),
                    RetryCount = reader.GetInt32(9),
                    Status = (TransmissionStatus)reader.GetInt32(10)
                });
            }
            }

            // Lecteur fermé : abandonner les entrées illisibles pour qu'elles ne soient plus relues
            foreach (var id in undecryptable)
            {
                await using var upd = conn.CreateCommand();
                upd.CommandText = """
                    UPDATE log_entries
                    SET status = @abandoned, error_message = @err
                    WHERE id = @id
                    """;
                upd.Parameters.AddWithValue("@abandoned", (int)TransmissionStatus.Abandoned);
                upd.Parameters.AddWithValue("@err", "undecryptable: encryption key changed or lost");
                upd.Parameters.AddWithValue("@id", id);
                await upd.ExecuteNonQueryAsync(ct);
            }
        }, ct);

        if (undecryptable.Count > 0)
            _logger.LogWarning(
                "{Count} buffered entr{Suffix} could not be decrypted (encryption key changed or lost) and {Verb} abandoned. " +
                "The next full sync re-sends complete files.",
                undecryptable.Count, undecryptable.Count == 1 ? "y" : "ies", undecryptable.Count == 1 ? "was" : "were");

        return results;
    }

    public async Task<IReadOnlyList<FileSyncRecord>> DequeuePendingFilesAsync(int maxCount, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        var results = new List<FileSyncRecord>();

        await ExecuteAsync(async (conn, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, atm_id, local_path, remote_path, file_size_bytes,
                       local_checksum, scheduled_utc, compressed, retry_count
                FROM file_sync_records
                WHERE status = @pending
                  AND retry_count < @maxRetry
                ORDER BY scheduled_utc ASC
                LIMIT @limit
                """;
            cmd.Parameters.AddWithValue("@pending", (int)TransmissionStatus.Pending);
            cmd.Parameters.AddWithValue("@maxRetry", _config.Transmission.MaxRetryAttempts);
            cmd.Parameters.AddWithValue("@limit", maxCount);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                results.Add(new FileSyncRecord
                {
                    Id = Guid.Parse(reader.GetString(0)),
                    AtmId = reader.GetString(1),
                    LocalPath = reader.GetString(2),
                    RemotePath = RebaseRemotePath(reader.GetString(3)),
                    FileSizeBytes = reader.GetInt64(4),
                    LocalChecksum = reader.IsDBNull(5) ? null : reader.GetString(5),
                    ScheduledUtc = DateTime.Parse(reader.GetString(6)),
                    Compressed = reader.GetInt32(7) == 1,
                    RetryCount = reader.GetInt32(8)
                });
            }
        }, ct);

        return results;
    }

    public async Task MarkEntryCompletedAsync(Guid entryId, CancellationToken ct = default)
        => await UpdateEntryStatusAsync(entryId, TransmissionStatus.Completed, null, ct);

    public async Task MarkEntryFailedAsync(Guid entryId, string errorMessage, CancellationToken ct = default)
        => await UpdateEntryStatusAsync(entryId, TransmissionStatus.Failed, errorMessage, ct);

    public async Task MarkFileCompletedAsync(Guid recordId, string remoteChecksum, CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await ExecuteAsync(async (conn, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE file_sync_records
                SET status = @done, remote_checksum = @chk, completed_utc = @now
                WHERE id = @id
                """;
            cmd.Parameters.AddWithValue("@done", (int)TransmissionStatus.Completed);
            cmd.Parameters.AddWithValue("@chk", remoteChecksum);
            cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("@id", recordId.ToString());
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    /// <summary>
    /// Octets RÉELLEMENT utilisés (pages occupées). La taille du fichier ne diminue
    /// jamais sans VACUUM : elle surestimerait l'occupation après une purge.
    /// </summary>
    public async Task<long> GetBufferSizeBytesAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        var (used, _, _) = await MeasureAsync(ct);
        return used;
    }

    private async Task<(long Used, long FileBytes, double FreeRatio)> MeasureAsync(CancellationToken ct)
    {
        long pages = 0, free = 0, pageSize = 0;
        await ExecuteAsync(async (conn, ct) =>
        {
            pages    = await ScalarAsync(conn, "PRAGMA page_count;", ct);
            free     = await ScalarAsync(conn, "PRAGMA freelist_count;", ct);
            pageSize = await ScalarAsync(conn, "PRAGMA page_size;", ct);
        }, ct);

        // page_count est la taille LOGIQUE (pages encore dans le WAL comprises) : ne pas ajouter le WAL.
        var used = Math.Max(0, pages - free) * pageSize;
        return (used, pages * pageSize, pages == 0 ? 0 : (double)free / pages);
    }

    private static async Task<long> ScalarAsync(SqliteConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
    }

    // ──────────────────────────────────────────────
    // Capacité : alerte, purge, pause, reprise
    // ──────────────────────────────────────────────

    public async Task<bool> HasCapacityAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        await EvaluateCapacityAsync(ct);
        return CapacityState != BufferCapacityState.Paused;
    }

    private async Task EvaluateCapacityAsync(CancellationToken ct)
    {
        if (Environment.TickCount64 < Interlocked.Read(ref _nextEvaluationTick)) return;
        if (!await _evalLock.WaitAsync(0, ct)) return;   // une évaluation est déjà en cours

        BufferCapacityState? changedTo = null;
        try
        {
            var r = _config.Retention;
            var cap = Math.Max(1, r.MaxLocalBufferSizeMb) * 1024L * 1024L;
            var minFree = Math.Max(0, r.MinFreeDiskMb) * 1024L * 1024L;
            var warnAt = cap * r.BufferWarnPercent / 100;
            var resumeBelow = cap * r.BufferResumePercent / 100;

            var (used, fileBytes, freeRatio) = await MeasureAsync(ct);
            var freeDisk = FreeDiskBytesProvider();

            // Sous pression : les lignes déjà acquittées par le serveur ne servent plus à rien ici.
            if (used >= warnAt || freeDisk < minFree + minFree / 2)
            {
                var purged = await PurgeCompletedAsync(ct);
                // VACUUM rend l'espace au disque ; il exige temporairement ~la taille de la base
                if (purged > 0 && freeRatio > 0.25 && freeDisk > fileBytes)
                    await ExecuteAsync(async (conn, c) =>
                    {
                        await using var cmd = conn.CreateCommand();
                        cmd.CommandText = "VACUUM";
                        await cmd.ExecuteNonQueryAsync(c);
                    }, ct);

                (used, fileBytes, freeRatio) = await MeasureAsync(ct);
                freeDisk = FreeDiskBytesProvider();
            }

            var old = CapacityState;
            var pressured = used >= warnAt || freeDisk < minFree + minFree / 2;
            BufferCapacityState next;
            if (old == BufferCapacityState.Paused)
            {
                // Hystérésis : on ne reprend que nettement sous le plafond, avec de la marge disque
                var recovered = used < resumeBelow && freeDisk >= minFree + minFree / 4;
                next = !recovered ? BufferCapacityState.Paused
                     : pressured ? BufferCapacityState.Warning : BufferCapacityState.Normal;
            }
            else if (used >= cap || freeDisk < minFree)
                next = BufferCapacityState.Paused;
            else
                next = pressured ? BufferCapacityState.Warning : BufferCapacityState.Normal;

            if (next != old)
            {
                _capacityState = (int)next;
                changedTo = next;
                _logger.Log(next == BufferCapacityState.Paused ? LogLevel.Critical : LogLevel.Warning,
                    "Buffer capacity {Old} -> {New}: used={UsedMb:N0} MB / cap={CapMb:N0} MB, free disk={FreeMb:N0} MB (min {MinMb:N0} MB). {Effect}",
                    old, next, used / 1048576, cap / 1048576, freeDisk / 1048576, minFree / 1048576,
                    next == BufferCapacityState.Paused
                        ? "Collection SUSPENDED - nothing is lost while the ATM keeps its source files."
                        : next == BufferCapacityState.Normal ? "Back to normal." : "Collection active.");
            }

            Interlocked.Exchange(ref _nextEvaluationTick,
                Environment.TickCount64 + (long)CapacityCheckInterval.TotalMilliseconds);
        }
        finally
        {
            _evalLock.Release();
        }

        if (changedTo is { } state)
            CapacityStateChanged?.Invoke(this, state);
    }

    /// <summary>Supprime les lignes et fichiers déjà acquittés par le serveur (sans attendre la rétention).</summary>
    private async Task<int> PurgeCompletedAsync(CancellationToken ct)
    {
        var deleted = 0;
        await ExecuteAsync(async (conn, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM log_entries WHERE status = @done;
                DELETE FROM file_sync_records WHERE status = @done;
                """;
            cmd.Parameters.AddWithValue("@done", (int)TransmissionStatus.Completed);
            deleted = await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
        if (deleted > 0)
            _logger.LogInformation("Buffer under pressure: purged {Count} already-transmitted record(s)", deleted);
        return deleted;
    }

    public async Task<long> GetPendingCountAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        long count = 0;
        await ExecuteAsync(async (conn, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT COUNT(*)
                FROM log_entries
                WHERE status IN (@pending, @failed)
                """;
            cmd.Parameters.AddWithValue("@pending", (int)TransmissionStatus.Pending);
            cmd.Parameters.AddWithValue("@failed", (int)TransmissionStatus.Failed);
            count = (long)(await cmd.ExecuteScalarAsync(ct))!;
        }, ct);
        return count;
    }

    public async Task PurgeExpiredDataAsync(CancellationToken ct = default)
    {
        await EnsureInitializedAsync(ct);
        var cutoff = DateTime.UtcNow.AddDays(-_config.Retention.BufferedDataRetentionDays).ToString("O");

        await ExecuteAsync(async (conn, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM log_entries
                WHERE status = @done AND captured_utc < @cutoff;
                DELETE FROM file_sync_records
                WHERE status = @done AND scheduled_utc < @cutoff;
                """;
            cmd.Parameters.AddWithValue("@done", (int)TransmissionStatus.Completed);
            cmd.Parameters.AddWithValue("@cutoff", cutoff);
            var deleted = await cmd.ExecuteNonQueryAsync(ct);
            if (deleted > 0)
                _logger.LogInformation("Purged {Count} expired buffer record(s)", deleted);
        }, ct);

        // VACUUM pour récupérer l'espace disque
        await ExecuteAsync(async (conn, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "VACUUM";
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    // ──────────────────────────────────────────────
    // Méthodes privées
    // ──────────────────────────────────────────────

    private async Task UpdateEntryStatusAsync(Guid id, TransmissionStatus status, string? error, CancellationToken ct)
    {
        await EnsureInitializedAsync(ct);
        await ExecuteAsync(async (conn, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = status == TransmissionStatus.Failed
                ? """
                  UPDATE log_entries
                  SET retry_count = retry_count + 1,
                      status = @pending,
                      error_message = @err
                  WHERE id = @id
                  """
                : "UPDATE log_entries SET status = @s WHERE id = @id";
            cmd.Parameters.AddWithValue("@s", (int)status);
            cmd.Parameters.AddWithValue("@id", id.ToString());
            if (status == TransmissionStatus.Failed)
            {
                cmd.Parameters.AddWithValue("@err", (object?)error ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@pending", (int)TransmissionStatus.Pending);
            }
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
    }

    private async Task ExecuteAsync(Func<SqliteConnection, CancellationToken, Task> action, CancellationToken ct)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenDurableAsync(ct);
            await action(conn, ct);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    private async Task ExecuteTxAsync(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, Task> action, CancellationToken ct)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            await using var conn = await OpenDurableAsync(ct);
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
            await action(conn, tx, ct);
            await tx.CommitAsync(ct);   // sans commit (exception), la transaction est annulée
        }
        finally
        {
            _dbLock.Release();
        }
    }

    /// <summary>
    /// synchronous=FULL est une option PAR CONNEXION. Avec NORMAL en mode WAL, une coupure de
    /// courant peut perdre des transactions déjà « validées » : inacceptable ici (ex. ATM débranché).
    /// </summary>
    private async Task<SqliteConnection> OpenDurableAsync(CancellationToken ct)
    {
        var conn = CreateConnection();
        try
        {
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA synchronous=FULL;";
            await cmd.ExecuteNonQueryAsync(ct);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    private SqliteConnection CreateConnection()
    {
        // Mode WAL = meilleure concurrence lecture/écriture, récupération plus robuste
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private
        }.ToString();
        return new SqliteConnection(connStr);
    }

    private static async Task CreateSchemaAsync(SqliteConnection conn, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=FULL;
            PRAGMA foreign_keys=ON;

            CREATE TABLE IF NOT EXISTS log_entries (
                id                  TEXT PRIMARY KEY,
                atm_id              TEXT NOT NULL,
                source_file_path    TEXT NOT NULL,
                content_encrypted   TEXT NOT NULL,
                format              INTEGER NOT NULL DEFAULT 0,
                captured_utc        TEXT NOT NULL,
                log_timestamp_utc   TEXT,
                remote_path         TEXT,
                checksum            TEXT,
                status              INTEGER NOT NULL DEFAULT 0,
                retry_count         INTEGER NOT NULL DEFAULT 0,
                error_message       TEXT,
                created_at          TEXT NOT NULL DEFAULT (datetime('now'))
            );

            CREATE TABLE IF NOT EXISTS file_sync_records (
                id                  TEXT PRIMARY KEY,
                atm_id              TEXT NOT NULL,
                local_path          TEXT NOT NULL,
                remote_path         TEXT NOT NULL,
                file_size_bytes     INTEGER NOT NULL DEFAULT 0,
                local_checksum      TEXT,
                remote_checksum     TEXT,
                scheduled_utc       TEXT NOT NULL,
                completed_utc       TEXT,
                status              INTEGER NOT NULL DEFAULT 0,
                compressed          INTEGER NOT NULL DEFAULT 0,
                retry_count         INTEGER NOT NULL DEFAULT 0,
                created_at          TEXT NOT NULL DEFAULT (datetime('now'))
            );

            -- Position de lecture de chaque fichier source, écrite dans la MÊME transaction que les lignes
            CREATE TABLE IF NOT EXISTS file_positions (
                path     TEXT PRIMARY KEY,
                position INTEGER NOT NULL
            );

            -- Taille distante acquittée de chaque fichier alimenté ligne par ligne
            CREATE TABLE IF NOT EXISTS remote_streams (
                remote_path     TEXT PRIMARY KEY,
                committed_bytes INTEGER NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_entries_status ON log_entries(status, captured_utc);
            CREATE INDEX IF NOT EXISTS idx_files_status ON file_sync_records(status, scheduled_utc);
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        _dbLock.Dispose();
        await Task.CompletedTask;
    }
}
