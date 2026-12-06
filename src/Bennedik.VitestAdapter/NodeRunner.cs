using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;

namespace Bennedik.VitestAdapter;

/// <summary>How a runner process ended.</summary>
internal sealed record RunnerOutcome
{
    /// <summary>The runner sent its "end" message: Vitest finished the work.</summary>
    public bool Ended { get; init; }
    public bool Cancelled { get; init; }
    public bool TimedOut { get; init; }

    /// <summary>All tests had finished, but Vitest did not close (global teardown) within the announced deadline.</summary>
    public bool ClosingTimedOut { get; init; }
    public TimeSpan ClosingLimit { get; init; }
    public int? ExitCode { get; init; }

    /// <summary>A fatal error the runner reported, or why the process could not start.</summary>
    public string? FatalError { get; init; }

    /// <summary>The last lines the process wrote to stderr.</summary>
    public string StderrTail { get; init; } = "";

    /// <summary>A sentence for test results that did not arrive.</summary>
    public string Describe(int timeoutSeconds)
    {
        if (Cancelled) return "The test run was cancelled.";
        if (ClosingTimedOut) return $"All tests had finished, but Vitest did not finish closing (global teardown) within {ClosingLimit.TotalSeconds:0} s, so it was stopped. Raise teardownTimeout in the Vitest config if the teardown needs longer.";
        if (TimedOut) return $"Vitest sent nothing for {timeoutSeconds} s (VitestTimeout), so the run was stopped. A test may be stuck in a synchronous loop.";
        if (FatalError is not null) return "Vitest failed: " + FatalError;
        if (!Ended) return $"Vitest exited (exit code {ExitCode?.ToString() ?? "unknown"}) before it finished." + (StderrTail.Length > 0 ? Environment.NewLine + StderrTail : "");
        return "Vitest finished without reporting this test.";
    }
}

/// <summary>Starts runner.mjs, feeds it a request, and passes protocol messages back.</summary>
internal sealed class NodeRunner
{
    private const int StderrTailLines = 40;

    private readonly AdapterSettings settings;
    private readonly IMessageLogger logger;
    private readonly string scriptPath;

    public NodeRunner(AdapterSettings settings, IMessageLogger logger, string? scriptPath = null)
    {
        this.settings = settings;
        this.logger = logger;
        this.scriptPath = scriptPath ?? RunnerScript.Path;
    }

    /// <summary>
    /// Runs the request. <paramref name="onMessage"/> is called on the calling thread, in
    /// order. Returns when the process is gone, at the latest a few seconds after a
    /// timeout or cancellation.
    /// </summary>
    public RunnerOutcome Run(RunnerRequest request, Action<RunnerMessage> onMessage, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = ResolveNode(),
            WorkingDirectory = settings.Root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.ArgumentList.Add(scriptPath);
        startInfo.Environment["NO_COLOR"] = "1";
        startInfo.Environment["FORCE_COLOR"] = "0";
        startInfo.Environment.Remove("NODE_OPTIONS");

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Win32Exception e)
        {
            return new RunnerOutcome
            {
                FatalError = $"Could not start Node.js \"{startInfo.FileName}\": {e.Message}. Install Node.js and put it on PATH, or set <VitestNodePath> in the test project.",
            };
        }

        var lines = new BlockingCollection<string>();
        var stderr = new Queue<string>();
        var stdoutThread = new Thread(() =>
        {
            try
            {
                string? line;
                while ((line = process.StandardOutput.ReadLine()) is not null) lines.Add(line);
            }
            catch (Exception)
            {
                // The process was killed while reading.
            }
            finally
            {
                lines.CompleteAdding();
            }
        }) { IsBackground = true, Name = "Vitest stdout" };
        var stderrThread = new Thread(() =>
        {
            try
            {
                string? line;
                while ((line = process.StandardError.ReadLine()) is not null)
                {
                    lock (stderr)
                    {
                        stderr.Enqueue(line);
                        if (stderr.Count > StderrTailLines) stderr.Dequeue();
                    }

                    if (line.Length > 0) logger.SendMessage(TestMessageLevel.Informational, "[Vitest] " + line);
                }
            }
            catch (Exception)
            {
                // The process was killed while reading.
            }
        }) { IsBackground = true, Name = "Vitest stderr" };
        stdoutThread.Start();
        stderrThread.Start();

        try
        {
            process.StandardInput.Write(Protocol.Serialize(request));
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The process died immediately; its output tells why.
        }

        var ended = false;
        var cancelled = false;
        var timedOut = false;
        string? fatal = null;
        var lastActivity = Stopwatch.StartNew();
        Stopwatch? sinceEnd = null;
        Stopwatch? sinceExitOrKill = null;
        var timeout = settings.TimeoutSeconds > 0 ? TimeSpan.FromSeconds(settings.TimeoutSeconds) : Timeout.InfiniteTimeSpan;
        var lineTaken = false;

        // While Vitest closes (global teardown) the runner may be silent for as long as it
        // announced; the inactivity timeout must not stop it before that.
        // A synchronous teardown blocks the runner's own timer, so the deadline is enforced
        // here too, whatever VitestTimeout is (even 0).
        TimeSpan? closingAllowance = null;
        Stopwatch? sinceClosing = null;
        var closingTimedOut = false;

