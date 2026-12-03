using AtmLogAgent.Core.Interfaces;
using AtmLogAgent.Core.Models;
using Microsoft.Extensions.Options;

namespace AtmLogAgent.Service.Workers;

// ══════════════════════════════════════════════════════════════
//  TransmissionWorker — Vide le tampon local vers le serveur SFTP
// ══════════════════════════════════════════════════════════════

/// <summary>
/// Consomme en continu le tampon local et transmet les entrées de log
/// au serveur distant. Gère le backpressure réseau intelligemment.
/// </summary>
public sealed class TransmissionWorker : BackgroundService
{
    private readonly IBufferService _buffer;
    private readonly ITransmissionService _transmission;
    private readonly IHealthMonitorService _health;
    private readonly AgentConfiguration _config;
    private readonly ILogger<TransmissionWorker> _logger;
    private bool _isOnline;

    public TransmissionWorker(
        IBufferService buffer,
        ITransmissionService transmission,
        IHealthMonitorService health,
        IOptions<AgentConfiguration> config,
        ILogger<TransmissionWorker> logger)
    {
        _buffer = buffer;
        _transmission = transmission;
        _health = health;
        _config = config.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("TransmissionWorker started");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessPendingEntriesAsync(stoppingToken);

                // Petite pause pour éviter la saturation CPU
                await Task.Delay(TimeSpan.FromMilliseconds(500), stoppingToken);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "TransmissionWorker error — pausing 30s before retry");
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            }
        }
    }

    private async Task ProcessPendingEntriesAsync(CancellationToken ct)
    {
        // Vérifier la connectivité avant de traiter
        if (!_isOnline)
        {
            _isOnline = await _transmission.TestConnectivityAsync(ct);
            if (_isOnline)
            {
                _logger.LogInformation("Network connectivity restored — resuming transmission");
                await _health.RecordAuditEventAsync(new AuditEvent
                {
                    AtmId = _config.Atm.AtmId,
                    EventType = AuditEventType.NetworkRestored,
                    Description = "Network connection restored",
                    Severity = Severity.Info
                }, ct);
            }
            else
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return;
            }
        }

        // Lots de 500 entrées, dans l'ordre d'insertion
        var entries = await _buffer.DequeuePendingEntriesAsync(500, ct);
        if (entries.Count == 0) return;

        var successCount = 0;
        var failCount = 0;

        // Parallélisme entre fichiers distants, jamais au sein d'un même fichier : un seul
        // append par fichier à la fois, lignes dans l'ordre de capture.
        var semaphore = new SemaphoreSlim(_config.Transmission.MaxConcurrentTransfers);
        var groups = entries
            .Where(e => !string.IsNullOrEmpty(e.RemotePath))
            .GroupBy(e => e.RemotePath!);

        var tasks = groups.Select(async group =>
        {
            await semaphore.WaitAsync(ct);
            try
            {
                var remotePath = group.Key;
                var batch = group.ToList();
                try
                {
                    // Offset distant acquitté. Inconnu (première fois, ou installation antérieure
                    // à ce mécanisme) : on adopte la taille réelle du serveur AVANT d'écrire, pour
                    // pouvoir réconcilier si l'agent s'arrête pendant cette première écriture.
                    var committed = await _buffer.GetRemoteCommittedBytesAsync(remotePath, ct);
                    if (committed is null)
                    {
                        committed = await _transmission.GetRemoteSizeAsync(remotePath, ct);
                        await _buffer.InitRemoteStreamAsync(remotePath, committed.Value, ct);
                    }

                    // 1) append idempotent  2) acquittement atomique (statuts + offset)
                    // Un crash entre 1 et 2 est réconcilié à la tentative suivante : pas de doublon.
                    var newCommitted = await _transmission.AppendBatchAsync(
                        remotePath, batch.Select(e => e.Content).ToList(), committed.Value, ct);

                    await _buffer.CompleteBatchAsync(
                        remotePath, batch.Select(e => e.Id).ToList(), newCommitted, ct);

                    Interlocked.Add(ref successCount, batch.Count);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    // Les lignes restent en attente (jamais abandonnées) et repartent du même état.
                    _logger.LogWarning(ex, "Failed to transmit {Count} entries to {Path}", batch.Count, remotePath);
                    Interlocked.Add(ref failCount, batch.Count);
                    _isOnline = false;   // forcer un test de connectivité avant de réessayer
                }
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks);

        if (successCount > 0)
            _logger.LogInformation("Transmitted {Success}/{Total} entries", successCount, entries.Count);
        if (failCount > 0)
            _logger.LogWarning("{Fail} entries not transmitted — will retry", failCount);
    }
}

