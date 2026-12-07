namespace SerenaMcpProxy;

/// <summary>
/// An error shown to the agent in the tool response (not only written to the log).
/// Not sealed on purpose: <c>SessionLostException</c> derives from it, so the proxy can tell a dead
/// MCP session (a restarted instance) from other Serena errors and reconnect.
/// </summary>
class SerenaException : Exception
{
    public SerenaException(string message) : base(message) { }
}
