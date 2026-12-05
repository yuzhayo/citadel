using CitadelBridge;
using Module.Agentrouter.Features.Proxy;
using Module.Agentrouter.SharedLogic;
using Xunit;

namespace Module.Agentrouter.Tests;

public sealed class AgentProxyImportTests
{
    [Fact]
    public void LocalReload_DoesNotReadCitadelOrCreateLocalState()
    {
        using var fixture = new PoolFixture();
        var pool = new AgentProxyPool(fixture.Store);

        pool.Reload();

        Assert.Empty(pool.Rows);
        Assert.False(File.Exists(fixture.StatePath));
    }

    [Fact]
    public void ExplicitReload_CopiesMetadataPreservesManualAndDoesNotChangeProducer()
    {
        using var fixture = new PoolFixture();
        var source = CreateSource(fixture, "http://user:Pass@source.test:8080");
        var endpoint = PoolFixture.Endpoint("http://user:Pass@source.test:8080");
        File.WriteAllText(ProxyPoolHealthContract.HealthPathFor(source),
            ProxyPoolHealthContract.Serialize([new ProxyHealthRecord(
                ProxyPoolHealthContract.EndpointKey(endpoint), ProxyHealthState.Healthy, 42,
                DateTimeOffset.UnixEpoch, "OK")]));
        File.WriteAllText(ProxyPoolOriginContract.OriginsPathFor(source),
            ProxyPoolOriginContract.Serialize([(endpoint, new ProxyPoolOrigin("webshare", "account-one"))], [endpoint]));
        var producerFiles = Directory.GetFiles(Path.GetDirectoryName(source)!)
            .ToDictionary(path => path, File.ReadAllBytes);
        fixture.Store.AddManual([endpoint, PoolFixture.Endpoint("http://manual.test:8080")]);
        var service = new AgentProxyImportService(fixture.Store, source);

        service.CopyCitadelPool();
        service.CopyCitadelPool();
        var pool = new AgentProxyPool(fixture.Store);
        pool.Reload();

        Assert.Equal(2, pool.Rows.Count);
        var copied = Assert.Single(pool.Rows, row => row.IsCopied);
        Assert.True(copied.IsManual);
        Assert.Equal(42, copied.LatencyMilliseconds);
        Assert.Equal(DateTimeOffset.UnixEpoch, copied.CheckedAtUtc);
        Assert.Equal("account-one", copied.OriginAccountId);
        foreach (var file in producerFiles) Assert.Equal(file.Value, File.ReadAllBytes(file.Key));

        File.WriteAllText(source, "http://new.test:8080");
        pool.Reload();
        Assert.DoesNotContain(pool.Rows, row => row.Endpoint.Host == "new.test");
        service.CopyCitadelPool();
        pool.Reload();
        Assert.Equal(3, pool.Rows.Count);
        Assert.Equal(2, pool.Rows.Count(row => row.IsManual));
    }

    [Fact]
    public void MissingOrMalformedSource_DoesNotOverwriteLastCopy()
    {
        using var fixture = new PoolFixture();
        fixture.Store.ReplaceCopied([PoolFixture.Row(PoolFixture.Endpoint("http://saved.test:8080"))], 1);
        var before = File.ReadAllBytes(fixture.StatePath);
        var source = Path.Combine(fixture.Root, "missing.txt");
        var service = new AgentProxyImportService(fixture.Store, source);

        Assert.ThrowsAny<IOException>(() => service.CopyCitadelPool());
        File.WriteAllText(source, "http://good.test:8080\nbad-private-proxy-line");
        var error = Assert.Throws<InvalidDataException>(() => service.CopyCitadelPool());
        Assert.DoesNotContain("bad-private", error.Message);
        Assert.Equal(before, File.ReadAllBytes(fixture.StatePath));
    }

    [Fact]
    public void ValidEmptySource_ClearsOnlyCopiedMembership()
    {
        using var fixture = new PoolFixture();
        fixture.Store.ReplaceCopied([PoolFixture.Row(PoolFixture.Endpoint("http://saved.test:8080"))], 1);
        fixture.Store.AddManual([PoolFixture.Endpoint("http://manual.test:8080")]);
        var source = CreateSource(fixture, "");

        new AgentProxyImportService(fixture.Store, source).CopyCitadelPool();

        Assert.Empty(fixture.Store.Read().Copied);
        Assert.Single(fixture.Store.Read().Manual);
    }

    [Fact]
    public void ChangingSource_StopsAfterOneRetryAndPreservesSavedCopy()
    {
        using var fixture = new PoolFixture();
        fixture.Store.ReplaceCopied([PoolFixture.Row(PoolFixture.Endpoint("http://saved.test:8080"))], 1);
        var before = File.ReadAllBytes(fixture.StatePath);
        var source = CreateSource(fixture, "http://source.test:8080");
        var reads = 0;
        var service = new AgentProxyImportService(fixture.Store, source, () =>
        {
            reads++;
            return ProxyPoolContract.ParseLines([$"http://source{reads}.test:8080"]) with { Revision = reads };
        });

        Assert.Throws<IOException>(() => service.CopyCitadelPool());

        Assert.Equal(4, reads);
        Assert.Equal(before, File.ReadAllBytes(fixture.StatePath));
    }

