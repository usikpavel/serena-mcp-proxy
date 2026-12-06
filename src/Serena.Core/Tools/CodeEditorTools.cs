// Code Editor & Symbol Retriever - Phase 6E
// Tools for symbol editing: replace_symbol_body, insert_before/after_symbol, replace_content, rename_symbol

using Microsoft.Extensions.Logging;
using Serena.Lsp;
using System.Text.Json;

namespace Serena.Core.Tools;

[SymbolicEdit]
public sealed class ReplaceSymbolBodyTool : ToolBase
{
    public ReplaceSymbolBodyTool(IToolContext context) : base(context) { }

    public override string Description =>
        "Replaces the body of the symbol with the given name_path.";

    protected override IReadOnlyList<ToolParameter> ExtractParameters() =>
    [
        new("name_path", "Name path of the symbol to replace.", typeof(string), Required: true),
        new("relative_path", "The relative path to the file containing the symbol.", typeof(string), Required: true),
        new("body", "The new symbol body including the signature line.", typeof(string), Required: true),
    ];

    protected override async Task<string> ApplyAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        string namePath = GetRequired<string>(arguments, "name_path");
        string relativePath = GetRequired<string>(arguments, "relative_path");
        string body = GetRequired<string>(arguments, "body");

        var editor = await RequireCodeEditorCacheFirstAsync(relativePath, ct);
        return await editor.ReplaceSymbolBodyAsync(namePath, relativePath, body, ct);
    }
}

[SymbolicEdit]
public sealed class InsertBeforeSymbolTool : ToolBase
{
    public InsertBeforeSymbolTool(IToolContext context) : base(context) { }

    public override string Description =>
        "Inserts the given content before the beginning of the definition of the given symbol.";

    protected override IReadOnlyList<ToolParameter> ExtractParameters() =>
    [
        new("name_path", "Name path of the symbol before which to insert content.", typeof(string), Required: true),
        new("relative_path", "The relative path to the file containing the symbol.", typeof(string), Required: true),
        new("body", "The content to be inserted.", typeof(string), Required: true),
    ];

    protected override async Task<string> ApplyAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        string namePath = GetRequired<string>(arguments, "name_path");
        string relativePath = GetRequired<string>(arguments, "relative_path");
        string body = GetRequired<string>(arguments, "body");

        var editor = await RequireCodeEditorCacheFirstAsync(relativePath, ct);
        return await editor.InsertBeforeSymbolAsync(namePath, relativePath, body, ct);
    }
}

[SymbolicEdit]
public sealed class InsertAfterSymbolTool : ToolBase
{
    public InsertAfterSymbolTool(IToolContext context) : base(context) { }

    public override string Description =>
        "Use this to insert code after a class/method/function definition.";

    protected override IReadOnlyList<ToolParameter> ExtractParameters() =>
    [
        new("name_path", "Name path of the symbol after which to insert content.", typeof(string), Required: true),
        new("relative_path", "The relative path to the file containing the symbol.", typeof(string), Required: true),
        new("body", "The content to be inserted.", typeof(string), Required: true),
    ];

    protected override async Task<string> ApplyAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        string namePath = GetRequired<string>(arguments, "name_path");
        string relativePath = GetRequired<string>(arguments, "relative_path");
        string body = GetRequired<string>(arguments, "body");

        var editor = await RequireCodeEditorCacheFirstAsync(relativePath, ct);
        return await editor.InsertAfterSymbolAsync(namePath, relativePath, body, ct);
    }
}

[CanEdit]
public sealed class ReplaceContentTool : ToolBase
{
    public ReplaceContentTool(IToolContext context) : base(context) { }

    public override string Description =>
        "Replaces one or more occurrences of a given pattern in a file with new content. " +
        "For several edits, or edits across files, use apply_edits instead: one call, one turn.";

    protected override IReadOnlyList<ToolParameter> ExtractParameters() =>
    [
        new("relative_path", "The relative path to the file.", typeof(string), Required: true),
        new("needle", "The string or regex pattern to search for.", typeof(string), Required: true),
        new("repl", "The replacement string.", typeof(string), Required: true),
        new("mode", "Either 'literal' or 'regex'.", typeof(string), Required: false, DefaultValue: "literal"),
        new("allow_multiple_occurrences", "Whether to allow replacing multiple occurrences.", typeof(bool), Required: false, DefaultValue: false),
        new("context_lines", "Lines of context to echo around the first replacement, numbered from one. 0 (default) echoes nothing.", typeof(int), Required: false, DefaultValue: 0),
        new("report_diagnostics", "Append the language server's diagnostics for the file when the server is running and Ready or Partial. Never starts a server.", typeof(bool), Required: false, DefaultValue: false),
        new("min_severity", "Lowest diagnostic severity to list when report_diagnostics is true: 'error' (default), 'warning', 'information' or 'hint'.", typeof(string), Required: false, DefaultValue: "error"),
    ];

    protected override async Task<string> ApplyAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        string relativePath = GetRequired<string>(arguments, "relative_path");
        string needle = GetRequired<string>(arguments, "needle");
        string repl = GetRequired<string>(arguments, "repl");
        var mode = ContentReplacement.ParseMode(GetOptional(arguments, "mode", "literal"));
        bool allowMultiple = GetOptional(arguments, "allow_multiple_occurrences", false);
        int contextLines = GetOptional(arguments, "context_lines", 0);
        bool reportDiagnostics = GetOptional(arguments, "report_diagnostics", false);
        var minSeverity = DiagnosticsReport.ParseMinSeverity(GetOptional(arguments, "min_severity", "error"));

        string absolutePath = ResolvePath(relativePath);
        var encoding = GetProjectEncoding();
        await using var lease = await Serena.Core.Editor.FileWriteGate.LockAsync(absolutePath, ct);
        string content = await File.ReadAllTextAsync(absolutePath, encoding, ct);

