using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Adapter;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;

namespace Bennedik.VitestAdapter;

/// <summary>Runs Vitest tests: one Node process and one Vitest run per test source.</summary>
[ExtensionUri(ExecutorUriString)]
public sealed class VitestExecutor : ITestExecutor
{
    public const string ExecutorUriString = "executor://Bennedik.VitestAdapter/v1";
    public static readonly Uri ExecutorUri = new(ExecutorUriString);

    private CancellationTokenSource cancellation = new();

    /// <summary>For tests of the adapter: a replacement for runner.mjs.</summary>
    internal string? ScriptPath { get; init; }

    public void RunTests(IEnumerable<string>? sources, IRunContext? runContext, IFrameworkHandle? frameworkHandle)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(frameworkHandle);
        cancellation = new CancellationTokenSource();

        foreach (var source in sources)
        {
            if (cancellation.IsCancellationRequested) return;
            var settings = Sources.Load(source, frameworkHandle);
            if (settings is null) continue;

            ITestCaseFilterExpression? filter;
            try
            {
                filter = runContext?.GetTestCaseFilter(TestFilter.SupportedProperties, TestFilter.GetProperty);
            }
            catch (TestPlatformFormatException e)
            {
                frameworkHandle.SendMessage(TestMessageLevel.Error, "[Vitest] Invalid test filter: " + e.Message);
                return;
            }

            if (filter is null)
            {
                new RunSession(source, settings, frameworkHandle, requested: null, ScriptPath).Run(cancellation.Token);
                continue;
            }

            var discovered = VitestDiscoverer.Discover(source, settings, frameworkHandle, cancellation.Token, ScriptPath);
            var selected = discovered.Where(t => filter.MatchTestCase(t, name => TestFilter.GetValue(t, name))).ToList();
            if (selected.Count > 0)
            {
                new RunSession(source, settings, frameworkHandle, selected, ScriptPath).Run(cancellation.Token);
            }
        }
    }

    public void RunTests(IEnumerable<TestCase>? tests, IRunContext? runContext, IFrameworkHandle? frameworkHandle)
    {
        ArgumentNullException.ThrowIfNull(tests);
        ArgumentNullException.ThrowIfNull(frameworkHandle);
        cancellation = new CancellationTokenSource();

        foreach (var group in tests.GroupBy(t => t.Source, StringComparer.OrdinalIgnoreCase))
        {
            if (cancellation.IsCancellationRequested) return;
            var settings = Sources.Load(group.Key, frameworkHandle);
            if (settings is null) continue;
            new RunSession(group.Key, settings, frameworkHandle, group.ToList(), ScriptPath).Run(cancellation.Token);
        }
    }

    public void Cancel() => cancellation.Cancel();
}

/// <summary>The properties `dotnet test --filter` can use.</summary>
internal static class TestFilter
{
    public static readonly string[] SupportedProperties = ["FullyQualifiedName", "Name", "DisplayName", "Tag"];

    public static TestProperty? GetProperty(string name) => name switch
    {
        "FullyQualifiedName" => TestCaseProperties.FullyQualifiedName,
        "Name" or "DisplayName" => TestCaseProperties.DisplayName,
        _ => null,
    };

    public static object? GetValue(TestCase testCase, string name)
    {
        var property = GetProperty(name);
        if (property is not null) return testCase.GetPropertyValue(property);
        var traits = testCase.Traits.Where(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)).Select(t => t.Value).ToArray();
        return traits.Length > 0 ? traits : null;
    }
}
