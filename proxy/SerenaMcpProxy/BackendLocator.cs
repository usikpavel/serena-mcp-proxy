namespace SerenaMcpProxy;

/// <summary>
/// Where the Serena backend lives. In the tool package it is the portable managed DLL:
/// <c>tools/net11.0/any/backend/serena.dll</c>, started with <c>dotnet</c>; this works on Windows and Linux.
/// For a development build, --backend-exe points at an executable or at a DLL.
/// </summary>
static class BackendLocator
{
    static string? _explicit;

    /// <summary>Backend path from --backend-exe; an empty value restores the packaged default.</summary>
    public static void Use(string? path) =>
        _explicit = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);

    /// <summary>The backend path for logs and messages; unlike <see cref="Launch"/> it does not check the file.</summary>
    public static string Description => _explicit ?? PackagedDll;

    static string PackagedDll => Path.Combine(AppContext.BaseDirectory, "backend", "serena.dll");

    /// <summary>The launch target: file name, prefix arguments and the path for logs.</summary>
    public static (string FileName, string PrefixArguments, string Description) Launch
    {
        get
        {
            var target = Description;
            if (!File.Exists(target))
            {
                throw new SerenaException(_explicit is null
                    ? $"backend not found: {target} - the tool package ships it; for a development build pass --backend-exe"
                    : $"backend not found: {target} (--backend-exe)");
            }

            return target.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? ("dotnet", $"\"{target}\"", target)
                : (target, string.Empty, target);
        }
    }
}
