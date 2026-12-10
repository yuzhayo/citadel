using CitadelBridge;
using Module.Mangareader.Sources;

namespace Module.Mangareader.Features.Downloader.Sources.Comix;

public sealed partial class ComixSource
{
    IChapterReaderCapture IChapterReaderSource.CreateReaderCapture(RemoteChapterManifest manifest, bool proxyMode) =>
        new ReaderCapture(_client, manifest.PageCount,
            ResolveReaderUrl(manifest.ReaderUrl, manifest.Chapter)
                ?? throw new ComixContractException("Comix did not return the selected chapter's reader link."));

    private static string? ResolveReaderUrl(string? value, RemoteChapterIdentity chapter)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!Uri.TryCreate(ComixOrigin, value, out var reader)
            || reader.Scheme != Uri.UriSchemeHttps
            || reader.Authority != ComixOrigin.Authority
            || reader.UserInfo.Length != 0)
        {
            throw new ComixContractException("Comix returned a reader link outside the provider origin.");
        }

        var segments = reader.AbsolutePath.Split('/');
        if (segments.Length != 4 || segments[1] != "title"
            || !segments[2].StartsWith(chapter.Title.TitleHid + "-", StringComparison.Ordinal)
            || !segments[3].StartsWith(chapter.ChapterId + "-chapter-", StringComparison.Ordinal))
        {
            throw new ComixContractException("Comix returned a reader link for a different chapter.");
        }

        return reader.AbsoluteUri;
    }

    private sealed class ReaderCapture(
        DownloaderPyHostClient browser,
        int pageCount,
        string readerUrl)
        : IChapterReaderCapture
    {
        private readonly string _readerId = Guid.NewGuid().ToString("N");
        private readonly long _sessionGeneration = browser.SessionGeneration;
        private bool _started;

        public async Task<BrowserFetchEvidence> SavePageAsync(
            RemotePage page, string path, CancellationToken cancellationToken)
        {
            try
            {
                // An open Comix browser already has its transport selected. A
                // UI proxy toggle applies to a future explicit Start, not this job.
                if (!browser.HasSessionFor(ComixContract.SourceId) || browser.SessionGeneration != _sessionGeneration)
                {
                    throw SessionUnavailable();
                }

                _started = true;
                return await browser.CaptureComixReaderPageAsync(
                    _sessionGeneration, _readerId, readerUrl,
                    pageCount, page, path, cancellationToken).ConfigureAwait(false);
            }
            catch (PyHostException exception) when (IsSessionUnavailable(exception))
            {
                throw SessionUnavailable(exception);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (!_started) return;
            try
            {
                await browser.CloseComixChapterReaderAsync(_sessionGeneration, _readerId).ConfigureAwait(false);
            }
            catch (PyHostException exception) when (IsSessionUnavailable(exception))
            {
                // Losing the browser also releases the reader tab it owned.
            }
        }

        private static bool IsSessionUnavailable(PyHostException exception) => exception.Code is
            "NO_BROWSER_SESSION" or "BROWSER_GONE"
            or "SESSION_NOT_FOUND" or "HOST_EXITED" or "CHAPTER_READER_CLOSED";

        private static ChapterReaderUnavailableException SessionUnavailable(Exception? cause = null) =>
            new("Sesi Comix untuk chapter ini sudah ditutup. Buka Comix dan pilih Resume Queue.", cause);
    }
}
