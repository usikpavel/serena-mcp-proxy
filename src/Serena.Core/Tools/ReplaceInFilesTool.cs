// Copyright © 2026 Usik Pavel
// Tool for bulk edits: replace_in_files — one block replaced across many files with a count guard and
// per-occurrence selection (dry run → occurrence_ids), like oraios/serena's tool of the same name.

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Serena.Core.Editor;

namespace Serena.Core.Tools;

/// <summary>
/// Replaces one block of text across many files.
/// <para>
/// Two ways to stay safe. Count guard: <c>expected_count</c> is the number of files that must change;
/// when it differs (or a file has more than one occurrence while <c>allow_multiple_occurrences</c> is
/// false), nothing is written and the matching files come back. Explicit selection: a dry run returns
/// every occurrence with an id; a second call with <c>occurrence_ids</c> replaces only those, and an
/// unknown or stale id leaves every file untouched.
/// </para>
/// </summary>
[CanEdit]
public sealed class ReplaceInFilesTool : ToolBase
{
    public ReplaceInFilesTool(IToolContext context) : base(context) { }

    public override string Description =>
        "Replaces one block of text across many files. Counts the files that really match and compares " +
        "them with expected_count: when the numbers differ, nothing is written and the matching files are " +
        "returned. dry_run reports every occurrence with an id and writes nothing; a second call with " +
        "occurrence_ids replaces only the selected ones (an unknown or stale id changes nothing). " +
        "mode is 'literal' or 'regex'; in regex mode backreferences are written $N.";

    protected override IReadOnlyList<ToolParameter> ExtractParameters() =>
    [
        new("needle", "The string or regex pattern to search for.", typeof(string), Required: true),
        new("repl", "The replacement string.", typeof(string), Required: true),
        new("expected_count", "Number of files that must change; -1 disables the guard. When it differs, nothing is written.", typeof(int), Required: false, DefaultValue: -1),
        new("mode", "Either 'literal' or 'regex'.", typeof(string), Required: false, DefaultValue: "literal"),
        new("relative_path", "Directory (or file) to search in. Defaults to the project root.", typeof(string), Required: false, DefaultValue: ""),
        new("paths_include_glob", "Only touch files whose name matches this glob (e.g. '*.md', '*.{md,txt}'); a pattern with a directory (e.g. 'src/*.cs') matches the path from the project root.", typeof(string), Required: false, DefaultValue: ""),
        new("paths_exclude_glob", "Skip files whose name matches this glob; a pattern with a directory matches the path from the project root.", typeof(string), Required: false, DefaultValue: ""),
        new("allow_multiple_occurrences", "Allow more than one occurrence inside a single file (ignored when occurrence_ids is given).", typeof(bool), Required: false, DefaultValue: false),
        new("dry_run", "Report the occurrences with their ids without writing anything.", typeof(bool), Required: false, DefaultValue: false),
        new("occurrence_ids", "Ids from a dry run: replace only these occurrences. Any unknown or stale id changes nothing.", typeof(List<string>), Required: false),
        new("max_answer_chars", "Max characters for the result. -1 for default; the text is truncated with a note.", typeof(int), Required: false, DefaultValue: -1),
    ];

    protected override async Task<string> ApplyAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        string needle = GetRequired<string>(arguments, "needle");
        string repl = GetRequired<string>(arguments, "repl");
        int expectedCount = GetOptional(arguments, "expected_count", -1);
        string mode = GetOptional(arguments, "mode", "literal");
        string relativePath = GetOptional(arguments, "relative_path", "");
        string includeGlob = GetOptional(arguments, "paths_include_glob", "");
        string excludeGlob = GetOptional(arguments, "paths_exclude_glob", "");
        bool allowMultiple = GetOptional(arguments, "allow_multiple_occurrences", false);
        bool dryRun = GetOptional(arguments, "dry_run", false);
        int maxAnswerChars = GetOptional(arguments, "max_answer_chars", -1);
        List<string> requestedIds = OccurrenceIds(arguments);

        if (expectedCount < -1)
        {
            throw new ArgumentException("expected_count must be -1 or >= 0.");
        }

        if (needle.Length == 0)
        {
            throw new ArgumentException("needle must not be empty.");
        }

