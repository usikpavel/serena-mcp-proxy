// Copyright © 2026 Usik Pavel
// Symbol navigation ported from oraios/serena: find_implementations (LSP), find_declaration (symbol model),
// get_diagnostics_for_symbol (file diagnostics filtered to the symbol's range).

using Serena.Core.Editor;
using Serena.Lsp;
using Serena.Lsp.Client;
using Serena.Lsp.Protocol.Types;

namespace Serena.Core.Tools;

/// <summary>
/// Asks the language server for the implementations of the symbol at the given name path
/// (LSP <c>textDocument/implementation</c>): interfaces, abstract members, partial methods.
/// </summary>
[OptionalTool]
public sealed class FindImplementationsTool : ToolBase
{
    public FindImplementationsTool(IToolContext context) : base(context) { }

    public override string Name => "find_implementations";

    public override string Description =>
        "Finds the implementations of the symbol at name_path (LSP textDocument/implementation). " +
        "Use it for an interface member or an abstract/virtual member to see what really runs.";

    protected override IReadOnlyList<ToolParameter> ExtractParameters() =>
    [
        new("name_path", "Name path of the symbol, e.g. 'IMyService/Execute'.", typeof(string), Required: true),
        new("relative_path", "The relative path to the file containing the symbol.", typeof(string), Required: true),
        new("max_answer_chars", "Max characters for the result. -1 for default.", typeof(int), Required: false, DefaultValue: -1),
    ];

    protected override async Task<string> ApplyAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        string namePath = GetRequired<string>(arguments, "name_path");
        string relativePath = GetRequired<string>(arguments, "relative_path");
        int maxAnswerChars = GetOptional(arguments, "max_answer_chars", -1);

        var retriever = await RequireReadOnlyRetrieverAsync(relativePath, ct);
        (LanguageServerSymbol? symbol, string? error) = await SymbolLookup.SingleAsync(retriever, namePath, relativePath, ct);
        if (error is not null)
        {
            return error;
        }

        LanguageServerSymbolLocation? location = symbol!.BodyLocation;
        if (location is null)
        {
            return $"Symbol '{namePath}' has no location in {relativePath}";
        }

        string absolutePath = ResolvePath(relativePath);
        LspClient client = await Context.Agent.GetLanguageServerForFileAsync(absolutePath, ct)
            ?? throw new InvalidOperationException($"No language server available for '{relativePath}'.");

        IReadOnlyList<Location> implementations = await client.RequestImplementationAsync(
            absolutePath, location.StartLine, location.StartColumn, ct);
        if (implementations.Count == 0)
        {
            return $"No implementations found for '{namePath}' in {relativePath}";
        }

        string projectRoot = RequireProjectRoot();
        var items = implementations
            .Select(implementation => new Dictionary<string, object?>
            {
                ["relative_path"] = PathOf(implementation.Uri, projectRoot),
                ["line"] = implementation.Range.Start.Line,
                ["character"] = implementation.Range.Start.Character,
            })
            .ToList();

        return LimitLength(ToJson(new { total = items.Count, implementations = items }), maxAnswerChars);
    }

    internal static string PathOf(string uri, string projectRoot)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed))
        {
            return uri;
        }

        return Path.GetRelativePath(projectRoot, parsed.LocalPath).Replace('\\', '/');
    }
}

/// <summary>
/// Returns where the symbol is declared: the file and range the language model reports for the name path.
/// Unlike oraios/serena's regex variant this goes through the symbol model, so the answer is a real
/// declaration of the language server, not a text match.
/// </summary>
[OptionalTool]
public sealed class FindDeclarationTool : ToolBase
{
    public FindDeclarationTool(IToolContext context) : base(context) { }

    public override string Name => "find_declaration";

    public override string Description =>
        "Finds where the symbol at name_path is declared (file, 0-based line and character, optional body). " +
        "Uses the language-server symbol model.";

    protected override IReadOnlyList<ToolParameter> ExtractParameters() =>
    [
        new("name_path", "Name path of the symbol, e.g. 'MyClass/MyMethod'.", typeof(string), Required: true),
        new("relative_path", "The relative path to the file to search in.", typeof(string), Required: true),
        new("include_body", "Whether to include the symbol's source code.", typeof(bool), Required: false, DefaultValue: false),
        new("max_answer_chars", "Max characters for the result. -1 for default.", typeof(int), Required: false, DefaultValue: -1),
    ];

