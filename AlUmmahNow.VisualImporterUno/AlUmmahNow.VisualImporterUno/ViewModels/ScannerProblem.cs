using AlUmmahNow.VisualImporterUno.Shell;

namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>
/// What staff see of a folder scanner error. The scanner's technical text (an exception message such as
/// "The 'InvokeCoreAsync' method cannot be called if the connection is not active") goes to Tools' log, never on screen.
/// </summary>
internal static class ScannerProblem
{
    // SignalR's messages when a call is made while the hub is not connected, or the connection closes under it
    private static readonly string[] LostConnection =
    [
        "connection is not active",
        "Not connected to FileScan service",
        "underlying connection being closed",
        "connection was stopped",
        "Connection was stopped",
    ];

    /// <summary>
    /// The error only says the connection to the scanner dropped. The scanner card already shows the connection and Tools
    /// reconnects by itself, so this is no problem to list.
    /// </summary>
    public static bool IsLostConnection(string? technical) =>
        technical is not null && LostConnection.Any(m => technical.Contains(m, StringComparison.OrdinalIgnoreCase));

    /// <summary>A plain, localized reason for the problem list, or null when there is no detail.</summary>
    public static string? Reason(string? technical)
    {
        if (string.IsNullOrWhiteSpace(technical)) return null;
        return Loc.Get(technical.Contains("timed out", StringComparison.OrdinalIgnoreCase) || technical.Contains("timeout", StringComparison.OrdinalIgnoreCase)
            ? "Problem_ReasonTimeout"
            : "Problem_ReasonScanner");
    }
}
