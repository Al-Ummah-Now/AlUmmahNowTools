using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>Review frames of a page's questions: <c>TOOLS_DEMO=1 TOOLS_DEMO_DIALOG=name</c> opens the one of that name.</summary>
internal static class DemoDialogs
{
    public static string? Name => Environment.GetEnvironmentVariable("TOOLS_DEMO") == "1" ? Environment.GetEnvironmentVariable("TOOLS_DEMO_DIALOG") : null;

    /// <summary>Notes longer than the dialog shows at once.</summary>
    public static AlUmmahNow.ToolsCore.Updates.UpdateView LongNotes => new(AlUmmahNow.ToolsCore.Updates.UpdateStage.Ready, "2026.11.23",
        string.Join('\n', Enumerable.Repeat("Imports resume faster after a restart, and a file that was being sent goes on from where it stopped.\nThe folder list shows each file's size.", 14)),
        string.Join('\n', Enumerable.Repeat("تُستأنف عمليات الاستيراد أسرع بعد إعادة التشغيل، ويُكمل الملف الذي كان يُرفع من حيث توقف.\nتعرض قائمة المجلدات حجم كل ملف.", 14)));

    public static string NoticeTitle => Loc.IsArabic ? "تعذّر حفظ التقرير" : "The report was not saved";

    public static string NoticeLines => string.Join('\n', Enumerable.Repeat(Loc.IsArabic ? "لا يمكن الكتابة في هذا المجلد.\nاختر مجلدًا آخر، ثم حاول مرة أخرى." : "This folder cannot be written to.\nChoose another folder, then try again.", 4));

    public static void OnLoaded(FrameworkElement page, string name, Func<Task> open)
    {
        if (Name != name) return;
        page.Loaded += async (_, _) =>
        {
            // A dialog needs the window's XamlRoot, which is ready a moment after the page loads
            await Task.Delay(1200);
            await open();
        };
    }
}
