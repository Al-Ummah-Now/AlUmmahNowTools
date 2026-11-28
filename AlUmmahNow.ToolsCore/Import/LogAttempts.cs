namespace AlUmmahNow.ToolsCore.Import;

/// <summary>Finds the current attempt and counts earlier attempts in the retained queue log.</summary>
public static class LogAttempts
{
    public static (int Start, int Earlier) Current(IReadOnlyList<LogLine> lines)
    {
        var start = 0;
        var earlier = 0;
        // "Added" belongs to the first start. A retry or resume begins the attempt before the worker picks it up.
        var awaitingStart = lines.Count > 0 && lines[0].Code == "added";
        for (var i = 0; i < lines.Count; i++)
        {
            switch (lines[i].Code)
            {
                case "retry" when i > 0 && lines[i - 1].Code == "resumed":
                    // Resuming a failed step also logs its retry.
                    break;
                case "retry" or "resumed":
                    Begin(i);
                    awaitingStart = true;
                    break;
                case "started" or "attempt":
                    if (!awaitingStart) Begin(i);
                    awaitingStart = false;
                    break;
            }
        }
        return (start, earlier);

        void Begin(int index)
        {
            if (index > start) earlier++;
            start = index;
        }
    }
}
