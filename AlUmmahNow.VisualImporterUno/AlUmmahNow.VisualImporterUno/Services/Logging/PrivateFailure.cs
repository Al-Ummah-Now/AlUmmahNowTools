using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace AlUmmahNow.VisualImporterUno.Services.Logging;

/// <summary>
/// A failure for the log without its messages: those of the scanner and the network can name files, folders,
/// addresses and people. The types, codes and the methods it came through say what went wrong.
/// </summary>
internal static class PrivateFailure
{
    public static string Describe(Exception error)
    {
        var lines = new List<string>();
        // An inner one is often the cause ("connection refused" under a request that failed)
        for (var e = error; e is not null && lines.Count < 10; e = e.InnerException)
        {
            lines.Add($"{e.GetType().FullName} (0x{e.HResult:X8})");
            // No file info: a build's own source paths can hold a user name
            var stack = new StackTrace(e, fNeedFileInfo: false).ToString().TrimEnd();
            if (stack.Length > 0) lines.Add(stack);
        }
        return string.Join(Environment.NewLine, lines);
    }
}
