using AlUmmahNow.ToolsCore.Import;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

public sealed class LogAttemptsTests
{
    [Theory]
    [InlineData("", 0, 0)]
    [InlineData("added paused", 0, 0)]
    [InlineData("added started done", 0, 0)]
    [InlineData("added started done started uploaded", 3, 1)]
    [InlineData("added started attempt_failed attempt attempt_failed attempt", 5, 2)]
    [InlineData("added started failed retry", 3, 1)]
    [InlineData("added started failed retry started uploaded", 3, 1)]
    [InlineData("added started paused stopped resumed attempt uploaded", 4, 1)]
    [InlineData("added started failed paused resumed retry started uploaded", 4, 1)]
    [InlineData("started paused stopped resumed started", 3, 1)]
    [InlineData("sent_check attempt_failed attempt uploaded", 2, 1)]
    [InlineData("sent_check uploaded", 0, 0)]
    public void Finds_attempts_in_retained_log(string codes, int start, int earlier)
    {
        var lines = codes.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(code => new LogLine(DateTimeOffset.UnixEpoch, LogLevel.Info, code, code)).ToArray();

        Assert.Equal((start, earlier), LogAttempts.Current(lines));
    }
}
