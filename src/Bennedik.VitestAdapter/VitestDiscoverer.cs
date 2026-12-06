using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Adapter;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;

namespace Bennedik.VitestAdapter;

/// <summary>
/// Discovers Vitest tests for test dlls that carry a "&lt;name&gt;.vitest.json" marker.
/// </summary>
[FileExtension(".dll")]
[DefaultExecutorUri(VitestExecutor.ExecutorUriString)]
public sealed class VitestDiscoverer : ITestDiscoverer
{
    public void DiscoverTests(IEnumerable<string> sources, IDiscoveryContext discoveryContext, IMessageLogger logger, ITestCaseDiscoverySink discoverySink)
    {
        foreach (var source in sources)
        {
            var settings = Sources.Load(source, logger);
            if (settings is null) continue;

            foreach (var testCase in Discover(source, settings, logger, CancellationToken.None))
            {
                discoverySink.SendTestCase(testCase);
            }
        }
    }

    internal static List<TestCase> Discover(string source, AdapterSettings settings, IMessageLogger logger, CancellationToken cancellationToken, string? scriptPath = null)
    {
        var found = new List<TestCase>();
        string? version = null;
        var request = new RunnerRequest { Mode = "discover", Root = settings.Root, Config = settings.Config };
        var outcome = new NodeRunner(settings, logger, scriptPath).Run(request, message =>
        {
            switch (message.Type)
            {
                case "hello":
                    version = message.VitestVersion;
                    break;
                case "test" when message.Test is not null:
                    found.Add(TestCaseFactory.Create(message.Test, source));
                    break;
                case "moduleError" when message.Module is not null:
                    logger.SendMessage(TestMessageLevel.Warning,
                        $"[Vitest] {message.Module.RelativeFile} failed to load: {ResultFactory.FormatMessages(message.Errors ?? [])}");
                    found.Add(TestCaseFactory.CreateLoadError(message.Module, source));
                    break;
                case "suiteError" when message.Test is not null:
                    found.Add(TestCaseFactory.CreateSuiteError(message.Test, source));
                    break;
                case "log":
                    Sources.Log(logger, message);
                    break;
            }
        }, cancellationToken);

        if (!outcome.Ended || outcome.FatalError is not null)
        {
            logger.SendMessage(TestMessageLevel.Error, $"[Vitest] Discovery in {settings.Root} failed. {outcome.Describe(settings.TimeoutSeconds)}");
        }
        else
        {
            logger.SendMessage(TestMessageLevel.Informational, $"[Vitest] Discovered {found.Count} tests in {settings.Root} (Vitest {version}).");
        }

        return found;
    }
}

internal static class Sources
{
    public static AdapterSettings? Load(string source, IMessageLogger logger)
    {
        try
        {
            var settings = AdapterSettings.TryLoad(source);
            if (settings is not null && !Directory.Exists(settings.Root))
            {
                logger.SendMessage(TestMessageLevel.Error, $"[Vitest] VitestRoot \"{settings.Root}\" (from {AdapterSettings.MarkerPathFor(source)}) does not exist.");
                return null;
            }

            return settings;
        }
        catch (Exception e)
        {
            logger.SendMessage(TestMessageLevel.Error, $"[Vitest] Cannot read {AdapterSettings.MarkerPathFor(source)}: {e.Message}");
            return null;
        }
    }

    public static void Log(IMessageLogger logger, RunnerMessage message)
    {
        var level = message.Level switch
        {
            "error" => TestMessageLevel.Error,
            "warning" => TestMessageLevel.Warning,
            _ => TestMessageLevel.Informational,
        };
        logger.SendMessage(level, "[Vitest] " + message.Message);
    }
}
