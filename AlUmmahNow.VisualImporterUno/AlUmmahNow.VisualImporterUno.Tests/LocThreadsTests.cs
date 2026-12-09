using System.Globalization;
using AlUmmahNow.VisualImporterUno.Shell;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

[Collection("CultureSensitive")]
public sealed class LocThreadsTests
{
    private const string Key = "ImportError_unexpected";

    [Fact]
    public async Task Strings_read_on_two_threads_in_two_languages_are_each_in_their_own_language()
    {
        // Uno keeps one set of strings for the whole process. A read in another language than the last one clears
        // that set and loads the other language, with no lock. Background work keeps the language it was started in,
        // so a read like this one could find the set cleared, or loaded in the other language.
        var english = Read("en-US");
        var arabic = Read("ar");
        Assert.NotEqual(Key, english);
        Assert.NotEqual(Key, arabic);
        Assert.NotEqual(english, arabic);

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var englishReads = ReadUntil("en-US", english, stop.Token);
        var arabicReads = ReadUntil("ar", arabic, stop.Token);
        var wrong = await Task.WhenAll(englishReads, arabicReads);

        Assert.Equal(new[] { "", "" }, wrong);
    }

    [Fact]
    public async Task Threads_that_all_need_the_strings_loaded_each_get_the_text()
    {
        // The first read of a run, or the first after a language change, loads the strings. Parallel tests (and the
        // app's own background work) make several such reads at once; each one cleared what the others were loading.
        var english = Read("en-US");
        for (var round = 0; round < 200; round++)
        {
            Read("fr"); // no French strings: the next English reads all have to load them again
            using var start = new Barrier(8);
            var reads = Enumerable.Range(0, 8).Select(_ => Task.Factory.StartNew(() =>
            {
                CultureInfo.CurrentUICulture = new CultureInfo("en-US");
                start.SignalAndWait();
                return Loc.Get(Key);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
            var texts = await Task.WhenAll(reads);
            Assert.All(texts, text => Assert.Equal(english, text));
        }
    }

    private static string Read(string culture)
    {
        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo(culture);
            return Loc.Get(Key);
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }
    }

    /// <summary>Reads the string until stopped, on a thread in the given language; the first wrong text, or "".</summary>
    private static Task<string> ReadUntil(string culture, string expected, CancellationToken stop) => Task.Run(() =>
    {
        CultureInfo.CurrentUICulture = new CultureInfo(culture);
        while (!stop.IsCancellationRequested)
        {
            var text = Loc.Get(Key);
            if (text != expected) return $"{culture}: {text}";
        }
        return "";
    });
}
