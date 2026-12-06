using System.Diagnostics;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using TestResult = Microsoft.VisualStudio.TestPlatform.ObjectModel.TestResult;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;

namespace Bennedik.VitestAdapter.Tests;

/// <summary>
/// Discovery and runs against the real Vitest in tests/fixtures/sample, which contains the
/// cases that broke Visual Studio's built-in support.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class FixtureTests
{
    private const string Basic = "test/basic.test.js";
    private static List<TestCase> discovered = [];
    private static RecordingHandle runAll = new();
    private static string source = "";

    [ClassInitialize]
    public static void DiscoverAndRunAll(TestContext context)
    {
        Fixture.RequireInstalled();
        source = Fixture.CreateSource(Fixture.Root);

        var discovery = new RecordingHandle();
        new VitestDiscoverer().DiscoverTests([source], null!, discovery, discovery);
        discovered = [.. discovery.Discovered];

        runAll = new RecordingHandle();
        new VitestExecutor().RunTests([source], null, runAll);
    }

    private static TestCase Discovered(string fqn)
    {
        var matches = discovered.Where(t => t.FullyQualifiedName == fqn).ToList();
        Assert.HasCount(1, matches, $"'{fqn}' not discovered exactly once.");
        return matches[0];
    }

    [TestMethod]
    public void DiscoversEveryTestOnceWithUniqueNames()
    {
        // 175 Vitest tests + 1 synthetic test for the file that fails to load.
        Assert.HasCount(176, discovered);
        Assert.HasCount(176, discovered.Select(t => t.FullyQualifiedName).Distinct().ToList());
        Assert.HasCount(176, discovered.Select(t => t.Id).Distinct().ToList());
    }

    [TestMethod]
    public void DuplicateTitlesAreNumbered()
    {
        Discovered(Fixture.Fqn(Basic, "names", "same title"));
        Discovered(Fixture.Fqn(Basic, "names", "same title") + " [2]");
        Assert.AreEqual("same title [3]", Discovered(Fixture.Fqn(Basic, "names", "same title") + " [3]").DisplayName);
    }

    [TestMethod]
    public void SpecialCharactersInTitlesSurvive()
    {
        Assert.AreEqual("has \"double quotes\" in it", Discovered(Fixture.Fqn(Basic, "names", "has \"double quotes\" in it")).DisplayName);
        Discovered(Fixture.Fqn(Basic, "names", "has :: a separator"));
        Discovered(Fixture.Fqn(Basic, "names", "has > an arrow"));
    }

    [TestMethod]
    public void NestingOfAnyDepthIsKept()
    {
        var test = Discovered(Fixture.Fqn(Basic, "level 1", "level 2", "level 3", "deeply nested"));
        CollectionAssert.AreEqual(new[] { null, Basic, "level 1 > level 2 > level 3", "deeply nested" }, (string?[])test.GetPropertyValue(VitestProperties.Hierarchy)!);
        Discovered(Fixture.Fqn(Basic, "level 1", "level 2", "in level 2"));
        Discovered(Fixture.Fqn(Basic, "top-level test outside any describe"));
    }

    [TestMethod]
    public void EachCaseIsItsOwnTest()
    {
        Discovered(Fixture.Fqn(Basic, "names", "add(1, 1) = 2"));
        Discovered(Fixture.Fqn(Basic, "names", "add(2, 2) = 4"));
        Discovered(Fixture.Fqn(Basic, "names", "add(3, 3) = 7"));
    }

    [TestMethod]
    public void TestsKnowTheirFileAndLine()
    {
        var test = Discovered(Fixture.Fqn(Basic, "basics", "fails with a stack"));
        Assert.AreEqual(Path.Combine(Fixture.Root, "test", "basic.test.js"), test.CodeFilePath);
        Assert.AreEqual(12, test.LineNumber);
        Assert.AreEqual(source, test.Source);
    }

    [TestMethod]
    public void TypeScriptAndTheLastFileAreDiscovered()
    {
        Discovered(Fixture.Fqn("test/nested/typed.test.ts", "typescript", "greets"));
        Assert.HasCount(150, discovered.Where(t => t.FullyQualifiedName.StartsWith("test/zz-last.test.js > ", StringComparison.Ordinal)).ToList());
    }

    [TestMethod]
    public void AFileThatFailsToLoadIsVisible()
    {
        Discovered(TestCaseFactory.LoadErrorFqn("test/broken.test.js"));
    }

    [TestMethod]
    public void RunAllReportsEveryDiscoveredTestOnce()
    {
        CollectionAssert.AreEquivalent(
            discovered.Select(t => t.FullyQualifiedName).ToList(),
            runAll.Results.Select(r => r.TestCase.FullyQualifiedName).ToList());
        CollectionAssert.AreEquivalent(
            discovered.Select(t => t.Id).ToList(),
            runAll.Results.Select(r => r.TestCase.Id).ToList(),
            "Run-all results must have the same TestCase ids as discovery, or Test Explorer shows them twice.");
    }

    [TestMethod]
    public void RunAllOutcomesMatchVitest()
    {
        var outcomes = runAll.Results.GroupBy(r => r.Outcome).ToDictionary(g => g.Key, g => g.Count());
        Assert.AreEqual(7, outcomes[TestOutcome.Failed]);
        Assert.AreEqual(3, outcomes[TestOutcome.Skipped]);
        Assert.AreEqual(166, outcomes[TestOutcome.Passed]);
    }

    [TestMethod]
    public void AFailureHasMessageDiffAndLinkableStack()
    {
        var result = runAll.Result(Fixture.Fqn(Basic, "basics", "fails with a stack"));

        Assert.AreEqual(TestOutcome.Failed, result.Outcome);
        StringAssert.Contains(result.ErrorMessage, "expected { a: 1, b: 2 } to deeply equal { a: 1, b: 3 }");
        StringAssert.Contains(result.ErrorMessage, "+ Received");
        StringAssert.Contains(result.ErrorStackTrace, $"in {Path.Combine(Fixture.Root, "test", "basic.test.js")}:line 13");
    }

    [TestMethod]
    public void ConsoleOutputBelongsToItsTestOnly()
    {
        var console = runAll.Result(Fixture.Fqn(Basic, "basics", "writes console output"));
        Assert.AreEqual("output of console test\n", console.Messages.Single(m => m.Category == TestResultMessage.StandardOutCategory).Text);
        Assert.AreEqual("error output of console test\n", console.Messages.Single(m => m.Category == TestResultMessage.StandardErrorCategory).Text);

        Assert.IsEmpty(runAll.Result(Fixture.Fqn(Basic, "basics", "writes nothing")).Messages);
        Assert.AreEqual(1, runAll.Results.Count(r => r.Messages.Any(m => m.Text?.Contains("output of console test", StringComparison.Ordinal) == true)));
    }

    [TestMethod]
    public void AFailingBeforeAllFailsItsTests()
    {
        var result = runAll.Result(Fixture.Fqn("test/hooks.test.js", "suite with failing beforeAll", "cannot run 1"));
        Assert.AreEqual(TestOutcome.Failed, result.Outcome);
        StringAssert.Contains(result.ErrorMessage, "beforeAll exploded");
        Assert.AreEqual(TestOutcome.Passed, runAll.Result(Fixture.Fqn("test/hooks.test.js", "suite without problems", "runs")).Outcome);
    }

    [TestMethod]
    public void TimeoutsSkipsAndTodosAreReported()
    {
        StringAssert.Contains(runAll.Result(Fixture.Fqn("test/timing.test.js", "never resolves and times out")).ErrorMessage, "timed out");
        Assert.AreEqual(TestOutcome.Passed, runAll.Result(Fixture.Fqn("test/timing.test.js", "leaves a timer running")).Outcome);
        Assert.AreEqual(TestOutcome.Skipped, runAll.Result(Fixture.Fqn(Basic, "basics", "is skipped")).Outcome);
        Assert.AreEqual(TestOutcome.Skipped, runAll.Result(Fixture.Fqn(Basic, "basics", "is a todo")).Outcome);
    }

    [TestMethod]
    public void TheLastFileRunsCompletely()
    {
        var last = runAll.Results.Where(r => r.TestCase.FullyQualifiedName.StartsWith("test/zz-last.test.js > ", StringComparison.Ordinal)).ToList();
        Assert.HasCount(150, last);
        Assert.IsTrue(last.All(r => r.Outcome == TestOutcome.Passed));
    }

    [TestMethod]
    public void ARunOfSelectedTestsReportsExactlyThose()
    {
        var selected = new[]
        {
            Discovered(Fixture.Fqn(Basic, "names", "same title") + " [2]"),
            Discovered(Fixture.Fqn(Basic, "names", "same title") + " [3]"),
            Discovered(Fixture.Fqn(Basic, "names", "has \"double quotes\" in it")),
            Discovered(Fixture.Fqn(Basic, "level 1", "level 2", "level 3", "deeply nested")),
            Discovered(Fixture.Fqn("test/zz-last.test.js", "last file", "generated test 150")),
        };
        var handle = new RecordingHandle();

        new VitestExecutor().RunTests(selected, null, handle);

        CollectionAssert.AreEquivalent(selected.Select(t => t.FullyQualifiedName).ToList(), handle.Results.Select(r => r.TestCase.FullyQualifiedName).ToList());
        Assert.AreEqual(TestOutcome.Passed, handle.Result(selected[0].FullyQualifiedName).Outcome);
        Assert.AreEqual(TestOutcome.Failed, handle.Result(selected[1].FullyQualifiedName).Outcome);
        Assert.AreEqual("from deeply nested\n", handle.Result(selected[3].FullyQualifiedName).Messages.Single().Text);
        CollectionAssert.AreEquivalent(selected.Select(t => t.FullyQualifiedName).ToList(), handle.Started.Select(t => t.FullyQualifiedName).ToList());
    }

    [TestMethod]
    public void ASelectedFileThatFailsToLoadFails()
    {
        var handle = new RecordingHandle();

        new VitestExecutor().RunTests([Discovered(TestCaseFactory.LoadErrorFqn("test/broken.test.js"))], null, handle);

        var result = handle.Result(TestCaseFactory.LoadErrorFqn("test/broken.test.js"));
        Assert.AreEqual(TestOutcome.Failed, result.Outcome);
        StringAssert.Contains(result.ErrorMessage, "does-not-exist.js");
    }

    [TestMethod]
    public void ATestThatNoLongerExistsIsNotFound()
    {
        var stale = new TestCase(Fixture.Fqn(Basic, "basics", "was renamed"), VitestExecutor.ExecutorUri, source)
        {
            CodeFilePath = Path.Combine(Fixture.Root, "test", "basic.test.js"),
        };
        stale.SetPropertyValue(VitestProperties.Names, new[] { "basics", "was renamed" });
        var handle = new RecordingHandle();

        new VitestExecutor().RunTests([stale, Discovered(Fixture.Fqn(Basic, "basics", "passes"))], null, handle);

        Assert.AreEqual(TestOutcome.NotFound, handle.Result(stale.FullyQualifiedName).Outcome);
        Assert.AreEqual(TestOutcome.Passed, handle.Result(Fixture.Fqn(Basic, "basics", "passes")).Outcome);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public void ATestStuckInASynchronousLoopIsStoppedByTheTimeout()
    {
        var shortTimeout = Fixture.CreateSource(Fixture.Root, timeoutSeconds: 3);
        var loops = Discovered(Fixture.Fqn("test/timing.test.js", "loops forever"));
        var neighbour = Discovered(Fixture.Fqn("test/timing.test.js", "leaves a timer running"));
        var handle = new RecordingHandle();
        var watch = Stopwatch.StartNew();
        Environment.SetEnvironmentVariable("VITEST_ADAPTER_FIXTURE_HANG", "1");
        try
        {
            new VitestExecutor().RunTests([Relocate(loops, shortTimeout), Relocate(neighbour, shortTimeout)], null, handle);
        }
        finally
        {
            Environment.SetEnvironmentVariable("VITEST_ADAPTER_FIXTURE_HANG", null);
        }

        var result = handle.Result(loops.FullyQualifiedName);
        Assert.AreEqual(TestOutcome.Failed, result.Outcome);
        StringAssert.Contains(result.ErrorMessage, "VitestTimeout");
        Assert.IsLessThan(30, watch.Elapsed.TotalSeconds);
        Assert.IsTrue(handle.Messages.Any(m => m.Level == TestMessageLevel.Error));
    }

    [TestMethod]
    public void AFilterRunsOnlyMatchingTests()
    {
        var handle = new RecordingHandle();

        new VitestExecutor().RunTests([source], new FilterContext("FullyQualifiedName~same title"), handle);

        Assert.HasCount(3, handle.Results);
    }

    private static TestCase Relocate(TestCase testCase, string newSource)
    {
        var copy = new TestCase(testCase.FullyQualifiedName, testCase.ExecutorUri, newSource) { CodeFilePath = testCase.CodeFilePath, LineNumber = testCase.LineNumber };
        copy.SetPropertyValue(VitestProperties.Names, testCase.GetPropertyValue(VitestProperties.Names));
        return copy;
    }
}
