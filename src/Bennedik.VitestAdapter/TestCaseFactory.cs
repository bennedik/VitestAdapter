using System.Text;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;

namespace Bennedik.VitestAdapter;

internal static class VitestProperties
{
    /// <summary>
    /// Test Explorer's hierarchy: [container, namespace, class, test group]. Same id and
    /// layout as Microsoft.TestPlatform.AdapterUtilities' HierarchyConstants.
    /// </summary>
    public static readonly TestProperty Hierarchy = TestProperty.Register(
        "TestCase.Hierarchy", "Hierarchy", typeof(string[]), TestPropertyAttributes.Immutable, typeof(TestCase));

    /// <summary>The describe path and title of the test, used to select it in a run.</summary>
    public static readonly TestProperty Names = TestProperty.Register(
        "Vitest.Names", "Vitest names", typeof(string[]), TestPropertyAttributes.Hidden, typeof(TestCase));

    /// <summary>Marks synthetic tests (a file that failed to load, unhandled errors).</summary>
    public static readonly TestProperty Kind = TestProperty.Register(
        "Vitest.Kind", "Vitest kind", typeof(string), TestPropertyAttributes.Hidden, typeof(TestCase));

    /// <summary>Vitest's task id (as of discovery), to select one of several tests with the same name.</summary>
    public static readonly TestProperty Id = TestProperty.Register(
        "Vitest.Id", "Vitest id", typeof(string), TestPropertyAttributes.Hidden, typeof(TestCase));

    /// <summary>True when another test of the same file has the same full name.</summary>
    public static readonly TestProperty Ambiguous = TestProperty.Register(
        "Vitest.Ambiguous", "Vitest ambiguous name", typeof(bool), TestPropertyAttributes.Hidden, typeof(TestCase));
}

internal static partial class TestCaseFactory
{
    public const string LoadErrorKind = "loadError";
    public const string RunErrorsKind = "runErrors";
    public const string SuiteErrorKind = "suiteError";
    public const string LoadErrorTitle = "(file failed to load)";
    /// <summary>Unhandled errors of a run, or a run that broke off.</summary>
    public const string RunErrorsFqn = "(Vitest errors)";

    /// <summary>On Windows file paths compare case-insensitively, elsewhere exactly.</summary>
    public static StringComparer PathComparer { get; } = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static TestCase Create(TestInfo test, string source)
    {
        var title = test.Names.Length > 0 ? test.Names[^1] : test.Fqn;
        var describes = test.Names.Length > 1 ? string.Join(" > ", test.Names[..^1]) : null;

        var testCase = new TestCase(test.Fqn, VitestExecutor.ExecutorUri, source)
        {
            DisplayName = title + DuplicateSuffix(test.Fqn),
            CodeFilePath = ToLocalPath(test.File),
            LineNumber = test.Line,
        };
        testCase.SetPropertyValue(VitestProperties.Hierarchy, new[]
        {
            null,
            test.RelativeFile,
            describes ?? FileName(test.RelativeFile),
            title,
        });
        testCase.SetPropertyValue(VitestProperties.Names, test.Names);
        if (!string.IsNullOrEmpty(test.Id))
        {
            testCase.SetPropertyValue(VitestProperties.Id, test.Id);
            testCase.SetPropertyValue(VitestProperties.Ambiguous, test.Ambiguous);
        }

        foreach (var tag in test.Tags ?? [])
        {
            testCase.Traits.Add("Tag", tag);
        }

        return testCase;
    }

    public static TestCase CreateLoadError(ModuleInfo module, string source)
    {
        var testCase = new TestCase(LoadErrorFqn(module.RelativeFile), VitestExecutor.ExecutorUri, source)
        {
            DisplayName = LoadErrorTitle,
            CodeFilePath = ToLocalPath(module.File),
            LineNumber = 1,
        };
        testCase.SetPropertyValue(VitestProperties.Hierarchy, new[] { null, module.RelativeFile, FileName(module.RelativeFile), LoadErrorTitle });
        testCase.SetPropertyValue(VitestProperties.Kind, LoadErrorKind);
        return testCase;
    }

    /// <summary>
    /// The errors of a suite or file that no test result carries (e.g. a failing afterAll).
    /// Without Vitest.Names, so running it reruns its whole file.
    /// </summary>
    public static TestCase CreateSuiteError(TestInfo info, string source)
    {
        var title = info.Names.Length > 0 ? info.Names[^1] : info.Fqn;
        var describes = info.Names.Length > 1 ? string.Join(" > ", info.Names[..^1]) : null;
        var testCase = new TestCase(info.Fqn, VitestExecutor.ExecutorUri, source)
        {
            DisplayName = title + DuplicateSuffix(info.Fqn),
            CodeFilePath = ToLocalPath(info.File),
            LineNumber = Math.Max(1, info.Line),
        };
        testCase.SetPropertyValue(VitestProperties.Hierarchy, new[] { null, info.RelativeFile, describes ?? FileName(info.RelativeFile), title });
        testCase.SetPropertyValue(VitestProperties.Kind, SuiteErrorKind);
        return testCase;
    }

