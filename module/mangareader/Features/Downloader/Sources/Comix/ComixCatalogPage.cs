using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using CitadelBridge;
using Module.Mangareader.Sources;

namespace Module.Mangareader.Features.Downloader.Sources.Comix;

public sealed partial class ComixSource
{
    private long _pageCatalogGeneration = -1;

    private async Task<T> ReadCatalogAsync<T>(
        Func<Task<T>> readClient,
        Func<long, Task<T>> readPage,
        CancellationToken cancellationToken)
    {
        await EnsureBrowserSessionAsync(cancellationToken).ConfigureAwait(false);
        var generation = _client.SessionGeneration;
        if (Interlocked.Read(ref _pageCatalogGeneration) != generation)
        {
            try
            {
                return await readClient().ConfigureAwait(false);
            }
            catch (PyHostException exception) when (exception.Code == "COMIX_CLIENT_EXPORT_MISSING")
            {
                Interlocked.Exchange(ref _pageCatalogGeneration, generation);
            }
        }

        return await readPage(generation).ConfigureAwait(false);
    }

    private Task<JsonObject> ReadCatalogPageInBrowserAsync(
        string kind, string url, int page, long generation, CancellationToken cancellationToken) =>
        _client.ReadComixCatalogPageAsync(new JsonObject
        {
            ["kind"] = kind,
            ["url"] = url,
            ["page"] = page,
        }, generation, cancellationToken);

    private Task<JsonObject> ReadTitlePageAsync(
        RemoteTitleIdentity title, long generation, CancellationToken cancellationToken) =>
        ReadCatalogPageInBrowserAsync("title", PublicTitleUrl(title), 1, generation, cancellationToken);

    private static (JsonObject Entry, RemoteTitleIdentity Identity) ReadPageTitle(
        JsonObject page, RemoteTitleIdentity expected)
    {
        var detail = page["detail"] as JsonObject ?? throw Missing("detail");
        var actual = ReadSummary(detail).Identity;
        if (actual.TitleHid != expected.TitleHid)
        {
            throw new ComixContractException("Comix opened a different title than the selected result.");
        }
        return (detail, actual);
    }

    private static string PublicTitleUrl(RemoteTitleIdentity title)
    {
        // Browse links are enough to open a title. Its public detail page supplies
        // the canonical numeric ID before a selected chapter reaches the Queue.
        var url = CanonicalTitleUrl(title.Slug);
        if (url.Length == 0)
        {
            throw new ComixContractException("Comix title has no public page link. Browse again and reopen the title.");
        }
        return url;
    }

    private async Task<IReadOnlyList<RemoteSourceGroup>> ReadPageGroupsAsync(
        RemoteTitleIdentity title, long generation, CancellationToken cancellationToken)
    {
        var page = await ReadTitlePageAsync(title, generation, cancellationToken).ConfigureAwait(false);
        ReadPageTitle(page, title);
        var items = page["groups"] as JsonArray ?? throw Missing("groups");
        var preferred = ReadString(page, "preferredGroup");
        return items.OfType<JsonObject>().Select(group => new RemoteSourceGroup(
                new RemoteGroupIdentity(ComixContract.SourceId, ReadString(group, "id") ?? throw Missing("group.id")),
                ReadString(group, "name") ?? throw Missing("group.name")))
            .OrderByDescending(group => group.DisplayName == preferred)
            .ToArray();
    }

    private async Task<IReadOnlyList<RemoteChapterSummary>> ReadPageChaptersAsync(
        RemoteTitleIdentity title, RemoteGroupIdentity group, long generation, CancellationToken cancellationToken)
    {
        if (!long.TryParse(group.GroupId, NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            throw new ComixContractException("Comix source group has no valid ID.");
        }

        var location = new UriBuilder(PublicTitleUrl(title)) { Query = "group_id=" + group.GroupId };
        var chapters = new List<JsonObject>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 1; index <= MaximumChapterPages; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await ReadCatalogPageInBrowserAsync(
                "chapters", location.Uri.AbsoluteUri, index, generation, cancellationToken).ConfigureAwait(false);
            var (_, identity) = ReadPageTitle(page, title);
            var items = page[ComixContract.FieldItems] as JsonArray ?? throw Missing(ComixContract.FieldItems);
            foreach (var item in items.OfType<JsonObject>())
            {
                var chapterId = ReadString(item, ComixContract.FieldChapterId) ?? throw Missing(ComixContract.FieldChapterId);
                if (ids.Add(chapterId)) chapters.Add(item);
            }

            if (!HasNextPage(page)) return ReadGroupChapters(chapters, identity, group);
        }

        throw new ComixContractException("Comix chapter listing exceeded the page limit.");
    }

    private static string BrowsePageUrl(RemoteBrowseRequest request, ComixBrowseQuery filter)
    {
        // The visible Browse page has its own query keys, distinct from the API.
        // Only apply filters whose public page encoding is known.
        if (filter.Genres.Count > 0 || filter.Demographics.Count > 0 || filter.Statuses.Count > 0
            || filter.MinimumChapter is not null || filter.YearFrom is not null || filter.YearTo is not null
            || filter.AuthorKey is not null || filter.ArtistKey is not null
            || (filter.Ratings.Count > 0 && !ComixOptions.DefaultRatingKeys.ToHashSet(StringComparer.Ordinal)
                .SetEquals(filter.Ratings)))
        {
            throw new ComixContractException("The current Comix Browse page adapter supports search, sort, and title type. Clear the other selected filters and try again.");
        }

        var sort = ComixOptions.FindSort(filter.SortKey) ?? throw new ComixContractException("Invalid Comix sort.");
        var query = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(request.Query)) AppendKey(query, "q", request.Query.Trim());
        AppendKey(query, "sort", sort.OrderField + ":" + sort.Direction);
        if (filter.Types.Count > 0) AppendKey(query, "types", string.Join(',', filter.Types));
        if (request.Page > 1) AppendKey(query, "page", request.Page.ToString(CultureInfo.InvariantCulture));
        return ComixContract.BaseUrl + "/browse?" + query;
    }
}
