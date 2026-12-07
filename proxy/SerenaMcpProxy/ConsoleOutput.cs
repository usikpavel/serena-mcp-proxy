using System.Text;

namespace SerenaMcpProxy;

/// <summary>
/// UTF-8 output for redirected streams. The console code page is left alone: it is shared by every
/// process in the window, and changing it breaks the shell output. When stdout/stderr are redirected
/// (a pipe or a file), they are replaced with UTF-8 writers so non-ASCII paths in the output do not
/// break the caller's capture. A real console receives Unicode from .NET as is.
/// </summary>
static class ConsoleOutput
{
    static bool _applied;

    public static void Utf8()
    {
        if (_applied) { return; }
        _applied = true;

        try
        {
            if (Console.IsOutputRedirected)
            {
                Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
            }

            if (Console.IsErrorRedirected)
            {
                Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });
            }
        }
        catch (IOException)
        {
            // No console (a service) - print with the default writers.
        }
        catch (System.Security.SecurityException)
        {
            // No rights - same.
        }
    }
}
