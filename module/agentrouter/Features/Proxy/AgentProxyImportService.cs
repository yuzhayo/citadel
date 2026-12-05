using System.IO;
using CitadelBridge;
using Module.Agentrouter.SharedLogic;

namespace Module.Agentrouter.Features.Proxy;

internal sealed record ProxyImportResult(int Added, int Duplicates);

/// <summary>Feature-owned, explicit imports. Local readers never invoke this service.</summary>
internal sealed class AgentProxyImportService
{
    private readonly AgentProxyPoolStore _store;
    private readonly string _sourcePath;
    private readonly Func<ProxyPoolSnapshot> _readSource;

    public AgentProxyImportService(AgentProxyPoolStore store, string? sourcePath = null,
        Func<ProxyPoolSnapshot>? readSource = null)
    {
        _store = store;
        _sourcePath = sourcePath ?? ProxyPoolContract.ActivePoolPath;
        _readSource = readSource ?? (() => ProxyPoolContract.ReadSnapshot(_sourcePath));
    }

    public int CopyCitadelPool()
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (!File.Exists(_sourcePath))
                throw new FileNotFoundException("Citadel Proxy has no readable committed pool. The saved pool was preserved.");
            var pool = _readSource();
            if (pool.SkippedLines != 0)
                throw new InvalidDataException("Citadel Proxy contains malformed entries. The saved pool was preserved.");
            var health = ProxyPoolHealthContract.ReadSnapshot(ProxyPoolHealthContract.HealthPathFor(_sourcePath));
            var origins = ProxyPoolOriginContract.ReadSnapshot(pool, ProxyPoolOriginContract.OriginsPathFor(_sourcePath));
            var confirm = _readSource();
            if (!File.Exists(_sourcePath) || confirm.SkippedLines != 0 || pool.Revision != confirm.Revision
                || ProxyPoolOriginContract.Fingerprint(pool.Endpoints) != ProxyPoolOriginContract.Fingerprint(confirm.Endpoints))
                continue;

            var rows = pool.Endpoints.Select(endpoint =>
            {
                var key = ProxyPoolHealthContract.EndpointKey(endpoint);
                health.Entries.TryGetValue(key, out var record);
                origins.Entries.TryGetValue(key, out var origin);
                return new AgentProxyRow(endpoint, record?.State ?? ProxyHealthState.Unknown,
                    record?.LatencyMilliseconds, record?.CheckedAtUtc, record?.Detail, origin?.AccountId);
            }).ToArray();
            _store.ReplaceCopied(rows, pool.Revision);
            return rows.Length;
        }
        throw new IOException("Citadel Proxy changed while copying. Retry Reload; the saved pool was preserved.");
    }

    public ProxyImportResult AddFromPaste(string text)
    {
        var endpoints = ParsePaste(text);
        var added = _store.AddManual(endpoints);
        return new ProxyImportResult(added, endpoints.Count - added);
    }

    internal static IReadOnlyList<ProxyEndpoint> ParsePaste(string text)
    {
        var endpoints = new List<ProxyEndpoint>();
        var errors = new List<string>();
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            if (string.IsNullOrWhiteSpace(lines[index])) continue;
            var line = lines[index].TrimStart();
            if (!line.Contains("://", StringComparison.Ordinal))
            {
                var parts = line.Split(':', 4);
                if (parts.Length == 4 && int.TryParse(parts[1], out _))
                {
                    line = $"http://{Uri.EscapeDataString(parts[2])}:{Uri.EscapeDataString(parts[3])}@{parts[0]}:{parts[1]}";
                }
                else if (parts.Length == 2)
                {
                    line = "http://" + line.TrimEnd();
                }
                else
                {
                    errors.Add($"Line {index + 1}: expected a proxy URL or host:port:username:password.");
                    continue;
                }
            }
            if (!ProxyPoolContract.TryParse(line, null, out var endpoint))
                errors.Add($"Line {index + 1}: invalid proxy scheme, host, port, or credentials.");
            else
                endpoints.Add(endpoint);
        }
        if (errors.Count > 0) throw new InvalidDataException(string.Join(Environment.NewLine, errors));
        if (endpoints.Count == 0) throw new InvalidDataException("Paste at least one proxy, one per line.");
        return endpoints;
    }
}