        bool regexMode = string.Equals(mode, "regex", StringComparison.OrdinalIgnoreCase);
        string projectRoot = RequireProjectRoot();
        string searchRoot = string.IsNullOrEmpty(relativePath) ? projectRoot : ResolvePath(relativePath);
        Encoding encoding = GetProjectEncoding();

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

        var files = new List<FileMatches>();
        foreach (string file in EnumerateFiles(searchRoot, projectRoot, includeFilter, excludeFilter))
        {
            ct.ThrowIfCancellationRequested();

            string content;
            try
            {
                content = await File.ReadAllTextAsync(file, encoding, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            string relative = Path.GetRelativePath(projectRoot, file).Replace('\\', '/');
            List<Occurrence> occurrences = FindOccurrences(relative, file, content, needle, repl, regexMode);
            if (occurrences.Count > 0)
            {
                files.Add(new FileMatches(relative, file, content, occurrences));
            }
        }

        List<Occurrence> all = files.SelectMany(file => file.Occurrences).ToList();
        List<Occurrence> selected;

        if (requestedIds.Count > 0)
        {
            var known = all.ToDictionary(occurrence => occurrence.Id, StringComparer.Ordinal);
            var stale = requestedIds.Where(id => !known.ContainsKey(id)).Distinct(StringComparer.Ordinal).ToList();
            if (stale.Count > 0)
            {
                // Explicit selection is all-or-nothing: a stale id means the text moved since the dry
                // run, so replacing the rest would silently change the wrong places.
                return LimitLength(ToJson(new
                {
                    applied = false,
                    stale_ids = stale,
                    occurrences = Brief(all),
                }), maxAnswerChars);
            }

            selected = requestedIds.Distinct(StringComparer.Ordinal).Select(id => known[id]).ToList();
        }
        else
        {
            var ambiguous = files
                .Where(file => file.Occurrences.Count > 1 && !allowMultiple)
                .Select(file => $"{file.RelativePath} ({file.Occurrences.Count})")
                .ToList();

            // The guard holds only when exactly expected_count files match and no file is ambiguous:
            // otherwise the caller gets the candidates back and no file is touched.
            if (ambiguous.Count > 0 || (expectedCount >= 0 && files.Count != expectedCount))
            {
                return LimitLength(ToJson(new
                {
                    expected_count = expectedCount,
                    matching_files = files.Count,
                    files = files.Select(file => file.RelativePath).ToList(),
                    ambiguous_files = ambiguous,
                    applied = false,
                }), maxAnswerChars);
            }

            selected = all;
        }

        if (dryRun)
        {
            return LimitLength(ToJson(new
            {
                dry_run = true,
                applied = false,
                total = selected.Count,
                occurrences = Brief(selected),
            }), maxAnswerChars);
        }

        var changed = new List<object>();
        foreach (FileMatches file in files.Where(file => selected.Any(occurrence => occurrence.Id.StartsWith(file.RelativePath + ":", StringComparison.Ordinal))))
        {
            List<Occurrence> ofFile = selected
                .Where(occurrence => occurrence.RelativePath == file.RelativePath)
                .OrderByDescending(occurrence => occurrence.Index)
                .ToList();
            if (ofFile.Count == 0)
            {
                continue;
            }

            string updated = file.Content;
            foreach (Occurrence occurrence in ofFile)
            {
                updated = string.Concat(
                    updated.AsSpan(0, occurrence.Index),
                    occurrence.Replacement,
                    updated.AsSpan(occurrence.Index + occurrence.Length));
            }

            await FileWriteGate.WriteAllTextAsync(file.AbsolutePath, updated, encoding, ct);
            await TryNotifyLspAsync(file.AbsolutePath, updated, ct);
            changed.Add(new { file = file.RelativePath, replacements = ofFile.Count });
        }

        return LimitLength(ToJson(new
        {
            dry_run = false,
            applied = true,
            changed_files = changed.Count,
            files = changed,
        }), maxAnswerChars);
    }

    /// <summary>
    /// Finds every occurrence of the needle in one file and gives it an id: file, 0-based line and
    /// character, and a short hash of the matched text. The hash makes an id stale as soon as the text
    /// at that place changes, so applying a selection never hits a different word.
    /// </summary>
    private static List<Occurrence> FindOccurrences(
        string relativePath, string absolutePath, string content, string needle, string repl, bool regexMode)
    {
        var result = new List<Occurrence>();
        List<int> lineStarts = LineStarts(content);

        if (regexMode)
        {
            string template = TextReplacementHelper.NormalizeLineEndings(
                TextReplacementHelper.NormalizeBackreferences(repl), content);
            var regex = TextReplacementHelper.CreateSearchRegex(needle);
            foreach (Match match in regex.Matches(content))
            {
                if (match.Length == 0)
                {
                    continue;
                }

                result.Add(CreateOccurrence(relativePath, absolutePath, content, lineStarts, match.Index, match.Length, match.Value, match.Result(template)));
            }

            return result;
        }

        string normalizedNeedle = TextReplacementHelper.NormalizeLineEndings(needle, content);
        string literalRepl = TextReplacementHelper.NormalizeLineEndings(repl, content);
        int start = 0;
        while (start <= content.Length - normalizedNeedle.Length)
        {
            int index = content.IndexOf(normalizedNeedle, start, StringComparison.Ordinal);
            if (index < 0)
            {
                break;
            }

            result.Add(CreateOccurrence(relativePath, absolutePath, content, lineStarts, index, normalizedNeedle.Length, normalizedNeedle, literalRepl));
            start = index + normalizedNeedle.Length;
        }

        return result;
    }

    private static Occurrence CreateOccurrence(
        string relativePath, string absolutePath, string content, List<int> lineStarts,
        int index, int length, string matched, string replacement)
    {
        int line = lineStarts.BinarySearch(index);
        if (line < 0)
        {
            line = ~line - 1;
        }

        int character = index - lineStarts[line];
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(matched)))[..8].ToLowerInvariant();
        string id = $"{relativePath}:{line}:{character}:{hash}";
        return new Occurrence(id, relativePath, absolutePath, index, length, line, character, matched, replacement);
    }

    private static List<int> LineStarts(string content)
    {
        var starts = new List<int> { 0 };
        for (int index = 0; index < content.Length; index++)
        {
            if (content[index] == '\n')
            {
                starts.Add(index + 1);
            }
        }

        return starts;
    }

    private static List<object> Brief(IEnumerable<Occurrence> occurrences) =>
        occurrences.Select(occurrence => (object)new
        {
            id = occurrence.Id,
            file = occurrence.RelativePath,
            line = occurrence.Line,
            character = occurrence.Character,
            match = occurrence.Matched,
            replacement = occurrence.Replacement,
        }).ToList();

    private static List<string> OccurrenceIds(IReadOnlyDictionary<string, object?> arguments)
    {
        if (!arguments.TryGetValue("occurrence_ids", out var value) || value is null)
        {
            return [];
        }

        if (value is IEnumerable<string> strings)
        {
            return strings.Where(id => !string.IsNullOrWhiteSpace(id)).ToList();
        }

        if (value is IEnumerable<object?> items)
        {
            return items.Select(item => item?.ToString() ?? "").Where(id => id.Length > 0).ToList();
        }

        throw new ArgumentException("occurrence_ids must be a list of strings.");
    }

    private IEnumerable<string> EnumerateFiles(
        string searchRoot, string projectRoot, GlobFilter? includeFilter, GlobFilter? excludeFilter)
    {
        List<string> files;
        if (File.Exists(searchRoot))
        {
            files = [searchRoot];
        }
        else
        {
            (_, List<string> scanned) = FileSystemHelpers.ScanDirectory(
                searchRoot, projectRoot, recursive: true, isIgnored: IsPathIgnored);
            files = scanned.Select(relative => Path.Combine(projectRoot, relative)).ToList();
        }

        if (includeFilter is not null)
        {
            files = files
                .Where(file => includeFilter.IsMatch(Path.GetRelativePath(projectRoot, file)))
                .ToList();
        }

        if (excludeFilter is not null)
        {
            files = files
                .Where(file => !excludeFilter.IsMatch(Path.GetRelativePath(projectRoot, file)))
                .ToList();
        }

        return files;
    }

    private sealed record Occurrence(
        string Id, string RelativePath, string AbsolutePath, int Index, int Length,
        int Line, int Character, string Matched, string Replacement);

    private sealed record FileMatches(string RelativePath, string AbsolutePath, string Content, List<Occurrence> Occurrences);
}
