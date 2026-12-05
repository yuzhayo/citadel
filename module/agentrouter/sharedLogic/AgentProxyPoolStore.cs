using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using CitadelBridge;

namespace Module.Agentrouter.SharedLogic;

internal sealed record AgentProxyPoolState(
    IReadOnlyList<AgentProxyRow> Copied,
    IReadOnlyList<AgentProxyRow> Manual,
    long SourceRevision,
    DateTimeOffset? CopiedAtUtc)
{
    public static AgentProxyPoolState Empty { get; } = new([], [], 0, null);

    public IReadOnlyList<AgentProxyRow> Rows => Copied.Concat(Manual)
        .GroupBy(row => row.Endpoint.Canonical, StringComparer.Ordinal)
        .Select(group => group.First() with
        {
            IsCopied = group.Any(row => row.IsCopied),
            IsManual = group.Any(row => row.IsManual),
        })
        .OrderBy(row => row.Endpoint.Canonical, StringComparer.Ordinal).ToArray();
}

/// <summary>The only writer of Agent Router's copied/manual proxy memberships.</summary>
internal sealed class AgentProxyPoolStore
{
    private const int Schema = 1;
    private readonly object _sync = new();
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter<ProxyHealthState>() },
    };

    public AgentProxyPoolStore(string? path = null) => StatePath = path ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Citadel", "agentrouter", "proxy-pool.json");

    public string StatePath { get; }

    public AgentProxyPoolState Read()
    {
        lock (_sync) return ReadUnlocked();
    }

    public void ReplaceCopied(IReadOnlyList<AgentProxyRow> rows, long sourceRevision)
    {
        lock (_sync)
        {
            var current = ReadUnlocked();
            WriteUnlocked(current with
            {
                Copied = rows.Select(row => row with { IsCopied = true, IsManual = false }).ToArray(),
                SourceRevision = sourceRevision,
                CopiedAtUtc = DateTimeOffset.UtcNow,
            });
        }
    }

    public int AddManual(IEnumerable<ProxyEndpoint> endpoints)
    {
        lock (_sync)
        {
            var current = ReadUnlocked();
            var manual = current.Manual.ToDictionary(row => row.Endpoint.Canonical, StringComparer.Ordinal);
            var added = 0;
            foreach (var endpoint in endpoints)
            {
                if (manual.TryAdd(endpoint.Canonical, new AgentProxyRow(
                    endpoint, ProxyHealthState.Unknown, null, null, null, null,
                    IsManual: true, IsCopied: false))) added++;
            }
            if (added > 0) WriteUnlocked(current with { Manual = manual.Values.ToArray() });
            return added;
        }
    }

    private AgentProxyPoolState ReadUnlocked()
    {
        if (!File.Exists(StatePath)) return AgentProxyPoolState.Empty;
        Document? document;
        try
        {
            document = JsonSerializer.Deserialize<Document>(File.ReadAllText(StatePath), Options);
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Agent Router proxy state is invalid; the saved file was preserved.");
        }
        if (document is null || document.Schema != Schema || document.Copied is null || document.Manual is null)
            throw new InvalidDataException("Unsupported Agent Router proxy state; the saved file was preserved.");
        return new AgentProxyPoolState(
            ReadEntries(document.Copied, manual: false), ReadEntries(document.Manual, manual: true),
            document.SourceRevision, document.CopiedAtUtc);
    }

    private static AgentProxyRow[] ReadEntries(Entry[] entries, bool manual)
    {
        var rows = new Dictionary<string, AgentProxyRow>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry is null || !ProxyPoolContract.TryParse(entry.Url, null, out var endpoint)
                || !Enum.IsDefined(entry.Health))
                throw new InvalidDataException("Invalid endpoint in Agent Router proxy state; the saved file was preserved.");
            rows.TryAdd(endpoint.Canonical, new AgentProxyRow(endpoint,
                manual ? ProxyHealthState.Unknown : entry.Health,
                manual ? null : entry.LatencyMilliseconds,
                manual ? null : entry.CheckedAtUtc,
                manual ? null : entry.Diagnostic,
                manual ? null : entry.OriginAccountId, manual, !manual));
        }
        return rows.Values.ToArray();
    }

    private void WriteUnlocked(AgentProxyPoolState state)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(StatePath))!;
        Directory.CreateDirectory(folder);
        var staging = Path.Combine(folder, Path.GetFileName(StatePath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var document = new Document(Schema, state.Copied.Select(Entry.From).ToArray(),
                state.Manual.Select(Entry.From).ToArray(), state.SourceRevision, state.CopiedAtUtc);
            File.WriteAllText(staging, JsonSerializer.Serialize(document, Options));
            File.Move(staging, StatePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(staging)) File.Delete(staging);
        }
    }

    private sealed record Document(int Schema, Entry[]? Copied, Entry[]? Manual,
        long SourceRevision, DateTimeOffset? CopiedAtUtc);

    private sealed record Entry(string Url, ProxyHealthState Health, long? LatencyMilliseconds,
        DateTimeOffset? CheckedAtUtc, string? Diagnostic, string? OriginAccountId)
    {
        public static Entry From(AgentProxyRow row) => new(row.Endpoint.Canonical, row.Health,
            row.LatencyMilliseconds, row.CheckedAtUtc, row.Diagnostic, row.OriginAccountId);
    }
}