// ══════════════════════════════════════════════════════════════
//  SyncWorker — Synchronisation complète des fichiers toutes les 24h
// ══════════════════════════════════════════════════════════════

public sealed class SyncWorker : BackgroundService
{
    private readonly ILogDiscoveryService _discovery;
    private readonly IBufferService _buffer;
    private readonly ITransmissionService _transmission;
    private readonly IEncryptionService _encryption;
    private readonly AgentConfiguration _config;
    private readonly ILogger<SyncWorker> _logger;

    private CancellationTokenSource? _delayCts;

    public SyncWorker(
        ILogDiscoveryService discovery,
        IBufferService buffer,
        ITransmissionService transmission,
        IEncryptionService encryption,
        ILogWatcherService watcher,
        IOptions<AgentConfiguration> config,
        ILogger<SyncWorker> logger)
    {
        _discovery = discovery;
        _buffer = buffer;
        _transmission = transmission;
        _encryption = encryption;
        _config = config.Value;
        _logger = logger;

        watcher.LogEntryReceived += OnLogEntryReceived;
    }

    private void OnLogEntryReceived(object? sender, LogEntry entry)
    {
        if (entry.IsEndOfPeriod)
        {
            _logger.LogInformation("EOP detected! Waking up SyncWorker for priority full sync.");
            _delayCts?.Cancel(); // Force le réveil du Task.Delay
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("SyncWorker started — full sync every {Hours}h",
            _config.Transmission.FullSyncIntervalHours);

        // Attendre avant le premier cycle (laisser le système se stabiliser)
        await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunFullSyncAsync(stoppingToken);
                await _buffer.PurgeExpiredDataAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Full sync failed — will retry next cycle");
            }

            try
            {
                _delayCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                await Task.Delay(
                    TimeSpan.FromHours(_config.Transmission.FullSyncIntervalHours),
                    _delayCts.Token);
            }
            catch (OperationCanceledException)
            {
                // Task.Delay annulé : soit par arrêt global, soit par EOP
                if (stoppingToken.IsCancellationRequested) break;
            }
            finally
            {
                _delayCts?.Dispose();
                _delayCts = null;
            }
        }
    }

    private async Task RunFullSyncAsync(CancellationToken ct)
    {
        _logger.LogInformation("Starting full file sync");
        var paths = await _discovery.DiscoverLogPathsAsync(ct);
        var totalFiles = 0;

        foreach (var dir in paths)
        {
            if (!Directory.Exists(dir)) continue;

            var files = _config.LogDiscovery.FilePatterns
                .SelectMany(p => Directory.EnumerateFiles(dir, p,
                    _config.LogDiscovery.IncludeSubdirectories
                        ? SearchOption.AllDirectories
                        : SearchOption.TopDirectoryOnly));

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                var fi = new FileInfo(file);
                var checksum = await _encryption.ComputeFileChecksumAsync(file, ct);
                var remotePath = _discovery.BuildRemotePath(file, fi.LastWriteTime);

                var record = new FileSyncRecord
                {
                    AtmId = _config.Atm.AtmId,
                    LocalPath = file,
                    RemotePath = remotePath,
                    FileSizeBytes = fi.Length,
                    LocalChecksum = checksum,
                    Compressed = false
                };

                await _buffer.EnqueueFileAsync(record, ct);
                totalFiles++;
            }
        }

        // Traiter les fichiers en attente
        var filesToSync = await _buffer.DequeuePendingFilesAsync(100, ct);
        var synced = 0;

        foreach (var record in filesToSync)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var result = await _transmission.TransmitFileAsync(record, ct);
                var remoteChecksum = _config.Security.EnableIntegrityChecks
                    && await _transmission.VerifyRemoteChecksumAsync(
                        result.RemotePath, result.PayloadChecksum, ct)
                        ? result.PayloadChecksum
                        : "";

                if (_config.Security.EnableIntegrityChecks && remoteChecksum.Length == 0)
                {
                    _logger.LogWarning(
                        "Full sync integrity verification failed for {RemotePath}",
                        result.RemotePath);
                    continue;
                }

                await _buffer.MarkFileCompletedAsync(record.Id, remoteChecksum, ct);
                synced++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "File sync failed for {File}", record.LocalPath);
            }
        }

        _logger.LogInformation("Full sync completed: {Synced}/{Total} file(s) synchronized", synced, totalFiles);
    }
}

