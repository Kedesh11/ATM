using AtmLogAgent.Core.Services;
using FluentAssertions;
using Xunit;

namespace AtmLogAgent.Tests;

public sealed class RebaseRemotePathTests
{
    private const string NewBase = "UBA/CAMEROUN/LITTORAL/DOUALA/AKWA/ATM-UBA-0001";

    [Theory]
    [InlineData("UBA/CAMEROUN/DOUALA/ATM-UBA-0001/2026/12/03/current.jrn")]                   // avant l'agence
    [InlineData("UBA/CAMEROUN/DOUALA/AKWA/ATM-UBA-0001/2026/12/03/current.jrn")]              // avant la province
    [InlineData("UBA/CAMEROUN/LITTORAL/DOUALA/AKWA/ATM-UBA-0001/2026/12/03/current.jrn")]     // déjà à jour
    public void Rebase_ShouldMoveQueuedPathToCurrentHierarchy(string queued)
    {
        LocalBufferService.RebaseRemotePath(queued, NewBase)
            .Should().Be(NewBase + "/2026/12/03/current.jrn");
    }

    [Theory]
    [InlineData("current.jrn")]
    [InlineData("a/b/c/d")]
    public void Rebase_ShouldLeaveUnrecognizedPathUntouched(string queued)
    {
        LocalBufferService.RebaseRemotePath(queued, NewBase).Should().Be(queued);
    }
}
