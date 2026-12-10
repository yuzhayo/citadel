using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Module.Mangareader.Features.Downloader.Sources;
using Module.Mangareader.Sources;

namespace Module.Mangareader.Features.Downloader.Queue;

public sealed record ChapterDownloadProgress(
    int CompletedPages,
    int PageCount,
    string StatusText);

/// <summary>
/// Terminal evidence from the final recovery attempt for one missing page.
/// Queue policy may distinguish a permanently absent page from a transient
/// transport or decoding failure without guessing from a display string.
/// </summary>
public sealed record PageFailureEvidence(
    int Ordinal,
    string RemoteKey,
    PageFetchOutcome Outcome,
    string Detail);

/// <summary>
/// One chapter's staging result. <see cref="FailedPages"/> is the authority on
/// completeness; typed <see cref="FailureEvidence"/> lets the Queue apply its
/// one narrow exception for permanently absent trailing pages.
/// </summary>
public sealed record PipelineResult(
    bool Complete,
    IReadOnlyList<StagedPage> Pages,
    IReadOnlyList<int> FailedPages,
    string? Detail,
    bool ManifestConflict)
{
    public IReadOnlyList<PageFailureEvidence> FailureEvidence { get; init; } = [];

    /// <summary>
    /// The page lane exhausted a recoverable pass and asks its owner to refresh
    /// the manifest in that owner's manifest lane. The pipeline never issues
    /// that provider request itself.
    /// </summary>
    public bool ManifestRefreshRequested { get; init; }

    public static PipelineResult Conflict(string detail) =>
        new(false, [], [], detail, ManifestConflict: true);

    /// <summary>
    /// A partial archive is safe only when every missing page is a confirmed
    /// permanent 404/410 at the trailing edge. Missing pages in the middle and
    /// all transient failures remain hard failures, preserving page order.
    /// </summary>
    public bool CanPublishIncomplete(int expectedPageCount)
    {
        if (Complete
            || ManifestConflict
            || Pages.Count == 0
            || expectedPageCount != Pages.Count + FailureEvidence.Count
            || FailedPages.Count != FailureEvidence.Count
            || FailureEvidence.Any(failure => failure.Outcome != PageFetchOutcome.NotFound))
        {
            return false;
        }

        var orderedPages = Pages.OrderBy(page => page.Ordinal).ToArray();
        for (var ordinal = 0; ordinal < orderedPages.Length; ordinal++)
        {
            if (orderedPages[ordinal].Ordinal != ordinal) return false;
        }

        var orderedFailures = FailureEvidence.OrderBy(failure => failure.Ordinal).ToArray();
        for (var index = 0; index < orderedFailures.Length; index++)
        {
            var expectedOrdinal = orderedPages.Length + index;
            if (orderedFailures[index].Ordinal != expectedOrdinal
                || !FailedPages.Contains(expectedOrdinal))
            {
                return false;
            }
        }

        return true;
    }
}

internal sealed record PageAttemptResult(
    StagedPageRecord? Record,
    PageFailureEvidence? Failure);

/// <summary>The per-page staging journal written to a job's own job.json.</summary>
internal sealed record JobJournal(
    string ManifestHash,
    List<StagedPageRecord> Pages);

