using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace SerenaMcpProxy;

/// <summary>
/// Per-user instance registry: root, port, pid and process start time. It replaces the WMI command-line
/// scan, so discovery and port ownership work the same on Windows and Linux. The file is written under a
/// short file lock and replaced atomically; stale records are dropped when the process is gone or the pid
/// was reused (the start time differs).
/// </summary>
static class InstanceStore
{
    public sealed record Record(string Root, int Port, int Pid, long StartTimeUtcTicks);

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    static string StateFile => StatePaths.InstanceState;

    public static List<Record> Read(ILogger? log) => WithLock(() =>
    {
        var records = Load(log);
        var live = records.Where(IsLive).ToList();
        if (live.Count != records.Count) { Save(live); }
        return live;
    });

    public static void Add(Record record, ILogger? log) => WithLock(() =>
    {
        var records = Load(log)
            .Where(existing => existing.Pid != record.Pid && !SameRoot(existing.Root, record.Root))
            .ToList();
        records.Add(record);
        Save(records);
        return 0;
    });

    public static void Remove(int pid) => WithLock(() =>
    {
        var records = Load(null).Where(record => record.Pid != pid).ToList();
        Save(records);
        return 0;
    });

    public static bool SameRoot(string left, string right) => string.Equals(
        Normalize(left), Normalize(right),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public static string Normalize(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>Windows paths are case-insensitive; Linux paths are not.</summary>
    public static StringComparer RootComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static bool IsLive(Record record)
    {
        try
        {
            using var process = Process.GetProcessById(record.Pid);
            if (process.HasExited) { return false; }

            // StartTime is exact on Windows. On Linux it is computed from jiffies and boot time, so
            // two reads from different processes can differ by a few milliseconds: allow a tolerance.
            var startTime = process.StartTime.ToUniversalTime();
            var recordedStartTime = new DateTime(record.StartTimeUtcTicks, DateTimeKind.Utc);
            return (startTime - recordedStartTime).Duration() <= TimeSpan.FromSeconds(1);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException
                                          or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    static List<Record> Load(ILogger? log)
    {
        if (!File.Exists(StateFile)) { return []; }

        try
        {
            var json = File.ReadAllText(StateFile);
            return JsonSerializer.Deserialize<List<Record>>(json, JsonOptions) ?? [];
        }
        catch (JsonException error)
        {
            log?.LogWarning("instance state is not readable ({Message}); ignoring {Path}", error.Message, StateFile);
            return [];
        }
    }

    static void Save(List<Record> records)
    {
        Directory.CreateDirectory(StatePaths.Root);
        var temp = StateFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(records, JsonOptions));
        File.Move(temp, StateFile, overwrite: true);
    }

    static T WithLock<T>(Func<T> action)
    {
        Directory.CreateDirectory(StatePaths.Root);
        var lockPath = StateFile + ".lock";

        for (var attempt = 0; attempt < 100; attempt++)
        {
            FileStream stream;
            try
            {
                stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 99)
            {
                Thread.Sleep(50);
                continue;
            }

            using (stream) { return action(); }
        }

        throw new SerenaException($"instance state is locked: {lockPath}");
    }
}
