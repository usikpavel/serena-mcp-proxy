using System.Text;
using Microsoft.Extensions.Logging;

namespace SerenaMcpProxy.Logging;

/// <summary>
/// Builds the proxy logging factory: a file (rotated at start) and - in HTTP mode - the console.
/// In stdio mode the console provider is not attached: stdout is the MCP channel, and extra text breaks it.
/// Access lines (category <see cref="AccessCategory"/>) go to the console only.
/// </summary>
static class ProxyLogFactory
{
    /// <summary>Access lines in uvicorn style: they are not written to the file, only to the console.</summary>
    public const string AccessCategory = "Access";

    const long MaxBytes = 5 * 1024 * 1024;

    public static ILoggerFactory Create(string logPath, bool console)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(logPath) ?? ".");
        Rotate(logPath);

        var syncRoot = new object();
        // FileShare.ReadWrite: a second proxy on the same port opens the same log to report "port busy".
        var file = new StreamWriter(
            new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
            new UTF8Encoding(false)) { AutoFlush = true };

        return LoggerFactory.Create(builder =>
        {
            builder.AddProvider(new TextLoggerProvider(file, syncRoot, category => category != AccessCategory));
            if (console) { builder.AddProvider(new TextLoggerProvider(Console.Out, syncRoot)); }
            builder.SetMinimumLevel(LogLevel.Information);
        });
    }

    // The log must not grow without a limit: a large file is moved to <path>.1 at start
    static void Rotate(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length < MaxBytes) { return; }

            var archived = path + ".1";
            File.Delete(archived);
            File.Move(path, archived);
        }
        catch (IOException) { /* the log is not critical: keep writing to the same file */ }
        catch (UnauthorizedAccessException) { }
    }
}
