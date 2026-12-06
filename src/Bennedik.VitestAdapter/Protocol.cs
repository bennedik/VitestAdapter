using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bennedik.VitestAdapter;

// Messages exchanged with runner.mjs. Keep in sync with the comments at the top of runner.mjs.

internal sealed class RunnerRequest
{
    public required string Mode { get; init; }
    public required string Root { get; init; }
    public string? Config { get; init; }

    /// <summary>null = all test files of the project.</summary>
    public List<FileRequest>? Files { get; init; }
}

internal sealed class FileRequest
{
    public required string File { get; init; }

    /// <summary>Name paths (describes + title) of the tests to run; null = the whole file.</summary>
    public List<string[]>? Names { get; init; }

    /// <summary>
    /// Vitest task ids of the selected tests, sent when a selected test's name is not
    /// unique in its file; Vitest then runs only tests that match a name and an id.
    /// </summary>
    public List<string>? Ids { get; init; }
}

internal sealed class RunnerMessage
{
    public string Type { get; set; } = "";
    public TestInfo? Test { get; set; }
    public ModuleInfo? Module { get; set; }
    public string? Outcome { get; set; }
    public double DurationMs { get; set; }
    public string? Note { get; set; }
    public List<ErrorInfo>? Errors { get; set; }
    public ErrorInfo? Error { get; set; }
    public List<OutputEntry>? Output { get; set; }
    public string? Level { get; set; }
    public string? Message { get; set; }
    public string? Reason { get; set; }

    /// <summary>"closing": how long the runner waits for Vitest to close (global teardown).</summary>
    public double TimeoutMs { get; set; }
    public string? VitestVersion { get; set; }
    public string? NodeVersion { get; set; }
}

internal sealed class TestInfo
{
    public string Fqn { get; set; } = "";
    public string? Id { get; set; }

    /// <summary>Another test of the file has the same full name.</summary>
    public bool Ambiguous { get; set; }
    public string File { get; set; } = "";
    public string RelativeFile { get; set; } = "";
    public string[] Names { get; set; } = [];
    public int Line { get; set; }
    public int Column { get; set; }
    public string? Mode { get; set; }
    public string[]? Tags { get; set; }
}

internal sealed class ModuleInfo
{
    public string File { get; set; } = "";
    public string RelativeFile { get; set; } = "";
}

internal sealed class ErrorInfo
{
    public string? Name { get; set; }
    public string? Message { get; set; }
    public string? Stack { get; set; }
    public string? Diff { get; set; }
    public List<StackFrameInfo>? Frames { get; set; }
}

internal sealed class StackFrameInfo
{
    public string? Method { get; set; }
    public string? File { get; set; }
    public int Line { get; set; }
    public int Column { get; set; }
}

internal sealed class OutputEntry
{
    public string Type { get; set; } = "stdout";
    public string Content { get; set; } = "";
}

internal static class Protocol
{
    public const string Marker = "@@vitest-adapter@@ ";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    /// <summary>
    /// Parses a stdout line. Returns null if the line is not a protocol line. The marker
    /// may be preceded by other text if something wrote to stdout without a newline.
    /// </summary>
    public static RunnerMessage? TryParse(string line)
    {
        var index = line.IndexOf(Marker, StringComparison.Ordinal);
        if (index < 0)
        {
            return null;
        }

        return JsonSerializer.Deserialize<RunnerMessage>(line.AsSpan(index + Marker.Length), JsonOptions);
    }

    public static string Serialize(RunnerRequest request) => JsonSerializer.Serialize(request, JsonOptions);
}
