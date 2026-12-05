using System;
using System.IO;
using System.Text.Json.Nodes;
using Module.Agentrouter.Features.Shortcuts;
using Xunit;

namespace Module.Agentrouter.Tests;

public sealed class OpenCodeProviderStoreTests
{
    [Fact]
    public void Discover_FindsHyphenatedAgentRouterProviders()
    {
        using var fixture = new ConfigFixture();

        var choices = fixture.Store.Discover();

        Assert.Equal(2, choices.Count);
        Assert.Contains(choices, choice => choice.Id == "agent-router-1"
            && choice.Label == "AgentRouter 1");
        Assert.Contains(choices, choice => choice.Id == "agent-router-2");
        Assert.DoesNotContain(choices, choice => choice.Id == "other-provider");
    }

    [Fact]
    public void TrySetApiKey_ReplacesOnlySelectedProviderAndPreservesRest()
    {
        using var fixture = new ConfigFixture();

        var ok = fixture.Store.TrySetApiKey("agent-router-2", "sk-new-key", out var error);

        Assert.True(ok, error);
        var root = JsonNode.Parse(File.ReadAllText(fixture.ConfigPath))!.AsObject();
        var providers = root["providers"]!.AsObject();
        Assert.Equal("sk-new-key",
            providers["agent-router-2"]!["settings"]!["apiKey"]!.GetValue<string>());
        Assert.Equal("keep-me",
            providers["agent-router-1"]!["settings"]!["apiKey"]!.GetValue<string>());
        Assert.Equal("untouched",
            providers["other-provider"]!["settings"]!["apiKey"]!.GetValue<string>());
        Assert.Equal("global", root["model"]!.GetValue<string>());
        Assert.NotNull(root["mcp"]!["servers"]);
    }

    [Fact]
    public void TrySetApiKey_UnknownProvider_LeavesFileByteIdentical()
    {
        using var fixture = new ConfigFixture();
        var before = File.ReadAllBytes(fixture.ConfigPath);

        var ok = fixture.Store.TrySetApiKey("does-not-exist", "sk-new", out var error);

        Assert.False(ok);
        Assert.Contains("not found", error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(fixture.ConfigPath));
    }

    [Fact]
    public void Discover_MissingConfigReturnsEmpty()
    {
        var store = new OpenCodeProviderStore(Path.Combine(
            AppContext.BaseDirectory, "opencode-fixtures", "missing.json"));

        Assert.Empty(store.Discover());
        Assert.False(store.TrySetApiKey("agent-router-1", "sk-new", out var error));
        Assert.Contains("unreadable", error, StringComparison.Ordinal);
    }

    private sealed class ConfigFixture : IDisposable
    {
        public ConfigFixture()
        {
            var directory = Path.Combine(AppContext.BaseDirectory, "opencode-fixtures");
            Directory.CreateDirectory(directory);
            ConfigPath = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(ConfigPath, """
            {
              "$schema": "https://opencode.ai/config.json",
              "model": "global",
              "providers": {
                "agent-router-1": {
                  "name": "AgentRouter 1 (Responses)",
                  "settings": { "baseURL": "https://a.test/", "apiKey": "keep-me" }
                },
                "agent-router-2": {
                  "name": "AgentRouter 2 (Responses)",
                  "settings": { "baseURL": "https://b.test/", "apiKey": "old" }
                },
                "other-provider": {
                  "name": "Unrelated",
                  "settings": { "apiKey": "untouched" }
                }
              },
              "mcp": { "servers": {} }
            }
            """);
            Store = new OpenCodeProviderStore(ConfigPath);
        }

        public string ConfigPath { get; }

        public OpenCodeProviderStore Store { get; }

        public void Dispose()
        {
            if (File.Exists(ConfigPath))
            {
                File.Delete(ConfigPath);
            }
        }
    }
}
