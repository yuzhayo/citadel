using CitadelBridge;

namespace Module.Agentrouter.SharedLogic;

/// <summary>One local endpoint with its copied metadata and source memberships.</summary>
internal sealed record AgentProxyRow(
    ProxyEndpoint Endpoint,
    ProxyHealthState Health,
    long? LatencyMilliseconds,
    DateTimeOffset? CheckedAtUtc,
    string? Diagnostic,
    string? OriginAccountId,
    bool IsManual = false,
    bool IsCopied = true);

internal sealed record AgentProxyChoice(string Value, string Label);

/// <summary>Local read model shared by Proxy and Shortcuts; never reads Citadel's pool.</summary>
internal sealed class AgentProxyPool
{
    private readonly object _sync = new();
    private AgentProxyPoolState _state = AgentProxyPoolState.Empty;

    public AgentProxyPool(AgentProxyPoolStore? store = null) => Store = store ?? new AgentProxyPoolStore();

    public AgentProxyPoolStore Store { get; }

    public IReadOnlyList<AgentProxyRow> Rows
    {
        get
        {
            lock (_sync)
            {
                return _state.Rows;
            }
        }
    }

    public DateTimeOffset? CopiedAtUtc
    {
        get
        {
            lock (_sync)
            {
                return _state.CopiedAtUtc;
            }
        }
    }

    public void Reload()
    {
        var state = Store.Read();
        lock (_sync) _state = state;
    }

    public IReadOnlyList<AgentProxyChoice> Choices(string? selected)
    {
        var choices = new List<AgentProxyChoice> { new("No proxy", "No proxy"), new("Random", "Random") };
        choices.AddRange(Rows.Select(row => new AgentProxyChoice(row.Endpoint.Canonical, Label(row.Endpoint))));
        if (!string.IsNullOrWhiteSpace(selected) && !choices.Any(choice => choice.Value == selected))
            choices.Add(new AgentProxyChoice(selected,
                ProxyPoolContract.TryParse(selected, null, out var endpoint)
                    ? Label(endpoint) + " · saved selection" : "Invalid saved proxy — choose another"));
        return choices;
    }

    public string? Resolve(string selection)
    {
        if (selection.Equals("No proxy", StringComparison.OrdinalIgnoreCase)) return null;
        if (selection.Equals("Random", StringComparison.OrdinalIgnoreCase))
        {
            var rows = Rows;
            if (rows.Count == 0)
                throw new InvalidOperationException("No proxies available. Reload or Add proxy, or select No proxy.");
            return rows[Random.Shared.Next(rows.Count)].Endpoint.Canonical;
        }
        if (!ProxyPoolContract.TryParse(selection, null, out var endpoint))
            throw new InvalidOperationException("Invalid saved proxy. Select a valid proxy or No proxy.");
        return endpoint.Canonical;
    }

    public static string Label(ProxyEndpoint endpoint) => endpoint.HasAuthentication
        ? $"{endpoint.Username}@{endpoint.Server} · {ProxyPoolHealthContract.EndpointKey(endpoint)[..6]}"
        : endpoint.Server;
}
