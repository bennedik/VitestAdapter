using System.Collections.Concurrent;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using TestResult = Microsoft.VisualStudio.TestPlatform.ObjectModel.TestResult;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Adapter;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;

namespace Bennedik.VitestAdapter.Tests;

/// <summary>Records what an adapter reports, like Visual Studio or vstest.console would.</summary>
internal sealed class RecordingHandle : IFrameworkHandle, ITestCaseDiscoverySink
{
    public ConcurrentQueue<(TestMessageLevel Level, string Message)> Messages { get; } = new();
    public ConcurrentQueue<TestCase> Started { get; } = new();
    public ConcurrentQueue<TestResult> Results { get; } = new();
    public ConcurrentQueue<TestCase> Discovered { get; } = new();

    public bool EnableShutdownAfterTestRun { get; set; }

    public TestResult Result(string fqn)
    {
        var matches = Results.Where(r => r.TestCase.FullyQualifiedName == fqn).ToList();
        Assert.HasCount(1, matches, $"Expected exactly one result for '{fqn}'. Results: {string.Join(", ", Results.Select(r => r.TestCase.FullyQualifiedName))}");
        return matches[0];
    }

    public void SendMessage(TestMessageLevel testMessageLevel, string message) => Messages.Enqueue((testMessageLevel, message));
    public void RecordStart(TestCase testCase) => Started.Enqueue(testCase);
    /// <summary>Simulates a slow result sink (Visual Studio under load).</summary>
    public TimeSpan RecordDelay { get; set; }

    public void RecordResult(TestResult testResult)
    {
        if (RecordDelay > TimeSpan.Zero) Thread.Sleep(RecordDelay);
        Results.Enqueue(testResult);
    }
    public void RecordEnd(TestCase testCase, TestOutcome outcome) { }
    public void RecordAttachments(IList<AttachmentSet> attachmentSets) { }
    public int LaunchProcessWithDebuggerAttached(string filePath, string? workingDirectory, string? arguments, IDictionary<string, string?>? environmentVariables) => throw new NotSupportedException();
    public void SendTestCase(TestCase discoveredTest) => Discovered.Enqueue(discoveredTest);
}

/// <summary>The JavaScript fixture project in tests/fixtures/sample.</summary>
internal static class Fixture
{
    public static readonly string RepositoryRoot = FindRepositoryRoot();
    public static readonly string Root = Path.Combine(RepositoryRoot, "tests", "fixtures", "sample");

    public static void RequireInstalled()
    {
        if (!Directory.Exists(Path.Combine(Root, "node_modules", "vitest")))
        {
            Assert.Inconclusive($"Run \"npm ci\" in {Root} first.");
        }
    }

    /// <summary>A fake test dll path with a marker file, in a fresh temp folder.</summary>
    public static string CreateSource(string root, int timeoutSeconds = 300, string config = "")
    {
        var directory = Path.Combine(Path.GetTempPath(), "VitestAdapterTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var source = Path.Combine(directory, "Fixture.Tests.dll");
        File.WriteAllText(Path.ChangeExtension(source, ".vitest.json"),
            $$"""{ "root": "{{root.Replace('\\', '/')}}", "config": "{{config}}", "nodePath": "", "timeoutSeconds": "{{timeoutSeconds}}" }""");
        return source;
    }

    /// <summary>The Vitest version installed in the fixture.</summary>
    public static string VitestVersion => System.Text.Json.JsonDocument.Parse(
        File.ReadAllText(Path.Combine(Root, "node_modules", "vitest", "package.json"))).RootElement.GetProperty("version").GetString()!;

    /// <summary>A copy of a discovered test case for another source (marker file).</summary>
    public static TestCase Relocated(this TestCase testCase, string newSource)
    {
        var copy = new TestCase(testCase.FullyQualifiedName, testCase.ExecutorUri, newSource) { CodeFilePath = testCase.CodeFilePath, LineNumber = testCase.LineNumber };
        copy.SetPropertyValue(VitestProperties.Names, testCase.GetPropertyValue(VitestProperties.Names));
        return copy;
    }

    public static string Fqn(string relativeFile, params string[] names) => string.Join(" > ", [relativeFile, .. names]);

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "VitestAdapter.slnx"))) return directory.FullName;
        }

        throw new InvalidOperationException("Repository root (VitestAdapter.slnx) not found.");
    }
}

/// <summary>Writes small runner.mjs stand-ins that misbehave on purpose.</summary>
internal static class FakeRunner
{
    public static string Write(string body)
    {
        var directory = Path.Combine(Path.GetTempPath(), "VitestAdapterTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "fake-runner.mjs");
        File.WriteAllText(path, """
            const MARKER = '@@vitest-adapter@@ ';
            const send = (m) => process.stdout.write(MARKER + JSON.stringify(m) + '\n');
            const test = (fqn, names) => ({ fqn, id: fqn, file: 'C:/project/test/a.test.js', relativeFile: 'test/a.test.js', names, line: 3, column: 1, mode: 'run', tags: [] });
            for await (const _ of process.stdin) { /* read the request */ }
            send({ type: 'hello', protocol: 1, vitestVersion: '4.1.0', nodeVersion: process.version });

            """ + body);
        return path;
    }

    public static AdapterSettings Settings(int timeoutSeconds = 300, double exitGraceSeconds = 10, double openPipeSeconds = 30)
    {
        var root = Path.Combine(Path.GetTempPath(), "VitestAdapterTests");
        Directory.CreateDirectory(root);
        return new AdapterSettings { Root = root, TimeoutSeconds = timeoutSeconds, ExitGracePeriod = TimeSpan.FromSeconds(exitGraceSeconds), OpenPipeLimit = TimeSpan.FromSeconds(openPipeSeconds) };
    }

    public static TestCase TestCase(string fqn, params string[] names)
    {
        var testCase = new TestCase(fqn, VitestExecutor.ExecutorUri, "C:/project/Fixture.Tests.dll") { CodeFilePath = "C:/project/test/a.test.js" };
        testCase.SetPropertyValue(VitestProperties.Names, names);
        return testCase;
    }
}

/// <summary>A run context with a `dotnet test --filter` expression.</summary>
internal sealed class FilterContext(string filter) : IRunContext
{
    public bool KeepAlive => false;
    public bool InIsolation => false;
    public bool IsDataCollectionEnabled => false;
    public bool IsBeingDebugged => false;
    public string? TestRunDirectory => null;
    public string? SolutionDirectory => null;
    public IRunSettings? RunSettings => null;

    public ITestCaseFilterExpression? GetTestCaseFilter(IEnumerable<string>? supportedProperties, Func<string, TestProperty?> propertyProvider)
    {
        var wrapper = new Microsoft.VisualStudio.TestPlatform.Common.Filtering.FilterExpressionWrapper(filter);
        return new Microsoft.VisualStudio.TestPlatform.Common.Filtering.TestCaseFilterExpression(wrapper);
    }
}
