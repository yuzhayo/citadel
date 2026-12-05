using System.Text.Json;
using CitadelBridge;
using Module.Agentrouter.SharedLogic;
using Xunit;

namespace Module.Agentrouter.Tests;

public sealed class AgentProxyPoolStoreTests
{
    [Fact]
    public void CopiedReplacement_PreservesManualMembershipAndSurvivesRestart()
    {
        using var fixture = new PoolFixture();
        var store = fixture.Store;
        var first = PoolFixture.Endpoint("http://u:p@gateway.test:8080");
        var second = PoolFixture.Endpoint("http://other:p@gateway.test:8080");
        store.ReplaceCopied([PoolFixture.Row(first)], 123);
        Assert.Equal(2, store.AddManual([first, second]));
        store.ReplaceCopied([], 124);

        var state = new AgentProxyPoolStore(fixture.StatePath).Read();

        Assert.Empty(state.Copied);
        Assert.Equal(2, state.Manual.Count);
        Assert.Equal(124, state.SourceRevision);
        Assert.NotNull(state.CopiedAtUtc);
    }

    [Fact]
    public void ManualDuplicate_IsNotWrittenAgain()
    {
        using var fixture = new PoolFixture();
        var endpoint = PoolFixture.Endpoint("http://User:Pass@gateway.test:8080");
        Assert.Equal(1, fixture.Store.AddManual([endpoint, endpoint]));
        var before = File.ReadAllBytes(fixture.StatePath);
        File.SetLastWriteTimeUtc(fixture.StatePath, DateTime.UnixEpoch.AddDays(10));

        Assert.Equal(0, fixture.Store.AddManual([endpoint]));
        Assert.Equal(before, File.ReadAllBytes(fixture.StatePath));
        Assert.Equal(DateTime.UnixEpoch.AddDays(10), File.GetLastWriteTimeUtc(fixture.StatePath));
    }

    [Theory]
    [InlineData("broken JSON")]
    [InlineData("{\"schema\":999,\"copied\":[],\"manual\":[]}")]
    [InlineData("{}")]
    public void CorruptState_IsReportedAndNeverOverwritten(string document)
    {
        using var fixture = new PoolFixture();
        File.WriteAllText(fixture.StatePath, document);

        Assert.ThrowsAny<Exception>(() => fixture.Store.Read());
        Assert.ThrowsAny<Exception>(() => fixture.Store.AddManual([PoolFixture.Endpoint("http://host.test:8080")]));
        Assert.Equal(document, File.ReadAllText(fixture.StatePath));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.tmp"));
    }

    [Fact]
    public void FailedReplacement_PreservesLastGoodDocumentAndRemovesStagingFile()
    {
        using var fixture = new PoolFixture();
        fixture.Store.AddManual([PoolFixture.Endpoint("http://one.test:8080")]);
        var before = File.ReadAllBytes(fixture.StatePath);
        using (new FileStream(fixture.StatePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = Record.Exception(() => fixture.Store.ReplaceCopied(
                [PoolFixture.Row(PoolFixture.Endpoint("http://two.test:8080"))], 1));
            Assert.True(error is IOException or UnauthorizedAccessException);
        }
        Assert.Equal(before, File.ReadAllBytes(fixture.StatePath));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.tmp"));
    }

    [Fact]
    public void FiftyEightCredentialsAtOneGateway_AreFiftyEightIdentities()
    {
        using var fixture = new PoolFixture();
        var endpoints = Enumerable.Range(1, 58)
            .Select(i => PoolFixture.Endpoint($"http://user{i}:Pass{i}@gateway.test:8080")).ToArray();

        Assert.Equal(58, fixture.Store.AddManual(endpoints));
        var saved = new AgentProxyPoolStore(fixture.StatePath).Read();

        Assert.Equal(58, saved.Manual.Count);
        Assert.Equal(58, saved.Manual.Select(row => row.Endpoint.Canonical).Distinct(StringComparer.Ordinal).Count());
        Assert.All(saved.Manual, row => Assert.Equal(ProxyHealthState.Unknown, row.Health));
    }
}

internal sealed class PoolFixture : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "agentrouter-pool-" + Guid.NewGuid());
    public string StatePath => Path.Combine(Root, "proxy-pool.json");
    public AgentProxyPoolStore Store { get; }

    public PoolFixture()
    {
        Directory.CreateDirectory(Root);
        Store = new AgentProxyPoolStore(StatePath);
    }

    public static ProxyEndpoint Endpoint(string value)
    {
        Assert.True(ProxyPoolContract.TryParse(value, null, out var endpoint));
        return endpoint;
    }

    public static AgentProxyRow Row(ProxyEndpoint endpoint) => new(
        endpoint, ProxyHealthState.Healthy, 10, DateTimeOffset.UtcNow, "OK", "source-account");

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
