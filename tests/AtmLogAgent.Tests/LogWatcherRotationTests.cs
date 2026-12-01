using System.Text;
using AtmLogAgent.Core.Models;
using AtmLogAgent.Core.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AtmLogAgent.Tests;

/// <summary>
/// Régression : rotation current.jrn → YYYYMMDD.jrn et lignes partielles.
/// </summary>
public sealed class LogWatcherRotationTests : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "watcher-" + Guid.NewGuid().ToString("N"));
    private readonly string _data;
    private readonly List<string> _lines = new();
    private readonly LogWatcherService _sut;

    public LogWatcherRotationTests()
    {
        Directory.CreateDirectory(_dir);
        _data = Path.Combine(_dir, "data");
        Directory.CreateDirectory(_data);
        Environment.SetEnvironmentVariable("ATMAGENT_DATA_DIR", _data);

        var cfg = new AgentConfiguration
        {
            Atm = new AtmIdentity { BankName = "BGFI", Country = "GABON", City = "LBV", AtmId = "ATM_001" },
            Transmission = new TransmissionConfig { Protocol = "SFTP", Host = "t", Port = 22, Username = "t" },
            Security = new SecurityConfig { LocalEncryptionKeyId = "t" },
            LogDiscovery = new LogDiscoveryConfig { FilePatterns = ["*.jrn"], IncludeSubdirectories = false },
            Update = new UpdateConfig { UpdateServerUrl = "https://t" },
            Monitoring = new MonitoringConfig { HeartbeatUrl = "https://t" },
            Retention = new RetentionConfig()
        };
        var opts = Options.Create(cfg);
        var enc = new EncryptionService(NullLogger<EncryptionService>.Instance, Path.Combine(_dir, "k.key"));
        var disc = new LogDiscoveryService(opts, NullLogger<LogDiscoveryService>.Instance);
        _sut = new LogWatcherService(opts, disc, enc, NullLogger<LogWatcherService>.Instance);
        _sut.LogEntryReceived += (_, e) => { lock (_lines) _lines.Add(e.Content); };
    }

    private async Task WaitForAsync(int count)
    {
        for (var i = 0; i < 50; i++)
        {
            lock (_lines) if (_lines.Count >= count) return;
            await Task.Delay(100);
        }
    }

    [Fact]
    public async Task Rotation_ShouldNotLoseNorDuplicateLines()
    {
        var current = Path.Combine(_dir, "current.jrn");
        await File.WriteAllTextAsync(current, "10:00:00 A1\r\n10:00:01 A2\r\n10:00:02 A3\r\n");
        await _sut.StartWatchingAsync(_dir);
        await WaitForAsync(3);

        File.Move(current, Path.Combine(_dir, "20260101.jrn"));
        await File.WriteAllTextAsync(current, "00:00:01 B1\r\n"); // plus court que l'ancien fichier
        await WaitForAsync(4);
        await Task.Delay(500);

        lock (_lines) _lines.Should().Equal("10:00:00 A1", "10:00:01 A2", "10:00:02 A3", "00:00:01 B1");
    }

    [Fact]
    public async Task PartialLine_ShouldBeEmittedOnlyOnceComplete()
    {
        var current = Path.Combine(_dir, "current.jrn");
        await File.WriteAllTextAsync(current, "10:00:00 FULL\r\n10:00:01 PAR");
        await _sut.StartWatchingAsync(_dir);
        await WaitForAsync(1);
        await Task.Delay(500);
        lock (_lines) _lines.Should().Equal("10:00:00 FULL");

        await File.AppendAllTextAsync(current, "TIAL\r\n");
        await WaitForAsync(2);
        lock (_lines) _lines.Should().Equal("10:00:00 FULL", "10:00:01 PARTIAL");
    }

    public async ValueTask DisposeAsync()
    {
        await _sut.StopAllAsync();
        _sut.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }
}
