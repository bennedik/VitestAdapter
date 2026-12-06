using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Adapter;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;

namespace Bennedik.VitestAdapter;

/// <summary>
/// One Vitest run for one test source: builds the request, maps streamed results back to
/// TestCases by fully qualified name, and reports every requested test exactly once.
/// </summary>
internal sealed class RunSession
{
    private readonly string source;
    private readonly AdapterSettings settings;
    private readonly IFrameworkHandle handle;
    private readonly string? scriptPath;

    /// <summary>The selected tests by FQN, or null when running everything.</summary>
    private readonly Dictionary<string, TestCase>? requested;

    /// <summary>TestCases created from messages when running everything.</summary>
    private readonly Dictionary<string, TestCase> created = new(StringComparer.Ordinal);

    private readonly HashSet<string> started = new(StringComparer.Ordinal);
    private readonly HashSet<string> finished = new(StringComparer.Ordinal);
    /// <summary>Unhandled errors of all Vitest runs of this request (Vitest 4.0 may need several).</summary>
    private readonly List<ErrorInfo> unhandledErrors = [];

    private readonly Dictionary<string, List<ErrorInfo>> loadErrors = new(TestCaseFactory.PathComparer);

    public RunSession(string source, AdapterSettings settings, IFrameworkHandle handle, List<TestCase>? requested, string? scriptPath)
    {
        this.source = source;
        this.settings = settings;
        this.handle = handle;
        this.scriptPath = scriptPath;
        if (requested is not null)
        {
            this.requested = new Dictionary<string, TestCase>(StringComparer.Ordinal);
            foreach (var testCase in requested)
            {
                this.requested.TryAdd(testCase.FullyQualifiedName, testCase);
            }
        }
    }

    public void Run(CancellationToken cancellationToken)
    {
        var request = BuildRequest();
        RunnerOutcome outcome;
        if (request.Files is { Count: 0 })
        {
            // Only synthetic tests were selected; there is nothing for Vitest to run.
            outcome = new RunnerOutcome { Ended = true };
        }
        else
        {
            outcome = new NodeRunner(settings, handle, scriptPath).Run(request, OnMessage, cancellationToken);
        }

        Finish(outcome);
    }

    internal RunnerRequest BuildRequest()
    {
        // "(Vitest errors)" belongs to no file: only a run of everything can show whether
        // the unhandled errors are gone. Only the requested results are recorded.
        if (requested is null || requested.Values.Any(t => KindOf(t) == TestCaseFactory.RunErrorsKind))
        {
            return new RunnerRequest { Mode = "run", Root = settings.Root, Config = settings.Config };
        }

        var files = new List<FileRequest>();
        var byFile = requested.Values
            .Where(t => !string.IsNullOrEmpty(t.CodeFilePath))
            .GroupBy(t => Path.GetFullPath(t.CodeFilePath!), TestCaseFactory.PathComparer);
        foreach (var group in byFile)
        {
            List<string[]>? names = [];
            List<string>? ids = [];
            var ambiguous = false;
            foreach (var testCase in group)
            {
                var testNames = testCase.GetPropertyValue<string[]?>(VitestProperties.Names, null);
                if (testNames is null || testNames.Length == 0)
                {
                    // A file that failed to load, a suite error, or a TestCase without our
                    // property: run the whole file; results are still mapped by FQN.
                    names = null;
                    break;
                }

                names.Add(testNames);
                ambiguous |= testCase.GetPropertyValue(VitestProperties.Ambiguous, false);
                var id = testCase.GetPropertyValue<string?>(VitestProperties.Id, null);
                if (string.IsNullOrEmpty(id)) ids = null;
                else ids?.Add(id);
            }

            // Names select every test with that name; ids pick the one that was meant.
            files.Add(new FileRequest { File = group.Key, Names = names, Ids = names is not null && ambiguous ? ids : null });
        }

        return new RunnerRequest { Mode = "run", Root = settings.Root, Config = settings.Config, Files = files };
    }

    private void OnMessage(RunnerMessage message)
    {
        switch (message.Type)
        {
            case "start" when message.Test is not null:
            {
                var testCase = Resolve(message.Test);
                if (testCase is not null && started.Add(testCase.FullyQualifiedName))
                {
                    handle.RecordStart(testCase);
                }

                break;
            }

            case "result" when message.Test is not null:
            {
                var testCase = Resolve(message.Test);
                if (testCase is not null)
                {
                    Record(ResultFactory.Create(testCase, message));
                }

                break;
            }

            case "moduleError" when message.Module is not null:
            {
                var errors = message.Errors ?? [];
                loadErrors[TestCaseFactory.ToLocalPath(message.Module.File)] = errors;
                var fqn = TestCaseFactory.LoadErrorFqn(message.Module.RelativeFile);
                var testCase = requested is null
                    ? GetOrCreate(fqn, () => TestCaseFactory.CreateLoadError(message.Module, source))
                    : requested.GetValueOrDefault(fqn);
                if (testCase is not null)
                {
                    Record(ResultFactory.Failed(testCase, ResultFactory.FormatMessages(errors), ResultFactory.FormatStacks(errors)));
                }
                else
                {
                    handle.SendMessage(TestMessageLevel.Error, $"[Vitest] {message.Module.RelativeFile} failed to load: {ResultFactory.FormatMessages(errors)}");
                }

                break;
            }

            case "suiteError" when message.Test is not null:
            {
                var errors = message.Errors ?? [];
                var test = message.Test;
                // Recorded even when not requested: the failure must not stay hidden.
                var testCase = requested?.GetValueOrDefault(test.Fqn) ?? GetOrCreate(test.Fqn, () => TestCaseFactory.CreateSuiteError(test, source));
                Record(ResultFactory.Failed(testCase, ResultFactory.FormatMessages(errors), ResultFactory.FormatStacks(errors)));
                break;
            }

            case "unhandledErrors":
                // Recorded in Finish, together with those of later runs of this request.
                unhandledErrors.AddRange(message.Errors ?? []);
                break;

            case "output" when message.Output is { Count: > 0 }:
            {
                var text = string.Concat(message.Output.Select(o => o.Content));
                var what = message.Test is not null
                    ? $"Console output of {message.Test.Fqn} that arrived after its result"
                    : $"Console output of {message.Module?.RelativeFile ?? "the run"} outside of tests";
                handle.SendMessage(TestMessageLevel.Informational, $"[Vitest] {what}:{Environment.NewLine}{text.TrimEnd()}");
                break;
            }

            case "log":
                Sources.Log(handle, message);
                break;
        }
    }

