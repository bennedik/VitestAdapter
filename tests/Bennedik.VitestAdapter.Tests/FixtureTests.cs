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
    private const string AfterAllError = "test/hooks.test.js > suite with failing afterAll > (suite error) [2]";
    private const string EmptySuiteError = "test/no-tests.test.js > suite without tests > (suite error)";
    private static List<TestCase> discovered = [];
    private static RecordingHandle runAll = new();
    private static string source = "";

    public TestContext TestContext { get; set; } = null!;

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
        // 179 Vitest tests + 1 synthetic test for the file that fails to load.
        Assert.HasCount(180, discovered);
        Assert.HasCount(180, discovered.Select(t => t.FullyQualifiedName).Distinct().ToList());
        Assert.HasCount(180, discovered.Select(t => t.Id).Distinct().ToList());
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
        // Plus the afterAll failures, which only a run can find.
        var runOnly = new[] { AfterAllError, EmptySuiteError };
        CollectionAssert.AreEquivalent(
            discovered.Select(t => t.FullyQualifiedName).Concat(runOnly).ToList(),
            runAll.Results.Select(r => r.TestCase.FullyQualifiedName).ToList());
        CollectionAssert.AreEquivalent(
            discovered.Select(t => t.Id).ToList(),
            runAll.Results.Where(r => !runOnly.Contains(r.TestCase.FullyQualifiedName)).Select(r => r.TestCase.Id).ToList(),
            "Run-all results must have the same TestCase ids as discovery, or Test Explorer shows them twice.");
    }

    [TestMethod]
    public void RunAllOutcomesMatchVitest()
    {
        var outcomes = runAll.Results.GroupBy(r => r.Outcome).ToDictionary(g => g.Key, g => g.Count());
        Assert.AreEqual(9, outcomes[TestOutcome.Failed]);
        Assert.AreEqual(4, outcomes[TestOutcome.Skipped]);
        Assert.AreEqual(169, outcomes[TestOutcome.Passed]);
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
    public void AFailingAfterAllIsNotHidden()
    {
        Assert.AreEqual(TestOutcome.Passed, runAll.Result(Fixture.Fqn("test/hooks.test.js", "suite with failing afterAll", "passes before the hook fails")).Outcome);
        var error = runAll.Result(AfterAllError);
        Assert.AreEqual(TestOutcome.Failed, error.Outcome);
        StringAssert.Contains(error.ErrorMessage, "afterAll exploded");
        Assert.AreEqual(Path.Combine(Fixture.Root, "test", "hooks.test.js"), error.TestCase.CodeFilePath);
        Assert.AreEqual("(suite error) [2]", error.TestCase.DisplayName);

        // The real test named "(suite error)" and the skipped test keep their own outcomes.
        Assert.AreEqual(TestOutcome.Passed, runAll.Result(Fixture.Fqn("test/hooks.test.js", "suite with failing afterAll", "(suite error)")).Outcome);
        Assert.AreEqual(TestOutcome.Skipped, runAll.Result(Fixture.Fqn("test/hooks.test.js", "suite with failing afterAll", "is skipped on purpose")).Outcome);
    }

    [TestMethod]
    public void AFailingHookOfASuiteWithoutTestsIsNotHidden()
    {
        var error = runAll.Result(EmptySuiteError);
        Assert.AreEqual(TestOutcome.Failed, error.Outcome);
        StringAssert.Contains(error.ErrorMessage, "afterAll of an empty suite exploded");
    }

    [TestMethod]
    public void AThrowingGlobalTeardownIsReportedLikeVitestDoes()
    {
        var teardown = Fixture.CreateSource(Fixture.Root, config: "vitest.teardown.config.js");
        var handle = new RecordingHandle();

        new VitestExecutor().RunTests([discovered.Single(t => t.FullyQualifiedName == Fixture.Fqn("test/nested/typed.test.ts", "typescript", "greets")).Relocated(teardown)], null, handle);

        Assert.AreEqual(TestOutcome.Passed, handle.Result(Fixture.Fqn("test/nested/typed.test.ts", "typescript", "greets")).Outcome);
        if (Fixture.VitestVersion.StartsWith("4.0.", StringComparison.Ordinal))
        {
            // Vitest 4.0 fails the run (close() rejects).
            var run = handle.Result(TestCaseFactory.RunErrorsFqn);
            Assert.AreEqual(TestOutcome.Failed, run.Outcome);
            StringAssert.Contains(run.ErrorMessage, "global teardown exploded");
        }
        else
        {
            // Vitest 4.1+ only logs it and passes; the adapter warns.
            Assert.IsFalse(handle.Results.Any(r => r.TestCase.FullyQualifiedName == TestCaseFactory.RunErrorsFqn));
            Assert.IsTrue(handle.Messages.Any(m => m.Level == TestMessageLevel.Warning && m.Message.Contains("global teardown exploded", StringComparison.Ordinal)));
        }
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public void ATeardownLongerThanTeardownTimeoutEndsTheRunWithAWarning()
    {
        var slow = Fixture.CreateSource(Fixture.Root, config: "vitest.slow-teardown.config.js");
        var handle = new RecordingHandle();
        var watch = Stopwatch.StartNew();

        new VitestExecutor().RunTests([Discovered(Fixture.Fqn("test/nested/typed.test.ts", "typescript", "greets")).Relocated(slow)], null, handle);

        Assert.AreEqual(TestOutcome.Passed, handle.Result(Fixture.Fqn("test/nested/typed.test.ts", "typescript", "greets")).Outcome);
        Assert.IsFalse(handle.Results.Any(r => r.TestCase.FullyQualifiedName == TestCaseFactory.RunErrorsFqn));
        Assert.IsTrue(handle.Messages.Any(m => m.Level == TestMessageLevel.Warning && m.Message.Contains("did not finish closing", StringComparison.Ordinal)));
        Assert.IsLessThan(30, watch.Elapsed.TotalSeconds, "teardownTimeout (0.5 s) + 5 s, not the 60 s teardown.");
    }

    [TestMethod]
    [Timeout(90_000, CooperativeCancellation = true)]
    public void ATeardownThatBlocksForeverIsStoppedEvenWithoutATimeout()
    {
        // VitestTimeout 0 (never): only the announced closing deadline can end this run.
        var blocking = Fixture.CreateSource(Fixture.Root, timeoutSeconds: 0, config: "vitest.blocking-teardown.config.js");
        var handle = new RecordingHandle();
        var watch = Stopwatch.StartNew();

        // If the closing deadline ever breaks, the test timeout must still stop the run.
        var executor = new VitestExecutor();
        using var cancel = TestContext.CancellationToken.Register(executor.Cancel);

        executor.RunTests([Discovered(Fixture.Fqn("test/nested/typed.test.ts", "typescript", "greets")).Relocated(blocking)], null, handle);

        Assert.AreEqual(TestOutcome.Passed, handle.Result(Fixture.Fqn("test/nested/typed.test.ts", "typescript", "greets")).Outcome);
        var run = handle.Result(TestCaseFactory.RunErrorsFqn);
        Assert.AreEqual(TestOutcome.Failed, run.Outcome);
        StringAssert.Contains(run.ErrorMessage, "did not finish closing");
        Assert.IsLessThan(45, watch.Elapsed.TotalSeconds, "teardownTimeout 0.5 s + 5 s + 10 s exit grace.");
    }

    [TestMethod]
    public void AnUnboundedTeardownTimeoutStillWaitsForClose()
    {
        var unbounded = Fixture.CreateSource(Fixture.Root, config: "vitest.infinite-teardown.config.js");
        var handle = new RecordingHandle();

        new VitestExecutor().RunTests([Discovered(Fixture.Fqn("test/nested/typed.test.ts", "typescript", "greets")).Relocated(unbounded)], null, handle);

        Assert.AreEqual(TestOutcome.Passed, handle.Result(Fixture.Fqn("test/nested/typed.test.ts", "typescript", "greets")).Outcome);
        Assert.IsFalse(handle.Messages.Any(m => m.Message.Contains("did not finish closing", StringComparison.Ordinal)),
            "An overflowing timer fires after 1 ms and abandons close at once.");
    }

    [TestMethod]
    public void AProjectWithoutTestsPasses()
    {
        var empty = Fixture.CreateSource(Fixture.Root, config: "vitest.empty.config.js");
        var handle = new RecordingHandle();

        new VitestExecutor().RunTests([empty], null, handle);

        Assert.IsEmpty(handle.Results, string.Join(Environment.NewLine, handle.Results.Select(r => $"{r.TestCase.FullyQualifiedName}: {r.ErrorMessage}")));
    }

    [TestMethod]
    public void AFailingAfterAllIsReportedInASelectedRunToo()
    {
        var handle = new RecordingHandle();

        new VitestExecutor().RunTests([Discovered(Fixture.Fqn("test/hooks.test.js", "suite with failing afterAll", "passes before the hook fails"))], null, handle);

        Assert.AreEqual(TestOutcome.Failed, handle.Result(AfterAllError).Outcome);
    }

    [TestMethod]
    public void SelectingOneOfSeveralTestsWithTheSameNameRunsOnlyThatOne()
    {
        var second = Discovered(Fixture.Fqn(Basic, "names", "same title") + " [2]");
        var settings = AdapterSettings.TryLoad(source)!;
        if (Fixture.VitestVersion.StartsWith("4.0.", StringComparison.Ordinal))
        {
            // Vitest 4.0 cannot select by id, so all three run (documented); only the
            // selected one is recorded.
            var handle = new RecordingHandle();
            new RunSession(source, settings, handle, [second], null).Run(CancellationToken.None);
            CollectionAssert.AreEqual(new[] { second.FullyQualifiedName }, handle.Results.Select(r => r.TestCase.FullyQualifiedName).ToList());
            var result = handle.Result(second.FullyQualifiedName);
            Assert.AreEqual(TestOutcome.Passed, result.Outcome, result.ErrorMessage);
            return;
        }

        CollectionAssert.AreEqual(new[] { Ran(second) }, TestsTheRunnerRan(second), "The other tests named 'same title' must not run.");
    }

    [TestMethod]
    public void ASelectedTestRunsWithoutTheRestOfItsFile()
    {
        var passes = Discovered(Fixture.Fqn(Basic, "basics", "passes"));

        CollectionAssert.AreEqual(new[] { Ran(passes) }, TestsTheRunnerRan(passes));
    }

    [TestMethod]
    public void TestsWhoseNamesJoinToTheSameNameAreSelectedApart()
    {
        // "names" > "has > an arrow" and "names > has" > "an arrow": one full name on Vitest 5.
        var first = Discovered(Fixture.Fqn(Basic, "names", "has > an arrow"));
        var second = Discovered(Fixture.Fqn(Basic, "names > has", "an arrow") + " [2]");

        CollectionAssert.AreEqual(new[] { Ran(first) }, TestsTheRunnerRan(first));
        CollectionAssert.AreEqual(new[] { Ran(second) }, TestsTheRunnerRan(second));
    }

    /// <summary>The result the runner sends for a selected test whose body ran and passed.</summary>
    private static string Ran(TestCase test) => $"{test.FullyQualifiedName}: passed";

    /// <summary>
    /// The results the runner sent for a run of the given tests, as "fqn: outcome": a
    /// selected test that Vitest skipped (a wrong filter) still sends a skipped result.
    /// </summary>
    private static List<string> TestsTheRunnerRan(params TestCase[] selected)
    {
        var settings = AdapterSettings.TryLoad(source)!;
        var request = new RunSession(source, settings, new RecordingHandle(), [.. selected], null).BuildRequest();
        var messages = new List<RunnerMessage>();

        new NodeRunner(settings, new RecordingHandle()).Run(request, messages.Add, CancellationToken.None);

        return messages.Where(m => m.Type == "result").Select(m => $"{m.Test!.Fqn}: {m.Outcome}").ToList();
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
        var handle = RunHanging("sync", out var hangs, out var neighbour, out var elapsed);

        var result = handle.Result(hangs.FullyQualifiedName);
        Assert.AreEqual(TestOutcome.Failed, result.Outcome);
        StringAssert.Contains(result.ErrorMessage, "VitestTimeout");
        Assert.IsLessThan(30, elapsed.TotalSeconds);
        Assert.IsTrue(handle.Messages.Any(m => m.Level == TestMessageLevel.Error));
        // The blocked worker never reports the neighbour to Vitest either, so it fails
        // as "no result"; it must not be missing.
        Assert.AreEqual(TestOutcome.Failed, handle.Result(neighbour.FullyQualifiedName).Outcome);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public void ResultsBeforeAHangingTestSurviveTheTimeout()
    {
        var handle = RunHanging("async", out var hangs, out var neighbour, out _);

        StringAssert.Contains(handle.Result(hangs.FullyQualifiedName).ErrorMessage, "VitestTimeout");
        Assert.AreEqual(TestOutcome.Passed, handle.Result(neighbour.FullyQualifiedName).Outcome, "It finished before the hang; its result must not be lost.");
    }

    private static RecordingHandle RunHanging(string mode, out TestCase hangs, out TestCase neighbour, out TimeSpan elapsed)
    {
        var shortTimeout = Fixture.CreateSource(Fixture.Root, timeoutSeconds: 3);
        hangs = Discovered(Fixture.Fqn("test/timing.test.js", "hangs"));
        neighbour = Discovered(Fixture.Fqn("test/timing.test.js", "leaves a timer running"));
        var handle = new RecordingHandle();
        var watch = Stopwatch.StartNew();
        Environment.SetEnvironmentVariable("VITEST_ADAPTER_FIXTURE_HANG", mode);
        try
        {
            new VitestExecutor().RunTests([Relocate(hangs, shortTimeout), Relocate(neighbour, shortTimeout)], null, handle);
        }
        finally
        {
            Environment.SetEnvironmentVariable("VITEST_ADAPTER_FIXTURE_HANG", null);
        }

        elapsed = watch.Elapsed;
        return handle;
    }

    [TestMethod]
    public void AFilterRunsOnlyMatchingTests()
    {
        var handle = new RecordingHandle();

        new VitestExecutor().RunTests([source], new FilterContext("FullyQualifiedName~same title"), handle);

        Assert.HasCount(3, handle.Results);
    }

    private static TestCase Relocate(TestCase testCase, string newSource) => testCase.Relocated(newSource);
}