        var result = ContentReplacement.Apply(content, needle, repl, mode, allowMultiple, relativePath);

        await lease.WriteAllTextAsync(result.NewContent, encoding, ct);
        await TryNotifyLspAsync(absolutePath, result.NewContent, ct);

        var answer = new System.Text.StringBuilder();
        answer.Append($"Replaced {result.Count} occurrence(s) in {relativePath}");
        if (contextLines > 0)
        {
            answer.Append('\n').Append(ContentReplacement.FormatContext(result.NewContent, result.FirstIndex, result.FirstLength, contextLines));
        }
        if (reportDiagnostics)
        {
            string? diagnostics = await DiagnosticsReport.TryBuildAfterEditAsync(Context, absolutePath, relativePath, minSeverity, ct);
            if (diagnostics is not null)
            {
                answer.Append('\n').Append(diagnostics);
            }
        }
        return answer.ToString();
    }

}

[SymbolicEdit]
public sealed class RenameSymbolTool : ToolBase
{
    public RenameSymbolTool(IToolContext context) : base(context) { }

    public override string Description =>
        "Renames the symbol with the given name_path to new_name throughout the entire codebase. " +
        "PERFORMANCE: ALWAYS requires Roslyn (full symbol graph). Returns a warming status until " +
        "get_language_server_status reports Ready. Call warm_language_server after set_active_solution " +
        "and wait for Ready before invoking this tool. When the workspace is Partial (a project failed " +
        "to load), the rename still runs and the answer is marked completeness: not_guaranteed.";

    protected override IReadOnlyList<ToolParameter> ExtractParameters() =>
    [
        new("name_path", "Name path of the symbol to rename.", typeof(string), Required: true),
        new("relative_path", "The relative path to the file containing the symbol.", typeof(string), Required: true),
        new("new_name", "The new name for the symbol.", typeof(string), Required: true),
    ];

    protected override async Task<string> ApplyAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        string namePath = GetRequired<string>(arguments, "name_path");
        string relativePath = GetRequired<string>(arguments, "relative_path");
        string newName = GetRequired<string>(arguments, "new_name");

        // A partially loaded workspace is not a reason to refuse the rename: Roslyn still returns a
        // complete workspace edit for the projects it did load. Run it and mark the answer as
        // incomplete rather than blocking it (decision for task 180.15).
        var state = Context.Agent.GetLanguageServerReadyState(Language.CSharp);

        var editor = await RequireCodeEditorAsync(relativePath, ct);
        string result = await editor.RenameSymbolAsync(namePath, relativePath, newName, ct);

        return state.State == WorkspaceReadyState.Partial
            ? PartialWorkspaceResult.Format(result, state.Warnings,
                "The rename was applied, but the workspace is only partially loaded: references inside " +
                "projects that failed to load may have been missed. Verify them manually.")
            : result;
    }
}

[SymbolicEdit]
public sealed class SafeDeleteSymbolTool : ToolBase
{
    public SafeDeleteSymbolTool(IToolContext context) : base(context) { }

    public override string Description =>
        "Deletes the symbol only when the loaded Roslyn workspace proves there are no references; " +
        "otherwise returns references. When the workspace is Partial (a project failed to load), the " +
        "reference check still runs but the answer is marked completeness: not_guaranteed, because the " +
        "symbol may still be referenced in a project that failed to load.";

    protected override IReadOnlyList<ToolParameter> ExtractParameters() =>
    [
        new("name_path_pattern", "Name path of the symbol to delete.", typeof(string), Required: true),
        new("relative_path", "The relative path to the file containing the symbol.", typeof(string), Required: true),
    ];

    protected override async Task<string> ApplyAsync(IReadOnlyDictionary<string, object?> arguments, CancellationToken ct)
    {
        string namePathPattern = GetRequired<string>(arguments, "name_path_pattern");
        string relativePath = GetRequired<string>(arguments, "relative_path");

        // "No references" is proven only within the projects Roslyn actually loaded. Rather than
        // blocking the delete on a Partial workspace, run it and mark the answer as incomplete:
        // the symbol may still be referenced in a project that failed to load (task 180.15).
        var state = Context.Agent.GetLanguageServerReadyState(Language.CSharp);

        var editor = await RequireCodeEditorAsync(relativePath, ct);
        string result = await editor.SafeDeleteSymbolAsync(namePathPattern, relativePath, ct);

        return state.State == WorkspaceReadyState.Partial
            ? PartialWorkspaceResult.Format(result, state.Warnings,
                "The workspace is only partially loaded: 'no references' was proven only within the " +
                "projects Roslyn loaded, so the symbol may still be referenced in a project that failed to load.")
            : result;
    }
}

/// <summary>
/// Builds the response for an edit tool that was allowed to run on a partially loaded
/// workspace. The edit may have succeeded, but the answer must not read as complete:
/// Roslyn failed to load some projects, so a renamed reference or a "no references"
/// verdict may be missing files. Mirrors the Partial shape used by
/// <see cref="FindReferencingSymbolsTool"/> so agents get one consistent signal.
/// </summary>
internal static class PartialWorkspaceResult
{
    public static string Format(string result, IReadOnlyList<string>? warnings, string incompletenessNote) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["workspace_state"] = "Partial",
            ["completeness"] = "not_guaranteed",
            ["note"] = incompletenessNote,
            ["workspace_warning_count"] = warnings?.Count ?? 0,
            ["workspace_warning_samples"] = FindReferencingSymbolsTool.SummarizeWorkspaceWarnings(warnings),
            ["status_hint"] = "Call get_language_server_status for the complete bounded warning list.",
            ["result"] = result,
        });
}
