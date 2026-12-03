using System.Text;
using AtmLogAgent.Core.Interfaces;
using AtmLogAgent.Core.Models;
using AtmLogAgent.Core.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AtmLogAgent.Tests;

/// <summary>
/// Exigence : après un crash ou une coupure, ni perte ni doublon.
/// Chaque test simule une interruption à un endroit précis de la chaîne
/// fichier ATM → tampon → serveur distant.
/// </summary>
public sealed class DurableDeliveryTests : IDisposable
{
    private const string Remote = "B/C/P/V/A/ATM_T/2026/01/01/current.jrn";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "durable-" + Guid.NewGuid().ToString("N"));

    public DurableDeliveryTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("ATMAGENT_DATA_DIR", _dir);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static AgentConfiguration Config() => new()
    {
        Atm = new AtmIdentity { BankName = "B", Country = "C", Province = "P", City = "V", Agency = "A", AtmId = "ATM_T" },
        Transmission = new TransmissionConfig { Protocol = "SFTP", Host = "t", Port = 22, Username = "t" },
        Security = new SecurityConfig { LocalEncryptionKeyId = "t" },
        LogDiscovery = new LogDiscoveryConfig { FilePatterns = ["*.jrn"], IncludeSubdirectories = false },
        Update = new UpdateConfig { UpdateServerUrl = "https://t" },
        Monitoring = new MonitoringConfig { HeartbeatUrl = "https://t" },
        Retention = new RetentionConfig()
    };

    private EncryptionService Enc() =>
        new(NullLogger<EncryptionService>.Instance, Path.Combine(_dir, "k.key"));

    /// <summary>Nouvelle instance = « redémarrage de l'agent » sur la même base.</summary>
    private LocalBufferService NewBuffer() =>
        new(Options.Create(Config()), Enc(), NullLogger<LocalBufferService>.Instance);

    private LogWatcherService NewWatcher(IBufferService buffer, string[]? patterns = null)
    {
        var opts = Options.Create(Config());
        var disc = new LogDiscoveryService(opts, NullLogger<LogDiscoveryService>.Instance);
        return new LogWatcherService(opts, disc, Enc(), NullLogger<LogWatcherService>.Instance, buffer);
    }

    private static LogEntry Entry(string content, Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(), AtmId = "ATM_T", SourceFilePath = "/l/current.jrn",
        Content = content, Format = LogFormat.Proprietary, RemotePath = Remote
    };

    private static byte[] Payload(params string[] lines) =>
        Encoding.UTF8.GetBytes(string.Concat(lines.Select(l => l + Environment.NewLine)));

    private static string Text(MemoryStream s) => Encoding.UTF8.GetString(s.ToArray());

    // ───────────── 1. Append distant idempotent ─────────────

    [Fact]
    public void Append_Normal_WritesAtCommittedOffset()
    {
        var remote = new MemoryStream();
        var p = Payload("L1", "L2");

        var (outcome, committed) = IdempotentAppend.Apply(remote, 0, p);

        outcome.Should().Be(AppendOutcome.Written);
        committed.Should().Be(p.Length);
        Text(remote).Should().Be(Encoding.UTF8.GetString(p));
    }

    [Fact]
    public void Append_CrashAfterWriteBeforeAck_DoesNotDuplicate()
    {
        var remote = new MemoryStream();
        var p = Payload("L1", "L2");
        IdempotentAppend.Apply(remote, 0, p);            // écrit… puis l'agent plante avant d'acquitter

        var (outcome, committed) = IdempotentAppend.Apply(remote, 0, p);   // redémarrage : même lot

        outcome.Should().Be(AppendOutcome.AlreadyPresent);
        committed.Should().Be(p.Length);
        Text(remote).Should().Be(Encoding.UTF8.GetString(p), "le lot ne doit être présent qu'une fois");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(11)]
    public void Append_PartialWriteThenRetry_CompletesWithoutDuplicate(int partialBytes)
    {
        var p = Payload("LIGNE-A", "LIGNE-B");
        var remote = new MemoryStream();
        remote.Write(p, 0, Math.Min(partialBytes, p.Length - 1));   // coupure réseau en plein envoi

        var (outcome, committed) = IdempotentAppend.Apply(remote, 0, p);

        outcome.Should().Be(AppendOutcome.Resumed);
        committed.Should().Be(p.Length);
        Text(remote).Should().Be(Encoding.UTF8.GetString(p));
    }

    [Fact]
    public void Append_RetryWithBiggerBatch_DoesNotDuplicateTheAlreadyWrittenPart()
    {
        var remote = new MemoryStream();
        var first = Payload("L1", "L2");
        IdempotentAppend.Apply(remote, 0, first);                    // lot 1 écrit, non acquitté

        var bigger = Payload("L1", "L2", "L3", "L4");                // au redémarrage le lot a grossi
        var (_, committed) = IdempotentAppend.Apply(remote, 0, bigger);

        committed.Should().Be(bigger.Length);
        Text(remote).Should().Be(Encoding.UTF8.GetString(bigger));
    }

    [Fact]
    public void Append_RetryWithSmallerBatch_DoesNotDuplicate_AndNextBatchContinues()
    {
        var remote = new MemoryStream();
        var big = Payload("L1", "L2", "L3");
        IdempotentAppend.Apply(remote, 0, big);                      // écrit 3 lignes, non acquitté

        var small = Payload("L1");
        var (_, c1) = IdempotentAppend.Apply(remote, 0, small);      // relivre seulement L1
        var rest = Payload("L2", "L3", "L4");
        var (_, c2) = IdempotentAppend.Apply(remote, c1, rest);      // la suite

        Text(remote).Should().Be(Encoding.UTF8.GetString(Payload("L1", "L2", "L3", "L4")));
        c2.Should().Be(remote.Length);
    }

    [Fact]
    public void Append_GarbageAfterCommittedOffset_IsTruncatedAndRewritten()
    {
        var remote = new MemoryStream();
        var committedPart = Payload("OK");
        remote.Write(committedPart);
        remote.Write(Encoding.UTF8.GetBytes("XX-GARBAGE"));          // résidu corrompu

        var (outcome, committed) = IdempotentAppend.Apply(remote, committedPart.Length, Payload("NEXT"));

        outcome.Should().Be(AppendOutcome.TruncatedAndRewritten);
        Text(remote).Should().Be(Encoding.UTF8.GetString(Payload("OK", "NEXT")));
        committed.Should().Be(remote.Length);
    }

    [Fact]
    public void Append_RemoteShorterThanCommitted_AppendsAtRealEnd()
    {
        var remote = new MemoryStream();                              // serveur a perdu son fichier
        var (outcome, committed) = IdempotentAppend.Apply(remote, 500, Payload("L9"));

        outcome.Should().Be(AppendOutcome.RemoteShorter);
        committed.Should().Be(remote.Length);
    }

    /// <summary>Quel que soit l'octet où la coupure survient, la reprise donne le même fichier.</summary>
    [Fact]
    public void Append_InterruptedAtEveryByte_AlwaysConvergesToExactlyOneCopy()
    {
        var p = Payload("10:00:00 A", "10:00:01 B", "10:00:02 C");
        for (var cut = 0; cut <= p.Length; cut++)
        {
            var remote = new MemoryStream();
            remote.Write(p, 0, cut);

            IdempotentAppend.Apply(remote, 0, p);
            IdempotentAppend.Apply(remote, 0, p);   // et une 2e reprise, par sécurité

            Text(remote).Should().Be(Encoding.UTF8.GetString(p), $"coupure à l'octet {cut}");
        }
    }

    // ───────────── 2. Atomicité du tampon ─────────────

    [Fact]
    public async Task EnqueueBatch_WritesLinesAndPositionTogether()
    {
        var buffer = NewBuffer();
        await buffer.EnqueueBatchAsync([Entry("L1"), Entry("L2")], "/l/current.jrn", 42);

        var restarted = NewBuffer();                                  // redémarrage
        (await restarted.DequeuePendingEntriesAsync(10)).Should().HaveCount(2);
        (await restarted.LoadFilePositionsAsync())["/l/current.jrn"].Should().Be(42);
    }

    [Fact]
    public async Task EnqueueBatch_FailureMidBatch_PersistsNothing_NotEvenThePosition()
    {
        var buffer = NewBuffer();
        var dup = Guid.NewGuid();
        await buffer.EnqueueBatchAsync([Entry("OLD", dup)], "/l/current.jrn", 10);

        // 2e entrée = clé primaire déjà présente → la transaction doit être annulée en entier
        var act = () => buffer.EnqueueBatchAsync([Entry("NEW-1"), Entry("NEW-2", dup)], "/l/current.jrn", 99);
        await act.Should().ThrowAsync<Exception>();

        var pending = await NewBuffer().DequeuePendingEntriesAsync(10);
        pending.Select(e => e.Content).Should().Equal("OLD");
        (await NewBuffer().LoadFilePositionsAsync())["/l/current.jrn"].Should().Be(10,
            "la position ne doit pas avancer si les lignes ne sont pas enregistrées");
    }

    [Fact]
    public async Task CompleteBatch_UpdatesStatusAndRemoteOffsetTogether()
    {
        var buffer = NewBuffer();
        var e1 = Entry("L1"); var e2 = Entry("L2");
        await buffer.EnqueueBatchAsync([e1, e2], "/l/current.jrn", 20);

        await buffer.CompleteBatchAsync(Remote, [e1.Id, e2.Id], 123);

        var restarted = NewBuffer();
        (await restarted.DequeuePendingEntriesAsync(10)).Should().BeEmpty();
        (await restarted.GetRemoteCommittedBytesAsync(Remote)).Should().Be(123);
    }

    [Fact]
    public async Task InitRemoteStream_DoesNotOverwriteAnExistingOffset()
    {
        var buffer = NewBuffer();
        await buffer.InitRemoteStreamAsync(Remote, 10);
        await buffer.InitRemoteStreamAsync(Remote, 999);
        (await buffer.GetRemoteCommittedBytesAsync(Remote)).Should().Be(10);
    }

    [Fact]
    public async Task Dequeue_ReturnsEntriesInInsertionOrder()
    {
        var buffer = NewBuffer();
        for (var i = 0; i < 30; i++)
            await buffer.EnqueueBatchAsync([Entry($"L{i:00}")], "/l/current.jrn", i);

        (await buffer.DequeuePendingEntriesAsync(100)).Select(e => e.Content)
            .Should().Equal(Enumerable.Range(0, 30).Select(i => $"L{i:00}"));
    }

    // ───────────── 3. Watcher + tampon : redémarrage ─────────────

    private async Task WaitUntil(Func<Task<bool>> cond)
    {
        for (var i = 0; i < 60; i++) { if (await cond()) return; await Task.Delay(100); }
    }

    [Fact]
    public async Task Restart_AfterCrash_NeitherLosesNorDuplicatesLines()
    {
        var logs = Path.Combine(_dir, "logs"); Directory.CreateDirectory(logs);
        var file = Path.Combine(logs, "current.jrn");
        await File.WriteAllTextAsync(file, "10:00:00 A1\r\n10:00:01 A2\r\n");

        var buffer1 = NewBuffer();
        var w1 = NewWatcher(buffer1);
        await w1.StartWatchingAsync(logs);
        await WaitUntil(async () => (await buffer1.GetPendingCountAsync()) >= 2);
        // « crash » : on abandonne w1 sans arrêt propre ni sauvegarde, puis l'ATM continue d'écrire
        w1.Dispose();
        await File.AppendAllTextAsync(file, "10:00:02 A3\r\n10:00:03 A4\r\n");

        var buffer2 = NewBuffer();                                    // redémarrage de l'agent
        var w2 = NewWatcher(buffer2);
        await w2.StartWatchingAsync(logs);
        await WaitUntil(async () => (await buffer2.GetPendingCountAsync()) >= 4);
        await Task.Delay(500);
        await w2.StopAllAsync(); w2.Dispose();

        (await NewBuffer().DequeuePendingEntriesAsync(100)).Select(e => e.Content)
            .Should().Equal("10:00:00 A1", "10:00:01 A2", "10:00:02 A3", "10:00:03 A4");
    }

    /// <summary>Tampon qui échoue au 1er lot : la position ne doit pas avancer, le lot doit être relu.</summary>
    private sealed class FlakyBuffer(IBufferService inner) : IBufferService
    {
        public int Failures;
        public Task EnqueueBatchAsync(IReadOnlyList<LogEntry> e, string f, long p, CancellationToken ct = default)
        {
            if (Failures > 0) { Failures--; throw new IOException("disque plein (simulé)"); }
            return inner.EnqueueBatchAsync(e, f, p, ct);
        }
        public Task<bool> HasCapacityAsync(CancellationToken ct = default) => inner.HasCapacityAsync(ct);
        public BufferCapacityState CapacityState => inner.CapacityState;
        public event EventHandler<BufferCapacityState>? CapacityStateChanged { add { } remove { } }
        public Task EnqueueAsync(LogEntry e, CancellationToken ct = default) => inner.EnqueueAsync(e, ct);
        public Task<IReadOnlyDictionary<string, long>> LoadFilePositionsAsync(CancellationToken ct = default) => inner.LoadFilePositionsAsync(ct);
        public void ReplaceFilePositions(IReadOnlyDictionary<string, long?> c) => inner.ReplaceFilePositions(c);
        public Task<long?> GetRemoteCommittedBytesAsync(string r, CancellationToken ct = default) => inner.GetRemoteCommittedBytesAsync(r, ct);
        public Task InitRemoteStreamAsync(string r, long b, CancellationToken ct = default) => inner.InitRemoteStreamAsync(r, b, ct);
        public Task CompleteBatchAsync(string r, IReadOnlyList<Guid> ids, long b, CancellationToken ct = default) => inner.CompleteBatchAsync(r, ids, b, ct);
        public Task EnqueueFileAsync(FileSyncRecord r, CancellationToken ct = default) => inner.EnqueueFileAsync(r, ct);
        public Task<IReadOnlyList<LogEntry>> DequeuePendingEntriesAsync(int m, CancellationToken ct = default) => inner.DequeuePendingEntriesAsync(m, ct);
        public Task<IReadOnlyList<FileSyncRecord>> DequeuePendingFilesAsync(int m, CancellationToken ct = default) => inner.DequeuePendingFilesAsync(m, ct);
        public Task MarkEntryCompletedAsync(Guid id, CancellationToken ct = default) => inner.MarkEntryCompletedAsync(id, ct);
        public Task MarkEntryFailedAsync(Guid id, string m, CancellationToken ct = default) => inner.MarkEntryFailedAsync(id, m, ct);
        public Task MarkFileCompletedAsync(Guid id, string c, CancellationToken ct = default) => inner.MarkFileCompletedAsync(id, c, ct);
        public Task<long> GetBufferSizeBytesAsync(CancellationToken ct = default) => inner.GetBufferSizeBytesAsync(ct);
        public Task<long> GetPendingCountAsync(CancellationToken ct = default) => inner.GetPendingCountAsync(ct);
        public Task PurgeExpiredDataAsync(CancellationToken ct = default) => inner.PurgeExpiredDataAsync(ct);
    }

    [Fact]
    public async Task BufferFailure_DoesNotAdvancePosition_AndLinesAreRetriedExactlyOnce()
    {
        var logs = Path.Combine(_dir, "logs"); Directory.CreateDirectory(logs);
        var file = Path.Combine(logs, "current.jrn");
        await File.WriteAllTextAsync(file, "10:00:00 A1\r\n10:00:01 A2\r\n");

        var real = NewBuffer();
        var flaky = new FlakyBuffer(real) { Failures = 1 };
        var w = NewWatcher(flaky);
        var act = () => w.StartWatchingAsync(logs);   // le rattrapage initial échoue une fois
        await act.Should().ThrowAsync<IOException>();
        (await real.GetPendingCountAsync()).Should().Be(0);

        await File.AppendAllTextAsync(file, "10:00:02 A3\r\n");      // un nouvel événement relit tout
        await w.StartWatchingAsync(logs);
        await WaitUntil(async () => (await real.GetPendingCountAsync()) >= 3);
        await Task.Delay(500);
        await w.StopAllAsync(); w.Dispose();

        (await NewBuffer().DequeuePendingEntriesAsync(100)).Select(e => e.Content)
            .Should().Equal("10:00:00 A1", "10:00:01 A2", "10:00:02 A3");
    }

    [Fact]
    public async Task Rename_PersistsPosition_SoArchiveIsNotReadAgainAfterRestart()
    {
        var logs = Path.Combine(_dir, "logs"); Directory.CreateDirectory(logs);
        var current = Path.Combine(logs, "current.jrn");
        await File.WriteAllTextAsync(current, "10:00:00 A1\r\n10:00:01 A2\r\n");

        var b1 = NewBuffer();
        var w1 = NewWatcher(b1);
        await w1.StartWatchingAsync(logs);
        await WaitUntil(async () => (await b1.GetPendingCountAsync()) >= 2);

        File.Move(current, Path.Combine(logs, "20260101.jrn"));      // rotation de minuit
        await File.WriteAllTextAsync(current, "00:00:01 B1\r\n");
        await WaitUntil(async () => (await b1.GetPendingCountAsync()) >= 3);
        await Task.Delay(500);
        w1.Dispose();                                                 // crash

        var b2 = NewBuffer();
        var w2 = NewWatcher(b2);
        await w2.StartWatchingAsync(logs);                            // rattrapage complet au redémarrage
        await Task.Delay(800);
        await w2.StopAllAsync(); w2.Dispose();

        (await NewBuffer().DequeuePendingEntriesAsync(100)).Select(e => e.Content)
            .Should().Equal("10:00:00 A1", "10:00:01 A2", "00:00:01 B1");
    }

    // ───────────── 4. Bout en bout : fichier → tampon → serveur ─────────────

    /// <summary>Serveur distant simulé ; peut « planter » après l'écriture, avant l'acquittement local.</summary>
    private sealed class FakeServer : ITransmissionService
    {
        public readonly MemoryStream File = new();
        public bool CrashAfterWriteOnce;
        public Task<long> GetRemoteSizeAsync(string r, CancellationToken ct = default) => Task.FromResult(File.Length);
        public Task<long> AppendBatchAsync(string r, IReadOnlyList<string> lines, long committed, CancellationToken ct = default)
        {
            var (_, nc) = IdempotentAppend.Apply(File, committed, Payload(lines.ToArray()));
            if (CrashAfterWriteOnce) { CrashAfterWriteOnce = false; throw new IOException("coupure après écriture (simulée)"); }
            return Task.FromResult(nc);
        }
        public Task<bool> TransmitEntryAsync(LogEntry e, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<FileTransmissionResult> TransmitFileAsync(FileSyncRecord r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> TestConnectivityAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> VerifyRemoteChecksumAsync(string r, string c, CancellationToken ct = default) => Task.FromResult(true);
    }

    /// <summary>Même séquence que TransmissionWorker : offset → append idempotent → acquittement atomique.</summary>
    private static async Task DrainOnce(IBufferService buffer, ITransmissionService server)
    {
        foreach (var group in (await buffer.DequeuePendingEntriesAsync(500)).GroupBy(e => e.RemotePath!))
        {
            var batch = group.ToList();
            var committed = await buffer.GetRemoteCommittedBytesAsync(group.Key);
            if (committed is null)
            {
                committed = await server.GetRemoteSizeAsync(group.Key);
                await buffer.InitRemoteStreamAsync(group.Key, committed.Value);
            }
            var nc = await server.AppendBatchAsync(group.Key, batch.Select(e => e.Content).ToList(), committed.Value);
            await buffer.CompleteBatchAsync(group.Key, batch.Select(e => e.Id).ToList(), nc);
        }
    }

    [Fact]
    public async Task EndToEnd_CrashAfterServerWrite_DeliversEveryLineExactlyOnce()
    {
        var server = new FakeServer { CrashAfterWriteOnce = true };
        var buffer = NewBuffer();
        var lines = Enumerable.Range(0, 200).Select(i => $"10:{i / 60:00}:{i % 60:00} LIGNE-{i}").ToArray();
        for (var i = 0; i < lines.Length; i += 50)
            await buffer.EnqueueBatchAsync(lines.Skip(i).Take(50).Select(l => Entry(l)).ToList(), "/l/current.jrn", i + 50);

        try { await DrainOnce(buffer, server); } catch (IOException) { }   // crash : écrit mais non acquitté
        buffer = NewBuffer();                                              // redémarrage
        await DrainOnce(buffer, server);
        await DrainOnce(buffer, server);                                   // un cycle de plus ne change rien

        Text(server.File).Should().Be(Encoding.UTF8.GetString(Payload(lines)));
        (await buffer.GetPendingCountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task EndToEnd_LegacyRemoteFile_IsNeverOverwrittenOrTruncated()
    {
        // Installation antérieure à ce mécanisme : le serveur contient déjà des données, aucun offset connu
        var server = new FakeServer();
        server.File.Write(Payload("ANCIEN-1", "ANCIEN-2"));
        var buffer = NewBuffer();
        await buffer.EnqueueBatchAsync([Entry("NOUVEAU")], "/l/current.jrn", 10);

        await DrainOnce(buffer, server);

        Text(server.File).Should().Be(Encoding.UTF8.GetString(Payload("ANCIEN-1", "ANCIEN-2", "NOUVEAU")));
    }
}
