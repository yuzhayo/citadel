using System.IO;
using System.Net;
using System.Text.Json.Nodes;
using CitadelBridge;
using Module.Mangareader.ShareLogic;
using Module.Mangareader.Sources;

namespace Module.Mangareader.Features.Downloader;

/// <summary>
/// Result of one browser-context fetch that wrote straight into staging. Page
/// bytes never travel through the pyhost protocol: only this evidence does.
/// </summary>
public sealed record BrowserFetchEvidence(
    int Status,
    long Bytes,
    string? Sha256,
    string ContentType,
    string? Path,
    IReadOnlyDictionary<string, string>? ResponseHeaders);

public sealed record BrowserRenderedPage(
    int Ordinal,
    string Path,
    long Bytes,
    string Sha256,
    string ContentType,
    int Width,
    int Height);

/// <summary>Outcome of an operator-requested browser proxy rotation.</summary>
public sealed record ProxyRotationResult(
    bool Changed,
    string? ProxyEndpoint,
    string? EgressIp,
    string Message);

/// <summary>
/// The Downloader's own command/payload adapter over the shared pyhost
/// transport. It owns this feature's browser lifetime: the host is started
/// lazily and remains available across navigation and close-to-tray. It ends
/// only through the feature's explicit Stop command or application shutdown,
/// and never shares CamoProf's process, profile, or session registry.
///
/// Timeouts are fixed per operation class rather than negotiated per call.
/// </summary>
public sealed class DownloaderPyHostClient : IDisposable
{
    /// <summary>Camoufox bootstrap and first navigation.</summary>
    public static readonly TimeSpan BootstrapTimeout = TimeSpan.FromSeconds(120);

    /// <summary>Maximum initial navigation wait for one proxied browser attempt.</summary>
    public static readonly TimeSpan ProxyConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ComixProxyConnectTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Catalog, detail, lookup, manifest, and browser fallback.</summary>
    public static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(45);

    /// <summary>
    /// One protected reader chapter: navigation, lazy-page materialization,
    /// composition, and staging all belong to this single browser operation.
    /// </summary>
    public static readonly TimeSpan ProtectedRenderTimeout = TimeSpan.FromSeconds(120);

    /// <summary>Each single page attempt.</summary>
    public static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Bounded public-IP check from the active browser context.</summary>
    public static readonly TimeSpan EgressProbeTimeout = TimeSpan.FromSeconds(15);

    private const string PluginName = "mangareader_downloader";
    private const int MaxProxyOpenAttempts = 3;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ProxyPoolAdapter? _proxyPool;
    private readonly string? _profileIdentity;
    private readonly ProxyLease? _fixedLease;
    private ProxyReservation? _sessionReservation;
    private readonly AsyncLocal<bool> _borrowOnly = new();
    private readonly AsyncLocal<string?> _borrowedSession = new();
    private readonly AsyncLocal<long> _borrowedGeneration = new();
    private long _sessionGeneration;
    private readonly Func<JsonObject, CancellationToken, Task<JsonObject>>? _openSessionOverride;
    private readonly Func<string, JsonObject, CancellationToken, Task<JsonObject>>? _commandOverride;
    private readonly Func<CancellationToken, Task<string>>? _egressProbeOverride;
    private PyHost? _host;
    private string? _session;
    private string? _sessionProvider;
    private string? _sessionStartUrl;
    private bool? _sessionHeadless;
    private bool _sessionProxyMode;
    private string? _activeProxyDisplay;
    private string? _activeProxyKey;
    private string? _activeEgressIp;
    private string? _nextProxySkipKey;
    private int _showBrowser;
    private int _disposed;

    public DownloaderPyHostClient(string stagingRoot) : this(stagingRoot, null)
    {
    }

