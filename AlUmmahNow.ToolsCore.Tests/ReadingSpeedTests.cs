using AlUmmahNow.ToolsCore.Import.Folders;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>The time a check still takes is said only while the speed is steady.</summary>
public class ReadingSpeedTests
{
    private const long Mb = 1_000_000;
    private readonly Clock _clock = new();
    private readonly ReadingSpeed _speed;
    private long _read;

    public ReadingSpeedTests() => _speed = new ReadingSpeed(_clock);

    private sealed class Clock : TimeProvider
    {
        private long _now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _now;
        public void Pass(int seconds) => _now += seconds * 1000;
    }

    private void Read(int seconds, int mbPerSecond, int every = 5)
    {
        for (var at = 0; at < seconds; at += every)
        {
            _clock.Pass(every);
            _read += every * mbPerSecond * Mb;
            _speed.At(_read);
        }
    }

    [Fact]
    public void A_steady_speed_tells_the_time_that_is_left()
    {
        Read(60, 100);
        Assert.Null(_speed.Left(60_000 * Mb));
        Read(40, 100);
        Assert.Equal(600, _speed.Left(60_000 * Mb)!.Value.TotalSeconds, 0);
    }

    [Fact]
    public void A_speed_that_changes_tells_nothing_until_it_is_steady_again()
    {
        Read(100, 100);
        Read(20, 40);
        Assert.Null(_speed.Left(60_000 * Mb));
        Read(100, 40);
        Assert.Equal(1500, _speed.Left(60_000 * Mb)!.Value.TotalSeconds, 0);
    }

    [Fact]
    public void A_reading_that_stands_still_or_starts_anew_tells_nothing()
    {
        Read(100, 100);
        _clock.Pass(21);
        Assert.Null(_speed.Left(60_000 * Mb));
        Read(60, 100);
        Assert.Null(_speed.Left(60_000 * Mb));
        Read(40, 100);
        Assert.NotNull(_speed.Left(60_000 * Mb));
        _speed.Restart();
        Assert.Null(_speed.Left(60_000 * Mb));
    }
}
