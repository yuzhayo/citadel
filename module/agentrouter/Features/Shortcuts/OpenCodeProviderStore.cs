using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Module.Agentrouter.Features.Shortcuts;

/// <summary>One OpenCode provider offered by the opencode column.</summary>
internal sealed record OpenCodeProviderChoice(string Id, string Label);

/// <summary>
/// Owns the Agent Router part of the user-global OpenCode config: finding the
/// agentrouter providers and writing one row's key into one provider's
/// <c>settings.apiKey</c>. Everything else in the file is preserved.
/// </summary>
internal sealed class OpenCodeProviderStore
{
    private const string Match = "agentrouter";

    private readonly string _configPath;

    /// <summary>The optional path is the test seam; production uses the global config.</summary>
    internal OpenCodeProviderStore(string? configPath = null)
    {
        _configPath = configPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".config", "opencode", "opencode.json");
    }

    public IReadOnlyList<OpenCodeProviderChoice> Discover()
    {
        var root = ReadRoot();
        if (root?["providers"] is not JsonObject providers)
        {
            return [];
        }

        var choices = new List<OpenCodeProviderChoice>();
        foreach (var entry in providers)
        {
            if (entry.Value is not JsonObject provider)
            {
                continue;
            }

            var name = Text(provider, "name");
            if (!Matches(entry.Key, name))
            {
                continue;
            }

            choices.Add(new OpenCodeProviderChoice(entry.Key, DisplayLabel(name, entry.Key)));
        }
        return choices;
    }

    /// <summary>
    /// Replaces only the selected provider's apiKey. A missing file, provider,
    /// or settings block is a clean refusal with a non-secret error.
    /// </summary>
    public bool TrySetApiKey(string providerId, string apiKey, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(providerId))
        {
            error = "no AgentRouter provider selected";
            return false;
        }
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            error = "no API key captured yet — Claim it first";
            return false;
        }

        var root = ReadRoot();
        if (root is null)
        {
            error = "opencode.json is missing or unreadable";
            return false;
        }
        if (root["providers"] is not JsonObject providers
            || providers[providerId] is not JsonObject provider)
        {
            error = $"provider '{providerId}' not found in opencode.json";
            return false;
        }
        if (!Matches(providerId, Text(provider, "name")))
        {
            error = "provider is not an AgentRouter provider";
            return false;
        }
        if (provider["settings"] is not JsonObject settings)
        {
            error = $"provider '{providerId}' has no settings block";
            return false;
        }

        settings["apiKey"] = apiKey;

        var temporaryPath = _configPath + ".tmp";
        try
        {
            File.WriteAllText(
                temporaryPath,
                root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temporaryPath, _configPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private JsonObject? ReadRoot()
    {
        if (!File.Exists(_configPath))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(File.ReadAllText(_configPath)) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Drop the trailing "(Responses)" marker from the dropdown label.
    /// The provider id and config name are untouched.</summary>
    private static string DisplayLabel(string name, string id)
    {
        var label = string.IsNullOrWhiteSpace(name) ? id : name;
        var open = label.LastIndexOf('(');
        if (open >= 0 && label.EndsWith(')'))
        {
            var inside = label[(open + 1)..^1].Trim();
            if (inside.Equals("response", StringComparison.OrdinalIgnoreCase)
                || inside.Equals("responses", StringComparison.OrdinalIgnoreCase))
            {
                return label[..open].TrimEnd();
            }
        }
        return label;
    }

    private static string Text(JsonObject owner, string key)
        => owner[key] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : string.Empty;

    private static bool Matches(string id, string name)
        => Normalize(id).Contains(Match, StringComparison.Ordinal)
            || Normalize(name).Contains(Match, StringComparison.Ordinal);

    private static string Normalize(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (character is '-' or '_' or ' ')
            {
                continue;
            }
            builder.Append(char.ToLowerInvariant(character));
        }
        return builder.ToString();
    }
}
