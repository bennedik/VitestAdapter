using System.Diagnostics;
using System.Text;

namespace Bennedik.VitestAdapter.Tests;

/// <summary>
/// The real runner.mjs against a fake Vitest, for behaviour that real Vitest and the
/// Windows pipe cannot provoke reliably.
/// </summary>
[TestClass]
public sealed class RunnerScriptTests
{
    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public void TheClosingMessageIsWrittenBeforeVitestCloses()
    {
        // On Linux and macOS stdout writes to a pipe are asynchronous. A preload delays the
        // write callback of "closing"; the fake close() records whether it had completed.
        // If the runner entered close() first, a synchronous teardown could keep "closing"
        // from ever reaching the host.
        var directory = Path.Combine(Path.GetTempPath(), "VitestAdapterTests", Guid.NewGuid().ToString("N"));
        var vitest = Path.Combine(directory, "project", "node_modules", "vitest");
        Directory.CreateDirectory(vitest);
        File.WriteAllText(Path.Combine(directory, "project", "package.json"), """{ "name": "fake-project", "private": true }""");
        File.WriteAllText(Path.Combine(vitest, "package.json"), """
            { "name": "vitest", "version": "4.1.0", "type": "module",
              "exports": { "./node": "./node.mjs", "./package.json": "./package.json" } }
            """);
        File.WriteAllText(Path.Combine(vitest, "node.mjs"), """
            export async function createVitest() {
                return {
                    config: { teardownTimeout: 1000 },
                    logger: { error() {} },
                    async collect() { return { testModules: [], unhandledErrors: [] }; },
                    async close() { process.stderr.write(`close started; closing written: ${globalThis.closingWritten === true}\n`); },
                };
            }
            """);
        var preload = Path.Combine(directory, "delay-closing-write.mjs");
        File.WriteAllText(preload, """
            const write = process.stdout.write.bind(process.stdout);
            process.stdout.write = (chunk, encoding, callback) => {
                if (typeof encoding === 'function') { callback = encoding; encoding = undefined; }
                if (!String(chunk).includes('"type":"closing"')) return write(chunk, encoding, callback);
                return write(chunk, encoding, (...args) => setTimeout(() => {
                    globalThis.closingWritten = true;
                    callback?.(...args);
                }, 300));
            };
            """);

        var startInfo = new ProcessStartInfo("node")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.ArgumentList.Add("--import");
        startInfo.ArgumentList.Add(new Uri(preload).AbsoluteUri);
        startInfo.ArgumentList.Add(RunnerScript.Path);
        using var process = Process.Start(startInfo)!;
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEndAsync();
        process.StandardInput.Write(Protocol.Serialize(new RunnerRequest { Mode = "discover", Root = Path.Combine(directory, "project") }));
        process.StandardInput.Close();
        // The runner's own deadline cannot fire while a teardown blocks it; stop Node here
        // before reading its output, which would otherwise wait for the pipes forever.
        if (!process.WaitForExit(20_000))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            Assert.Fail($"The runner did not exit within 20 s.{Environment.NewLine}stdout: {stdout.Result}{Environment.NewLine}stderr: {stderr.Result}");
        }

        StringAssert.Contains(stderr.Result, "close started; closing written: true");
        StringAssert.Contains(stdout.Result, "\"type\":\"end\"");
    }
}
