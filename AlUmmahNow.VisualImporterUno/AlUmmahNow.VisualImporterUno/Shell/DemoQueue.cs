using System.Reflection;
using AlUmmahNow.ToolsCore.Import;
using AlUmmahNow.ToolsCore.Import.Folders;
using AlUmmahNow.VisualImporterUno.ViewModels;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>A made-up queue of several channels, added by hand and from channel folders, for the demo (<c>TOOLS_DEMO_QUEUE=channels</c>, two of them with one name: <c>same-name</c>, empty but for a pause: <c>paused-empty</c>): nothing is uploaded.</summary>
internal static class DemoQueue
{
    private static string Scene => Environment.GetEnvironmentVariable("TOOLS_DEMO_QUEUE") ?? "";

    public static bool On => Scene is "channels" or "same-name" or "paused-empty";

    private const string Lessons = "pair_lessons", Circles = "pair_circles";

    private static readonly HashSet<string> Paused = [];

    public static IReadOnlyList<FolderPair> Pairs => DemoFolders.AllPairs.Take(2).Select(p => p with { Paused = Paused.Contains(p.Id) }).ToList();

    public static void PauseFolder(ImportQueue queue, string id, bool pause)
    {
        if (pause) Paused.Add(id);
        else Paused.Remove(id);
        queue.HoldPair(id, pause ? PairHold.New : PairHold.None);
    }

    private enum S { Done, Encode, Upload, Server, Waiting, Failed, Changed }

    private static readonly (int Channel, string? Pair, string En, string Ar, S State)[] Rows =
    [
        (0, null, "Zakat on trade goods", "زكاة عروض التجارة", S.Failed),
        (1, null, "The treaty of Hudaybiyyah", "صلح الحديبية", S.Waiting),
        (0, Lessons, "Praying while travelling", "صلاة المسافر", S.Upload),
        (2, null, "Surah Maryam", "سورة مريم", S.Encode),
        (1, Circles, "The first revelation", "نزول الوحي", S.Waiting),
        (0, Lessons, "The Friday prayer", "صلاة الجمعة", S.Waiting),
        (2, null, "Surah Al-Kahf", "سورة الكهف", S.Done),
        (1, null, "The conquest of Makkah", "فتح مكة", S.Waiting),
        (1, null, "The farewell pilgrimage", "حجة الوداع", S.Waiting),
        (1, null, "The battle of Badr", "غزوة بدر", S.Changed),
        (1, Circles, "The migration to Madinah", "الهجرة إلى المدينة", S.Waiting),
        (0, Lessons, "The eclipse prayer", "صلاة الكسوف", S.Waiting),
        (0, null, "Zakat on livestock", "زكاة الأنعام", S.Waiting),
        (2, null, "Surah Yusuf", "سورة يوسف", S.Waiting),
        (2, null, "Surah Ibrahim", "سورة إبراهيم", S.Failed),
        (0, Lessons, "Wiping over the socks", "المسح على الخفين", S.Done),
        (2, null, "Surah Al-Isra", "سورة الإسراء", S.Server),
        (1, null, "The year of sorrow", "عام الحزن", S.Done),
    ];

    public static void Fill(ImportQueue queue)
    {
        if (Scene != "paused-empty") queue.Add(Rows.Select((row, index) => Item(row, index)).ToList());
        // Paused by themselves: a whole channel, and another channel's folder. Or the whole queue
        if (Environment.GetEnvironmentVariable("TOOLS_DEMO_QUEUE_PAUSED") is { Length: > 0 } paused)
        {
            if (paused == "all") queue.PauseNew();
            else queue.PauseAll();
        }
        else
        {
            queue.Hold(new(DemoImport.Channels[1].Id, null), DemoImport.Channels[1]);
            PauseFolder(queue, Lessons, pause: true);
        }
    }

    private static QueueItem Item((int Channel, string? Pair, string En, string Ar, S State) row, int index)
    {
        var folder = row.Pair is null ? "/Volumes/Media/Ready" : Pairs.First(p => p.Id == row.Pair).Folder;
        var video = DemoImport.Video(folder, row.En + ".mp4", 640_000_000 + index * 97_000_000L, row.Ar, ["ar"], false, true);
        var channel = DemoImport.Channels[row.Channel];
        if (Scene == "same-name" && row.Channel == 2) channel = channel with { Name = DemoImport.Channels[0].Name, NameLocalized = DemoImport.Channels[0].NameLocalized };
        var item = QueueItem.For(video with { Metadata = video.Metadata with { TitleEn = row.En } }, "batch_channels", channel.Id, DemoImport.Now.AddMinutes(index - 40));
        (item.Channel, item.PairId) = (channel with { OwnerEmail = null }, row.Pair);
        ImportStepKind? at = row.State switch
        {
            S.Done => null, S.Encode => ImportStepKind.Encode, S.Upload or S.Failed => ImportStepKind.Upload, S.Server => ImportStepKind.Check, _ => ImportStepKind.Hash,
        };
        foreach (var step in item.Steps) step.Status = at is null || step.Kind < at ? StepStatus.Done : StepStatus.Pending;
        if (at is not { } kind) return item;
        var current = item.Steps.First(s => s.Kind == kind);
        switch (row.State)
        {
            case S.Encode or S.Upload:
                current.Status = StepStatus.Running;
                Set(item, nameof(QueueItem.Progress), row.State == S.Upload ? 0.64 : 0.38);
                break;
            case S.Server: (current.WaitingOnServer, current.NextAttemptAt) = (true, DemoImport.Now.AddSeconds(20)); break;
            case S.Failed or S.Changed:
                (current.Status, current.Attempts, current.Retryable) = (StepStatus.Failed, 3, true);
                (current.LastErrorCode, current.LastError) = row.State == S.Failed ? ("server_unreachable", "The server could not be reached") : ("file_changed", "The file changed after it was scanned");
                break;
        }
        return item;
    }

    private static void Set(QueueItem item, string property, object value) =>
        typeof(QueueItem).GetProperty(property, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(item, value);
}
