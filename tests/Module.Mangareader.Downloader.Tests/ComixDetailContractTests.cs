using System.IO;
using System.Text.Json.Nodes;
using CitadelBridge;
using Module.Mangareader.Features.Downloader;
using Module.Mangareader.Features.Downloader.Catalog;
using Module.Mangareader.Features.Downloader.FilterSearch;
using Module.Mangareader.Features.Downloader.Sources;
using Module.Mangareader.Sources;
using Module.Mangareader.Features.Downloader.Sources.Comix;
using Module.Mangareader.ShareLogic;

namespace Module.Mangareader.Downloader.Tests;

/// <summary>
/// The detail, group, chapter and manifest contracts, frozen from payloads
/// captured live on 2026-09-05 through the page's own Axios client (which is what
/// decrypts them — the raw network body for chapters arrives as <c>{"e":…}</c>).
/// Each test is one real contract, transcribed and trimmed, not an assumed shape.
/// </summary>
public sealed class ComixDetailContractTests
{
    private static readonly RemoteTitleIdentity Title = new(
        "comix", "119397", "50xj7", "/title/50xj7-lucky-bitch");

    /// <summary>Captured <c>GET /api/v1/manga/50xj7</c>, trimmed.</summary>
    private const string DetailPayload = """
    {
      "id": 119397,
      "hid": "50xj7",
      "title": "Lucky Bitch",
      "altTitles": ["Lucky Beach", "\ub7ed\ud0a4\ube44\uce58"],
      "type": "manhwa",
      "status": "releasing",
      "originalLanguage": "ko",
      "year": 2026,
      "contentRating": "safe",
      "poster": {
        "medium": "https://static.comix.ws/9e8f/i/a/97/6a57b776ce3ac@280.jpg",
        "large": "https://static.comix.ws/9e8f/i/a/97/6a57b776ce3ac.jpg"
      },
      "latestChapter": 20,
      "hasChapters": true,
      "synopsis": "Jeong-im, a girl raised in a remote seaside village, finally snaps.",
      "url": "/title/50xj7-lucky-bitch",
      "firstChapterUrl": "/title/50xj7-lucky-bitch/10913444-chapter-1",
      "latestChapterUrl": "/title/50xj7-lucky-bitch/11312240-chapter-20",
      "genres": [
        { "id": 11, "title": "Drama", "slug": "drama" },
        { "id": 87267, "title": "Mature", "slug": "mature" }
      ],
      "demographics": [{ "id": 3, "title": "Josei", "slug": "josei" }],
      "formats": [{ "id": 93170, "title": "Long Strip", "slug": "long-strip" }],
      "tags": [],
      "authors": [
        { "id": 1108, "title": "MAJOR", "slug": "major" },
        { "id": 7704, "title": "Yaksu", "slug": "yaksu" }
      ],
      "artists": [{ "id": 7705, "title": "Yaksu", "slug": "yaksu" }]
    }
    """;

    /// <summary>
    /// Captured <c>GET /api/v1/manga/50xj7/chapters?order[number]=desc</c>: two
    /// groups that both published chapter 19, which is exactly the case where
    /// mixing them would silently replace a translation.
    /// </summary>
    private const string ChaptersPayload = """
    {
      "items": [
        {
          "id": 11312240, "mangaId": 119397, "number": 20, "volume": 0, "name": "",
          "language": "en", "isOfficial": false, "groupId": 1387,
          "group": { "id": 1387, "name": "DivaScans" },
          "url": "/title/50xj7-lucky-bitch/11312240-chapter-20"
        },
        {
          "id": 11302252, "mangaId": 119397, "number": 19, "volume": 0, "name": "",
          "language": "en", "isOfficial": false, "groupId": 1387,
          "group": { "id": 1387, "name": "DivaScans" },
          "url": "/title/50xj7-lucky-bitch/11302252-chapter-19"
        },
        {
          "id": 11308257, "mangaId": 119397, "number": 19, "volume": 0, "name": "",
          "language": "en", "isOfficial": false, "groupId": 9303,
          "group": { "id": 9303, "name": "Luna Toons" },
          "url": "/title/50xj7-lucky-bitch/11308257-chapter-19"
        },
        {
          "id": 11288270, "mangaId": 119397, "number": 18, "volume": 0, "name": "",
          "language": "en", "isOfficial": false, "groupId": 9303,
          "group": { "id": 9303, "name": "Luna Toons" },
          "url": "/title/50xj7-lucky-bitch/11288270-chapter-18"
        }
      ],
      "meta": {
        "total": 39, "perPage": 20, "page": 1, "lastPage": 2,
        "from": 1, "to": 20, "hasNext": true, "hasPrev": false
      }
    }
    """;

