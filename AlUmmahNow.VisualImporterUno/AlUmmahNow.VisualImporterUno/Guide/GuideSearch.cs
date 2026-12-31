using System.Text;

namespace AlUmmahNow.VisualImporterUno.Guide;

/// <summary>Something found in the guide: a topic, or one entry of it.</summary>
public sealed record GuideHit(GuideTopic Topic, GuideItem? Item, string Title, string Text)
{
    /// <summary>As the part of an <see cref="Shell.AppLink"/> to the guide.</summary>
    public string Part => Item?.Id is { } item ? Topic.Id + ":" + item : Topic.Id;
}

/// <summary>
/// Search through the whole guide in both languages at once, whatever the window's language: a message somebody sends in the
/// other language is found too. Arabic is matched without its marks and with its letter forms folded, and «الـ» at the start of
/// a word may be left out or added.
/// </summary>
public sealed class GuideSearch
{
    /// <summary>More than these are not read through anyway.</summary>
    internal const int Most = 30;

    private readonly GuideBook _book;
    private readonly List<Entry> _entries;

    public GuideSearch(GuideBook book)
    {
        _book = book;
        _entries = book.Topics.SelectMany(EntriesOf).ToList();
    }

    /// <summary>Best first; every word asked for is in each of them.</summary>
    public IReadOnlyList<GuideHit> Find(string? query, bool arabic)
    {
        var words = Fold(query).Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Stem).Distinct().ToArray();
        if (words.Length == 0) return [];
        var phrase = string.Join(' ', words);
        return _entries
            .Select((entry, place) => (entry, place, score: entry.Score(words, phrase)))
            .Where(e => e.score > 0)
            .OrderByDescending(e => e.score).ThenBy(e => e.place)
            .Take(Most)
            .Select(e => Hit(e.entry, arabic))
            .ToList();
    }

    private GuideHit Hit(Entry e, bool arabic)
    {
        var item = e.Item;
        var text = _book.Text(item is null ? e.Topic.What : item.Text ?? item.Do ?? item.A, arabic);
        return new(e.Topic, item, _book.Text(item is null ? e.Topic.Title : item.Name, arabic), text);
    }

    private IEnumerable<Entry> EntriesOf(GuideTopic topic)
    {
        // Entries without a name or a place of their own (a step, a note) are found as their topic
        var own = topic.Items.Where(i => i is { Id: not null, Name: not null }).ToList();
        var rest = topic.Items.Except(own);
        yield return new(topic, null,
            Both(topic.Title),
            Fold(string.Join(' ', topic.Words)),
            string.Join(' ', new[] { Both(topic.What), Both(topic.When) }.Concat(topic.Parts.SelectMany(p => new[] { Both(p.Title), Both(p.Intro) })).Concat(rest.Select(Body))));
        foreach (var item in own)
            // With the topic's title, so "folders paused" finds the state of a folder
            yield return new(topic, item, Both(item.Name), Both(topic.Title), Body(item));
    }

    private string Body(GuideItem i) => string.Join(' ', new[] { Both(i.Name), Both(i.Text), Both(i.Default), Both(i.Do), Both(i.A), Both(i.B), Fold(i.Code) }
        .Concat(i.Messages.Select(m => Fold(_book.Label(m, false)) + " " + Fold(_book.Label(m, true)))));

    private string Both(GuideText? text) => text is null ? "" : Fold(_book.Text(text, false)) + " " + Fold(_book.Text(text, true));

    private sealed record Entry(GuideTopic Topic, GuideItem? Item, string Title, string Near, string Body)
    {
        public int Score(string[] words, string phrase)
        {
            var score = 0;
            foreach (var word in words)
            {
                var found = In(Title, word, 12) + In(Near, word, 6) + In(Body, word, 2);
                if (found == 0) return 0;
                score += found;
            }
            // All of it in the name, side by side: this is what was meant. A topic goes before the entries inside topics
            if (Title.Contains(phrase, StringComparison.Ordinal)) score += 20;
            return Item is null ? score + 4 : score;
        }

        /// <summary>More at the start of a word than inside one</summary>
        private static int In(string text, string word, int worth)
        {
            var best = 0;
            for (var at = text.IndexOf(word, StringComparison.Ordinal); at >= 0; at = text.IndexOf(word, at + 1, StringComparison.Ordinal))
            {
                if (at == 0 || text[at - 1] == ' ') return worth;
                best = worth / 2;
            }
            return best;
        }
    }

    /// <summary>"folders" finds "folder", «المجلد» finds «مجلد».</summary>
    private static string Stem(string word) =>
        word.Length > 4 && word.StartsWith("ال", StringComparison.Ordinal) ? word[2..]
        : word.Length > 3 && word[^1] == 's' && word[^2] != 's' ? word[..^1]
        : word;

    /// <summary>Lower case letters and digits with single spaces between them; Arabic without marks and with one form per letter.</summary>
    internal static string Fold(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var folded = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is >= '\u064B' and <= '\u065F' or '\u0670' or '\u0640' or '\'' or '’') continue;
            var letter = c switch
            {
                'أ' or 'إ' or 'آ' or 'ٱ' => 'ا',
                'ى' or 'ئ' => 'ي',
                'ة' => 'ه',
                'ؤ' => 'و',
                >= '٠' and <= '٩' => (char)('0' + (c - '٠')),
                _ => char.ToLowerInvariant(c),
            };
            if (char.IsLetterOrDigit(letter)) folded.Append(letter);
            else if (folded.Length > 0 && folded[^1] != ' ') folded.Append(' ');
        }
        return folded.ToString().TrimEnd();
    }
}
