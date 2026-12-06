// Copyright © 2026 Usik Pavel

namespace Serena.Lsp.Client;

/// <summary>
/// Roslyn knows the class of a Razor component: the Razor source generator produces it, and
/// <c>workspace/symbol</c> reports it with the location mapped back to the <c>.razor</c> file.
/// The per-document outline of a <c>.razor</c> file, however, holds only the members of its
/// <c>@code</c> block, so the component class itself never reaches the outline and
/// <c>find_symbol</c> cannot see it. This adds the class to the outline of <c>.razor</c> files.
/// </summary>
public static class RazorComponentSymbols
{
    /// <summary>
    /// Returns the outline of <paramref name="absolutePath"/>. For <c>.razor</c> files the
    /// component class reported by <c>workspace/symbol</c> is merged into the outline.
    /// </summary>
    public static async Task<IReadOnlyList<UnifiedSymbolInformation>> RequestAsync(
        LspClient client, string absolutePath, CancellationToken ct = default)
    {
        var symbols = await FrameworkConditionalSymbols.RequestAsync(client, absolutePath, ct)
            .ConfigureAwait(false);

        if (!absolutePath.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
        {
            return symbols;
        }

        var component = await FindComponentClassAsync(client, absolutePath, ct).ConfigureAwait(false);
        return component.Count == 0
            ? symbols
            : FrameworkConditionalSymbols.Merge(symbols, component);
    }

    private static async Task<List<UnifiedSymbolInformation>> FindComponentClassAsync(
        LspClient client, string absolutePath, CancellationToken ct)
    {
        // Razor names the generated class after the file, so the file name is the query.
        string className = Path.GetFileNameWithoutExtension(absolutePath);
        if (className.Length == 0)
        {
            return [];
        }

        // Roslyn may format the location URI differently from PathToUri, so compare file paths.
        string expectedPath = Path.GetFullPath(absolutePath);
        var found = await client.RequestWorkspaceSymbolAsync(className, ct).ConfigureAwait(false);

        var result = new List<UnifiedSymbolInformation>();
        foreach (var symbol in found)
        {
            string symbolPath = Path.GetFullPath(LspClient.UriToPath(symbol.Location.Uri));
            if (!string.Equals(symbolPath, expectedPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Add(new UnifiedSymbolInformation
            {
                Name = symbol.Name,
                Kind = symbol.Kind,
                Location = symbol.Location,
                BodyRange = symbol.Location.Range,
                SelectionRange = symbol.Location.Range,
                ContainerName = symbol.ContainerName,
            });
        }

        return result;
    }
}
