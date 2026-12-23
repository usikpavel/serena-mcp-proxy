// File Tools - Phase 6B
// Tools for file operations: read_file, create_text_file, list_dir, find_file, search_for_pattern

using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Serena.Core.Editor;

namespace Serena.Core.Tools;

public sealed class ReadFileTool : ToolBase
{
    public ReadFileTool(IToolContext context) : base(context) { }

    public override string Description =>
        "Reads the given file or a chunk of it. Returns the full text of the file at the given relative path.";

    protected override IReadOnlyList<ToolParameter> ExtractParameters() =>
    [
        new("relative_path", "The relative path to the file to read.", typeof(string), Required: true),
        new("start_line", "The 0-based line index to start reading from. Default: 0 (beginning of file).", typeof(int), Required: false, DefaultValue: 0),
        new("end_line", "The 0-based line index to stop reading at (inclusive). -1 means end of file.", typeof(int), Required: false, DefaultValue: -1),
        new("max_answer_chars", "Max characters for the result. -1 for no limit.", typeof(int), Required: false, DefaultValue: -1),
    ];

    protected override async Task<string> ApplyAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        string relativePath = GetRequired<string>(arguments, "relative_path");
        int startLine = GetOptional(arguments, "start_line", 0);
        int endLine = GetOptional(arguments, "end_line", -1);
        int maxChars = GetOptional(arguments, "max_answer_chars", -1);

        // T8: reject explicit negative line indices. The default-injected -1 for
        // end_line (caller omitted it) means "to end of file" and is preserved.
        if (arguments.ContainsKey("start_line") && startLine < 0)
        {
            return "start_line must be >= 0";
        }
        if (arguments.ContainsKey("end_line") && endLine < 0)
        {
            return "end_line must be >= 0";
        }

        string fullPath = ResolvePath(relativePath);
        if (Directory.Exists(fullPath))
        {
            return $"Path '{relativePath}' is a directory, expected a file.";
        }
        if (!File.Exists(fullPath))
        {
            return $"Path not found: {relativePath}";
        }

        string[] lines = await File.ReadAllLinesAsync(fullPath, GetProjectEncoding(), ct);
        if (startLine > 0 || endLine >= 0)
        {
            int end = endLine >= 0 ? Math.Min(endLine + 1, lines.Length) : lines.Length;
            int start = Math.Min(startLine, lines.Length);
            lines = lines[start..end];
        }

        string result = string.Join('\n', lines);
        return LimitLength(result, maxChars);
    }
}

[CanEdit]
public sealed class CreateTextFileTool : ToolBase
{
    public CreateTextFileTool(IToolContext context) : base(context) { }

    public override string Description =>
        "Write a new file or overwrite an existing file. Returns a message indicating success or failure.";

    protected override IReadOnlyList<ToolParameter> ExtractParameters() =>
    [
        new("relative_path", "The relative path to the file to create.", typeof(string), Required: true),
        new("content", "The content to write to the file.", typeof(string), Required: true),
    ];

    protected override async Task<string> ApplyAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        string relativePath = GetRequired<string>(arguments, "relative_path");
        string content = GetRequired<string>(arguments, "content");

        string fullPath = ResolvePath(relativePath);
        bool willOverwrite = File.Exists(fullPath);

        string? dir = Path.GetDirectoryName(fullPath);
        if (dir is not null)
        {
            Directory.CreateDirectory(dir);
        }

        await using var lease = await Serena.Core.Editor.FileWriteGate.LockAsync(fullPath, ct);
        await lease.WriteAllTextAsync(content, GetProjectEncoding(), ct);
        await TryNotifyLspAsync(fullPath, content, ct);

        string answer = $"File created: {relativePath}.";
        if (willOverwrite)
        {
            answer += " Overwrote existing file.";
        }
        return answer;
    }
}

public sealed class ListDirTool : ToolBase
{
    public ListDirTool(IToolContext context) : base(context) { }

