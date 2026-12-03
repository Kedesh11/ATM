using AtmLogAgent.Core.Models;
using AtmLogAgent.Core.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AtmLogAgent.Tests;

/// <summary>
/// Règle de capacité : quand le tampon est plein, on suspend la collecte (positions figées) au lieu
/// de supprimer des lignes ; la reprise est automatique, avec hystérésis. Les lignes restent dans le
/// fichier source de l'ATM, donc rien n'est perdu tant que ce fichier existe.
/// </summary>
public sealed class BufferCapacityTests : IDisposable
{
    private const string Remote = "B/C/P/V/A/ATM_T/2026/01/01/current.jrn";
    private const long MiB = 1024 * 1024;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cap-" + Guid.NewGuid().ToString("N"));

    public BufferCapacityTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("ATMAGENT_DATA_DIR", _dir);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private AgentConfiguration Config(long capMb = 1, long minFreeMb = 0) => new()
    {
        Atm = new AtmIdentity { BankName = "B", Country = "C", Province = "P", City = "V", Agency = "A", AtmId = "ATM_T" },
        Transmission = new TransmissionConfig { Protocol = "SFTP", Host = "t", Port = 22, Username = "t" },
        Security = new SecurityConfig { LocalEncryptionKeyId = "t" },
        LogDiscovery = new LogDiscoveryConfig { FilePatterns = ["*.jrn"], IncludeSubdirectories = false },
        Update = new UpdateConfig { UpdateServerUrl = "https://t" },
        Monitoring = new MonitoringConfig { HeartbeatUrl = "https://t" },
        Retention = new RetentionConfig { MaxLocalBufferSizeMb = capMb, MinFreeDiskMb = minFreeMb }
    };

    private EncryptionService Enc() => new(NullLogger<EncryptionService>.Instance, Path.Combine(_dir, "k.key"));

    private LocalBufferService NewBuffer(long capMb = 1, long minFreeMb = 0, Func<long>? free = null) =>
        new(Options.Create(Config(capMb, minFreeMb)), Enc(), NullLogger<LocalBufferService>.Instance)
        {
            CapacityCheckInterval = TimeSpan.Zero,
            FreeDiskBytesProvider = free ?? (() => long.MaxValue)
        };

    private static string Big(int i) => $"10:00:{i % 60:00} L{i:000} " + new string('x', 100_000);

    private static LogEntry Entry(string content) => new()
    {
        AtmId = "ATM_T", SourceFilePath = "/l/current.jrn", Content = content,
        Format = LogFormat.Proprietary, RemotePath = Remote
    };

    private static async Task Fill(LocalBufferService b, int count)
    {
        for (var i = 0; i < count; i++)
            await b.EnqueueBatchAsync([Entry(Big(i))], "/l/current.jrn", i + 1);
    }

    private static async Task CompleteOldest(LocalBufferService b, int count)
    {
        var batch = (await b.DequeuePendingEntriesAsync(count)).ToList();
        await b.CompleteBatchAsync(Remote, batch.Select(e => e.Id).ToList(), 1);
    }

    // ───────────── Le tampon lui-même ─────────────

    [Fact]
    public async Task UnderCap_HasCapacity()
    {
        var b = NewBuffer();
        await Fill(b, 2);
        (await b.HasCapacityAsync()).Should().BeTrue();
        b.CapacityState.Should().NotBe(BufferCapacityState.Paused);
    }

    [Fact]
    public async Task OverCap_PausesCollection_AndLosesNothing()
    {
        var b = NewBuffer();
        await Fill(b, 12);                                   // ≈ 1,6 Mo > plafond de 1 Mo

        (await b.HasCapacityAsync()).Should().BeFalse();
        b.CapacityState.Should().Be(BufferCapacityState.Paused);
        (await b.DequeuePendingEntriesAsync(100)).Should().HaveCount(12, "aucune ligne en attente n'est supprimée");
    }

