namespace AlUmmahNow.VisualImporterUno.ViewModels;

/// <summary>The files of the queue that belong together in its filter.</summary>
public enum QueueGroup
{
    All,
    /// <summary>The video, its captions or something else of the file stopped: it goes on only once somebody does something</summary>
    NeedsYou,
    InProgress,
    Finished,
}

public static class QueueGroups
{
    /// <summary>What an arrow key chooses from here, round the ends; null for any other key. Left and Right follow the page's direction.</summary>
    public static QueueGroup? Arrow(this QueueGroup from, Windows.System.VirtualKey key, bool rightToLeft)
    {
        var step = key switch
        {
            Windows.System.VirtualKey.Down => 1,
            Windows.System.VirtualKey.Up => -1,
            Windows.System.VirtualKey.Right => rightToLeft ? -1 : 1,
            Windows.System.VirtualKey.Left => rightToLeft ? 1 : -1,
            _ => 0,
        };
        if (step == 0) return null;
        var count = Enum.GetValues<QueueGroup>().Length;
        return (QueueGroup)(((int)from + step + count) % count);
    }
}
