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
    private readonly Dictionary<string, List<ErrorInfo>> loadErrors = new(StringComparer.OrdinalIgnoreCase);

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
        if (requested is null)
        {
            return new RunnerRequest { Mode = "run", Root = settings.Root, Config = settings.Config };
        }

        var files = new List<FileRequest>();
        var byFile = requested.Values
            .Where(t => !string.IsNullOrEmpty(t.CodeFilePath))
            .GroupBy(t => Path.GetFullPath(t.CodeFilePath!), StringComparer.OrdinalIgnoreCase);
        foreach (var group in byFile)
        {
            List<string[]>? names = [];
            foreach (var testCase in group)
            {
                var testNames = testCase.GetPropertyValue<string[]?>(VitestProperties.Names, null);
                if (testNames is null || testNames.Length == 0)
                {
                    // A file that failed to load, or a TestCase without our property:
                    // run the whole file; results are still mapped by FQN.
                    names = null;
                    break;
                }

                names.Add(testNames);
            }

            files.Add(new FileRequest { File = group.Key, Names = names });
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

            case "unhandledErrors":
            {
                var errors = message.Errors ?? [];
                var testCase = RunErrorsTestCase();
                Record(ResultFactory.Failed(testCase,
                    "Vitest reported unhandled errors during the run:" + Environment.NewLine + ResultFactory.FormatMessages(errors),
                    ResultFactory.FormatStacks(errors)));
                break;
            }

            case "output" when message.Output is { Count: > 0 }:
            {
                var where = message.Module?.RelativeFile ?? "the run";
                var text = string.Concat(message.Output.Select(o => o.Content));
                handle.SendMessage(TestMessageLevel.Informational, $"[Vitest] Console output of {where} outside of tests:{Environment.NewLine}{text.TrimEnd()}");
                break;
            }

            case "log":
                Sources.Log(handle, message);
                break;
        }
    }

    private void Finish(RunnerOutcome outcome)
    {
        var broken = !outcome.Ended && !outcome.Cancelled;
        if (broken)
        {
            handle.SendMessage(TestMessageLevel.Error, $"[Vitest] {outcome.Describe(settings.TimeoutSeconds)}");
        }

        IEnumerable<TestCase> missing = requested is not null
            ? requested.Values.Where(t => !finished.Contains(t.FullyQualifiedName)).ToList()
            : created.Values.Where(t => started.Contains(t.FullyQualifiedName) && !finished.Contains(t.FullyQualifiedName)).ToList();

        foreach (var testCase in missing)
        {
            if (outcome.Cancelled)
            {
                // Leave them "not run"; the platform knows the run was cancelled.
                continue;
            }

            var kind = testCase.GetPropertyValue<string?>(VitestProperties.Kind, null);
            var file = string.IsNullOrEmpty(testCase.CodeFilePath) ? null : Path.GetFullPath(testCase.CodeFilePath);
            if (file is not null && loadErrors.TryGetValue(file, out var errors))
            {
                Record(ResultFactory.Failed(testCase, ResultFactory.FormatMessages(errors), ResultFactory.FormatStacks(errors)));
            }
            else if (broken)
            {
                Record(ResultFactory.Failed(testCase, "Vitest did not report a result for this test. " + outcome.Describe(settings.TimeoutSeconds)));
            }
            else if (kind == TestCaseFactory.LoadErrorKind)
            {
                Record(new TestResult(testCase)
                {
                    Outcome = TestOutcome.Passed,
                    ErrorMessage = "The file loads now. Rebuild the test project or refresh Test Explorer to see its tests.",
                });
            }
            else if (kind == TestCaseFactory.RunErrorsKind)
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

        // Nothing at all could be reported for a broken "run all": make the failure visible
        // as a test, so that dotnet test fails.
        if (broken && requested is null)
        {
            Record(ResultFactory.Failed(RunErrorsTestCase(), outcome.Describe(settings.TimeoutSeconds)));
        }
    }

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
