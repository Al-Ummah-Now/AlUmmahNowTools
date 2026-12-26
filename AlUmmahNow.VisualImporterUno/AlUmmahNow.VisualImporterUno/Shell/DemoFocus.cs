using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>
/// The check of the keyboard's way through a page (scripts/suggest-check.mjs, page ImportBars), demo only:
/// <c>TOOLS_DEMO_FOCUS_LOG=file</c> writes down what has the focus whenever that changes, in a window of
/// <c>TOOLS_DEMO_FOCUS_SIZE=480x640</c>. The script types with the system's keyboard, and puts the focus somewhere to begin with by
/// writing a control's name in <c>file.focus</c>.
/// </summary>
internal static class DemoFocus
{
    public static void Start(FrameworkElement root)
    {
        if (Environment.GetEnvironmentVariable("TOOLS_DEMO") != "1" || Environment.GetEnvironmentVariable("TOOLS_DEMO_FOCUS_LOG") is not { Length: > 0 } path) return;
        var request = path + ".focus";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var last = "";
        var sized = false;
        var timer = root.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(30);
        timer.Tick += (_, _) =>
        {
            if (clock.ElapsedMilliseconds < 1000 || root.XamlRoot is not { } window) return;
            if (!sized)
            {
                sized = true;
                if ((Environment.GetEnvironmentVariable("TOOLS_DEMO_FOCUS_SIZE") ?? "").Split('x') is [var width, var height])
                    App.Current.MainWindow!.AppWindow.Resize(new Windows.Graphics.SizeInt32 { Width = (int)(int.Parse(width) * window.RasterizationScale), Height = (int)(int.Parse(height) * window.RasterizationScale) });
            }
            if (File.Exists(request) && Named(root, File.ReadAllText(request)) is { } asked && asked.Focus(FocusState.Keyboard)) File.Delete(request);
            var now = $"focus={Name(FocusManager.GetFocusedElement(window))}\twidth={window.Size.Width:0}";
            if (now == last) return;
            last = now;
            File.AppendAllText(path, $"{clock.ElapsedMilliseconds}\t{now}\n");
        };
        timer.Start();
    }

    private static string Name(object? focused) => focused switch
    {
        MenuFlyoutItem item => AutomationProperties.GetName(item),
        FrameworkElement { Name.Length: > 0 } named => named.Name,
        DependencyObject other => $"{other.GetType().Name} {AutomationProperties.GetName(other)}".Trim(),
        _ => "",
    };

    private static Control? Named(DependencyObject parent, string name)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Control control && control.Name == name) return control;
            if (Named(child, name) is { } deeper) return deeper;
        }
        return null;
    }
}