        while (true)
        {
            if (lines.TryTake(out var line, 100))
            {
                var message = Handle(line);
                if (message is not null)
                {
                    lastActivity.Restart();
                    switch (message.Type)
                    {
                        case "end":
                            ended = true;
                            sinceEnd ??= Stopwatch.StartNew();
                            break;
                        case "closing":
                            closingAllowance = TimeSpan.FromMilliseconds(Math.Max(0, message.TimeoutMs)) + settings.ExitGracePeriod;
                            sinceClosing = Stopwatch.StartNew();
                            break;
                        case "fatal":
                            fatal = message.Error?.Message ?? "unknown error";
                            if (message.Error?.Stack is { Length: > 0 } stack) logger.SendMessage(TestMessageLevel.Error, "[Vitest] " + stack);
                            break;
                    }

                    onMessage(message);
                }

                // No "continue": a process that writes without pause must still be
                // stopped on cancel, timeout and after its exit grace period.
                lineTaken = true;
            }
            else if (lines.IsCompleted)
            {
                break;
            }
            else
            {
                lineTaken = false;
            }

            if (sinceExitOrKill is not null)
            {
                // The process is gone (or being killed). Once its stdout is closed, read
                // everything it wrote, however long the results take to record. While a
                // child process still holds stdout open, stop after 3 s without output, or
                // OpenPipeLimit in all.
                if (lines.IsAddingCompleted) continue;
                if ((!lineTaken && sinceExitOrKill.Elapsed > TimeSpan.FromSeconds(3)) || sinceExitOrKill.Elapsed > settings.OpenPipeLimit) break;
                continue;
            }

            if (process.HasExited)
            {
                sinceExitOrKill = Stopwatch.StartNew();
            }
            else if (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                Kill(process);
                sinceExitOrKill = Stopwatch.StartNew();
            }
            else if (sinceEnd is not null && sinceEnd.Elapsed > settings.ExitGracePeriod)
            {
                logger.SendMessage(TestMessageLevel.Informational, $"[Vitest] The Node process did not exit {settings.ExitGracePeriod.TotalSeconds:0} s after Vitest finished; stopping it.");
                Kill(process);
                sinceExitOrKill = Stopwatch.StartNew();
            }
            else if (!ended && sinceClosing is not null && sinceClosing.Elapsed > closingAllowance)
            {
                closingTimedOut = true;
                logger.SendMessage(TestMessageLevel.Error, $"[Vitest] Vitest did not finish closing (global teardown) within {closingAllowance.Value.TotalSeconds:0} s; stopping it.");
                Kill(process);
                sinceExitOrKill = Stopwatch.StartNew();
            }
            else if (!ended && sinceClosing is null && timeout != Timeout.InfiniteTimeSpan && lastActivity.Elapsed > timeout)
            {
                timedOut = true;
                logger.SendMessage(TestMessageLevel.Error, $"[Vitest] No message from Vitest for {settings.TimeoutSeconds} s; stopping the run. Set <VitestTimeout> (seconds, 0 = never) to change this.");
                Kill(process);
                sinceExitOrKill = Stopwatch.StartNew();
            }
        }

        if (!process.HasExited)
        {
            Kill(process);
        }

        process.WaitForExit(5000);
        stderrThread.Join(1000);
        int? exitCode = process.HasExited ? process.ExitCode : null;
        string tail;
        lock (stderr) tail = string.Join(Environment.NewLine, stderr);

        return new RunnerOutcome
        {
            Ended = ended,
            Cancelled = cancelled,
            TimedOut = timedOut,
            ClosingTimedOut = closingTimedOut,
            ClosingLimit = closingAllowance ?? TimeSpan.Zero,
            ExitCode = exitCode,
            FatalError = fatal,
            StderrTail = tail,
        };
    }

    /// <summary>Parses a stdout line; logs lines that are not protocol messages.</summary>
    private RunnerMessage? Handle(string line)
    {
        try
        {
            var message = Protocol.TryParse(line);
            if (message is null && line.Length > 0) logger.SendMessage(TestMessageLevel.Informational, "[Vitest] " + line);
            return message;
        }
        catch (Exception e)
        {
            logger.SendMessage(TestMessageLevel.Warning, $"[Vitest] Unreadable message from runner: {e.Message}: {line}");
            return null;
        }
    }

    private string ResolveNode()
    {
        if (!string.IsNullOrWhiteSpace(settings.NodePath))
        {
            return settings.NodePath!;
        }

        // Process.Start searches PATH. Fall back to the default install location, because
        // Visual Studio may start the test host with a PATH that lacks Node.js.
        var executable = OperatingSystem.IsWindows() ? "node.exe" : "node";
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator))
        {
            if (directory.Length == 0) continue;
            try
            {
                var candidate = System.IO.Path.Combine(directory.Trim('"'), executable);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException)
            {
                // Invalid PATH entry.
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var candidate = System.IO.Path.Combine(programFiles, "nodejs", executable);
            if (File.Exists(candidate)) return candidate;
        }

        return executable;
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
            // Already gone.
        }
    }
}