    private void Finish(RunnerOutcome outcome)
    {
        // A fatal error can follow the "end" message (e.g. a failing globalSetup), so it
        // counts as broken even then.
        var broken = (!outcome.Ended || outcome.FatalError is not null) && !outcome.Cancelled;
        if (broken)
        {
            handle.SendMessage(TestMessageLevel.Error, $"[Vitest] {outcome.Describe(settings.TimeoutSeconds)}");
        }

        IEnumerable<TestCase> missing = requested is not null
            ? requested.Values.Where(t => !finished.Contains(t.FullyQualifiedName)).ToList()
            : created.Values.Where(t => started.Contains(t.FullyQualifiedName) && !finished.Contains(t.FullyQualifiedName)).ToList();

        var breakShown = false;
        foreach (var testCase in missing)
        {
            if (outcome.Cancelled)
            {
                // Leave them "not run"; the platform knows the run was cancelled.
                continue;
            }

            var kind = KindOf(testCase);
            if (kind == TestCaseFactory.RunErrorsKind && unhandledErrors.Count > 0)
            {
                continue; // Recorded below.
            }

            var file = string.IsNullOrEmpty(testCase.CodeFilePath) ? null : Path.GetFullPath(testCase.CodeFilePath);
            if (file is not null && loadErrors.TryGetValue(file, out var errors))
            {
                Record(ResultFactory.Failed(testCase, ResultFactory.FormatMessages(errors), ResultFactory.FormatStacks(errors)));
            }
            else if (broken)
            {
                Record(ResultFactory.Failed(testCase, "Vitest did not report a result for this test. " + outcome.Describe(settings.TimeoutSeconds)));
                breakShown = true;
            }
            else if (kind == TestCaseFactory.LoadErrorKind)
            {
                Record(new TestResult(testCase)
                {
                    Outcome = TestOutcome.Passed,
                    ErrorMessage = "The file loads now. Rebuild the test project or refresh Test Explorer to see its tests.",
                });
            }
            else if (kind is TestCaseFactory.RunErrorsKind or TestCaseFactory.SuiteErrorKind)
            {
                Record(new TestResult(testCase) { Outcome = TestOutcome.Passed });
            }
            else
            {
                Record(new TestResult(testCase)
                {
                    Outcome = TestOutcome.NotFound,
                    ErrorMessage = "Vitest did not find this test. Its file, describe block or title may have changed since discovery; rebuild the test project or refresh Test Explorer.",
                });
            }
        }

        // A broken run that no failed result shows (a run of everything, or a fatal error
        // after every selected test passed): make it visible as a failed test, so that
        // Test Explorer and dotnet test do not show only passing results.
        // Unhandled errors from every Vitest run of the request go into one result.
        var runErrors = new List<string>();
        if (broken && (requested is null || !breakShown))
        {
            runErrors.Add(outcome.Describe(settings.TimeoutSeconds));
        }

        if (unhandledErrors.Count > 0)
        {
            runErrors.Add("Vitest reported unhandled errors during the run:" + Environment.NewLine + ResultFactory.FormatMessages(unhandledErrors));
        }

        if (runErrors.Count > 0)
        {
            Record(ResultFactory.Failed(RunErrorsTestCase(), string.Join(Environment.NewLine + Environment.NewLine, runErrors), ResultFactory.FormatStacks(unhandledErrors)));
        }
    }

    private static string? KindOf(TestCase testCase) => testCase.GetPropertyValue<string?>(VitestProperties.Kind, null);

    private TestCase? Resolve(TestInfo test)
    {
        if (requested is not null)
        {
            return requested.GetValueOrDefault(test.Fqn);
        }

        return GetOrCreate(test.Fqn, () => TestCaseFactory.Create(test, source));
    }

    private TestCase RunErrorsTestCase()
    {
        if (requested is not null && requested.TryGetValue(TestCaseFactory.RunErrorsFqn, out var selected))
        {
            return selected;
        }

        return GetOrCreate(TestCaseFactory.RunErrorsFqn, () => TestCaseFactory.CreateRunErrors(source));
    }

    private TestCase GetOrCreate(string fqn, Func<TestCase> create)
    {
        if (!created.TryGetValue(fqn, out var testCase))
        {
            created[fqn] = testCase = create();
        }

        return testCase;
    }

    private void Record(TestResult result)
    {
        var testCase = result.TestCase;
        if (!finished.Add(testCase.FullyQualifiedName))
        {
            return;
        }

        if (started.Add(testCase.FullyQualifiedName))
        {
            handle.RecordStart(testCase);
        }

        result.ComputerName ??= Environment.MachineName;
        handle.RecordResult(result);
        handle.RecordEnd(testCase, result.Outcome);
    }
}
