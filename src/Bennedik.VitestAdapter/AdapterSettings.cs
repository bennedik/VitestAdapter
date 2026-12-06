using System.Text.Json;

namespace Bennedik.VitestAdapter;

/// <summary>
/// Settings for one test source, read from the marker file "&lt;TargetName&gt;.vitest.json"
/// that the package's MSBuild targets write next to the built test dll.
/// </summary>
internal sealed record AdapterSettings
{
    public const string MarkerSuffix = ".vitest.json";
    public const int DefaultTimeoutSeconds = 300;

    /// <summary>Absolute path of the JavaScript project (the folder with package.json).</summary>
    public required string Root { get; init; }

    /// <summary>Optional Vitest config file, absolute or relative to <see cref="Root"/>.</summary>
    public string? Config { get; init; }

    /// <summary>Optional path of node(.exe); otherwise "node" from PATH.</summary>
    public string? NodePath { get; init; }

    /// <summary>Seconds without any message from Vitest before the run is stopped; 0 = never.</summary>
    public int TimeoutSeconds { get; init; } = DefaultTimeoutSeconds;

    /// <summary>Time the Node process gets to exit after Vitest finished. Not configurable in the marker.</summary>
    public TimeSpan ExitGracePeriod { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long to keep reading after the process is gone while something (a child
    /// process) still holds its stdout open. Not set from the marker; tests shorten it.
    /// </summary>
    public TimeSpan OpenPipeLimit { get; init; } = TimeSpan.FromSeconds(30);

    public static string MarkerPathFor(string source)
    {
        var directory = Path.GetDirectoryName(source) ?? "";
        return Path.Combine(directory, Path.GetFileNameWithoutExtension(source) + MarkerSuffix);
    }

    /// <summary>
    /// Returns the settings for <paramref name="source"/>, or null if the source has no
    /// marker file (it is not a Vitest test project). Throws if the marker is invalid.
    /// </summary>
    public static AdapterSettings? TryLoad(string source)
    {
        var marker = MarkerPathFor(source);
        if (!File.Exists(marker))
        {
            return null;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(marker));
        var json = document.RootElement;
        var root = GetString(json, "root");
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new InvalidDataException($"{marker} has no \"root\".");
        }

        var baseDirectory = Path.GetDirectoryName(marker) ?? "";
        root = Path.GetFullPath(Path.Combine(baseDirectory, root));

        var timeout = DefaultTimeoutSeconds;
        if (json.TryGetProperty("timeoutSeconds", out var timeoutElement))
        {
            timeout = timeoutElement.ValueKind switch
            {
                JsonValueKind.Number => timeoutElement.GetInt32(),
                JsonValueKind.String when int.TryParse(timeoutElement.GetString(), out var parsed) => parsed,
                _ => DefaultTimeoutSeconds,
            };
        }

        var config = GetString(json, "config");
        var nodePath = GetString(json, "nodePath");
        return new AdapterSettings
        {
            Root = root,
            Config = string.IsNullOrWhiteSpace(config) ? null : Path.GetFullPath(Path.Combine(root, config)),
            NodePath = string.IsNullOrWhiteSpace(nodePath) ? null : nodePath,
            TimeoutSeconds = Math.Max(0, timeout),
        };
    }

    private static string? GetString(JsonElement json, string name)
        => json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
