using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using CitadelBridge;
using Module.Agentrouter.Features.Claim;
using Xunit;

namespace Module.Agentrouter.Tests;

public sealed class ProxyRoutingTests
{
    [Fact]
    public async Task HttpProxy_AnswersAuthenticationChallengeWithoutOriginAuthorization()
    {
        var authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("User:test-pass"));
        using var proxy = new LocalHttpServer("authenticated", requiredAuthorization: authorization);
        var address = new UriBuilder(proxy.Address) { UserName = "User", Password = "test-pass" }.Uri;
        using var handler = AgentRouterProxyHttpHandler.Create(Parse(address));
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

        Assert.Equal("authenticated", await client.GetStringAsync("http://account.test:18080/balance"));

        Assert.Equal(1, proxy.AuthenticatedRequests);
        Assert.Equal(2, proxy.RequestCount);
        Assert.False(proxy.ReceivedOriginAuthorization);
    }

    [Fact]
    public async Task BalanceCheck_UsesSelectedProxyAndPreservesBalanceWhenItFails()
    {
        using var selectedProxy = new LocalHttpServer("proxy unavailable", "502 Bad Gateway");
        using var profile = new StoredProfile();
        var before = File.ReadAllText(profile.Store.PathFor(StoredProfile.Id));
        using var service = new AgentRouterBalanceService(profile.Store, new AgentRouterCheckLimiter());

        var outcome = await service.CheckAsync(StoredProfile.Id, Parse(selectedProxy.Address));

        Assert.Equal("unreachable", outcome.State);
        Assert.Equal(1, selectedProxy.RequestCount);
        Assert.Equal(before, File.ReadAllText(profile.Store.PathFor(StoredProfile.Id)));
    }

    [Fact]
    public async Task LoginCheck_UsesSelectedProxyAndStoresFailureWhenItFails()
    {
        using var selectedProxy = new LocalHttpServer("proxy unavailable", "502 Bad Gateway");
        using var profile = new StoredProfile();
        using var service = new AgentRouterLoginService(profile.Store, new AgentRouterCheckLimiter());

        var outcome = await service.CheckAsync(StoredProfile.Id, Parse(selectedProxy.Address));

        Assert.Equal("saved", outcome.State);
        Assert.Equal(1, selectedProxy.RequestCount);
        var saved = Assert.IsType<AgentRouterRunProfile>(profile.Store.Read(StoredProfile.Id));
        Assert.NotNull(saved.Login);
        Assert.False(saved.Login.Verified);
        Assert.False(saved.Login.Success);
        Assert.Equal("test-only-pat", saved.Pat);
        Assert.Equal(1m, saved.Balance!.Usd);
    }

    [Fact]
    public async Task NoProxy_ReachesOriginInsteadOfSystemProxy()
    {
        using var origin = new LocalHttpServer("origin");
        using var systemProxy = new LocalHttpServer("system proxy");
        var previous = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new WebProxy(systemProxy.Address);
        try
        {
            using var handler = AgentRouterProxyHttpHandler.Create(null);
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

            var body = await client.GetStringAsync(origin.Address);

            Assert.Equal("origin", body);
            Assert.Equal(1, origin.RequestCount);
            Assert.Equal(0, systemProxy.RequestCount);
        }
        finally
        {
            HttpClient.DefaultProxy = previous;
        }
    }

    [Fact]
    public async Task SelectedHttpProxy_ReceivesRequestInsteadOfSystemProxy()
    {
        using var selectedProxy = new LocalHttpServer("selected proxy");
        using var systemProxy = new LocalHttpServer("system proxy");
        var previous = HttpClient.DefaultProxy;
        HttpClient.DefaultProxy = new WebProxy(systemProxy.Address);
        try
        {
            var endpoint = Parse(selectedProxy.Address);
            using var handler = AgentRouterProxyHttpHandler.Create(endpoint);
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

            var body = await client.GetStringAsync("http://account.test:18080/balance");

            Assert.Equal("selected proxy", body);
            Assert.Equal(1, selectedProxy.RequestCount);
            Assert.Equal(0, systemProxy.RequestCount);
        }
        finally
        {
            HttpClient.DefaultProxy = previous;
        }
    }

    private static ProxyEndpoint Parse(Uri address)
    {
        Assert.True(ProxyPoolContract.TryParse(address.ToString(), null, out var endpoint));
        return endpoint;
    }

    private sealed class StoredProfile : IDisposable
    {
        public const string Id = "routing-test";
        private readonly string _root = Path.Combine(Path.GetTempPath(), "agentrouter-proxy-" + Guid.NewGuid());

        public StoredProfile()
        {
            Directory.CreateDirectory(_root);
            Store = new AgentRouterRunProfileStore(_root);
            File.WriteAllText(Store.PathFor(Id), """{"profile":"routing-test","pat":"test-only-pat","user_id":1}""");
            Assert.True(Store.WriteBalance(Id, new BalanceSnapshot(500_000, 0, 1m, 0m, DateTimeOffset.UtcNow)));
        }

        public AgentRouterRunProfileStore Store { get; }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }

    private sealed class LocalHttpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _server;
        private readonly string _body;
        private readonly string _status;
        private readonly string? _requiredAuthorization;
        private int _requestCount;
        private int _authenticatedRequests;
        public int AuthenticatedRequests => Volatile.Read(ref _authenticatedRequests);
        public bool ReceivedOriginAuthorization { get; private set; }

        public LocalHttpServer(string body, string status = "200 OK", string? requiredAuthorization = null)
        {
            _body = body;
            _status = status;
            _requiredAuthorization = requiredAuthorization;
            _listener.Start();
            Address = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");
            _server = ServeAsync();
        }

        public Uri Address { get; }
        public int RequestCount => Volatile.Read(ref _requestCount);

        private async Task ServeAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    var authorized = _requiredAuthorization is null;
                    while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 } line)
                    {
                        if (line.StartsWith("Proxy-Authorization: ", StringComparison.OrdinalIgnoreCase))
                            authorized = line[21..] == _requiredAuthorization;
                        if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                            ReceivedOriginAuthorization = true;
                    }
                    Interlocked.Increment(ref _requestCount);
                    if (!authorized)
                    {
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(
                            "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"local-test\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), _stop.Token);
                        continue;
                    }
                    if (_requiredAuthorization is not null) Interlocked.Increment(ref _authenticatedRequests);
                    var bytes = Encoding.UTF8.GetBytes(_body);
                    var header = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {_status}\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header, _stop.Token);
                    await stream.WriteAsync(bytes, _stop.Token);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _server.GetAwaiter().GetResult();
            _listener.Stop();
            _stop.Dispose();
        }
    }
}
