using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AlUmmahNow.VisualImporterUno.Shell;

/// <summary>Moves the keyboard to a control without its tip coming out: nobody pointed at it.</summary>
internal static class QuietFocus
{
    public static void On(Control? control)
    {
        if (control is null) return;
        var tip = ToolTipService.GetToolTip(control);
        if (tip is not null) ToolTipService.SetToolTip(control, null);
        control.Focus(FocusState.Programmatic);
        if (tip is not null) control.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => ToolTipService.SetToolTip(control, tip));
    }
}