    [Fact]
    public async Task Resumes_AutomaticallyOnceTransmittedLinesAreFreed()
    {
        var b = NewBuffer();
        await Fill(b, 12);
        (await b.HasCapacityAsync()).Should().BeFalse();

        await CompleteOldest(b, 12);                         // le réseau est revenu : tout est acquitté

        (await b.HasCapacityAsync()).Should().BeTrue();
        b.CapacityState.Should().Be(BufferCapacityState.Normal);
    }

    [Fact]
    public async Task Hysteresis_StaysPausedBetweenResumeThresholdAndCap()
    {
        var b = NewBuffer();
        await Fill(b, 12);
        (await b.HasCapacityAsync()).Should().BeFalse();

        var cap = MiB;
        var resumeBelow = cap * 80 / 100;
        var sawBand = false;
        for (var i = 0; i < 12; i++)
        {
            await CompleteOldest(b, 1);
            var has = await b.HasCapacityAsync();
            var used = await b.GetBufferSizeBytesAsync();
            if (used >= resumeBelow)
            {
                sawBand = true;
                has.Should().BeFalse($"utilisé={used} ≥ seuil de reprise {resumeBelow} : on reste en pause");
            }
            else
            {
                has.Should().BeTrue($"utilisé={used} < seuil de reprise : la collecte reprend");
                break;
            }
        }
        sawBand.Should().BeTrue("le test doit traverser la zone d'hystérésis");
    }

    [Fact]
    public async Task UnderPressure_PurgesAlreadyTransmittedLines_AndWarns()
    {
        var b = NewBuffer();
        await Fill(b, 8);                                    // ≈ 1,07 Mo : au-dessus de l'alerte
        await CompleteOldest(b, 7);                          // 7 acquittées, 1 en attente

        (await b.HasCapacityAsync()).Should().BeTrue();
        var sizeAfter = await b.GetBufferSizeBytesAsync();
        sizeAfter.Should().BeLessThan(MiB / 2, "les lignes déjà transmises sont purgées sans attendre 7 jours");
        (await b.DequeuePendingEntriesAsync(100)).Should().ContainSingle("la ligne non transmise est conservée");
    }

    [Fact]
    public async Task LowDiskSpace_Pauses_EvenWhenBufferIsSmall_AndResumesWithMargin()
    {
        long free = 100 * MiB;                               // < marge de 1 Go
        var b = NewBuffer(capMb: 500, minFreeMb: 1024, free: () => free);
        await Fill(b, 1);

        (await b.HasCapacityAsync()).Should().BeFalse("un disque presque plein ne doit pas être rempli davantage");

        free = 1100 * MiB;                                   // au-dessus de la marge mais pas de marge+25 %
        (await b.HasCapacityAsync()).Should().BeFalse("hystérésis : pas de reprise à la limite");

        free = 2000 * MiB;
        (await b.HasCapacityAsync()).Should().BeTrue();
    }

    [Fact]
    public async Task StateChanges_RaiseEvents_InOrder()
    {
        var b = NewBuffer();
        var seen = new List<BufferCapacityState>();
        b.CapacityStateChanged += (_, s) => seen.Add(s);

        await Fill(b, 12);
        await b.HasCapacityAsync();                          // → Paused
        await CompleteOldest(b, 12);
        await b.HasCapacityAsync();                          // → Normal

        seen.Should().Equal(BufferCapacityState.Paused, BufferCapacityState.Normal);
    }

    // ───────────── Watcher + tampon plein ─────────────

    private LogWatcherService NewWatcher(LocalBufferService buffer, TimeSpan retry)
    {
        var opts = Options.Create(Config());
        var disc = new LogDiscoveryService(opts, NullLogger<LogDiscoveryService>.Instance);
        return new LogWatcherService(opts, disc, Enc(), NullLogger<LogWatcherService>.Instance, buffer)
        {
            PausedRetryDelay = retry
        };
    }

    private static async Task WaitUntil(Func<bool> cond, int ms = 8000)
    {
        for (var i = 0; i < ms / 50 && !cond(); i++) await Task.Delay(50);
    }

