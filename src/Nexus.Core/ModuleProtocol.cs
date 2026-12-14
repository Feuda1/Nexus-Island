using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nexus.Core;

/// <summary>
/// Wire protocol between the shell and an isolated module process (MOD-1).
/// JSON Lines over the child's stdin/stdout: one message per line.
/// Host → module commands: init / ping / shutdown.
/// Module → host events: ready / pong / error / shutdown-done.
/// Pure data + (de)serialization so both sides and tests share one definition.
/// </summary>
public static class ModuleProtocol
{
    public const string CmdInit = "init";
    public const string CmdPing = "ping";
    public const string CmdShutdown = "shutdown";

    public const string EventReady = "ready";
    public const string EventPong = "pong";
    public const string EventError = "error";
    public const string EventShutdownDone = "shutdown-done";
}

public sealed class ModuleMessage
{
    [JsonPropertyName("cmd")]
    public string? Cmd { get; set; }

    [JsonPropertyName("event")]
    public string? Event { get; set; }

    [JsonPropertyName("value")]
    public string? Value { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("id")]
    public string? Id { get; set; }
}

public static class ModuleMessageJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize(ModuleMessage message) =>
        JsonSerializer.Serialize(message, Options);

    /// <returns>null for blank/invalid lines (caller decides whether to log).</returns>
    public static ModuleMessage? TryDeserialize(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            return JsonSerializer.Deserialize<ModuleMessage>(line, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Manifest of an isolated module placed under the user modules directory.</summary>
public sealed record IsolatedModuleManifest(
    string Id,
    string Name,
    string Version,
    string Description,
    string Dll,
    string EntryType);

/// <summary>JSON (de)serialization for <see cref="IsolatedModuleManifest"/> files.</summary>
public static class IsolatedModuleManifestJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static IsolatedModuleManifest? TryParse(string json)
    {
        try
        {
            var manifest = JsonSerializer.Deserialize<IsolatedModuleManifest>(json, Options);
            return string.IsNullOrWhiteSpace(manifest?.Id) || string.IsNullOrWhiteSpace(manifest.Dll)
                ? null
                : manifest;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