    [Theory]
    [InlineData(200)]
    [InlineData(503)]
    [InlineData(null)]
    public async Task OpeningAComixResultShowsItsTitleBeforeTheProviderAnswers(int? status)
    {
        var root = Path.Combine(Path.GetTempPath(), "comix-detail-open-" + Guid.NewGuid().ToString("N"));
        var replyToTitle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replyToChapters = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredChapters = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<string>();

        try
        {
            using var client = new DownloaderPyHostClient(root,
                new ProxyPoolAdapter("Downloader", Path.Combine(root, "unused-proxy.txt")),
                (_, _) => Task.FromResult(new JsonObject { ["session"] = "s1" }),
                async (command, input, _) =>
                {
                    Assert.Equal("downloader.api", command);
                    var path = new Uri(input["url"]!.GetValue<string>()).AbsolutePath;
                    requests.Add(path);
                    if (path == "/api/v1/manga/50xj7")
                    {
                        await replyToTitle.Task;
                        return new JsonObject
                        {
                            ["status"] = status ?? 200,
                            ["is_json"] = true,
                            ["json"] = JsonNode.Parse(DetailPayload),
                        };
                    }

                    Assert.Equal("/api/v1/manga/50xj7/chapters", path);
                    enteredChapters.SetResult();
                    await replyToChapters.Task;
                    var chapters = JsonNode.Parse(ChaptersPayload)!;
                    chapters["meta"]!["hasNext"] = false;
                    return new JsonObject { ["status"] = 200, ["is_json"] = true, ["json"] = chapters };
                });
            var source = new ComixSource(client);
            var registry = new MangaSourceRegistry([
                new MangaSourceRegistration(source, () => new NoFilterContribution()),
            ]);
            var catalog = new CatalogFeature(registry, () => false);
            catalog.SelectSource(source.Id);
            var summary = new RemoteTitleSummary(Title, "Title from the result card", null, "Ch. 20");
            var open = catalog.OpenTitleAsync(summary, CancellationToken.None);

            try
            {
                Assert.True(catalog.State.IsDetailOpen);
                Assert.Same(summary, catalog.State.Detail!.Summary);
                Assert.True(catalog.State.IsActionBusy);
                Assert.Empty(catalog.State.Chapters);

                if (status is null) catalog.Back();
                replyToTitle.SetResult();
                if (status == 200)
                {
                    await enteredChapters.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    Assert.Equal("Lucky Bitch", catalog.State.Detail!.Summary.DisplayName);
                    Assert.True(catalog.State.IsActionBusy);
                    replyToChapters.SetResult();
                }
                await open.WaitAsync(TimeSpan.FromSeconds(3));

                Assert.Equal(status is not null, catalog.State.IsDetailOpen);
                Assert.False(catalog.State.IsActionBusy);
                if (status == 200)
                {
                    Assert.Null(catalog.State.ErrorMessage);
                    Assert.Equal("DivaScans", catalog.State.Groups[0].DisplayName);
                    Assert.Equal(2, catalog.State.Chapters.Count);
                    Assert.Equal(["/api/v1/manga/50xj7", "/api/v1/manga/50xj7/chapters"], requests);
                }
                else if (status == 503)
                {
                    Assert.Contains("503", catalog.State.ErrorMessage);
                    Assert.Same(summary, catalog.State.Detail!.Summary);
                    Assert.Empty(catalog.State.Chapters);
                    Assert.Equal(["/api/v1/manga/50xj7"], requests);
                }
                else
                {
                    Assert.Null(catalog.State.Detail);
                    Assert.Null(catalog.State.ErrorMessage);
                    Assert.Equal(["/api/v1/manga/50xj7"], requests);
                }
            }
            finally
            {
                replyToTitle.TrySetResult();
                replyToChapters.TrySetResult();
                await open;
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GroupsAndSelectedGroupReuseOneChapterPaginationResult()
    {
        var root = Path.Combine(Path.GetTempPath(), "comix-detail-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var proxyPath = Path.Combine(root, "proxy.txt");
        await File.WriteAllTextAsync(proxyPath, "http://proxy.test:8080");
        var pool = new ProxyPoolAdapter("Downloader", proxyPath) { Enabled = true };
        var chapterRequests = 0;

        try
        {
            using var client = new DownloaderPyHostClient(
                Path.Combine(root, "staging"),
                pool,
                (_, _) => Task.FromResult(new JsonObject { ["session"] = "s1" }),
                (command, _, _) =>
                {
                    Assert.Equal("downloader.api", command);
                    chapterRequests++;
                    var payload = JsonNode.Parse(ChaptersPayload)!.AsObject();
                    payload["meta"]!["hasNext"] = false;
                    return Task.FromResult(new JsonObject
                    {
                        ["status"] = 200,
                        ["is_json"] = true,
                        ["json"] = payload,
                    });
                });
            var source = new ComixSource(client);

            var groups = await source.GetGroupsAsync(Title, CancellationToken.None);
            var chapters = await source.GetChaptersAsync(
                Title, groups[0].Identity, CancellationToken.None);

            Assert.Equal(2, chapters.Count);
            Assert.Equal(1, chapterRequests);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ChangedClientUsesTheSameBrowserToReadBrowseTitleAndChapters()
    {
        var root = Path.Combine(Path.GetTempPath(), "comix-catalog-page-" + Guid.NewGuid().ToString("N"));
        var commands = new List<string>();
        var opened = 0;
        try
        {
            using var client = new DownloaderPyHostClient(root, new ProxyPoolAdapter("Downloader"),
                (_, _) =>
                {
                    opened++;
                    return Task.FromResult(new JsonObject { ["session"] = "s1" });
                },
                (command, payload, _) =>
                {
                    Assert.Equal("s1", payload["session"]!.GetValue<string>());
                    if (command == "downloader.api")
                    {
                        commands.Add(command);
                        throw new PyHostException("COMIX_CLIENT_EXPORT_MISSING", "The site's client changed.");
                    }

                    Assert.Equal("downloader.comix.catalog_page", command);
                    var request = payload["request"]!.AsObject();
                    var kind = request["kind"]!.GetValue<string>();
                    var url = request["url"]!.GetValue<string>();
                    commands.Add(kind);
                    if (kind == "browse")
                    {
                        Assert.Contains("q=Lucky%20Bitch", url);
                        return Task.FromResult(JsonNode.Parse("""
                            { "items": [{ "hid": "50xj7", "title": "Lucky Bitch", "url": "https://comix.ws/title/50xj7-lucky-bitch" }], "meta": { "hasNext": false } }
                            """)!.AsObject());
                    }

                    if (kind == "title")
                    {
                        Assert.Equal("https://comix.ws/title/50xj7-lucky-bitch", url);
                        return Task.FromResult(new JsonObject
                        {
                            ["detail"] = JsonNode.Parse(DetailPayload),
                            ["groups"] = JsonNode.Parse("""[{ "id": 1387, "name": "DivaScans" }]"""),
                        });
                    }

                    Assert.Equal("chapters", kind);
                    Assert.EndsWith("?group_id=1387", url);
                    var chapters = JsonNode.Parse(ChaptersPayload)!.AsObject();
                    chapters["detail"] = JsonNode.Parse(DetailPayload);
                    chapters["meta"]!["hasNext"] = false;
                    return Task.FromResult(chapters);
                });

            var source = new ComixSource(client);
            var browse = await source.BrowseAsync(new RemoteBrowseRequest("Lucky Bitch", 1, null), CancellationToken.None);
            var result = Assert.Single(browse.Items);
            var detail = await source.GetTitleAsync(result.Identity, CancellationToken.None);
            Assert.Equal("119397", detail.Summary.Identity.TitleId);
            var groups = await source.GetGroupsAsync(result.Identity, CancellationToken.None);
            var group = Assert.Single(groups);
            var chapters = await source.GetChaptersAsync(result.Identity, group.Identity, CancellationToken.None);

            Assert.Equal(["11312240", "11302252"], chapters.Select(chapter => chapter.Identity.ChapterId));
            Assert.All(chapters, chapter => Assert.Equal("119397", chapter.Identity.Title.TitleId));
            Assert.Equal(["downloader.api", "browse", "title", "title", "chapters"], commands);
            Assert.Equal(1, opened);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task QueueReadsAndCapturesReaderSlotsWithoutReplacingTheBrowserAfterAProxyToggle()
    {
        var root = Path.Combine(Path.GetTempPath(), "comix-queue-reader-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var proxyPath = Path.Combine(root, "proxy.txt");
        await File.WriteAllTextAsync(proxyPath, "http://proxy.test:8080");
        var pool = new ProxyPoolAdapter("Downloader", proxyPath) { Enabled = true };
        var opened = 0;
        var commands = new List<string>();
        var readerUrl = "https://comix.ws/title/50xj7-lucky-bitch/11312240-chapter-20";
        try
        {
            using var client = new DownloaderPyHostClient(root, pool,
                (_, _) =>
                {
                    opened++;
                    return Task.FromResult(new JsonObject { ["session"] = "browse-session" });
                },
                (command, payload, _) =>
                {
                    Assert.Equal("browse-session", payload["session"]!.GetValue<string>());
                    commands.Add(command);
                    if (command == "downloader.comix.reader_manifest")
                    {
                        Assert.Equal("50xj7", payload["title_hid"]!.GetValue<string>());
                        Assert.Equal("11312240", payload["chapter_id"]!.GetValue<string>());
                        return Task.FromResult(new JsonObject { ["url"] = readerUrl, ["page_count"] = 2 });
                    }

                    if (command == "downloader.comix.reader_page")
                    {
                        Assert.Equal(readerUrl, payload["url"]!.GetValue<string>());
                        Assert.Null(payload["page_url"]);
                        Assert.Equal(0, payload["ordinal"]!.GetValue<int>());
                        return Task.FromResult(new JsonObject { ["status"] = 200 });
                    }

                    Assert.Equal("downloader.comix.reader_close", command);
                    return Task.FromResult(new JsonObject());
                });

            await client.EnsureSessionAsync("comix", "https://comix.ws/browse", headless: false, CancellationToken.None);
            pool.Enabled = false;
            var source = new ComixSource(client);
            var chapter = new RemoteChapterIdentity("comix", Title with { Slug = "" }, "11312240", "20",
                new RemoteGroupIdentity("comix", "1387"));

            var manifest = await source.GetManifestAsync(chapter, CancellationToken.None);
            Assert.Equal(readerUrl, manifest.ReaderUrl);
            Assert.Equal([0, 1], manifest.Pages.Select(page => page.Ordinal));
            Assert.All(manifest.Pages, page => Assert.Equal(readerUrl, page.Url));
            await using (var reader = ((IChapterReaderSource)source).CreateReaderCapture(manifest, proxyMode: false))
            {
                var evidence = await reader.SavePageAsync(manifest.Pages[0], "page.webp", CancellationToken.None);
                Assert.Equal(200, evidence.Status);
            }

            Assert.Equal(["downloader.comix.reader_manifest", "downloader.comix.reader_page", "downloader.comix.reader_close"], commands);
            Assert.Equal(1, opened);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Captured <c>GET /api/v1/chapters/11312240</c>, trimmed to 3 pages.</summary>
    private const string ManifestPayload = """
    {
      "id": 11312240,
      "mangaId": 119397,
      "number": 20,
      "groupId": 1387,
      "group": { "id": 1387, "name": "DivaScans" },
      "url": "/title/50xj7-lucky-bitch/11312240-chapter-20",
      "pages": {
        "baseUrl": "",
        "items": [
          { "width": 800, "height": 1334, "url": "https://j24n.wowpic2.store/i5/aaa" },
          { "width": 800, "height": 1334, "url": "https://j24n.wowpic2.store/i5/bbb" },
          { "width": 800, "height": 1332, "url": "https://j24n.wowpic2.store/i5/ccc?8" }
        ]
      }
    }
    """;

    private static IReadOnlyList<JsonObject> ChapterItems() =>
        [.. JsonNode.Parse(ChaptersPayload)!["items"]!.AsArray().OfType<JsonObject>()];

    [Fact]
    public void TheCapturedDetailDecodesAndKeepsTheCallersIdentity()
    {
        var detail = ComixSource.ReadTitleDetail(
            JsonNode.Parse(DetailPayload)!.AsObject(), Title);

        // Identity must not drift between the browse result and the detail, or a
        // confirmed folder mapping and a queued job would name different titles.
        Assert.Equal(Title, detail.Summary.Identity);
        Assert.Equal("Lucky Bitch", detail.Summary.DisplayName);
        Assert.Equal("https://static.comix.ws/9e8f/i/a/97/6a57b776ce3ac.jpg", detail.Summary.CoverUrl);
        Assert.Equal("Ch. 20", detail.Summary.LatestChapterLabel);
        Assert.StartsWith("Jeong-im", detail.Description!, StringComparison.Ordinal);

        Assert.Equal(2, detail.Genres.Count);
        Assert.Equal("11", detail.Genres[0].Key);
        Assert.Equal("Drama", detail.Genres[0].DisplayName);

        // The detail header renders "DisplayName: Key", so the label carries the
        // field name and the key carries the captured value.
        Assert.Contains(detail.Metadata, entry => entry.DisplayName == "Type" && entry.Key == "manhwa");
        Assert.Contains(detail.Metadata, entry => entry.DisplayName == "Status" && entry.Key == "releasing");
        Assert.Contains(detail.Metadata, entry => entry.DisplayName == "Authors" && entry.Key == "MAJOR, Yaksu");
    }

    [Fact]
    public void GroupsStayDistinctAndChaptersNeverMixBetweenThem()
    {
        var chapters = ChapterItems();

        var groups = ComixSource.ReadGroups(chapters);
        Assert.Equal(2, groups.Count);
        Assert.Equal("1387", groups[0].Identity.GroupId);
        Assert.Equal("DivaScans", groups[0].DisplayName);
        Assert.Equal("9303", groups[1].Identity.GroupId);
        Assert.Equal("Luna Toons", groups[1].DisplayName);

        var diva = ComixSource.ReadGroupChapters(chapters, Title, groups[0].Identity);
        Assert.Equal(new[] { "20", "19" }, diva.Select(chapter => chapter.Identity.ChapterNumber).ToArray());
        Assert.Equal(new[] { "11312240", "11302252" }, diva.Select(chapter => chapter.Identity.ChapterId).ToArray());
        Assert.All(diva, chapter => Assert.Equal("1387", chapter.Identity.Group.GroupId));

        var luna = ComixSource.ReadGroupChapters(chapters, Title, groups[1].Identity);
        Assert.Equal(new[] { "19", "18" }, luna.Select(chapter => chapter.Identity.ChapterNumber).ToArray());
        Assert.All(luna, chapter => Assert.Equal("9303", chapter.Identity.Group.GroupId));

        // Chapter 19 exists in both groups and must stay two distinct chapters.
        Assert.NotEqual(
            diva.Single(chapter => chapter.Identity.ChapterNumber == "19").Identity.ChapterId,
            luna.Single(chapter => chapter.Identity.ChapterNumber == "19").Identity.ChapterId);
    }

    [Fact]
    public void AnEmptyChapterNameFallsBackToItsNumber()
    {
        var chapters = ChapterItems();
        var diva = ComixSource.ReadGroupChapters(chapters, Title, new RemoteGroupIdentity("comix", "1387"));

        Assert.Equal("Chapter 20", diva[0].DisplayName);
        Assert.Equal(0, diva[0].OrderIndex);
    }

    [Fact]
    public void ADecimalChapterNumberSurvivesAsText()
    {
        var payload = JsonNode.Parse("""
        {
          "items": [
            { "id": 5550001, "number": 10.5, "name": "", "groupId": 1387,
              "group": { "id": 1387, "name": "DivaScans" } }
          ],
          "meta": { "total": 1, "hasNext": false }
        }
        """)!["items"]!.AsArray().OfType<JsonObject>().ToList();

        var chapters = ComixSource.ReadGroupChapters(
            payload, Title, new RemoteGroupIdentity("comix", "1387"));

        Assert.Equal("10.5", chapters[0].Identity.ChapterNumber);
        Assert.Equal("Chapter 10.5", chapters[0].DisplayName);
    }

    [Fact]
    public void TheCapturedManifestKeepsPageOrderAndSuppliesTheReferer()
    {
        var chapter = new RemoteChapterIdentity(
            "comix", Title, "11312240", "20", new RemoteGroupIdentity("comix", "1387"));

        var manifest = ComixSource.ReadManifest(
            JsonNode.Parse(ManifestPayload)!.AsObject(), chapter);

        Assert.Equal(3, manifest.PageCount);
        Assert.Equal(new[] { 0, 1, 2 }, manifest.Pages.Select(page => page.Ordinal).ToArray());
        Assert.Equal(
            new[]
            {
                "https://j24n.wowpic2.store/i5/aaa",
                "https://j24n.wowpic2.store/i5/bbb",
                "https://j24n.wowpic2.store/i5/ccc?8",
            },
            manifest.Pages.Select(page => page.Url).ToArray());
        Assert.Equal(chapter, manifest.Chapter);
        Assert.Equal("https://comix.ws/title/50xj7-lucky-bitch/11312240-chapter-20", manifest.ReaderUrl);
        Assert.Equal("https://comix.ws/", manifest.RequestHeaders["Referer"]);
        Assert.StartsWith("sha256:", manifest.ManifestHash, StringComparison.Ordinal);

        // No scramble descriptor was captured, so pages carry no transform and
        // the fetched bytes are kept exactly as they arrive.
        Assert.All(manifest.Pages, page => Assert.Null(page.Transform));
    }

    [Theory]
    [InlineData("https://other.example/title/50xj7-lucky-bitch/11312240-chapter-20")]
    [InlineData("/title/50xj7-lucky-bitch/11302252-chapter-19")]
    public void ReaderLinkMustMatchTheSelectedComixChapter(string readerLink)
    {
        var chapter = new RemoteChapterIdentity(
            "comix", Title, "11312240", "20", new RemoteGroupIdentity("comix", "1387"));
        var payload = JsonNode.Parse(ManifestPayload)!.AsObject();
        payload["url"] = readerLink;

        Assert.Throws<ComixContractException>(() => ComixSource.ReadManifest(payload, chapter));
    }

    [Fact]
    public void ARelativePageUrlIsAContractFailureNotAGuessedJoin()
    {
        var chapter = new RemoteChapterIdentity(
            "comix", Title, "11312240", "20", new RemoteGroupIdentity("comix", "1387"));
        var payload = JsonNode.Parse("""
        {
          "pages": { "baseUrl": "", "items": [ { "width": 800, "height": 1200, "url": "/i5/relative" } ] }
        }
        """)!.AsObject();

        Assert.Throws<ComixContractException>(() => ComixSource.ReadManifest(payload, chapter));
    }

    [Fact]
    public void AnEmptyManifestIsRefused()
    {
        var chapter = new RemoteChapterIdentity(
            "comix", Title, "11312240", "20", new RemoteGroupIdentity("comix", "1387"));
        var payload = JsonNode.Parse("""{ "pages": { "baseUrl": "", "items": [] } }""")!.AsObject();

        Assert.Throws<ComixContractException>(() => ComixSource.ReadManifest(payload, chapter));
    }
}
