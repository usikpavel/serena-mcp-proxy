using System.Text;

namespace SerenaMcpProxy;

/// <summary>
/// A line range of one <c>projects:</c> entry in <c>serena_config.yml</c> plus the path itself.
/// A folded YAML entry spans several lines, so the entry keeps its first line, line count and root.
/// </summary>
readonly record struct ProjectEntry(int FirstLine, int LineCount, string Root);

/// <summary>
/// Reading and editing <c>~/.serena/serena_config.yml</c> - the file owned by Serena. Serena writes it
/// through <c>yaml.dump</c>, which folds long values onto several lines (width around 80): a folded value
/// joins lines with a space, so continuations are glued back with a space instead of reading the first
/// entry line as the whole path. Only the <c>projects:</c> list is edited line by line: rebuilding the
/// whole YAML would lose the other settings.
/// </summary>
static class SerenaConfig
{
    /// <summary>The default Serena file; `prune --config` substitutes its own path.</summary>
    public static string DefaultPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".serena", "serena_config.yml");

    /// <summary>The file as text; the BOM flag is remembered to put it back on write.</summary>
    public static (string Text, bool HasBom) Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;

        return (Encoding.UTF8.GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0)), hasBom);
    }

    public static void Write(string path, string text, bool hasBom) =>
        File.WriteAllText(path, text, new UTF8Encoding(hasBom));

    /// <summary>Entries of the `projects:` list in order; the list ends at the first other key.</summary>
    public static List<ProjectEntry> Entries(string text)
    {
        var lines = text.Split('\n');
        var entries = new List<ProjectEntry>();

        var start = Array.FindIndex(lines, line => line.TrimEnd('\r') == "projects:");
        if (start < 0) { return entries; }

        for (var index = start + 1; index < lines.Count(); index++)
        {
            var value = lines[index].TrimEnd('\r');
            if (!value.StartsWith("- ", StringComparison.Ordinal))
            {
                // An indented line without its own `- ` is a continuation of the previous folded path
                if (value.StartsWith(' ') && value.Trim().Length > 0 && entries.Count > 0)
                {
                    var last = entries[^1];
                    entries[^1] = last with { LineCount = last.LineCount + 1, Root = last.Root + " " + value.Trim() };
                    continue;
                }

                break;
            }

            entries.Add(new ProjectEntry(index, 1, value[2..].Trim().Trim('"')));
        }

        return entries;
    }

    /// <summary>The text without the given entries and their continuation lines.</summary>
    public static string Without(string text, IReadOnlyList<ProjectEntry> entries)
    {
        var lines = text.Split('\n').ToList();

        foreach (var entry in entries.OrderByDescending(item => item.FirstLine))
        {
            lines.RemoveRange(entry.FirstLine, entry.LineCount);
        }

        return string.Join('\n', lines);
    }

    /// <summary>
    /// Guard before writing a file owned by Serena: exactly the entries that were not removed must remain.
    /// It catches a parsing error (for example, a folded path taken for a whole entry) that would leave an
    /// orphan continuation line in the file.
    /// </summary>
    public static void AssertEntries(string text, IEnumerable<string> expectedRoots)
    {
        if (!Entries(text).Select(entry => entry.Root).SequenceEqual(expectedRoots))
        {
            throw new SerenaException("the `projects:` list did not match after the edit - the file was left untouched");
        }
    }
}