    public override string Description =>
        "Lists files and directories in the given directory (optionally with recursion). " +
        "When recursive=true, .gitignore'd paths (e.g. bin/, obj/, node_modules/) are skipped " +
        "by default to keep output manageable; pass skip_ignored_files=false to include them.";

    protected override IReadOnlyList<ToolParameter> ExtractParameters() =>
    [
        new("relative_path", "The relative path to the directory to list; pass '.' for project root.", typeof(string), Required: true),
        new("recursive", "Whether to scan subdirectories recursively.", typeof(bool), Required: false, DefaultValue: false),
        new("skip_ignored_files", "Whether to skip .gitignore'd files. Defaults to true when recursive=true (to skip bin/obj/etc), false when recursive=false.", typeof(bool), Required: false, DefaultValue: false),
        new("max_answer_chars", "Max characters for the result. -1 for default.", typeof(int), Required: false, DefaultValue: -1),
    ];

    protected override Task<string> ApplyAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        string relativePath = GetRequired<string>(arguments, "relative_path");
        bool recursive = GetOptional(arguments, "recursive", false);
        // v1.0.28: when the caller does not explicitly pass skip_ignored_files,
        // default to true on recursive walks so bin/, obj/, node_modules/, etc.
        // don't blow past the output cap. Non-recursive walks default to false
        // for back-compat — top-level output is bounded.
        bool skipIgnored = arguments.ContainsKey("skip_ignored_files")
            ? GetOptional(arguments, "skip_ignored_files", false)
            : recursive;
        int maxChars = GetOptional(arguments, "max_answer_chars", -1);

        string fullPath = ResolvePath(relativePath);
        if (File.Exists(fullPath))
        {
            return Task.FromResult($"Path '{relativePath}' is a file, expected a directory.");
        }
        if (!Directory.Exists(fullPath))
        {
            return Task.FromResult($"Path not found: {relativePath}");
        }

        string projectRoot = RequireProjectRoot();
        var (dirs, files) = FileSystemHelpers.ScanDirectory(
            fullPath, projectRoot, recursive,
            skipIgnored ? IsPathIgnored : null);

        string result = ToJson(new { dirs, files });
        return Task.FromResult(LimitLength(result, maxChars));
    }
}

public sealed class FindFileTool : ToolBase
{
    public FindFileTool(IToolContext context) : base(context) { }

    public override string Description =>
        "Finds non-gitignored files matching the given file mask within the given relative path.";

    protected override IReadOnlyList<ToolParameter> ExtractParameters() =>
    [
        new("file_mask", "The filename or file mask (using * or ?) to search for.", typeof(string), Required: true),
        new("relative_path", "The relative path to the directory to search in; pass '.' for project root.", typeof(string), Required: false, DefaultValue: "."),
    ];

    protected override Task<string> ApplyAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        string fileMask = GetRequired<string>(arguments, "file_mask");
        string relativePath = GetOptional(arguments, "relative_path", ".");

        // T9: validate the glob compiles up-front so a bad pattern (e.g. unbalanced `[`)
        // surfaces a clear error instead of an indistinguishable empty result list.
        Regex compiledMask;
        try
        {
            compiledMask = new Regex(FileSystemHelpers.GlobToRegex(fileMask), RegexOptions.IgnoreCase);
        }
        catch (ArgumentException ex)
        {
            return Task.FromResult($"invalid glob: {ex.Message}");
        }

        string fullPath = ResolvePath(relativePath);
        if (File.Exists(fullPath))
        {
            return Task.FromResult($"Path '{relativePath}' is a file, expected a directory.");
        }
        if (!Directory.Exists(fullPath))
        {
            return Task.FromResult($"Path not found: {relativePath}");
        }

        string projectRoot = RequireProjectRoot();
        var (_, allFiles) = FileSystemHelpers.ScanDirectory(
            fullPath, projectRoot, recursive: true,
            isIgnored: IsPathIgnored);

        var matchingFiles = allFiles
            .Where(f => compiledMask.IsMatch(Path.GetFileName(f)))
            .ToList();

        return Task.FromResult(ToJson(new { files = matchingFiles }));
    }
}