    public static TestCase CreateRunErrors(string source)
    {
        var testCase = new TestCase(RunErrorsFqn, VitestExecutor.ExecutorUri, source)
        {
            DisplayName = RunErrorsFqn,
        };
        testCase.SetPropertyValue(VitestProperties.Hierarchy, new[] { null, "(Vitest)", "(Vitest)", RunErrorsFqn });
        testCase.SetPropertyValue(VitestProperties.Kind, RunErrorsKind);
        return testCase;
    }

    public static string LoadErrorFqn(string relativeFile) => relativeFile + " > " + LoadErrorTitle;

    /// <summary>Converts the forward-slash paths Vitest reports to the local form.</summary>
    public static string ToLocalPath(string file)
        => string.IsNullOrEmpty(file) ? file : Path.GetFullPath(file.Replace('/', Path.DirectorySeparatorChar));

    private static string FileName(string relativeFile)
    {
        var index = relativeFile.LastIndexOf('/');
        return index >= 0 ? relativeFile[(index + 1)..] : relativeFile;
    }

    private static string DuplicateSuffix(string fqn)
    {
        var match = DuplicateSuffixRegex().Match(fqn);
        return match.Success ? match.Value : "";
    }

    [GeneratedRegex(@" \[\d+\]$")]
    private static partial Regex DuplicateSuffixRegex();
}

internal static class ResultFactory
{
    public static TestResult Create(TestCase testCase, RunnerMessage message)
    {
        var result = new TestResult(testCase)
        {
            Outcome = message.Outcome switch
            {
                "passed" => TestOutcome.Passed,
                "failed" => TestOutcome.Failed,
                "skipped" => TestOutcome.Skipped,
                _ => TestOutcome.None,
            },
            Duration = TimeSpan.FromMilliseconds(Math.Max(0, message.DurationMs)),
            ComputerName = Environment.MachineName,
        };

        var errors = message.Errors ?? [];
        if (errors.Count > 0)
        {
            result.ErrorMessage = FormatMessages(errors);
            result.ErrorStackTrace = FormatStacks(errors);
        }
        else if (result.Outcome == TestOutcome.Skipped && !string.IsNullOrEmpty(message.Note))
        {
            result.ErrorMessage = message.Note;
        }

        AddOutput(result, message.Output);
        return result;
    }

    public static TestResult Failed(TestCase testCase, string errorMessage, string? stackTrace = null) => new(testCase)
    {
        Outcome = TestOutcome.Failed,
        ErrorMessage = errorMessage,
        ErrorStackTrace = stackTrace,
        ComputerName = Environment.MachineName,
    };

    public static void AddOutput(TestResult result, IEnumerable<OutputEntry>? output)
    {
        if (output is null) return;
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        foreach (var entry in output)
        {
            (entry.Type == "stderr" ? stderr : stdout).Append(entry.Content);
        }

        if (stdout.Length > 0) result.Messages.Add(new TestResultMessage(TestResultMessage.StandardOutCategory, stdout.ToString()));
        if (stderr.Length > 0) result.Messages.Add(new TestResultMessage(TestResultMessage.StandardErrorCategory, stderr.ToString()));
    }

    public static string FormatMessages(IEnumerable<ErrorInfo> errors)
    {
        var builder = new StringBuilder();
        foreach (var error in errors)
        {
            if (builder.Length > 0) builder.AppendLine().AppendLine();
            var message = error.Message ?? "";
            if (!string.IsNullOrEmpty(error.Name) && error.Name != "Error" && !message.StartsWith(error.Name, StringComparison.Ordinal))
            {
                builder.Append(error.Name).Append(": ");
            }

            builder.Append(message);
            if (!string.IsNullOrWhiteSpace(error.Diff))
            {
                builder.AppendLine().AppendLine().Append(error.Diff.TrimEnd());
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Writes stack frames as "at f in file:line n", the form Test Explorer turns into
    /// links. Uses Vitest's source-mapped frames when present, otherwise the raw stack.
    /// </summary>
    public static string? FormatStacks(IEnumerable<ErrorInfo> errors)
    {
        var builder = new StringBuilder();
        foreach (var error in errors)
        {
            if (error.Frames is { Count: > 0 } frames)
            {
                foreach (var frame in frames)
                {
                    var method = string.IsNullOrEmpty(frame.Method) ? "<anonymous>" : frame.Method;
                    if (string.IsNullOrEmpty(frame.File))
                    {
                        builder.Append("   at ").AppendLine(method);
                        continue;
                    }

                    var file = frame.File.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
                        ? new Uri(frame.File).LocalPath
                        : frame.File;
                    builder.Append("   at ").Append(method).Append(" in ")
                        .Append(TestCaseFactory.ToLocalPath(file)).Append(":line ").Append(frame.Line).AppendLine();
                }
            }
            else if (!string.IsNullOrEmpty(error.Stack))
            {
                // Drop the message lines that V8 puts in front of the frames.
                var stackLines = error.Stack.Split('\n')
                    .Select(l => l.TrimEnd('\r'))
                    .SkipWhile(l => !l.TrimStart().StartsWith("at ", StringComparison.Ordinal));
                foreach (var l in stackLines) builder.AppendLine(l);
            }
        }

        return builder.Length > 0 ? builder.ToString().TrimEnd() : null;
    }
}
