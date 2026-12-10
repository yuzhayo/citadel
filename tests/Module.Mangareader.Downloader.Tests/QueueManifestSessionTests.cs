using System.IO;
using System.Text.Json.Nodes;
using Module.Mangareader.Features.Downloader;
using Module.Mangareader.Features.Downloader.Queue;
using Module.Mangareader.Features.Downloader.Sources.Comix;
using Module.Mangareader.ShareLogic;
using Module.Mangareader.Sources;

namespace Module.Mangareader.Downloader.Tests;

public sealed class QueueManifestSessionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Citadel.QueueManifest.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ComixManifestCannotStartItsOwnBrowserWhileDownloaderIsInactive()
    {
        Directory.CreateDirectory(_root);
        var poolPath = Path.Combine(_root, "pool.txt");
        File.WriteAllText(poolPath, "http://proxy.test:80");
        var pool = new ProxyPoolAdapter("test", poolPath) { Enabled = true };
        var opened = 0;
        using var downloader = new DownloaderPyHostClient(_root, pool, (_, _) =>
        {
            opened++;
            return Task.FromResult(new JsonObject { ["session"] = "unexpected" });
        }, (_, _, _) => throw new InvalidOperationException("Manifest must wait for the existing browser."));
        var source = new ComixSource(downloader);

        await Assert.ThrowsAsync<ComixContractException>(() => source.GetManifestAsync(Chapter(), CancellationToken.None));

        Assert.Equal(0, opened);
        Assert.False(downloader.HasSession);
        Assert.Empty(pool.Reservations.Snapshot());
    }

    [Fact]
    public void APreviouslySavedManifestIsStillCheckedForIdentityAndIntegrity()
    {
        Directory.CreateDirectory(_root);
        var manifest = ComixSource.ReadManifest(JsonNode.Parse("""
            { "pages": { "items": [{ "url": "https://images.test/1.jpg" }] } }
            """)!.AsObject(), Chapter());

        var store = new QueueManifestStore(Path.Combine(_root, "manifest.json"));
        store.Write(manifest);
        Assert.Equal(manifest.ManifestHash, store.Read(Chapter())!.ManifestHash);
        Assert.Null(store.Read(Chapter() with { ChapterId = "different" }));
        File.WriteAllText(Path.Combine(_root, "manifest.json"), File.ReadAllText(Path.Combine(_root, "manifest.json")).Replace("images.test", "altered.test"));
        Assert.Null(store.Read(Chapter()));
        File.WriteAllText(Path.Combine(_root, "manifest.json"), "{\"Schema\":1,\"Hash\":\"invalid\",\"Manifest\":null}");
        Assert.Null(store.Read(Chapter()));
    }

    private static RemoteChapterIdentity Chapter() => new("comix",
        new RemoteTitleIdentity("comix", "title", "hid", ""), "chapter", "1", new RemoteGroupIdentity("comix", "group"));
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