public sealed class SearchForPatternTool : ToolBase
{
    public const int MaxContextLines = 500;
    public const int DefaultMaxAnswerChars = 100_000;

    public SearchForPatternTool(IToolContext context) : base(context) { }

    public override string Description =>
        "Searches for arbitrary patterns in the codebase using regex. " +
        "context_lines_before/after are hard-capped at 500 each. " +
        "Overlapping context is merged to avoid repeated lines. " +
        "max_answer_chars defaults to 100,000; pass -1 to disable the cap.";

    protected override IReadOnlyList<ToolParameter> ExtractParameters() =>
    [
        new("substring_pattern", "Regular expression pattern to search for.", typeof(string), Required: true),
        new("relative_path", "Restrict search to this file or directory.", typeof(string), Required: false, DefaultValue: ""),
        new("context_lines_before", "Number of lines of context before each match. Hard-capped at 500.", typeof(int), Required: false, DefaultValue: 0),
        new("context_lines_after", "Number of lines of context after each match. Hard-capped at 500.", typeof(int), Required: false, DefaultValue: 0),
        new("max_answer_chars", "Max characters for the result. Default 100,000; pass -1 to disable.", typeof(int), Required: false, DefaultValue: DefaultMaxAnswerChars),
        new("paths_include_glob", "Only search files whose name matches this glob pattern (e.g. '*.cs', '*.{cs,html}'); a pattern with a directory (e.g. 'src/*.cs') matches the path from the project root.", typeof(string), Required: false, DefaultValue: ""),
        new("paths_exclude_glob", "Exclude files whose name matches this glob pattern (e.g. '*.min.js'); a pattern with a directory matches the path from the project root.", typeof(string), Required: false, DefaultValue: ""),
        new("restrict_search_to_code_files", "When true, only search files that the language server can analyze.", typeof(bool), Required: false, DefaultValue: false),
    ];

    protected override async Task<string> ApplyAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        string pattern = GetRequired<string>(arguments, "substring_pattern");
        string relativePath = GetOptional(arguments, "relative_path", "");
        int contextBefore = GetOptional(arguments, "context_lines_before", 0);
        int contextAfter = GetOptional(arguments, "context_lines_after", 0);
        int maxChars = GetOptional(arguments, "max_answer_chars", DefaultMaxAnswerChars);
        string includeGlob = GetOptional(arguments, "paths_include_glob", "");
        string excludeGlob = GetOptional(arguments, "paths_exclude_glob", "");
        bool codeFilesOnly = GetOptional(arguments, "restrict_search_to_code_files", false);

        if (contextBefore > MaxContextLines)
        {
            Logger.LogWarning("context_lines_before clamped from {Requested} to {Clamped}", contextBefore, MaxContextLines);
            contextBefore = MaxContextLines;
        }
        if (contextAfter > MaxContextLines)
        {
            Logger.LogWarning("context_lines_after clamped from {Requested} to {Clamped}", contextAfter, MaxContextLines);
            contextAfter = MaxContextLines;
        }

        string projectRoot = RequireProjectRoot();
        string searchRoot = string.IsNullOrEmpty(relativePath)
            ? projectRoot
            : ResolvePath(relativePath);
        var regex = new Regex(pattern, RegexOptions.Singleline | RegexOptions.Multiline, TimeSpan.FromSeconds(10));

        GlobFilter? includeFilter;
        GlobFilter? excludeFilter;
        try
        {
            includeFilter = string.IsNullOrEmpty(includeGlob) ? null : GlobFilter.Compile(includeGlob);
            excludeFilter = string.IsNullOrEmpty(excludeGlob) ? null : GlobFilter.Compile(excludeGlob);
        }
        catch (ArgumentException ex)
        {
            return $"invalid glob: {ex.Message}";
        }

        var filesToSearch = EnumerateSearchFiles(searchRoot, projectRoot, includeFilter, excludeFilter, codeFilesOnly);
        var results = await CollectMatchesAsync(filesToSearch, regex, contextBefore, contextAfter, projectRoot, ct);

