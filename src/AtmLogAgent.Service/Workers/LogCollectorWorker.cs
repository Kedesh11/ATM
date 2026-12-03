using AtmLogAgent.Core.Interfaces;
using AtmLogAgent.Core.Models;
using Microsoft.Extensions.Options;

namespace AtmLogAgent.Service.Workers;

/// <summary>
/// Worker de collecte des logs en temps réel.
/// Orchestre la découverte des répertoires, la surveillance des fichiers
/// et l'enfilement des nouvelles entrées dans le tampon local.
/// Redémarre automatiquement en cas d'erreur.
/// </summary>
public sealed class LogCollectorWorker : BackgroundService
{
    private readonly ILogDiscoveryService _discovery;
    private readonly ILogWatcherService _watcher;
    private readonly IBufferService _buffer;
    private readonly IHealthMonitorService _health;
    private readonly AgentConfiguration _config;
    private readonly ILogger<LogCollectorWorker> _logger;

    public LogCollectorWorker(
        ILogDiscoveryService discovery,
        ILogWatcherService watcher,
        IBufferService buffer,
        IHealthMonitorService health,
        IOptions<AgentConfiguration> config,
        ILogger<LogCollectorWorker> logger)
    {
        _discovery = discovery;
        _watcher = watcher;
        _buffer = buffer;
        _health = health;
        _config = config.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("LogCollectorWorker started");

        // Le watcher écrit lui-même les lignes dans le tampon, avec la position de lecture, dans
        // une seule transaction. Ne PAS s'abonner ici pour réinsérer : ce serait des doublons.
        _buffer.CapacityStateChanged += OnCapacityStateChanged;
        _watcher.SourceDataLost += OnSourceDataLost;

        try
        {
            await StartWatchingAllPathsAsync(stoppingToken);

            // Rester actif — la surveillance est event-driven
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("LogCollectorWorker stopping gracefully");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "LogCollectorWorker encountered a fatal error");
            await _health.RecordAuditEventAsync(new AuditEvent
            {
                AtmId = "UNKNOWN",
                EventType = AuditEventType.AgentCrash,
                Description = "LogCollectorWorker crashed",
                Details = ex.Message,
                Severity = Severity.Critical
            }, CancellationToken.None);
            throw;
        }
        finally
        {
            _buffer.CapacityStateChanged -= OnCapacityStateChanged;
            _watcher.SourceDataLost -= OnSourceDataLost;
            await _watcher.StopAllAsync();
        }
    }

    private async Task StartWatchingAllPathsAsync(CancellationToken ct)
    {
        var paths = await _discovery.DiscoverLogPathsAsync(ct);

        if (paths.Count == 0)
        {
            _logger.LogWarning("No log paths discovered — check configuration");
            return;
        }

        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            await _watcher.StartWatchingAsync(path, ct);
        }

        _logger.LogInformation("Watching {Count} log director(y/ies)", paths.Count);
    }

    private void OnCapacityStateChanged(object? sender, BufferCapacityState state)
    {
        var (severity, text) = state switch
        {
            BufferCapacityState.Paused  => (Severity.Critical,
                "Local buffer full (size cap or low disk space): collection SUSPENDED. " +
                "No line is lost while the ATM keeps its source files — restore connectivity or free space."),
            BufferCapacityState.Warning => (Severity.Warning,
                "Local buffer above warning threshold (or disk space getting low)."),
            _                           => (Severity.Info, "Local buffer back to normal — collection resumed."),
        };
        RecordAudit(AuditEventType.BufferThresholdExceeded, text, state.ToString(), severity);
    }

    private void OnSourceDataLost(object? sender, string message) =>
        RecordAudit(AuditEventType.LogDataLost, "Unread log data lost with its source file", message, Severity.Critical);

    private void RecordAudit(AuditEventType type, string description, string details, Severity severity)
    {
        // Handlers synchrones : on délègue sans bloquer le thread appelant (collecte ou évaluation)
        _ = Task.Run(async () =>
        {
            try
            {
                await _health.RecordAuditEventAsync(new AuditEvent
                {
                    AtmId = _config.Atm.AtmId,
                    EventType = type,
                    Description = description,
                    Details = details,
                    Severity = severity
                }, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to record audit event {Type}", type);
            }
        });
    }
}