/// <summary>
/// Owns one chapter's download: bounded page concurrency, the fixed retry
/// schedule, failed-page-only recovery, source-owned transforms, and the
/// staging journal that makes resume safe. It holds no job state — the queue
/// feature owns that — and it never publishes.
/// </summary>
public sealed class ChapterDownloadPipeline
{
    /// <summary>Retries after the initial attempt, per pass.</summary>
    public static readonly IReadOnlyList<TimeSpan> RetryDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
    ];

    public const int DirectPageConcurrency = 2;
    public const int ProxyPageConcurrency = 8;
    private const int JournalCheckpointInterval = 8;

    private readonly PageTransport _transport;
    private readonly IMangaSource _source;
    private readonly string _stagingRoot;
    private readonly string _jobsRoot;
    private readonly IReadOnlyList<TimeSpan> _retryDelays;
    private readonly object _journalGate = new();
    private int _pagesSinceStart;
    internal Func<RemoteChapterIdentity, CancellationToken, Task<RemoteChapterManifest>>? ManifestResolver { get; set; }

    public ChapterDownloadPipeline(
        PageTransport transport,
        IMangaSource source,
        string stagingRoot,
        IReadOnlyList<TimeSpan>? retryDelays = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _source = source ?? throw new ArgumentNullException(nameof(source));
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingRoot);
        _stagingRoot = Path.GetFullPath(stagingRoot);
        _jobsRoot = Path.Combine(_stagingRoot, "jobs");
        _retryDelays = retryDelays ?? RetryDelays;
    }

    public string StagingRoot => _stagingRoot;

    /// <summary>One job's staging folder, always inside the staging root.</summary>
    public string JobRoot(string jobId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        var candidate = Path.GetFullPath(Path.Combine(_jobsRoot, jobId));
        if (!candidate.StartsWith(_jobsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("job id keluar dari root staging: " + jobId);
        }

        return candidate;
    }

    public async Task<PipelineResult> RunAsync(
        DownloadJobRecord job,
        RemoteChapterManifest manifest,
        string referer,
        IProgress<ChapterDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(manifest);

        var jobRoot = JobRoot(job.JobId);
        Directory.CreateDirectory(Path.Combine(jobRoot, "pages"));

        // A refreshed manifest that changed identity or order is a visible
        // conflict; old and new staging are never mixed.
        var journal = ReadJournal(jobRoot);
        if (journal is not null
            && !string.Equals(journal.ManifestHash, manifest.ManifestHash, StringComparison.Ordinal))
        {
            return PipelineResult.Conflict(
                "Manifest provider berubah sejak staging dibuat; job perlu dimulai ulang.");
        }

        var records = new ConcurrentDictionary<int, StagedPageRecord>(
            (journal?.Pages ?? []).ToDictionary(record => record.Ordinal));
        var failures = new ConcurrentDictionary<int, PageFailureEvidence>();
        var completed = 0;
        await using var reader = (_source as IChapterReaderSource)?.CreateReaderCapture(manifest, _transport.UsesProxy);

        Report(progress, completed, manifest.PageCount, "Memulai chapter");

        try
        {

        // First pass: every expected page, continuing past failures.
        completed = await RunPassAsync(
            manifest, reader, referer, jobRoot, records, failures,
            Enumerable.Range(0, manifest.PageCount).ToList(),
            progress, completed, cancellationToken).ConfigureAwait(false);

        var shouldRefreshManifest = reader is null && !job.ManifestRefreshAttempted && failures.Count > 0
            && (!_transport.HasIndependentSession || failures.Values.All(
                failure => failure.Outcome == PageFetchOutcome.NetworkFailed));
        if (shouldRefreshManifest && ManifestResolver is null)
        {
            var stagedPages = StagedPages(jobRoot, records);
            return new PipelineResult(
                false,
                stagedPages,
                [.. failures.Keys.Order()],
                $"{failures.Count} page meminta refresh manifest sebelum fallback.",
                ManifestConflict: false)
            {
                FailureEvidence = [.. failures.Values.OrderBy(failure => failure.Ordinal)],
                ManifestRefreshRequested = true,
            };
        }

        if (shouldRefreshManifest && ManifestResolver is not null)
        {
            // Recovery pass: refresh the same chapter and retry only the
            // failures, never the pages that already validated.
            RemoteChapterManifest refreshed;
            try
            {
                refreshed = await ManifestResolver(manifest.Chapter, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or QueueSessionUnavailableException))
            {
                return new PipelineResult(
                    false,
                    [],
                    [.. failures.Keys.Order()],
                    "Recovery gagal menyegarkan manifest: " + exception.GetBaseException().Message,
                    ManifestConflict: false)
                {
                    FailureEvidence = [.. failures.Values.OrderBy(failure => failure.Ordinal)],
                };
            }

            if (!string.Equals(refreshed.ManifestHash, manifest.ManifestHash, StringComparison.Ordinal))
            {
                return PipelineResult.Conflict(
                    "Manifest berubah saat recovery; job perlu dimulai ulang.");
            }

            Report(progress, completed, manifest.PageCount, $"Memulihkan {failures.Count} page gagal");
            var retryOrdinals = failures.Keys.Order().ToList();
            failures.Clear();
            completed = await RunPassAsync(
                refreshed, null, referer, jobRoot, records, failures,
                retryOrdinals, progress, completed, cancellationToken).ConfigureAwait(false);
        }

        WriteJournal(jobRoot, manifest.ManifestHash, records);

        if (failures.Count > 0)
        {
            var stagedPages = StagedPages(jobRoot, records);
            return new PipelineResult(
                false,
                stagedPages,
                [.. failures.Keys.Order()],
                $"{failures.Count} page tetap gagal setelah recovery.",
                ManifestConflict: false)
            {
                FailureEvidence = [.. failures.Values.OrderBy(failure => failure.Ordinal)],
            };
        }

        var staged = new List<StagedPage>(manifest.PageCount);
        for (var ordinal = 0; ordinal < manifest.PageCount; ordinal++)
        {
            if (!records.TryGetValue(ordinal, out var record))
            {
                return new PipelineResult(
                    false,
                    [],
                    [ordinal],
                    $"Page {ordinal} tidak punya catatan staging.",
                    ManifestConflict: false);
            }

            staged.Add(new StagedPage(ordinal, Path.Combine(jobRoot, record.RelativePath), record.Format));
        }

        Report(progress, manifest.PageCount, manifest.PageCount, "Lengkap");
        return new PipelineResult(true, staged, [], null, ManifestConflict: false);
        }
        finally
        {
            // Parallel.ForEachAsync has settled every worker before this runs.
            // Include the tail smaller than the periodic checkpoint batch.
            WriteJournal(jobRoot, manifest.ManifestHash, records);
        }
    }

    /// <summary>Removes one job's staging. Only called after queue state is committed.</summary>
    public void DeleteStaging(string jobId)
    {
        var jobRoot = JobRoot(jobId);
        if (Directory.Exists(jobRoot))
        {
            Directory.Delete(jobRoot, recursive: true);
        }
    }

    private async Task<int> RunPassAsync(
        RemoteChapterManifest manifest,
        IChapterReaderCapture? reader,
        string referer,
        string jobRoot,
        ConcurrentDictionary<int, StagedPageRecord> records,
        ConcurrentDictionary<int, PageFailureEvidence> failures,
        IReadOnlyList<int> ordinals,
        IProgress<ChapterDownloadProgress>? progress,
        int completed,
        CancellationToken cancellationToken)
    {
        var counter = completed;
        var options = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = reader is not null ? 1 : _transport.UsesProxy
                ? ProxyPageConcurrency
                : DirectPageConcurrency,
        };

        await Parallel.ForEachAsync(ordinals, options, async (ordinal, token) =>
        {
            if (reader is not null && !failures.IsEmpty) return;
            var page = manifest.Pages[ordinal];

            // Resume reuses a page only when its record and its bytes still
            // validate against the current immutable manifest.
            if (records.TryGetValue(ordinal, out var existing)
                && string.Equals(existing.RemoteKey, page.RemoteKey, StringComparison.Ordinal)
                && IsReusable(Path.Combine(jobRoot, existing.RelativePath), existing))
            {
                var reused = Interlocked.Increment(ref counter);
                Report(progress, reused, manifest.PageCount, $"Page {ordinal + 1} dipakai ulang");
                return;
            }

            var attempt = await AttemptPageAsync(page, ordinal, jobRoot, referer, manifest, reader, token)
                .ConfigureAwait(false);
            if (attempt.Record is null)
            {
                failures[ordinal] = attempt.Failure ?? new PageFailureEvidence(
                    ordinal,
                    page.RemoteKey,
                    PageFetchOutcome.NetworkFailed,
                    "page attempt ended without failure evidence");

                Report(progress, Volatile.Read(ref counter), manifest.PageCount, $"Page {ordinal + 1} gagal");
                return;
            }

            records[ordinal] = attempt.Record;
            CheckpointJournal(jobRoot, manifest.ManifestHash, records);

            var done = Interlocked.Increment(ref counter);
            Report(progress, done, manifest.PageCount, $"Page {ordinal + 1} tersimpan");
        }).ConfigureAwait(false);

        return Volatile.Read(ref counter);
    }

    /// <summary>
    /// One page: bounded native attempts rotate through the proxy pool, then
    /// at most one browser fallback. Permanent failures never consume retries.
    /// </summary>
    private async Task<PageAttemptResult> AttemptPageAsync(
        RemotePage page,
        int ordinal,
        string jobRoot,
        string referer,
        RemoteChapterManifest manifest,
        IChapterReaderCapture? reader,
        CancellationToken cancellationToken)
    {
        var basePath = Path.Combine(jobRoot, "pages", PageFileName(ordinal, page));
        Directory.CreateDirectory(Path.GetDirectoryName(basePath)!);
        var rawPath = basePath + ".raw";
        var rawRelative = Path.GetRelativePath(_stagingRoot, rawPath);
        if (reader is not null || page.Transform?.Kind == "cucumber-rendered")
        {
            var rendered = reader is not null
                ? await _transport.FetchReaderPageAsync(reader, page, rawRelative, cancellationToken).ConfigureAwait(false)
                : await _transport.FetchRenderedAsync(page, cancellationToken).ConfigureAwait(false);
            if (rendered.Succeeded && rendered.StoredPath is not null)
            {
                var staged = await FinalizeFetchedPageAsync(
                    page, ordinal, jobRoot, basePath, rawPath, rendered, cancellationToken).ConfigureAwait(false);
                if (staged.Record is not null) return staged;
                return staged;
            }
            return new PageAttemptResult(null, new PageFailureEvidence(
                ordinal, page.RemoteKey, rendered.Outcome,
                rendered.Detail ?? rendered.Outcome.ToString()));
        }
        if (_transport.HasIndependentSession)
        {
            var fetched = await _transport.FetchIndependentAsync(
                page, rawRelative, referer, manifest.RequestHeaders, cancellationToken).ConfigureAwait(false);
            if (fetched.Succeeded && fetched.StoredPath is not null)
                return await FinalizeFetchedPageAsync(page, ordinal, jobRoot, basePath, rawPath,
                    fetched, cancellationToken).ConfigureAwait(false);
            return new PageAttemptResult(null, new PageFailureEvidence(
                ordinal, page.RemoteKey, fetched.Outcome, fetched.Detail ?? fetched.Outcome.ToString()));
        }
        var lastFailure = new PageFailureEvidence(
            ordinal,
            page.RemoteKey,
            PageFetchOutcome.NetworkFailed,
            "page request did not complete");
        var browserFallbackEligible = false;

        for (var attempt = 0; attempt <= _retryDelays.Count; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attempt > 0)
            {
                await Task.Delay(_retryDelays[attempt - 1], cancellationToken).ConfigureAwait(false);
            }

            PageFetchResult fetch;
            try
            {
                fetch = await _transport
                    .FetchNativeAsync(page, rawRelative, referer, manifest.RequestHeaders, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException)
            {
                lastFailure = lastFailure with { Detail = exception.GetBaseException().Message };
                browserFallbackEligible = true;
                continue;
            }

            if (!fetch.Succeeded || fetch.StoredPath is null)
            {
                lastFailure = new PageFailureEvidence(
                    ordinal,
                    page.RemoteKey,
                    fetch.Outcome,
                    fetch.Detail ?? fetch.Outcome.ToString());
                browserFallbackEligible = fetch.IsFallbackEligible;
                if (!ShouldRetryNative(fetch.Outcome)) break;
                continue;
            }

            browserFallbackEligible = false;
            var staged = await FinalizeFetchedPageAsync(
                page, ordinal, jobRoot, basePath, rawPath, fetch, cancellationToken).ConfigureAwait(false);
            if (staged.Record is not null) return staged;

            lastFailure = staged.Failure ?? lastFailure;
            if (!ShouldRetryNative(lastFailure.Outcome)) break;
        }

        if (browserFallbackEligible)
        {
            var fallback = await _transport
                .FetchBrowserFallbackAsync(page, rawRelative, referer, manifest.RequestHeaders, cancellationToken)
                .ConfigureAwait(false);
            if (fallback.Succeeded && fallback.StoredPath is not null)
            {
                var staged = await FinalizeFetchedPageAsync(
                    page, ordinal, jobRoot, basePath, rawPath, fallback, cancellationToken).ConfigureAwait(false);
                if (staged.Record is not null) return staged;
                lastFailure = staged.Failure ?? lastFailure;
            }
            else
            {
                lastFailure = new PageFailureEvidence(
                    ordinal,
                    page.RemoteKey,
                    fallback.Outcome,
                    fallback.Detail ?? fallback.Outcome.ToString());
            }
        }

        TryDelete(rawPath);
        return new PageAttemptResult(null, lastFailure);
    }

    internal static bool ShouldRetryNative(PageFetchOutcome outcome) =>
        outcome is PageFetchOutcome.NetworkFailed
            or PageFetchOutcome.Rejected
            or PageFetchOutcome.Throttled
            or PageFetchOutcome.Challenge;

    private async Task<PageAttemptResult> FinalizeFetchedPageAsync(
        RemotePage page,
        int ordinal,
        string jobRoot,
        string basePath,
        string rawPath,
        PageFetchResult fetch,
        CancellationToken cancellationToken)
    {
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(fetch.StoredPath!, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return Failed(PageFetchOutcome.NetworkFailed, "staged page could not be read");
        }

        var format = fetch.Format;
        var transformed = false;
        if (page.Transform is not null || _source.Capabilities.TransformsPages)
        {
            try
            {
                var image = await _source
                    .TransformPageAsync(page, bytes, fetch.ResponseHeaders, cancellationToken)
                    .ConfigureAwait(false);
                bytes = image.Bytes;
                format = image.Format;
                transformed = true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (
                exception is InvalidDataException or InvalidOperationException or IOException)
            {
                return Failed(
                    exception is InvalidDataException
                        ? PageFetchOutcome.Challenge
                        : PageFetchOutcome.NetworkFailed,
                    exception.GetBaseException().Message);
            }
        }

        var finalPath = basePath + "." + format;
        var temporary = finalPath + ".part";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, finalPath, overwrite: true);
        }
        catch (IOException)
        {
            return Failed(PageFetchOutcome.NetworkFailed, "validated page could not be staged");
        }
        finally
        {
            TryDelete(temporary);
        }

        TryDelete(rawPath);
        return new PageAttemptResult(
            new StagedPageRecord(
                ordinal,
                page.RemoteKey,
                Path.GetRelativePath(jobRoot, finalPath),
                page.ExpectedBytes,
                bytes.Length,
                Convert.ToHexString(SHA256.HashData(bytes)),
                format,
                transformed,
                Validated: true),
            null);

        PageAttemptResult Failed(PageFetchOutcome outcome, string detail) =>
            new(null, new PageFailureEvidence(ordinal, page.RemoteKey, outcome, detail));
    }

    private static IReadOnlyList<StagedPage> StagedPages(
        string jobRoot,
        ConcurrentDictionary<int, StagedPageRecord> records) =>
        [.. records.OrderBy(pair => pair.Key).Select(pair =>
            new StagedPage(
                pair.Key,
                Path.Combine(jobRoot, pair.Value.RelativePath),
                pair.Value.Format))];

    private static bool IsReusable(string absolutePath, StagedPageRecord record)
    {
        if (!File.Exists(absolutePath)) return false;

        try
        {
            if (new FileInfo(absolutePath).Length != record.ObservedBytes) return false;
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(absolutePath)));
            return string.Equals(hash, record.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string PageFileName(int ordinal, RemotePage page) =>
        ordinal.ToString("D5") + "-" + Sanitize(page.RemoteKey);

    private static string Sanitize(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (var character in value)
        {
            builder.Append(char.IsLetterOrDigit(character) || character is '.' or '-' or '_'
                ? character
                : '_');
        }

        return builder.Length == 0 ? "page" : builder.ToString();
    }

    private static void Report(
        IProgress<ChapterDownloadProgress>? progress,
        int completed,
        int total,
        string status) =>
        progress?.Report(new ChapterDownloadProgress(completed, total, status));

    private static JobJournal? ReadJournal(string jobRoot)
    {
        var path = Path.Combine(jobRoot, "job.json");
        if (!File.Exists(path)) return null;

        try
        {
            return JsonSerializer.Deserialize<JobJournal>(File.ReadAllText(path));
        }
        catch (Exception exception) when (
            exception is IOException or JsonException or UnauthorizedAccessException)
        {
            // A damaged journal trusts nothing: every page is re-validated by
            // hash before reuse anyway.
            return null;
        }
    }

    private static void WriteJournal(
        string jobRoot,
        string manifestHash,
        ConcurrentDictionary<int, StagedPageRecord> records) =>
        DownloaderJson.WriteAtomic(
            Path.Combine(jobRoot, "job.json"),
            new JobJournal(
                manifestHash,
                [.. records.OrderBy(pair => pair.Key).Select(pair => pair.Value)]));

    /// <summary>
    /// Persist progress in small batches so pause/crash recovery redownloads at
    /// most a bounded tail instead of the whole chapter. Atomic writes are
    /// serialized per pipeline because page workers finish concurrently.
    /// </summary>
    private void CheckpointJournal(
        string jobRoot,
        string manifestHash,
        ConcurrentDictionary<int, StagedPageRecord> records)
    {
        if (Interlocked.Increment(ref _pagesSinceStart) % JournalCheckpointInterval != 0) return;
        lock (_journalGate)
        {
            WriteJournal(jobRoot, manifestHash, records);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}