    [Fact]
    public void StaleMetadata_IsNotAttachedToNewCopiedEndpoints()
    {
        using var fixture = new PoolFixture();
        var old = PoolFixture.Endpoint("http://user:old@gateway.test:8080");
        var source = CreateSource(fixture, "http://user:new@gateway.test:8080");
        File.WriteAllText(ProxyPoolOriginContract.OriginsPathFor(source),
            ProxyPoolOriginContract.Serialize([(old, new ProxyPoolOrigin("webshare", "old-account"))], [old]));

        new AgentProxyImportService(fixture.Store, source).CopyCitadelPool();

        var saved = Assert.Single(fixture.Store.Read().Copied);
        Assert.Null(saved.OriginAccountId);
        Assert.Null(saved.CheckedAtUtc);
        Assert.Equal(ProxyHealthState.Unknown, saved.Health);
    }

    [Fact]
    public void SavedRoute_IsRetainedOutsidePoolAndRandomEmptyIsRefused()
    {
        using var fixture = new PoolFixture();
        var pool = new AgentProxyPool(fixture.Store);
        pool.Reload();
        const string selected = "http://User:private-pass@saved.test:8080";

        var choices = pool.Choices(selected);

        var choice = Assert.Single(choices, item => item.Value == selected);
        Assert.DoesNotContain("private-pass", choice.Label);
        Assert.Equal(selected, pool.Resolve(selected));
        Assert.Empty(pool.Rows);
        Assert.Throws<InvalidOperationException>(() => pool.Resolve("Random"));
        Assert.Null(pool.Resolve("No proxy"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Paste_FiftyEightCredentials_SavesAndDeduplicates(bool urlFormat)
    {
        using var fixture = new PoolFixture();
        var service = new AgentProxyImportService(fixture.Store);
        var text = string.Join("\r\n", Enumerable.Range(1, 58).Select(i => urlFormat
            ? $"http://user{i}:Pass{i}@gateway.test:8080"
            : $"gateway.test:8080:user{i}:Pass{i}"));

        var first = service.AddFromPaste(text);
        var again = service.AddFromPaste(text);

        Assert.Equal(58, first.Added);
        Assert.Equal(0, first.Duplicates);
        Assert.Equal(0, again.Added);
        Assert.Equal(58, again.Duplicates);
        Assert.Equal(58, new AgentProxyPoolStore(fixture.StatePath).Read().Rows.Count);
    }

    [Fact]
    public void Paste_PreservesCredentialCharactersAndEquivalentFormsDeduplicate()
    {
        using var fixture = new PoolFixture();
        var service = new AgentProxyImportService(fixture.Store);

        var result = service.AddFromPaste(
            "\r\ngateway.test:8080:User@zone:Pass:p%40 \r\nhttp://User%40zone:Pass%3Ap%2540%20@gateway.test:8080\n");

        Assert.Equal(1, result.Added);
        Assert.Equal(1, result.Duplicates);
        var row = Assert.Single(fixture.Store.Read().Rows);
        Assert.Equal("User@zone", row.Endpoint.Username);
        Assert.Equal("Pass:p%40 ", row.Endpoint.Password);
        Assert.DoesNotContain("Pass", AgentProxyPool.Label(row.Endpoint));
    }

    [Theory]
    [InlineData("gateway.test:0:User:secret")]
    [InlineData("gateway.test:8080::secret")]
    [InlineData("not-a-proxy-secret")]
    [InlineData("2001:db8::1:1080")]
    public void Paste_InvalidLine_PreventsEntireWriteAndRetainsExistingState(string invalid)
    {
        using var fixture = new PoolFixture();
        fixture.Store.AddManual([PoolFixture.Endpoint("http://saved.test:8080")]);
        var before = File.ReadAllBytes(fixture.StatePath);

        var error = Assert.Throws<InvalidDataException>(() =>
            new AgentProxyImportService(fixture.Store).AddFromPaste("http://good.test:8080\n" + invalid));

        Assert.Contains("Line 2", error.Message);
        Assert.DoesNotContain("secret", error.Message);
        Assert.Equal(before, File.ReadAllBytes(fixture.StatePath));
    }

    [Fact]
    public void EmptyPaste_DoesNotCreateState()
    {
        using var fixture = new PoolFixture();
        Assert.Throws<InvalidDataException>(() => new AgentProxyImportService(fixture.Store).AddFromPaste("\r\n  \r\n"));
        Assert.False(File.Exists(fixture.StatePath));
    }

    private static string CreateSource(PoolFixture fixture, string text)
    {
        var folder = Path.Combine(fixture.Root, "producer");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "proxy.txt");
        File.WriteAllText(path, text);
        return path;
    }
}