        string result = ToJson(results);
        return LimitLength(result, maxChars);
    }

    private IEnumerable<string> EnumerateSearchFiles(
        string searchRoot, string projectRoot, GlobFilter? includeFilter, GlobFilter? excludeFilter, bool codeFilesOnly)
    {
        IEnumerable<string> files = File.Exists(searchRoot)
            ? [searchRoot]
            : EnumerateSearchTree(searchRoot, projectRoot);

        if (includeFilter is not null)
        {
            files = files.Where(f => includeFilter.IsMatch(Path.GetRelativePath(projectRoot, f)));
        }

        if (excludeFilter is not null)
        {
            files = files.Where(f => !excludeFilter.IsMatch(Path.GetRelativePath(projectRoot, f)));
        }

        if (codeFilesOnly)
        {
            files = files.Where(LanguageServerSymbolRetriever.CanAnalyzeFile);
        }

        return files;
    }

    private IEnumerable<string> EnumerateSearchTree(string searchRoot, string projectRoot)
    {
        var pending = new Stack<string>();
        pending.Push(searchRoot);
        while (pending.Count > 0)
        {
            string directory = pending.Pop();
            IEnumerable<string> directories;
            IEnumerable<string> files;
            try
            {
                directories = Directory.EnumerateDirectories(directory).ToArray();
                files = Directory.EnumerateFiles(directory).ToArray();
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
            catch (IOException)
            {
                continue;
            }

            foreach (string childDirectory in directories)
            {
                string relative = Path.GetRelativePath(projectRoot, childDirectory);
                if (!IsPathIgnored(relative))
                {
                    pending.Push(childDirectory);
                }
            }

            foreach (string file in files)
            {
                if (!IsPathIgnored(Path.GetRelativePath(projectRoot, file)))
                {
                    yield return file;
                }
            }
        }
    }

    private async Task<Dictionary<string, List<string>>> CollectMatchesAsync(
        IEnumerable<string> filesToSearch, Regex regex, int contextBefore, int contextAfter,
        string projectRoot, CancellationToken ct)
    {
        var results = new ConcurrentDictionary<string, List<string>>();
        // Parallel scanning: file I/O + regex are CPU/IO bound; high parallelism
        // is safe here (no LSP involvement). Default to ProcessorCount, override
        // with SERENA_SEARCH_PARALLELISM env var (clamped 1-32).
        int parallelism = GetSearchParallelism();

        await Parallel.ForEachAsync(
            filesToSearch,
            new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = ct },
            async (filePath, token) =>
            {
                var fileMatches = await FindMatchesInFileAsync(filePath, regex, contextBefore, contextAfter, token);
                if (fileMatches is not null)
                {
                    string rel = Path.GetRelativePath(projectRoot, filePath).Replace('\\', '/');
                    results[rel] = fileMatches;
                }
            });

        return new Dictionary<string, List<string>>(results);
    }

    private static int GetSearchParallelism()
    {
        string? raw = Environment.GetEnvironmentVariable("SERENA_SEARCH_PARALLELISM");
        if (int.TryParse(raw, out int value))
        {
            return Math.Clamp(value, 1, 32);
        }
        return Math.Min(Environment.ProcessorCount, 16);
    }

    private async Task<List<string>?> FindMatchesInFileAsync(
        string filePath, Regex regex, int contextBefore, int contextAfter, CancellationToken ct)
    {
        try
        {
            string content = await File.ReadAllTextAsync(filePath, GetProjectEncoding(), ct);
            var matches = regex.Matches(content);
            if (matches.Count == 0)
            {
                return null;
            }

            string[] lines = content.Split('\n');
            int[] lineStarts = BuildLineStarts(content);
            var matchRanges = matches
                .Select(match =>
                {
                    int matchStart = FindLine(lineStarts, match.Index);
                    int matchEnd = FindLine(
                        lineStarts, match.Index + Math.Max(0, match.Length - 1));
                    return (MatchStart: matchStart, MatchEnd: matchEnd);
                })
                .ToList();

            return MergeContextRanges(matchRanges, lines.Length, contextBefore, contextAfter)
                .Select(range => FormatMatchContext(lines, range, matchRanges))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static int[] BuildLineStarts(string content)
    {
        var starts = new List<int> { 0 };
        for (int i = 0; i < content.Length; i++)
        {
            if (content[i] == '\n')
            {
                starts.Add(i + 1);
            }
        }
        return starts.ToArray();
    }

    private static int FindLine(int[] lineStarts, int offset)
    {
        int index = Array.BinarySearch(lineStarts, offset);
        return index >= 0 ? index : ~index - 1;
    }

    private static List<(int Start, int End)> MergeContextRanges(
        IReadOnlyList<(int MatchStart, int MatchEnd)> matches,
        int lineCount,
        int contextBefore,
        int contextAfter)
    {
        var merged = new List<(int Start, int End)>();
        foreach (var match in matches)
        {
            var next = (
                Start: Math.Max(0, match.MatchStart - contextBefore),
                End: Math.Min(lineCount - 1, match.MatchEnd + contextAfter));
            if (merged.Count == 0 || next.Start > merged[^1].End + 1)
            {
                merged.Add(next);
            }
            else
            {
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, next.End));
            }
        }
        return merged;
    }

    private static string FormatMatchContext(
        string[] lines,
        (int Start, int End) context,
        IReadOnlyList<(int MatchStart, int MatchEnd)> matches)
    {

        var sb = new StringBuilder();
        for (int i = context.Start; i <= context.End; i++)
        {
            bool isMatch = matches.Any(match => i >= match.MatchStart && i <= match.MatchEnd);
            sb.AppendLine(RenderMatchLine(i + 1, lines[i], isMatch));
        }
        return sb.ToString().TrimEnd();
    }

    // v0.1.2: Strip trailing CR so CRLF-terminated source files do not yield
    // "\r\r\n" in rendered output (StringBuilder.AppendLine appends Environment.NewLine,
    // which is "\r\n" on Windows; without the trim, the line itself already ends in "\r").
    private static string RenderMatchLine(int lineNumber1Based, string rawLine, bool isMatch)
    {
        string prefix = isMatch ? "  > " : "    ";
        string trimmed = (rawLine.Length > 0 && rawLine[rawLine.Length - 1] == '\r') ? rawLine.Substring(0, rawLine.Length - 1) : rawLine;
        return $"{prefix}{lineNumber1Based,4}:{trimmed}";
    }
}

