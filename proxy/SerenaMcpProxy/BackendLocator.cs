namespace SerenaMcpProxy;

/// <summary>
/// Where the Serena backend executable lives. In the tool package it is embedded next to the proxy:
/// <c>tools/net10.0/any/backend/serena.exe</c>, so <c>AppContext.BaseDirectory/backend/serena.exe</c> is the
/// default. For a development build, --backend-exe points at a local Serena build instead.
/// </summary>
static class BackendLocator
{
    static string? _explicit;

    /// <summary>Backend path from --backend-exe; an empty value restores the packaged default.</summary>
    public static void Use(string? path) =>
        _explicit = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);

    /// <summary>The backend path for logs and messages; unlike <see cref="Exe"/> it does not check the file.</summary>
    public static string Description =>
        _explicit ?? Path.Combine(AppContext.BaseDirectory, "backend", "serena.exe");

    /// <summary>The backend executable; a missing file is a hard error before an instance is started.</summary>
    public static string Exe
    {
        get
        {
            var exe = Description;
            if (File.Exists(exe)) { return exe; }

            throw new SerenaException(_explicit is null
                ? $"backend not found: {exe} - the tool package ships it; for a development build pass --backend-exe"
                : $"backend not found: {exe} (--backend-exe)");
        }
    }
}
