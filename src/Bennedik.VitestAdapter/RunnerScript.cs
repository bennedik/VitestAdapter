using System.Security.Cryptography;

namespace Bennedik.VitestAdapter;

/// <summary>
/// The Node side (runner.mjs) is embedded in the adapter dll, so it always matches the
/// adapter version and needs no deployment of its own. It is written once per content
/// hash to a folder under the temp directory.
/// </summary>
internal static class RunnerScript
{
    private const string ResourceName = "Bennedik.VitestAdapter.runner.mjs";
    private static readonly Lazy<string> CachedPath = new(Extract, LazyThreadSafetyMode.ExecutionAndPublication);

    public static string Path => CachedPath.Value;

    private static string Extract()
    {
        byte[] content;
        using (var stream = typeof(RunnerScript).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is missing."))
        using (var memory = new MemoryStream())
        {
            stream.CopyTo(memory);
            content = memory.ToArray();
        }

        var hash = Convert.ToHexString(SHA256.HashData(content))[..16].ToLowerInvariant();
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Bennedik.VitestAdapter", hash);
        var file = System.IO.Path.Combine(directory, "runner.mjs");
        if (File.Exists(file) && File.ReadAllBytes(file).AsSpan().SequenceEqual(content))
        {
            return file;
        }

        Directory.CreateDirectory(directory);
        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temporary, content);
        try
        {
            File.Move(temporary, file, overwrite: true);
        }
        catch (IOException) when (File.Exists(file))
        {
            // Another process wrote the same content at the same moment.
            File.Delete(temporary);
        }

        return file;
    }
}