/// <summary>
/// Shared file system utilities used by file tools.
/// </summary>
internal static class FileSystemHelpers
{
    private static readonly string[] IgnoredPrefixes =
    [
        ".git/", ".git\\",
        "node_modules/", "node_modules\\",
        ".serena/", ".serena\\",
        "bin/", "bin\\",
        "obj/", "obj\\",
        "__pycache__/", "__pycache__\\",
    ];

    public static bool IsDefaultIgnored(string relativePath)
    {
        return IgnoredPrefixes.Any(prefix =>
            relativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            || relativePath is ".git" or "node_modules" or ".serena" or "bin" or "obj" or "__pycache__";
    }

    public static (List<string> Dirs, List<string> Files) ScanDirectory(
        string path, string relativeTo, bool recursive, Func<string, bool>? isIgnored = null)
    {
        var dirs = new List<string>();
        var files = new List<string>();

        if (!Directory.Exists(path))
        {
            return (dirs, files);
        }

        foreach (string entry in Directory.EnumerateFileSystemEntries(path))
        {
            string relative = Path.GetRelativePath(relativeTo, entry).Replace('\\', '/');

            if (isIgnored?.Invoke(relative) == true)
            {
                continue;
            }

            ClassifyEntry(entry, relative, relativeTo, recursive, isIgnored, dirs, files);
        }

        return (dirs, files);
    }

    private static void ClassifyEntry(
        string entry, string relative, string relativeTo, bool recursive,
        Func<string, bool>? isIgnored, List<string> dirs, List<string> files)
    {
        if (Directory.Exists(entry))
        {
            dirs.Add(relative);
            if (recursive)
            {
                var (subDirs, subFiles) = ScanDirectory(entry, relativeTo, true, isIgnored);
                dirs.AddRange(subDirs);
                files.AddRange(subFiles);
            }
        }
        else
        {
            files.Add(relative);
        }
    }

    public static bool MatchesGlob(string relativePath, string pattern) =>
        GlobFilter.Compile(pattern).IsMatch(relativePath);

    /// <summary>
    /// Translates a glob pattern (`*`, `?`, `[seq]` character classes, `{a,b}` alternatives) to a regex
    /// anchored on both ends. Throws <see cref="ArgumentException"/> if the pattern is not valid
    /// (e.g. unbalanced `[`, `{` or `}`).
    /// </summary>
    public static string GlobToRegex(string pattern)
    {
        var sb = new StringBuilder("^");
        AppendGlob(sb, pattern.AsSpan());
        sb.Append('$');
        return sb.ToString();
    }

    private static void AppendGlob(StringBuilder sb, ReadOnlySpan<char> pattern)
    {
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            switch (c)
            {
                case '*': sb.Append(".*"); break;
                case '?': sb.Append('.'); break;
                case '[':
                    int classEnd = pattern[i..].IndexOf(']');
                    if (classEnd < 0) { throw new ArgumentException("unbalanced '[' in glob pattern"); }
                    sb.Append(pattern.Slice(i, classEnd + 1));
                    i += classEnd;
                    break;
                case ']':
                    throw new ArgumentException("unbalanced ']' in glob pattern");
                case '{':
                    sb.Append("(?:");
                    AppendAlternatives(sb, pattern, i);
                    i = FindClosingBrace(pattern, i);
                    break;
                case '}':
                    throw new ArgumentException("unbalanced '}' in glob pattern");
                default:
                    sb.Append(Regex.Escape(c.ToString()));
                    break;
            }
        }
    }