    [Fact]
    public async Task FullBuffer_FreezesPosition_ThenCollectsEveryLineExactlyOnce()
    {
        var logs = Path.Combine(_dir, "logs"); Directory.CreateDirectory(logs);
        var lines = Enumerable.Range(0, 20).Select(Big).ToArray();
        await File.WriteAllTextAsync(Path.Combine(logs, "current.jrn"), string.Join("\r\n", lines) + "\r\n");

        var buffer = NewBuffer();
        var w = NewWatcher(buffer, TimeSpan.FromMilliseconds(150));
        var received = new List<string>();
        w.LogEntryReceived += (_, e) => { lock (received) received.Add(e.Content); };

        await w.StartWatchingAsync(logs);                    // le tampon se remplit avant la fin du fichier
        await WaitUntil(() => buffer.CapacityState == BufferCapacityState.Paused);
        buffer.CapacityState.Should().Be(BufferCapacityState.Paused);
        int frozen; lock (received) frozen = received.Count;
        frozen.Should().BeLessThan(lines.Length, "la lecture est suspendue : le reste attend dans le fichier source");

        // Le réseau revient : tout ce qui est en tampon est acquitté, à plusieurs reprises
        for (var round = 0; round < 40; round++)
        {
            await CompleteOldest(buffer, 100);
            await Task.Delay(100);
            lock (received) if (received.Count == lines.Length) break;
        }
        await Task.Delay(500);
        await w.StopAllAsync(); w.Dispose();

        lock (received) received.Should().Equal(lines, "ni perte ni doublon malgré la pause");
    }

    [Fact]
    public async Task SourceFileDeletedWhilePaused_RaisesDataLoss()
    {
        var logs = Path.Combine(_dir, "logs"); Directory.CreateDirectory(logs);
        var file = Path.Combine(logs, "current.jrn");
        await File.WriteAllTextAsync(file, string.Join("\r\n", Enumerable.Range(0, 20).Select(Big)) + "\r\n");

        var buffer = NewBuffer();
        var w = NewWatcher(buffer, TimeSpan.FromMilliseconds(150));
        var lost = new List<string>();
        w.SourceDataLost += (_, m) => { lock (lost) lost.Add(m); };

        await w.StartWatchingAsync(logs);
        await WaitUntil(() => buffer.CapacityState == BufferCapacityState.Paused);

        File.Delete(file);                                   // l'ATM purge son journal pendant la pause
        await WaitUntil(() => { lock (lost) return lost.Count > 0; });
        await w.StopAllAsync(); w.Dispose();

        lock (lost)
        {
            lost.Should().ContainSingle();
            lost[0].Should().Contain("DATA LOSS").And.Contain("current.jrn");
        }
    }

    [Fact]
    public async Task SourceFileRenamedWhilePaused_IsNotReportedAsLoss_AndIsFullyCollected()
    {
        var logs = Path.Combine(_dir, "logs"); Directory.CreateDirectory(logs);
        var file = Path.Combine(logs, "current.jrn");
        var lines = Enumerable.Range(0, 20).Select(Big).ToArray();
        await File.WriteAllTextAsync(file, string.Join("\r\n", lines) + "\r\n");

        var buffer = NewBuffer();
        var w = NewWatcher(buffer, TimeSpan.FromMilliseconds(150));
        var received = new List<string>(); var lost = new List<string>();
        w.LogEntryReceived += (_, e) => { lock (received) received.Add(e.Content); };
        w.SourceDataLost += (_, m) => { lock (lost) lost.Add(m); };

        await w.StartWatchingAsync(logs);
        await WaitUntil(() => buffer.CapacityState == BufferCapacityState.Paused);

        File.Move(file, Path.Combine(logs, "20260101.jrn"));  // rotation normale pendant la pause
        for (var round = 0; round < 40; round++)
        {
            await CompleteOldest(buffer, 100);
            await Task.Delay(100);
            lock (received) if (received.Count == lines.Length) break;
        }
        await Task.Delay(500);
        await w.StopAllAsync(); w.Dispose();

        lock (lost) lost.Should().BeEmpty();
        lock (received) received.Should().Equal(lines);
    }
}