// ══════════════════════════════════════════════════════════════
//  UpdateWorker — Vérification et installation des mises à jour
// ══════════════════════════════════════════════════════════════

public sealed class UpdateWorker : BackgroundService
{
    private readonly IUpdateService _updateService;
    private readonly IHealthMonitorService _health;
    private readonly AgentConfiguration _config;
    private readonly ILogger<UpdateWorker> _logger;

    public UpdateWorker(
        IUpdateService updateService,
        IHealthMonitorService health,
        IOptions<AgentConfiguration> config,
        ILogger<UpdateWorker> logger)
    {
        _updateService = updateService;
        _health = health;
        _config = config.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_config.Update.EnableAutoUpdate)
        {
            _logger.LogInformation("Auto-update disabled — UpdateWorker inactive");
            return;
        }

        _logger.LogInformation("UpdateWorker started — checking every {Hours}h",
            _config.Update.CheckIntervalHours);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var update = await _updateService.CheckForUpdateAsync(stoppingToken);
                if (update is not null)
                {
                    _logger.LogInformation("Update available: v{Current} → v{New}",
                        _updateService.CurrentVersion, update.Version);

                    var applied = await _updateService.ApplyUpdateAsync(update, stoppingToken);
                    await _health.RecordAuditEventAsync(new AuditEvent
                    {
                        AtmId = _config.Atm.AtmId,
                        EventType = applied ? AuditEventType.UpdateInstalled : AuditEventType.UpdateFailed,
                        Description = applied
                            ? $"Updated to v{update.Version}"
                            : $"Update to v{update.Version} failed",
                        Severity = applied ? Severity.Info : Severity.Error
                    }, stoppingToken);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Update check failed");
            }

            await Task.Delay(TimeSpan.FromHours(_config.Update.CheckIntervalHours), stoppingToken);
        }
    }
}

// ══════════════════════════════════════════════════════════════
//  HealthWorker — Heartbeats et supervision centralisée
// ══════════════════════════════════════════════════════════════

public sealed class HealthWorker : BackgroundService
{
    private readonly IHealthMonitorService _health;
    private readonly AgentConfiguration _config;
    private readonly ILogger<HealthWorker> _logger;

    public HealthWorker(
        IHealthMonitorService health,
        IOptions<AgentConfiguration> config,
        ILogger<HealthWorker> logger)
    {
        _health = health;
        _config = config.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("HealthWorker started — heartbeat every {Sec}s",
            _config.Monitoring.HeartbeatIntervalSeconds);

        await _health.RecordAuditEventAsync(new AuditEvent
        {
            AtmId = _config.Atm.AtmId,
            EventType = AuditEventType.AgentStarted,
            Description = "ATM Log Agent started",
            Severity = Severity.Info
        }, stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _health.SendHeartbeatAsync(stoppingToken);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Heartbeat failed");
            }

            await Task.Delay(
                TimeSpan.FromSeconds(_config.Monitoring.HeartbeatIntervalSeconds),
                stoppingToken);
        }

        await _health.RecordAuditEventAsync(new AuditEvent
        {
            AtmId = _config.Atm.AtmId,
            EventType = AuditEventType.AgentStopped,
            Description = "ATM Log Agent stopped gracefully",
            Severity = Severity.Info
        }, CancellationToken.None);
    }
}