    private static void AppendAlternatives(StringBuilder sb, ReadOnlySpan<char> pattern, int open)
    {
        int close = FindClosingBrace(pattern, open);
        if (close < 0) { throw new ArgumentException("unbalanced '{' in glob pattern"); }

        int depth = 0;
        int start = open + 1;
        for (int i = start; i < close; i++)
        {
            char c = pattern[i];
            if (c == '{') { depth++; }
            else if (c == '}') { depth--; }
            else if (c == ',' && depth == 0)
            {
                AppendGlob(sb, pattern[start..i]);
                sb.Append('|');
                start = i + 1;
            }
        }
        AppendGlob(sb, pattern[start..close]);
        sb.Append(')');
    }

    private static int FindClosingBrace(ReadOnlySpan<char> pattern, int open)
    {
        int depth = 0;
        for (int i = open; i < pattern.Length; i++)
        {
            if (pattern[i] == '{') { depth++; }
            else if (pattern[i] == '}' && --depth == 0) { return i; }
        }
        return -1;
    }
}

/// <summary>
/// A compiled glob filter: a pattern with a directory (`src/*.cs`) matches the path relative to the
/// project root; a pattern without one (`*.cs`, `README.md`) matches the file name at any depth.
/// </summary>
internal sealed class GlobFilter
{
    private readonly Regex _regex;
    private readonly bool _matchPath;

    private GlobFilter(Regex regex, bool matchPath)
    {
        _regex = regex;
        _matchPath = matchPath;
    }

    public static GlobFilter Compile(string pattern)
    {
        string normalized = pattern.Replace('\\', '/');
        var regex = new Regex(FileSystemHelpers.GlobToRegex(normalized), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return new GlobFilter(regex, normalized.Contains('/'));
    }

    public bool IsMatch(string relativePath)
    {
        string normalized = relativePath.Replace('\\', '/');
        string candidate = _matchPath ? normalized : Path.GetFileName(normalized);
        return _regex.IsMatch(candidate);
    }
}
