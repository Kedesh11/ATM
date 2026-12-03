using AtmLogAgent.Core.Models;
using AtmLogAgent.Core.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AtmLogAgent.Tests;

/// <summary>
/// Régression : après perte de la clé de chiffrement (conteneur recréé), le tampon persistant
/// contient des entrées illisibles. Elles ne doivent pas bloquer la transmission des suivantes.
/// </summary>
public sealed class LocalBufferKeyLossTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bufkey-" + Guid.NewGuid().ToString("N"));

    private static AgentConfiguration Config(string keyPath) => new()
    {
        Atm = new AtmIdentity { BankName = "T", Country = "T", City = "T", AtmId = "ATM_T" },
        Transmission = new TransmissionConfig
        {
            Protocol = "SFTP", Host = "t", Port = 22, Username = "t", MaxRetryAttempts = 3
        },
        Security = new SecurityConfig { LocalEncryptionKeyId = keyPath },
        LogDiscovery = new LogDiscoveryConfig(),
        Update = new UpdateConfig { UpdateServerUrl = "https://t" },
        Monitoring = new MonitoringConfig { HeartbeatUrl = "https://t" },
        Retention = new RetentionConfig { BufferedDataRetentionDays = 7 }
    };

    private LocalBufferService NewBuffer(string keyFile)
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("ATMAGENT_DATA_DIR", _dir);
        var enc = new EncryptionService(NullLogger<EncryptionService>.Instance, Path.Combine(_dir, keyFile));
        return new LocalBufferService(Options.Create(Config(Path.Combine(_dir, keyFile))), enc,
            NullLogger<LocalBufferService>.Instance);
    }

    private static LogEntry Entry(string content) => new()
    {
        AtmId = "ATM_T", SourceFilePath = "/l/current.jrn", Content = content,
        Format = LogFormat.Proprietary, RemotePath = "B/C/V/A/ATM_T/2026/01/01/current.jrn"
    };

    [Fact]
    public async Task EntriesEncryptedWithLostKey_ShouldBeAbandoned_AndNotBlockNewOnes()
    {
        var oldBuffer = NewBuffer("old.key");
        await oldBuffer.EnqueueAsync(Entry("10:00:00 ANCIENNE ENTREE"));
        await oldBuffer.EnqueueAsync(Entry("10:00:01 ANCIENNE ENTREE 2"));

        // Même base de données, mais une autre clé (la précédente a disparu avec le conteneur)
        var newBuffer = NewBuffer("new.key");
        await newBuffer.EnqueueAsync(Entry("11:00:00 NOUVELLE ENTREE"));

        var pending = await newBuffer.DequeuePendingEntriesAsync(10);   // ne doit pas lever

        pending.Should().ContainSingle().Which.Content.Should().Be("11:00:00 NOUVELLE ENTREE");

        // Les entrées illisibles sont écartées : plus relues, plus comptées comme en attente
        (await newBuffer.DequeuePendingEntriesAsync(10)).Should().ContainSingle();
        (await newBuffer.GetPendingCountAsync()).Should().Be(1);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* sqlite peut garder un handle */ }
    }
}