    protected override async Task<string> ApplyAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        string namePath = GetRequired<string>(arguments, "name_path");
        string relativePath = GetRequired<string>(arguments, "relative_path");
        bool includeBody = GetOptional(arguments, "include_body", false);
        int maxAnswerChars = GetOptional(arguments, "max_answer_chars", -1);

        var retriever = await RequireReadOnlyRetrieverAsync(relativePath, ct);
        (LanguageServerSymbol? symbol, string? error) = await SymbolLookup.SingleAsync(retriever, namePath, relativePath, ct);
        if (error is not null)
        {
            return error;
        }

        LanguageServerSymbolLocation? location = symbol!.BodyLocation;
        if (location is null)
        {
            return $"Symbol '{namePath}' has no location in {relativePath}";
        }

        string? body = includeBody ? ReadRange(location) : null;
        return LimitLength(ToJson(new
        {
            relative_path = location.RelativePath,
            line = location.StartLine,
            character = location.StartColumn,
            end_line = location.EndLine,
            name_path = symbol.NamePath,
            kind = symbol.Kind.ToString(),
            body,
        }), maxAnswerChars);
    }

    private string? ReadRange(LanguageServerSymbolLocation location)
    {
        try
        {
            string absolutePath = ResolvePath(location.RelativePath);
            return string.Join("\n", File.ReadLines(absolutePath)
                .Skip(location.StartLine)
                .Take(location.EndLine - location.StartLine + 1));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>
/// Reports the diagnostics the language server holds inside one symbol's range, optionally also at the
/// places that refer to the symbol.
/// </summary>
[OptionalTool]
public sealed class GetDiagnosticsForSymbolTool : ToolBase
{
    private const int DefaultTimeoutSeconds = 30;
    private const int MaxReferenceFiles = 10;

    public GetDiagnosticsForSymbolTool(IToolContext context) : base(context) { }

    public override string Name => "get_diagnostics_for_symbol";

    public override string Description =>
        "Gets diagnostics (errors, warnings) inside one symbol: resolves name_path, awaits the language " +
        "server's report for the file and keeps only what falls into the symbol's range. " +
        "check_symbol_references also reports diagnostics at the places that refer to the symbol.";

    protected override IReadOnlyList<ToolParameter> ExtractParameters() =>
    [
        new("name_path", "Name path of the symbol, e.g. 'MyClass/MyMethod'.", typeof(string), Required: true),
        new("relative_path", "The relative path to the file containing the symbol.", typeof(string), Required: true),
        new("min_severity", "Lowest LSP severity to include: 1=Error, 2=Warning, 3=Information, 4=Hint. Defaults to 4.", typeof(int), Required: false, DefaultValue: (int)DiagnosticSeverity.Hint),
        new("check_symbol_references", "Also report diagnostics at the lines that refer to the symbol (first 10 files).", typeof(bool), Required: false, DefaultValue: false),
        new("max_answer_chars", "Max characters for the result. -1 for default.", typeof(int), Required: false, DefaultValue: -1),
    ];

    protected override async Task<string> ApplyAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        string namePath = GetRequired<string>(arguments, "name_path");
        string relativePath = GetRequired<string>(arguments, "relative_path");
        int minSeverity = GetOptional(arguments, "min_severity", (int)DiagnosticSeverity.Hint);
        bool checkReferences = GetOptional(arguments, "check_symbol_references", false);
        int maxAnswerChars = GetOptional(arguments, "max_answer_chars", -1);

        if (minSeverity is < 1 or > 4)
        {
            return "min_severity must be 1..4 (1=Error, 2=Warning, 3=Information, 4=Hint)";
        }

        var retriever = await RequireReadOnlyRetrieverAsync(relativePath, ct);
        (LanguageServerSymbol? symbol, string? error) = await SymbolLookup.SingleAsync(retriever, namePath, relativePath, ct);
        if (error is not null)
        {
            return error;
        }

        LanguageServerSymbolLocation? location = symbol!.BodyLocation;
        if (location is null)
        {
            return $"Symbol '{namePath}' has no location in {relativePath}";
        }

        string absolutePath = ResolvePath(location.RelativePath);
        IReadOnlyList<FileDiagnostic>? diagnostics = await DiagnosticsOfAsync(absolutePath, ct);
        if (diagnostics is null)
        {
            return ToJson(new
            {
                relative_path = location.RelativePath,
                name_path = symbol.NamePath,
                status = "unknown",
                message = $"The language server reported nothing for this file within {DefaultTimeoutSeconds}s " +
                          "— this is NOT the same as 'no problems'.",
            });
        }

        var inSymbol = Describe(diagnostics, minSeverity)
            .Where(item => item.Line >= location.StartLine && item.Line <= location.EndLine)
            .Select(item => item.Payload)
            .ToList();

        var atReferences = new List<object>();
        if (checkReferences)
        {
            IReadOnlyList<ReferenceResult> references = await retriever.FindReferencesAsync(symbol, 0, 0, ct);
            foreach (var group in references.GroupBy(reference => reference.RelativePath).Take(MaxReferenceFiles))
            {
                string referencePath = ResolvePath(group.Key);
                IReadOnlyList<FileDiagnostic>? referenceDiagnostics = await DiagnosticsOfAsync(referencePath, ct);
                if (referenceDiagnostics is null)
                {
                    continue;
                }

                HashSet<int> lines = group.Select(reference => reference.Line).ToHashSet();
                foreach (var item in Describe(referenceDiagnostics, minSeverity).Where(item => lines.Contains(item.Line)))
                {
                    atReferences.Add(new Dictionary<string, object?>
                    {
                        ["relative_path"] = group.Key,
                        ["line"] = item.Line,
                        ["severity"] = item.Severity,
                        ["message"] = item.Message,
                    });
                }
            }
        }

        return LimitLength(ToJson(new
        {
            relative_path = location.RelativePath,
            line = location.StartLine,
            end_line = location.EndLine,
            name_path = symbol.NamePath,
            total = inSymbol.Count,
            diagnostics = inSymbol,
            reference_diagnostics = atReferences,
        }), maxAnswerChars);
    }

    private async Task<IReadOnlyList<FileDiagnostic>?> DiagnosticsOfAsync(string absolutePath, CancellationToken ct)
    {
        LspClient client = await Context.Agent.GetLanguageServerForFileAsync(absolutePath, ct)
            ?? throw new InvalidOperationException($"No language server available for '{absolutePath}'.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(DefaultTimeoutSeconds));
        try
        {
            return await client.RequestDocumentDiagnosticsAsync(absolutePath, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static IEnumerable<(int Line, string Severity, string Message, Dictionary<string, object?> Payload)> Describe(
        IReadOnlyList<FileDiagnostic> diagnostics, int minSeverity) =>
        diagnostics
            .Where(diagnostic => (int)diagnostic.Severity <= minSeverity)
            .OrderBy(diagnostic => diagnostic.Line)
            .ThenBy(diagnostic => diagnostic.Character)
            .Select(diagnostic =>
            {
                string severity = diagnostic.Severity.ToString();
                int line = diagnostic.Line;
                return (line, severity, diagnostic.Message, new Dictionary<string, object?>
                {
                    ["line"] = line,
                    ["character"] = diagnostic.Character,
                    ["severity"] = severity,
                    ["message"] = diagnostic.Message,
                    ["code"] = diagnostic.Code,
                });
            });
}

/// <summary>Resolves a name path to exactly one symbol, or explains why it could not.</summary>
file static class SymbolLookup
{
    public static async Task<(LanguageServerSymbol? Symbol, string? Error)> SingleAsync(
        ISymbolRetriever retriever, string namePath, string relativePath, CancellationToken ct)
    {
        IReadOnlyList<LanguageServerSymbol> symbols = await retriever.FindSymbolsByNamePathAsync(
            namePath, relativePath, ct: ct);
        if (symbols.Count == 0)
        {
            return (null, $"Symbol '{namePath}' not found in {relativePath}");
        }

        if (symbols.Count > 1)
        {
            return (null, $"Multiple symbols match '{namePath}' in {relativePath}: " +
                string.Join(", ", symbols.Select(symbol => symbol.NamePath)) +
                ". Please provide a more specific name_path.");
        }

        return (symbols[0], null);
    }
}
