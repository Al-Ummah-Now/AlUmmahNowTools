namespace AlUmmahNow.ToolsCore.Import.Folders;

/// <summary>An amount of data. A type of its own, so that it is never taken for a number of files.</summary>
public readonly record struct DataSize(long Bytes);

/// <summary>How far a check is. What its numbers count is told by the type.</summary>
public abstract record FolderProgress
{
    private FolderProgress() { }

    /// <summary>From 0 to 1; null while the end is not known.</summary>
    public abstract double? Part { get; }

    /// <summary>So many were found until now.</summary>
    public sealed record Found(int Files) : FolderProgress
    {
        public override double? Part => null;
    }

    /// <summary>So many videos are done.</summary>
    public sealed record Counted(int Done, int Total) : FolderProgress
    {
        public override double? Part => Total > 0 ? Math.Clamp((double)Done / Total, 0, 1) : null;
    }

    /// <summary>Files are read whole.</summary>
    /// <param name="Video">The one that is read now, from 1</param>
    /// <param name="Done">Of all of them together</param>
    /// <param name="Left">Only while the speed is steady</param>
    public sealed record Reading(int Video, int Videos, DataSize Done, DataSize Total, TimeSpan? Left = null) : FolderProgress
    {
        public override double? Part => Total.Bytes > 0 ? Math.Clamp((double)Done.Bytes / Total.Bytes, 0, 1) : null;
    }
}

/// <summary>
/// How long the rest of a reading takes, from the speed of the last minutes. Known only while that speed is steady: a drive that
/// slows down, a share that pauses or another folder's turn would make a guess of it.
/// </summary>
internal sealed class ReadingSpeed(TimeProvider time)
{
    private const int Slices = 4;
    internal static readonly TimeSpan Slice = TimeSpan.FromSeconds(20);
    /// <summary>A slice may be so much faster or slower than all of them</summary>
    private const double Apart = 0.25;

    private readonly Queue<(long At, long Bytes)> _marks = new();
    private (long At, long Bytes)? _last;

    public void Restart()
    {
        _marks.Clear();
        _last = null;
    }

    /// <summary>So many bytes were read by now, of all files.</summary>
    public void At(long bytes)
    {
        var now = (time.GetTimestamp(), bytes);
        // Nothing for longer than a slice: it stood still, and what was measured before is over
        if (_last is { } last && time.GetElapsedTime(last.At, now.Item1) > Slice) Restart();
        _last = now;
        if (_marks.Count > 0 && time.GetElapsedTime(_marks.Last().At, now.Item1) < Slice) return;
        _marks.Enqueue(now);
        if (_marks.Count > Slices + 1) _marks.Dequeue();
    }

    public TimeSpan? Left(long bytes)
    {
        if (_marks.Count <= Slices || _last is not { } last || time.GetElapsedTime(last.At) > Slice) return null;
        var marks = _marks.ToArray();
        var speed = Speed(marks[0], marks[^1]);
        if (speed <= 0) return null;
        for (var i = 1; i < marks.Length; i++)
            if (IsApart(marks[i - 1], marks[i])) return null;
        // What came after the last mark counts too, once there is enough of it
        if (time.GetElapsedTime(marks[^1].At, last.At) >= Slice / 4 && IsApart(marks[^1], last)) return null;
        return TimeSpan.FromSeconds(bytes / speed);

        bool IsApart((long At, long Bytes) from, (long At, long Bytes) to) => Math.Abs(Speed(from, to) / speed - 1) > Apart;
    }

    private double Speed((long At, long Bytes) from, (long At, long Bytes) to) => (to.Bytes - from.Bytes) / time.GetElapsedTime(from.At, to.At).TotalSeconds;
}