    internal DownloaderPyHostClient(string stagingRoot, ProxyPoolAdapter? proxyPool)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingRoot);
        StagingRoot = Path.GetFullPath(stagingRoot);
        _proxyPool = proxyPool;
        Directory.CreateDirectory(StagingRoot);
    }

    internal DownloaderPyHostClient(string stagingRoot, ProxyPoolAdapter pool,
        string profileIdentity, ProxyLease fixedLease,
        Func<JsonObject, CancellationToken, Task<JsonObject>>? openSession = null,
        Func<string, JsonObject, CancellationToken, Task<JsonObject>>? command = null) : this(stagingRoot, pool)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(profileIdentity, @"^queue-[a-f0-9]{32}$"))
            throw new ArgumentException("Invalid Queue profile identity.", nameof(profileIdentity));
        _profileIdentity = profileIdentity;
        _fixedLease = fixedLease;
        _openSessionOverride = openSession;
        _commandOverride = command;
    }

    internal bool HasSessionFor(string provider, bool proxyMode) =>
        HasSessionFor(provider) && _sessionProxyMode == proxyMode;

    internal long SessionGeneration => Volatile.Read(ref _sessionGeneration);

    // Called only inside QueueSharedSessionAdapter's serial gate. Ensuring the
    // borrowed source may reuse this session, but can never bootstrap or replace it.
    internal IDisposable BorrowExistingSession()
    {
        _borrowOnly.Value = true;
        _borrowedSession.Value = _session;
        _borrowedGeneration.Value = Volatile.Read(ref _sessionGeneration);
        return new BorrowScope(this);
    }

    private sealed class BorrowScope(DownloaderPyHostClient owner) : IDisposable
    {
        public void Dispose()
        {
            owner._borrowOnly.Value = false;
            owner._borrowedSession.Value = null;
        }
    }

    internal DownloaderPyHostClient(
        string stagingRoot,
        ProxyPoolAdapter proxyPool,
        Func<JsonObject, CancellationToken, Task<JsonObject>> openSession,
        Func<string, JsonObject, CancellationToken, Task<JsonObject>>? command = null,
        Func<CancellationToken, Task<string>>? egressProbe = null)
        : this(stagingRoot, proxyPool)
    {
        _openSessionOverride = openSession ?? throw new ArgumentNullException(nameof(openSession));
        _commandOverride = command;
        _egressProbeOverride = egressProbe;
    }

    /// <summary>Absolute root every browser write must stay inside.</summary>
    public string StagingRoot { get; }

    /// <summary>
    /// Whether the next explicit browser-backed action should use a visible
    /// window. Off preserves the Downloader's normal headless behavior.
    /// </summary>
    public bool ShowBrowser
    {
        get => Volatile.Read(ref _showBrowser) != 0;
        set => Volatile.Write(ref _showBrowser, value ? 1 : 0);
    }

    /// <summary>
    /// Non-blocking presentation snapshot. A bootstrap owns <see cref="_gate"/>
    /// for as long as 120 seconds, so UI code must never wait on that operation
    /// merely to decide whether the Stop button is enabled.
    /// </summary>
    public bool HasSession => Volatile.Read(ref _session) is not null;

    /// <summary>
    /// Full canonical endpoint used by the current interactive browser
    /// session. Null means direct mode or no active browser session.
    /// </summary>
    public string? ActiveProxyDisplay => Volatile.Read(ref _activeProxyDisplay);

    /// <summary>
    /// Public IP observed from the active browser context. Null means there is
    /// no active session or the probe did not complete.
    /// </summary>
    public string? ActiveEgressIp => Volatile.Read(ref _activeEgressIp);

    /// <summary>
    /// Closes the interactive browser and marks its endpoint to be excluded
    /// from the next proxy reservation. Returns false when there is no active
    /// rotatable proxy session.
    /// </summary>
    public bool RotateProxy()
    {
        if (_fixedLease is not null || _proxyPool?.IsProxyMode != true)
        {
            return false;
        }

        var currentKey = Volatile.Read(ref _activeProxyKey);
        if (string.IsNullOrWhiteSpace(currentKey))
        {
            return false;
        }

        var hasAlternative = _proxyPool.AvailableCandidates(ProxyTarget.Browser)
            .Any(endpoint => !string.Equals(
                endpoint.Canonical, currentKey, StringComparison.Ordinal));
        if (!hasAlternative)
        {
            return false;
        }

        Volatile.Write(ref _nextProxySkipKey, currentKey);
        AbortSession();
        return true;
    }

    /// <summary>
    /// Reopens the active browser through alternate pool endpoints. A candidate
    /// is accepted only after its browser-context egress IP differs from the
    /// current verified IP; otherwise the previous endpoint is restored.
    /// </summary>
    public async Task<ProxyRotationResult> RotateProxyWithVerifiedEgressAsync(
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_fixedLease is not null || _proxyPool?.IsProxyMode != true
                || _session is null || _sessionReservation?.Lease is not { } originalLease
                || _sessionProvider is not { } provider || _sessionStartUrl is not { } startUrl
                || _sessionHeadless is not { } headless)
            {
                return new(false, ActiveProxyDisplay, ActiveEgressIp,
                    "Proxy browser session is not ready for rotation.");
            }

            string? previousIp;
            try
            {
                previousIp = await ProbeEgressCoreAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                return new(false, ActiveProxyDisplay, null,
                    "Current proxy egress IP could not be verified; rotation was not started: "
                    + exception.GetBaseException().Message);
            }
            if (previousIp is null)
            {
                return new(false, ActiveProxyDisplay, null,
                    "Current proxy egress IP could not be verified; rotation was not started.");
            }

            Volatile.Write(ref _activeEgressIp, previousIp);
            var excluded = new HashSet<string>(StringComparer.Ordinal)
            {
                originalLease.Endpoint.Canonical,
            };
            var maximumCandidates = _proxyPool.AvailableCandidates(ProxyTarget.Browser).Count;
            Exception? lastFailure = null;

            await CloseSessionCoreAsync(cancellationToken).ConfigureAwait(false);
            for (var candidateAttempt = 0; candidateAttempt < maximumCandidates; candidateAttempt++)
            {
                try
                {
                    var response = await OpenWithProxyFailoverAsync(
                        provider, startUrl, headless, cancellationToken, excluded).ConfigureAwait(false);
                    SetOpenedSession(response, provider, startUrl, headless);

                    var candidateIp = await ProbeEgressCoreAsync(cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(candidateIp)
                        && !string.Equals(candidateIp, previousIp, StringComparison.Ordinal))
                    {
                        Volatile.Write(ref _activeEgressIp, candidateIp);
                        return new(true, ActiveProxyDisplay, candidateIp,
                            "Proxy changed and egress IP was verified.");
                    }

                    lastFailure = new PyHostException(
                        "PROXY_EGRESS_UNCHANGED",
                        "candidate proxy has the same public egress IP");
                    if (Volatile.Read(ref _activeProxyKey) is { } rejected)
                    {
                        excluded.Add(rejected);
                    }
                    await CloseSessionCoreAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    lastFailure = exception;
                    if (Volatile.Read(ref _activeProxyKey) is { } rejected)
                    {
                        excluded.Add(rejected);
                    }
                    try { await CloseSessionCoreAsync(CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception closeException) { lastFailure = closeException; }
                }
            }

            try
            {
                var restored = await OpenWithProxyFailoverAsync(
                    provider,
                    startUrl,
                    headless,
                    cancellationToken,
                    candidatesOverride: [originalLease.Endpoint]).ConfigureAwait(false);
                SetOpenedSession(restored, provider, startUrl, headless);
                Volatile.Write(ref _activeEgressIp, previousIp);
                return new(false, ActiveProxyDisplay, previousIp,
                    "No proxy with a different verified egress IP is available in the pool.");
            }
            catch (Exception restoreException) when (!cancellationToken.IsCancellationRequested)
            {
                return new(false, null, null,
                    "No different egress IP was found and the original session could not be restored: "
                    + (lastFailure ?? restoreException).GetBaseException().Message);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Non-blocking provider-specific readiness snapshot used by Queue. This
    /// never creates a host or waits for an in-flight bootstrap.
    /// </summary>
    public bool HasSessionFor(string provider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        return Volatile.Read(ref _session) is not null
            && string.Equals(
                Volatile.Read(ref _sessionProvider),
                provider,
                StringComparison.Ordinal);
    }

    /// <summary>
    /// Ensures a browser session for one provider, opening the provider page so
    /// the secure session is negotiated before any API call. Reuses the existing
    /// session when the provider matches.
    /// </summary>
    public async Task<string> EnsureSessionAsync(
        string provider,
        string url,
        bool headless,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ThrowIfDisposed();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_borrowOnly.Value)
            {
                if (!HasSessionFor(provider) || _session != _borrowedSession.Value
                    || _sessionGeneration != _borrowedGeneration.Value)
                    throw new PyHostException("NO_BROWSER_SESSION", "Shared session is no longer available.");
                return _session!;
            }
            if (_session is not null
                && string.Equals(_sessionProvider, provider, StringComparison.Ordinal)
                && _sessionHeadless == headless
                && _sessionProxyMode == (_fixedLease is not null || _proxyPool?.IsProxyMode == true))
            {
                return _session;
            }

            await CloseSessionCoreAsync(cancellationToken).ConfigureAwait(false);

            var response = await OpenWithProxyFailoverAsync(
                provider,
                url,
                headless,
                cancellationToken).ConfigureAwait(false);

            SetOpenedSession(response, provider, url, headless);
            try
            {
                Volatile.Write(ref _activeEgressIp,
                    await ProbeEgressCoreAsync(cancellationToken).ConfigureAwait(false));
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                // An egress diagnostic must not turn an otherwise usable provider
                // session into a failed catalog start. Explicit rotation refuses
                // to proceed until this value can be verified.
                Volatile.Write(ref _activeEgressIp, null);
                System.Diagnostics.Trace.TraceWarning(
                    "[Downloader] egress probe unavailable: " + exception.GetBaseException().Message);
            }
            return _session!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// One API call through the page context, so provider signing and cookies
    /// apply. The response is bounded well under the protocol limit.
    /// </summary>
    public async Task<JsonObject> ApiAsync(string url, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        try
        {
            return await SendApiAsync(url, cancellationToken).ConfigureAwait(false);
        }
        catch (PyHostException exception) when (
            exception.Code is "SITE_CHALLENGE_TIMEOUT" or "API_CLIENT_UNAVAILABLE"
            && _fixedLease is null
            && _proxyPool?.IsProxyMode == true)
        {
            var provider = Volatile.Read(ref _sessionProvider);
            var startUrl = Volatile.Read(ref _sessionStartUrl);
            var headless = _sessionHeadless;
            if (provider is null || startUrl is null || headless is null
                || !RotateProxyAfterFailure())
            {
                throw;
            }

            await EnsureSessionAsync(provider, startUrl, headless.Value, cancellationToken)
                .ConfigureAwait(false);
            return await SendApiAsync(url, cancellationToken).ConfigureAwait(false);
        }
    }

    private Task<JsonObject> SendApiAsync(string url, CancellationToken cancellationToken) =>
        SendOnSessionAsync(
            "downloader.api",
            payload => payload["url"] = url,
            payload => payload["timeout_ms"] = (int)ApiTimeout.TotalMilliseconds,
            ApiTimeout,
            cancellationToken);

    internal Task<JsonObject> ReadComixCatalogPageAsync(
        JsonObject request, long generation, CancellationToken cancellationToken) =>
        SendOnSessionAsync("downloader.comix.catalog_page",
            payload => payload["request"] = request,
            payload => payload["timeout_ms"] = (int)ApiTimeout.TotalMilliseconds - 5000,
            ApiTimeout, cancellationToken, requiredProvider: "comix", requiredGeneration: generation);

    internal Task<JsonObject> ReadComixReaderManifestAsync(
        RemoteChapterIdentity chapter, long generation, CancellationToken cancellationToken) =>
        SendOnSessionAsync("downloader.comix.reader_manifest",
            payload =>
            {
                payload["title_hid"] = chapter.Title.TitleHid;
                payload["title_id"] = chapter.Title.TitleId;
                payload["chapter_id"] = chapter.ChapterId;
                payload["chapter_number"] = chapter.ChapterNumber;
                payload["timeout_ms"] = (int)ApiTimeout.TotalMilliseconds - 5000;
            }, null, ApiTimeout, cancellationToken, requiredProvider: "comix", requiredGeneration: generation);

    /// <summary>
    /// Browser-context fetch of one page into staging. The destination is
    /// validated here and again in Python, and only evidence comes back.
    /// </summary>
    public async Task<BrowserFetchEvidence> FetchToStagingAsync(
        string url,
        string relativePath,
        string? referer,
        bool requiredProxyMode,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);

        var target = ResolveContained(relativePath);
        var response = await SendOnSessionAsync(
            "downloader.fetch",
            payload =>
            {
                payload["url"] = url;
                payload["path"] = target;
                payload["root"] = StagingRoot;
                payload["timeout_ms"] = (int)PageTimeout.TotalMilliseconds;
                if (!string.IsNullOrWhiteSpace(referer))
                {
                    payload["referer"] = referer;
                }
            },
            null,
            PageTimeout,
            cancellationToken,
            requiredProxyMode).ConfigureAwait(false);

        return ReadFetchEvidence(response);
    }

    internal async Task<BrowserFetchEvidence> CaptureComixReaderPageAsync(
        long generation, string readerId, string url,
        int pageCount, RemotePage page, string relativePath, CancellationToken cancellationToken)
    {
        var target = ResolveContained(relativePath);
        var response = await SendOnSessionAsync(
            "downloader.comix.reader_page",
            payload =>
            {
                payload["reader"] = readerId;
                payload["url"] = url;
                // The live-reader manifest identifies slots in the chapter, not CDN URLs.
                payload["page_url"] = page.Url == url ? null : page.Url;
                payload["ordinal"] = page.Ordinal;
                payload["page_count"] = pageCount;
                payload["path"] = target;
                payload["root"] = StagingRoot;
                payload["timeout_ms"] = (int)ApiTimeout.TotalMilliseconds - 5000;
            },
            null, ApiTimeout, cancellationToken, requiredProvider: "comix", requiredGeneration: generation).ConfigureAwait(false);
        return ReadFetchEvidence(response);
    }

    internal Task CloseComixChapterReaderAsync(long generation, string readerId) =>
        SendOnSessionAsync("downloader.comix.reader_close", payload => payload["reader"] = readerId,
            null, PageTimeout, CancellationToken.None, requiredProvider: "comix", requiredGeneration: generation);

    private static BrowserFetchEvidence ReadFetchEvidence(JsonObject response) =>
        new(
            response["status"]?.GetValue<int>() ?? 0,
            response["bytes"]?.GetValue<long>() ?? 0,
            response["sha256"]?.GetValue<string>(),
            response["content_type"]?.GetValue<string>() ?? string.Empty,
            response["path"]?.GetValue<string>(),
            ReadHeaders(response["response_headers"] as JsonObject));
    public async Task<IReadOnlyList<BrowserRenderedPage>> RenderChapterToStagingAsync(
        string url,
        string relativeDirectory,
        bool requiredProxyMode,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeDirectory);
        var directory = ResolveContained(relativeDirectory);
        var response = await SendOnSessionAsync(
            "downloader.render",
            payload =>
            {
                payload["url"] = url;
                payload["root"] = StagingRoot;
                payload["directory"] = directory;
                payload["timeout_ms"] = (int)ProtectedRenderTimeout.TotalMilliseconds;
            },
            null,
            ProtectedRenderTimeout,
            cancellationToken,
            requiredProxyMode).ConfigureAwait(false);
        var pages = response["pages"] as JsonArray
            ?? throw new InvalidOperationException("browser render returned no pages");
        return pages.Select(node =>
        {
            var item = node?.AsObject() ?? throw new InvalidOperationException("invalid rendered page");
            return new BrowserRenderedPage(
                item["ordinal"]?.GetValue<int>() ?? throw new InvalidOperationException("rendered page ordinal missing"),
                item["path"]?.GetValue<string>() ?? throw new InvalidOperationException("rendered page path missing"),
                item["bytes"]?.GetValue<long>() ?? 0,
                item["sha256"]?.GetValue<string>() ?? throw new InvalidOperationException("rendered page hash missing"),
                item["content_type"]?.GetValue<string>() ?? "image/jpeg",
                item["width"]?.GetValue<int>() ?? 0,
                item["height"]?.GetValue<int>() ?? 0);
        }).OrderBy(page => page.Ordinal).ToArray();
    }

    private static IReadOnlyDictionary<string, string>? ReadHeaders(JsonObject? value)
    {
        if (value is null) return null;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in value)
        {
            if (pair.Value is JsonValue node && node.TryGetValue<string>(out var text))
            {
                headers[pair.Key] = text;
            }
        }

        return headers;
    }

    /// <summary>
    /// Releases the browser without ending the host, so a failed provider
    /// handshake can retry cleanly. It is never triggered by inactivity or
    /// routed-view navigation.
    /// </summary>
    public async Task ReleaseSessionAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await CloseSessionCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Stops the Downloader-owned host immediately. The active request fails at
    /// once and a later explicit action creates a new host and browser session.
    /// This never targets CamoProf or another module's process.
    /// </summary>
    public void AbortSession()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var host = Interlocked.Exchange(ref _host, null);
        Interlocked.Exchange(ref _session, null);
        Interlocked.Exchange(ref _sessionProvider, null);
        Interlocked.Exchange(ref _sessionStartUrl, null);
        _sessionHeadless = null;
        _sessionProxyMode = false;
        Volatile.Write(ref _activeProxyDisplay, null);
        Volatile.Write(ref _activeProxyKey, null);
        Volatile.Write(ref _activeEgressIp, null);
        host?.Abort();
        Interlocked.Exchange(ref _sessionReservation, null)?.Dispose();
    }

    private bool RotateProxyAfterFailure()
    {
        var reservation = Volatile.Read(ref _sessionReservation);
        if (reservation is not null)
        {
            _proxyPool?.ReportFailure(reservation.Lease);
        }
        return RotateProxy();
    }

    /// <summary>Canonicalizes a staging-relative path and refuses escapes.</summary>
    public string ResolveContained(string relativePath)
    {
        var candidate = Path.GetFullPath(Path.Combine(StagingRoot, relativePath));
        var root = Path.GetFullPath(StagingRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "path unduhan keluar dari staging Downloader: " + relativePath);
        }

        return candidate;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        PyHost? host;
        string? session;
        _gate.Wait();
        try
        {
            host = _host;
            session = _session;
            _host = null;
            _session = null;
            _sessionProvider = null;
            _sessionHeadless = null;
            _sessionProxyMode = false;
        }
        finally
        {
            _gate.Release();
        }

        if (host is null)
        {
            return;
        }

        // PyHost.Dispose walks its graceful shutdown ladder and can wait for a
        // browser to close. Keep that off the caller's thread, matching the
        // existing CamoProf composition; the ladder's last step kills the tree,
        // and only this feature's own process is ever targeted.
        _ = Task.Run(() =>
        {
            if (session is not null)
            {
                try
                {
                    host.SendAsync(
                        "downloader.close",
                        new JsonObject { ["session"] = session },
                        ApiTimeout,
                        CancellationToken.None).GetAwaiter().GetResult();
                }
                catch (Exception)
                {
                    // Dispose below is the backstop.
                }
            }

            host.Dispose();
            Interlocked.Exchange(ref _sessionReservation, null)?.Dispose();
        });

        _gate.Dispose();
    }

    private async Task<JsonObject> SendOnSessionAsync(
        string command,
        Action<JsonObject> configure,
        Action<JsonObject>? configureExtra,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        bool? requiredProxyMode = null,
        string? requiredProvider = null,
        long? requiredGeneration = null)
    {
        ThrowIfDisposed();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_session is null || (_borrowOnly.Value && (_session != _borrowedSession.Value
                || _sessionGeneration != _borrowedGeneration.Value))
                || (requiredGeneration is { } generation && (_sessionGeneration != generation
                    || !string.Equals(requiredProvider, _sessionProvider, StringComparison.Ordinal))))
            {
                throw new PyHostException(
                    "NO_BROWSER_SESSION",
                    "tidak ada session browser Downloader; buka provider lebih dulu");
            }
            if (requiredProxyMode is { } expected && _sessionProxyMode != expected)
            {
                throw new PyHostException(
                    "SESSION_TRANSPORT_MISMATCH",
                    "session browser tidak memakai mode proxy/direct yang dikunci untuk chapter ini");
            }

            var payload = new JsonObject { ["session"] = _session };
            // Reader commands write to this job's staging. Once started, settle
            // the command before cancellation can release or remove those files.
            var commandToken = requiredGeneration is null ? cancellationToken : CancellationToken.None;
            configure(payload);
            configureExtra?.Invoke(payload);
            cancellationToken.ThrowIfCancellationRequested();
            if (_commandOverride is not null)
                return await _commandOverride(command, payload, commandToken).ConfigureAwait(false);
            var host = await EnsureHostCoreAsync().ConfigureAwait(false);

            try
            {
                var response = await host
                    .SendAsync(command, payload, timeout, commandToken)
                    .ConfigureAwait(false);
                return response;
            }
            catch (PyHostException ex) when ((_borrowOnly.Value || requiredGeneration is not null) && ex.Code == "TIMEOUT")
            {
                // The protocol owner dispatches serially. A successful ping is
                // a settlement barrier for the previous timed-out command. Do
                // not release the borrowed gate/staging merely because C# timed out.
                while (true)
                {
                    try { await host.PingAsync(CancellationToken.None).ConfigureAwait(false); break; }
                    catch (PyHostException pending) when (pending.Code == "TIMEOUT") { }
                    catch (Exception) { break; } // stopped/exited host can no longer write
                }
                throw;
            }
            catch (PyHostException ex) when (ex.Code is "BROWSER_GONE" or "HOST_EXITED" or "SESSION_NOT_FOUND")
            {
                // The browser is gone: drop the local registration so the next
                // explicit action bootstraps a fresh one.
                _session = null;
                _sessionProvider = null;
                _sessionStartUrl = null;
                _sessionHeadless = null;
                _sessionProxyMode = false;
                Volatile.Write(ref _activeProxyDisplay, null);
                Volatile.Write(ref _activeProxyKey, null);
                Volatile.Write(ref _activeEgressIp, null);
                Interlocked.Exchange(ref _sessionReservation, null)?.Dispose();
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<JsonObject> OpenWithProxyFailoverAsync(
        string provider,
        string url,
        bool headless,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? excludedCandidates = null,
        IReadOnlyList<ProxyEndpoint>? candidatesOverride = null)
    {
        var attempts = _fixedLease is not null ? 1 : _proxyPool?.IsProxyMode == true ? MaxProxyOpenAttempts : 1;
        var skipKey = Interlocked.Exchange(ref _nextProxySkipKey, null);
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lease = _fixedLease;
            if (lease is null && _proxyPool?.IsProxyMode == true)
            {
                var candidates = candidatesOverride ?? _proxyPool.AvailableCandidates(ProxyTarget.Browser);
                if (excludedCandidates is not null)
                {
                    candidates = candidates.Where(endpoint => !excludedCandidates.Contains(endpoint.Canonical)).ToArray();
                }
                if (!string.IsNullOrWhiteSpace(skipKey))
                {
                    var alternatives = candidates
                        .Where(endpoint => !string.Equals(
                            endpoint.Canonical, skipKey, StringComparison.Ordinal))
                        .ToArray();
                    if (alternatives.Length > 0) candidates = alternatives;
                }
                if (candidates.Count == 0)
                {
                    throw new ProxyPoolException("PROXY_POOL_EXHAUSTED", "no eligible browser proxy remains for rotation");
                }
                _sessionReservation = await _proxyPool.ReserveAsync(
                    "downloader-browser", candidates, cancellationToken)
                    .ConfigureAwait(false);
                lease = _sessionReservation.Lease;
            }
            var parameters = new JsonObject
            {
                ["provider"] = provider,
                ["url"] = url,
                ["headless"] = headless,
                ["timeout_ms"] = (int)BootstrapTimeout.TotalMilliseconds,
            };
            if (lease is not null)
            {
                parameters["proxy"] = lease.ToLaunchOptions().ToJson();
                var connectTimeout = provider == "comix" ? ComixProxyConnectTimeout : ProxyConnectTimeout;
                parameters["connect_timeout_ms"] = (int)connectTimeout.TotalMilliseconds;
            }
            if (_profileIdentity is not null) parameters["profile_identity"] = _profileIdentity;

            try
            {
                if (_openSessionOverride is not null)
                {
                    return await _openSessionOverride(parameters, cancellationToken).ConfigureAwait(false);
                }

                var host = await EnsureHostCoreAsync().ConfigureAwait(false);
                return await host
                    .SendAsync("downloader.open", parameters, BootstrapTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (
                lease is not null
                && IsRetryableProxyOpenFailure(ex, cancellationToken))
            {
                _proxyPool?.ReportFailure(lease);
                Interlocked.Exchange(ref _sessionReservation, null)?.Dispose();
                if (attempt >= attempts) throw;
            }
            catch
            {
                Interlocked.Exchange(ref _sessionReservation, null)?.Dispose();
                throw;
            }
        }
    }

    private void SetOpenedSession(JsonObject response, string provider, string url, bool headless)
    {
        _session = response["session"]?.GetValue<string>()
            ?? throw new PyHostException("BAD_RESPONSE", "downloader.open tidak mengembalikan session");
        _sessionProvider = provider;
        _sessionStartUrl = url;
        _sessionHeadless = headless;
        _sessionProxyMode = _fixedLease is not null || _proxyPool?.IsProxyMode == true;
        var activeLease = _fixedLease ?? _sessionReservation?.Lease;
        Volatile.Write(ref _activeProxyDisplay, activeLease?.Endpoint.Canonical);
        Volatile.Write(ref _activeProxyKey, activeLease?.Endpoint.Canonical);
        Volatile.Write(ref _activeEgressIp, null);
        Interlocked.Increment(ref _sessionGeneration);
    }

    // Called while _gate is held, after _session has been registered.
    private async Task<string?> ProbeEgressCoreAsync(CancellationToken cancellationToken)
    {
        if (_egressProbeOverride is not null)
        {
            return ValidateEgressIp(await _egressProbeOverride(cancellationToken).ConfigureAwait(false));
        }

        // Unit tests with an open-session fake intentionally have no live
        // browser process. Production always reaches the pyhost command below.
        if (_openSessionOverride is not null) return null;
        if (_session is null) return null;

        var host = await EnsureHostCoreAsync().ConfigureAwait(false);
        var response = await host.SendAsync(
            "downloader.egress",
            new JsonObject { ["session"] = _session, ["timeout_ms"] = (int)EgressProbeTimeout.TotalMilliseconds },
            EgressProbeTimeout,
            cancellationToken).ConfigureAwait(false);
        return ValidateEgressIp(response["ip"]?.GetValue<string>());
    }

    private static string ValidateEgressIp(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !IPAddress.TryParse(value.Trim(), out var address))
        {
            throw new PyHostException("BAD_EGRESS_IP", "browser egress probe returned no valid IP address");
        }
        return address.ToString();
    }

    private static bool IsRetryableProxyOpenFailure(
        Exception error,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return false;
        return error is TimeoutException
            || error is PyHostException pyhost
                && pyhost.Code is "BROWSER_LAUNCH" or "TIMEOUT" or "SITE_CHALLENGE_TIMEOUT";
    }

    private async Task CloseSessionCoreAsync(CancellationToken cancellationToken)
    {
        var host = _host;
        var session = _session;
        _session = null;
        _sessionProvider = null;
        _sessionStartUrl = null;
        _sessionHeadless = null;
        _sessionProxyMode = false;
        Volatile.Write(ref _activeProxyDisplay, null);
        Volatile.Write(ref _activeProxyKey, null);
        Volatile.Write(ref _activeEgressIp, null);
        if (host is null || session is null)
        {
            Interlocked.Exchange(ref _sessionReservation, null)?.Dispose();
            return;
        }

        try
        {
            await host.SendAsync(
                "downloader.close",
                new JsonObject { ["session"] = session },
                ApiTimeout,
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // A failed close must settle the owned host before releasing its proxy.
            host.Abort();
            _host = null;
            throw;
        }
        finally { Interlocked.Exchange(ref _sessionReservation, null)?.Dispose(); }
    }

    private async Task<PyHost> EnsureHostCoreAsync()
    {
        if (_host is not null)
        {
            return _host;
        }

        var python = RuntimeSetup.VenvPython;
        if (!File.Exists(python))
        {
            throw new InvalidOperationException(
                "runtime belum siap — jalankan Setup runtime di tab Runtime CamoProf");
        }

        var script = RuntimeSetup.DeployedPyhostScript;
        if (!File.Exists(script))
        {
            throw new InvalidOperationException("payload pyhost tidak ter-deploy: " + script);
        }

        // The host requires an absolute credential root to answer anything but
        // ping. The Downloader never reads or writes Google profiles; it only
        // shares the resolved location so the host starts healthy.
        _host = PyHost.Start(python, script, CredenzPath.Resolve(), PluginName);
        await Task.CompletedTask.ConfigureAwait(false);
        return _host;
    }

    private void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
