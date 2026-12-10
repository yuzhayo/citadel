using Module.Mangareader.Sources;

namespace Module.Mangareader.Features.Downloader.Sources;

/// <summary>A provider whose images must come from its live chapter reader.</summary>
internal interface IChapterReaderSource
{
    IChapterReaderCapture CreateReaderCapture(RemoteChapterManifest manifest, bool proxyMode);
}

/// <summary>One job's reader tab, opened on demand and disposed after its page workers settle.</summary>
internal interface IChapterReaderCapture : IAsyncDisposable
{
    Task<BrowserFetchEvidence> SavePageAsync(RemotePage page, string path, CancellationToken cancellationToken);
}

internal sealed class ChapterReaderUnavailableException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);
