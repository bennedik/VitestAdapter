using System.Diagnostics;
using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using TestResult = Microsoft.VisualStudio.TestPlatform.ObjectModel.TestResult;

namespace Bennedik.VitestAdapter.Tests;

/// <summary>
/// The runner process misbehaves (simulated with small scripts): the adapter must still
/// report every requested test and return.
/// </summary>
[TestClass]
public sealed class ProcessTests
{
    // Each test returns only through a deadline of the host; if one regresses, MSTest's
    // timeout cancels the run instead of leaving the test hanging.
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public void AProcessThatNeverExitsAfterTheLastResultIsStopped()
    {
        var script = FakeRunner.Write("""
            send({ type: 'start', test: test('test/a.test.js > one', ['one']) });
            send({ type: 'result', test: test('test/a.test.js > one', ['one']), outcome: 'passed', durationMs: 3, errors: [], output: [] });
            send({ type: 'end', reason: 'passed' });
            setInterval(() => {}, 1000);
            """);
        var handle = new RecordingHandle();
        var watch = Stopwatch.StartNew();

        new RunSession("x.dll", FakeRunner.Settings(exitGraceSeconds: 1), handle, [FakeRunner.TestCase("test/a.test.js > one", "one")], script).Run(TestContext.CancellationToken);

        Assert.AreEqual(TestOutcome.Passed, handle.Result("test/a.test.js > one").Outcome);
        Assert.IsLessThan(15, watch.Elapsed.TotalSeconds);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public void TestsWithoutResultFailWhenTheProcessDies()
    {
        var script = FakeRunner.Write("""
            send({ type: 'start', test: test('test/a.test.js > one', ['one']) });
            send({ type: 'result', test: test('test/a.test.js > one', ['one']), outcome: 'passed', durationMs: 3, errors: [], output: [] });
            send({ type: 'start', test: test('test/a.test.js > two', ['two']) });
            process.stderr.write('worker crashed\n');
            setTimeout(() => process.exit(3), 100);
            """);
        var handle = new RecordingHandle();

        new RunSession("x.dll", FakeRunner.Settings(), handle,
            [FakeRunner.TestCase("test/a.test.js > one", "one"), FakeRunner.TestCase("test/a.test.js > two", "two")], script).Run(TestContext.CancellationToken);

        Assert.AreEqual(TestOutcome.Passed, handle.Result("test/a.test.js > one").Outcome);
        var two = handle.Result("test/a.test.js > two");
        Assert.AreEqual(TestOutcome.Failed, two.Outcome);
        StringAssert.Contains(two.ErrorMessage, "exit code 3");
        StringAssert.Contains(two.ErrorMessage, "worker crashed");
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public void ABrokenRunAllFailsVisibly()
    {
        var script = FakeRunner.Write("""
            send({ type: 'fatal', error: { message: 'Vitest is not installed in C:/project' } });
            setTimeout(() => process.exit(1), 50);
            """);
        var handle = new RecordingHandle();

        new RunSession("x.dll", FakeRunner.Settings(), handle, requested: null, script).Run(TestContext.CancellationToken);

        var result = handle.Result(TestCaseFactory.RunErrorsFqn);
        Assert.AreEqual(TestOutcome.Failed, result.Outcome);
        StringAssert.Contains(result.ErrorMessage, "Vitest is not installed");
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public void SilenceLongerThanTheTimeoutStopsTheRun()
    {
        var script = FakeRunner.Write("""
            send({ type: 'start', test: test('test/a.test.js > stuck', ['stuck']) });
            for (;;) { }
            """);
        var handle = new RecordingHandle();
        var watch = Stopwatch.StartNew();

        new RunSession("x.dll", FakeRunner.Settings(timeoutSeconds: 2), handle, [FakeRunner.TestCase("test/a.test.js > stuck", "stuck")], script).Run(TestContext.CancellationToken);

        var result = handle.Result("test/a.test.js > stuck");
        Assert.AreEqual(TestOutcome.Failed, result.Outcome);
        StringAssert.Contains(result.ErrorMessage, "VitestTimeout");
        Assert.IsLessThan(15, watch.Elapsed.TotalSeconds);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public void CancellationKillsTheProcessAndReportsNothingMore()
    {
        var script = FakeRunner.Write("""
            send({ type: 'start', test: test('test/a.test.js > stuck', ['stuck']) });
            setInterval(() => {}, 1000);
            """);
        var handle = new RecordingHandle();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var watch = Stopwatch.StartNew();

        new RunSession("x.dll", FakeRunner.Settings(timeoutSeconds: 0), handle, [FakeRunner.TestCase("test/a.test.js > stuck", "stuck")], script).Run(cancellation.Token);

        Assert.IsEmpty(handle.Results);
        Assert.IsLessThan(10, watch.Elapsed.TotalSeconds);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public void ATestMissingFromACompleteRunIsNotFound()
    {
        var script = FakeRunner.Write("""
            send({ type: 'end', reason: 'passed' });
            """);
        var handle = new RecordingHandle();

        new RunSession("x.dll", FakeRunner.Settings(), handle, [FakeRunner.TestCase("test/a.test.js > renamed", "renamed")], script).Run(TestContext.CancellationToken);

        Assert.AreEqual(TestOutcome.NotFound, handle.Result("test/a.test.js > renamed").Outcome);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public void MissingNodeIsReportedNotThrown()
    {
        var settings = FakeRunner.Settings() with { NodePath = Path.Combine(Path.GetTempPath(), "no-such-node.exe") };
        var handle = new RecordingHandle();

        new RunSession("x.dll", settings, handle, requested: null, FakeRunner.Write("")).Run(TestContext.CancellationToken);

        StringAssert.Contains(handle.Result(TestCaseFactory.RunErrorsFqn).ErrorMessage, "VitestNodePath");
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public void AFatalErrorAfterTheEndMessageFailsARunAll()
    {
        // Vitest can end the run from its cleanup path before start() rejects (global setup).
        var script = FakeRunner.Write("""
            send({ type: 'end', reason: 'passed' });
            send({ type: 'fatal', error: { message: 'global setup boom' } });
            setTimeout(() => process.exit(1), 50);
            """);
        var handle = new RecordingHandle();

        new RunSession("x.dll", FakeRunner.Settings(), handle, requested: null, script).Run(TestContext.CancellationToken);

        var result = handle.Result(TestCaseFactory.RunErrorsFqn);
        Assert.AreEqual(TestOutcome.Failed, result.Outcome);
        StringAssert.Contains(result.ErrorMessage, "global setup boom");
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public void AFatalErrorAfterTheEndMessageFailsSelectedTests()
    {
        var script = FakeRunner.Write("""
            send({ type: 'end', reason: 'passed' });
            send({ type: 'fatal', error: { message: 'global setup boom' } });
            setTimeout(() => process.exit(1), 50);
            """);
        var handle = new RecordingHandle();

        new RunSession("x.dll", FakeRunner.Settings(), handle, [FakeRunner.TestCase("test/a.test.js > one", "one")], script).Run(TestContext.CancellationToken);

        var result = handle.Result("test/a.test.js > one");
        Assert.AreEqual(TestOutcome.Failed, result.Outcome, "Not NotFound: the run failed.");
        StringAssert.Contains(result.ErrorMessage, "global setup boom");
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public void AProcessThatKeepsWritingIsStillStoppedByTheTimeout()
    {
        var script = FakeRunner.Write("""
            send({ type: 'start', test: test('test/a.test.js > stuck', ['stuck']) });
            setInterval(() => process.stdout.write('noise\n'), 5);
            """);
        var handle = new RecordingHandle();
        var watch = Stopwatch.StartNew();

        new RunSession("x.dll", FakeRunner.Settings(timeoutSeconds: 2), handle, [FakeRunner.TestCase("test/a.test.js > stuck", "stuck")], script).Run(TestContext.CancellationToken);

        StringAssert.Contains(handle.Result("test/a.test.js > stuck").ErrorMessage, "VitestTimeout");
        Assert.IsLessThan(15, watch.Elapsed.TotalSeconds);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public void CancelWorksWhileTheProcessKeepsWriting()
    {
        var script = FakeRunner.Write("""
            send({ type: 'start', test: test('test/a.test.js > busy', ['busy']) });
            setInterval(() => process.stdout.write('noise\n'), 5);
            """);
        var handle = new RecordingHandle();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var watch = Stopwatch.StartNew();

        new RunSession("x.dll", FakeRunner.Settings(), handle, [FakeRunner.TestCase("test/a.test.js > busy", "busy")], script).Run(cancel.Token);

        Assert.IsLessThan(10, watch.Elapsed.TotalSeconds);
        Assert.IsEmpty(handle.Results);
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public void ASuiteErrorIsRecordedEvenWhenItWasNotRequested()
    {
        var script = FakeRunner.Write("""
            send({ type: 'result', test: test('test/a.test.js > s > one', ['s', 'one']), outcome: 'passed', durationMs: 1, errors: [], output: [] });
            send({ type: 'suiteError', test: test('test/a.test.js > s > (suite error)', ['s', '(suite error)']), errors: [{ message: 'afterAll boom' }] });
            send({ type: 'end', reason: 'failed' });
            """);
        var handle = new RecordingHandle();

        new RunSession("x.dll", FakeRunner.Settings(), handle, [FakeRunner.TestCase("test/a.test.js > s > one", "s", "one")], script).Run(TestContext.CancellationToken);

        Assert.AreEqual(TestOutcome.Passed, handle.Result("test/a.test.js > s > one").Outcome);
        var error = handle.Result("test/a.test.js > s > (suite error)");
        Assert.AreEqual(TestOutcome.Failed, error.Outcome);
        StringAssert.Contains(error.ErrorMessage, "afterAll boom");
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public void AFatalErrorAfterEverySelectedTestPassedFailsTheRun()
    {
        var script = FakeRunner.Write("""
            send({ type: 'result', test: test('test/a.test.js > one', ['one']), outcome: 'passed', durationMs: 1, errors: [], output: [] });
            send({ type: 'end', reason: 'passed' });
            send({ type: 'fatal', error: { message: 'teardown boom' } });
            setTimeout(() => process.exit(1), 50);
            """);
        var handle = new RecordingHandle();

        new RunSession("x.dll", FakeRunner.Settings(), handle, [FakeRunner.TestCase("test/a.test.js > one", "one")], script).Run(TestContext.CancellationToken);

        Assert.AreEqual(TestOutcome.Passed, handle.Result("test/a.test.js > one").Outcome);
        var run = handle.Result(TestCaseFactory.RunErrorsFqn);
        Assert.AreEqual(TestOutcome.Failed, run.Outcome, "Only passing results must not remain when the run failed.");
        StringAssert.Contains(run.ErrorMessage, "teardown boom");
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public void ResultsBufferedBeforeTheProcessExitedAreAllRead()
    {
        // The process is long gone while a slow result sink still works through its output.
        var script = FakeRunner.Write("""
            for (let i = 1; i <= 8; i++) send({ type: 'result', test: test(`test/a.test.js > t${i}`, [`t${i}`]), outcome: 'passed', durationMs: 1, errors: [], output: [] });
            send({ type: 'end', reason: 'passed' });
            """);
        var handle = new RecordingHandle { RecordDelay = TimeSpan.FromMilliseconds(400) };
        var requested = Enumerable.Range(1, 8).Select(i => FakeRunner.TestCase($"test/a.test.js > t{i}", $"t{i}")).ToList();

        new RunSession("x.dll", FakeRunner.Settings(openPipeSeconds: 1), handle, requested, script).Run(TestContext.CancellationToken);

        Assert.HasCount(8, handle.Results);
        Assert.IsTrue(handle.Results.All(r => r.Outcome == TestOutcome.Passed), string.Join(Environment.NewLine, handle.Results.Select(r => r.ErrorMessage)));
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public void UnhandledErrorsOfSeveralRunsAreAllReported()
    {
        // Vitest 4.0 selections run as several Vitest runs, each with its own errors.
        var script = FakeRunner.Write("""
            send({ type: 'result', test: test('test/a.test.js > one', ['one']), outcome: 'passed', durationMs: 1, errors: [], output: [] });
            send({ type: 'unhandledErrors', errors: [{ message: 'first rejection' }] });
            send({ type: 'unhandledErrors', errors: [{ message: 'second rejection', frames: [{ method: 'later', file: 'C:/project/test/b.test.js', line: 7 }] }] });
            send({ type: 'end', reason: 'failed' });
            """);
        var handle = new RecordingHandle();

        new RunSession("x.dll", FakeRunner.Settings(), handle, [FakeRunner.TestCase("test/a.test.js > one", "one")], script).Run(TestContext.CancellationToken);

        var run = handle.Result(TestCaseFactory.RunErrorsFqn);
        Assert.AreEqual(TestOutcome.Failed, run.Outcome);
        StringAssert.Contains(run.ErrorMessage, "first rejection");
        StringAssert.Contains(run.ErrorMessage, "second rejection");
        StringAssert.Contains(run.ErrorStackTrace, "at later in");
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public void ClosingMayTakeAsLongAsTheRunnerAnnounced()
    {
        // The global teardown is slower than VitestTimeout, but within the announced deadline.
        var script = FakeRunner.Write("""
            send({ type: 'result', test: test('test/a.test.js > one', ['one']), outcome: 'passed', durationMs: 1, errors: [], output: [] });
            send({ type: 'closing', timeoutMs: 4000 });
            setTimeout(() => { send({ type: 'end', reason: 'passed' }); process.exit(0); }, 2500);
            """);
        var handle = new RecordingHandle();

        new RunSession("x.dll", FakeRunner.Settings(timeoutSeconds: 1, exitGraceSeconds: 1), handle, [FakeRunner.TestCase("test/a.test.js > one", "one")], script).Run(TestContext.CancellationToken);

        Assert.AreEqual(TestOutcome.Passed, handle.Result("test/a.test.js > one").Outcome);
        Assert.IsFalse(handle.Results.Any(r => r.TestCase.FullyQualifiedName == TestCaseFactory.RunErrorsFqn), "The run must not be stopped while Vitest closes.");
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public void ClosingThatNeverEndsIsStoppedAndFailsTheRun()
    {
        // A synchronous teardown blocks the runner's own deadline timer. The host enforces
        // the announced deadline, even with VitestTimeout = 0 (never).
        var script = FakeRunner.Write("""
            send({ type: 'result', test: test('test/a.test.js > one', ['one']), outcome: 'passed', durationMs: 1, errors: [], output: [] });
            send({ type: 'closing', timeoutMs: 500 });
            for (;;) { }
            """);
        var handle = new RecordingHandle();
        var watch = Stopwatch.StartNew();

        new RunSession("x.dll", FakeRunner.Settings(timeoutSeconds: 0, exitGraceSeconds: 1), handle, [FakeRunner.TestCase("test/a.test.js > one", "one")], script).Run(TestContext.CancellationToken);

        Assert.AreEqual(TestOutcome.Passed, handle.Result("test/a.test.js > one").Outcome);
        var run = handle.Result(TestCaseFactory.RunErrorsFqn);
        Assert.AreEqual(TestOutcome.Failed, run.Outcome);
        StringAssert.Contains(run.ErrorMessage, "did not finish closing");
        Assert.IsFalse(run.ErrorMessage!.Contains("VitestTimeout", StringComparison.Ordinal), "The result must name the closing phase, not a stuck test.");
        Assert.IsLessThan(15, watch.Elapsed.TotalSeconds);
    }
}
