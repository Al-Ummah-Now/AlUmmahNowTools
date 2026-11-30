param(
    [Parameter(Mandatory)][string] $Executable,
    [string] $Fixture,
    [int] $ExpectedRows,
    [ValidateSet('queue', 'review')][string] $Mode = 'queue'
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @'
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

public static class ResizeCheck
{
    public const int DeadlineMs = 400;
    const uint WmNull = 0, WmNcHitTest = 0x84, HtRight = 11, HtBottomRight = 17;
    const uint MouseDown = 2, MouseUp = 4, MouseMoveAbsolute = 0x8001;
    const uint GetDragFullWindows = 0x26, SetDragFullWindows = 0x25;
    const uint InMoveSize = 2;
    const uint AsyncPosition = 0x4014; // SWP_ASYNCWINDOWPOS | SWP_NOACTIVATE | SWP_NOZORDER

    [StructLayout(LayoutKind.Sequential)]
    struct Rect { public int Left, Top, Right, Bottom; }

    struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct GuiInfo
    {
        public int Size;
        public uint Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public Rect CaretRect;
    }

    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, IntPtr processId);
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")] static extern bool GetParameter(uint action, uint param, out int value, uint flags);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")] static extern bool SetParameter(uint action, uint param, IntPtr value, uint flags);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extra);

    public static void UsePhysicalCoordinates() { SetThreadDpiAwarenessContext(new IntPtr(-4)); }

    public static bool FullWindowDrag()
    {
        int value;
        if (!GetParameter(GetDragFullWindows, 0, out value, 0))
            throw new InvalidOperationException("Could not read the live resize setting.");
        return value != 0;
    }

    public static void FullWindowDrag(bool enabled)
    {
        if (!SetParameter(SetDragFullWindows, enabled ? 1u : 0u, IntPtr.Zero, 0))
            throw new InvalidOperationException("Could not set the live resize setting.");
    }

    static void MoveMouse(int x, int y)
    {
        // Use injected mouse input for both movement and clicks so the Win32 modal loop sees each move.
        uint absoluteX = (uint)((x * 65536L + 32768) / GetSystemMetrics(0));
        uint absoluteY = (uint)((y * 65536L + 32768) / GetSystemMetrics(1));
        mouse_event(MouseMoveAbsolute, absoluteX, absoluteY, 0, UIntPtr.Zero);
    }

    static GuiInfo ThreadInfo(IntPtr hwnd)
    {
        var info = new GuiInfo { Size = Marshal.SizeOf(typeof(GuiInfo)) };
        uint thread = GetWindowThreadProcessId(hwnd, IntPtr.Zero);
        if (thread == 0 || !GetGUIThreadInfo(thread, ref info))
            throw new InvalidOperationException("Could not query the window's GUI thread.");
        return info;
    }

    static Rect Bounds(IntPtr hwnd)
    {
        Rect rect;
        if (!GetWindowRect(hwnd, out rect))
            throw new InvalidOperationException("Could not read the window bounds.");
        return rect;
    }

    static IntPtr Message(IntPtr hwnd, uint message, int data)
    {
        IntPtr result;
        // Bound cross-thread calls so a stuck window cannot also hang the test.
        if (SendMessageTimeout(hwnd, message, IntPtr.Zero, new IntPtr(data), 3, DeadlineMs, out result) == IntPtr.Zero)
        {
            int error = Marshal.GetLastWin32Error();
            var info = new GuiInfo { Size = Marshal.SizeOf(typeof(GuiInfo)) };
            uint thread = GetWindowThreadProcessId(hwnd, IntPtr.Zero);
            if (thread != 0) GetGUIThreadInfo(thread, ref info);
            throw new TimeoutException(String.Format(
                "GUI thread did not process message 0x{0:X} within {1} ms; Win32 error={2}; flags=0x{3:X}; capture=0x{4:X}.",
                message, DeadlineMs, error, info.Flags, info.Capture.ToInt64()));
        }
        return result;
    }

    public static void Position(IntPtr hwnd, int width, int height)
    {
        if (!SetWindowPos(hwnd, IntPtr.Zero, 30, 30, width, height, AsyncPosition))
            throw new InvalidOperationException("Could not position the test window.");
        WaitFor(hwnd, () =>
        {
            var rect = Bounds(hwnd);
            return rect.Left == 30 && rect.Top == 30 && rect.Right == 30 + width && rect.Bottom == 30 + height;
        }, "positioning the test window", 5000);
        Message(hwnd, WmNull, 0);
    }

    static long WaitFor(IntPtr hwnd, Func<bool> condition, string action, int timeout = DeadlineMs)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds >= timeout)
            {
                var info = ThreadInfo(hwnd);
                throw new TimeoutException(String.Format("{0} took over {1} ms; right={2}; GUI flags=0x{3:X}; capture=0x{4:X}; moveSize=0x{5:X}",
                    action, timeout, Bounds(hwnd).Right, info.Flags, info.Capture.ToInt64(), info.MoveSize.ToInt64()));
            }
            Thread.Sleep(5);
        }
        return clock.ElapsedMilliseconds;
    }

    static Point FindResizeHandle(IntPtr hwnd, Rect rect, bool corner)
    {
        int middle = (rect.Bottom + rect.Top) / 2;
        int yStart = corner ? rect.Bottom - 1 : middle;
        int yEnd = corner ? rect.Bottom - 16 : middle;
        for (int y = yStart; y >= yEnd; y--)
            for (int x = rect.Right - 1; x >= rect.Right - 16; x--)
            {
                long hit = Message(hwnd, WmNcHitTest, (y << 16) | (x & 0xffff)).ToInt64();
                if (hit == (corner ? HtBottomRight : HtRight))
                    return new Point { X = x, Y = y };
            }
        throw new InvalidOperationException("Could not hit-test a native resize handle.");
    }

    public static long Drag(IntPtr hwnd, int widthDelta, int heightDelta, bool allowMinimumSize)
    {
        var rect = Bounds(hwnd);
        var handle = FindResizeHandle(hwnd, rect, heightDelta != 0);
        int x = handle.X, y = handle.Y;
        MoveMouse(x, y);
        Thread.Sleep(40);
        mouse_event(MouseDown, 0, 0, 0, UIntPtr.Zero);
        long slowest = 0;
        try
        {
            WaitFor(hwnd, () => (ThreadInfo(hwnd).Flags & InMoveSize) != 0, "entering native resize");
            for (int step = 1; step <= 12; step++)
            {
                int dx = widthDelta * step / 12, dy = heightDelta * step / 12;
                var frame = Stopwatch.StartNew();
                MoveMouse(x + dx, y + dy);
                Message(hwnd, WmNull, 0);
                if (!allowMinimumSize)
                {
                    WaitFor(hwnd, () =>
                    {
                        var current = Bounds(hwnd);
                        return Math.Abs(current.Right - rect.Right - dx) <= 3
                            && Math.Abs(current.Bottom - rect.Bottom - dy) <= 3;
                    }, "following the resize drag");
                }
                Message(hwnd, WmNull, 0);
                slowest = Math.Max(slowest, frame.ElapsedMilliseconds);
                if (slowest > DeadlineMs)
                    throw new TimeoutException("A resize step took " + slowest + " ms.");
                Thread.Sleep(20);
            }
        }
        finally { mouse_event(MouseUp, 0, 0, 0, UIntPtr.Zero); }

        WaitFor(hwnd, () =>
        {
            var info = ThreadInfo(hwnd);
            return (info.Flags & InMoveSize) == 0 && info.Capture == IntPtr.Zero;
        }, "leaving native resize and releasing mouse capture");
        Message(hwnd, WmNull, 0);
        return slowest;
    }
}
'@

$env:TOOLS_DEMO = '1'
$env:TOOLS_DEMO_PAGE = 'Import'
$env:TOOLS_DEMO_LANG = 'en'
$env:TOOLS_DEMO_UPDATE = 'none'
$env:TOOLS_DEMO_IMPORT_FIXTURE = $Fixture
if ($Fixture) {
    if ($Mode -eq 'review') {
        $env:TOOLS_DEMO_IMPORT = 'fixture-review'
        $env:TOOLS_DEMO_IMPORT_SCROLL = 'review'
    } else {
        $env:TOOLS_DEMO_IMPORT_SCROLL = 'end'
    }
}

$logDir = Join-Path ([IO.Path]::GetTempPath()) ("import-resize-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $logDir | Out-Null
$stdout = Join-Path $logDir 'stdout'
$stderr = Join-Path $logDir 'stderr'
$initialDragSetting = [ResizeCheck]::FullWindowDrag()
Write-Host "Windows full window drag was enabled: $initialDragSetting"
$app = $null
try {
    if (!$initialDragSetting) { [ResizeCheck]::FullWindowDrag($true) }
    if (![ResizeCheck]::FullWindowDrag()) { throw 'Full window drag must be enabled for this check.' }
    $app = Start-Process -FilePath $Executable -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    $startup = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($app.HasExited) { throw "App exited during startup with code $($app.ExitCode)." }
        $app.Refresh()
        $hwnd = $app.MainWindowHandle
        $ready = !$Fixture -or (Select-String -LiteralPath $stdout -Pattern 'import UI first layout:' -Quiet)
        if ($hwnd -ne [IntPtr]::Zero -and $ready) { break }
        if ($startup.Elapsed.TotalSeconds -ge 90) { throw 'Importer did not finish its initial layout.' }
        Start-Sleep -Milliseconds 200
    } while ($true)

    if ($ExpectedRows -gt 0 -and !(Select-String -LiteralPath $stdout -Pattern "import UI first layout:.*\b$Mode=$ExpectedRows\b" -Quiet)) {
        throw "Expected $ExpectedRows $Mode rows in the synthetic import."
    }
    Start-Sleep -Seconds 2
    [ResizeCheck]::UsePhysicalCoordinates()
    $screen = [Windows.Forms.Screen]::PrimaryScreen.WorkingArea
    $width = [Math]::Min(1130, $screen.Width - 80)
    $height = [Math]::Min(720, $screen.Height - 80)
    [ResizeCheck]::Position($hwnd, $width, $height)
    $shell = New-Object -ComObject WScript.Shell
    if (!$shell.AppActivate($app.Id)) { throw 'Could not activate the importer.' }
    Start-Sleep -Milliseconds 500

    $cpu = $app.TotalProcessorTime
    $timer = [Diagnostics.Stopwatch]::StartNew()
    try {
        foreach ($delta in @((535 - $width), ($width - 535), (535 - $width), ($width - 535))) {
            $slowest = [ResizeCheck]::Drag($hwnd, $delta, 0, $false)
            Write-Host "Completed drag by ${delta}px; slowest step ${slowest}ms; mouse capture released."
        }
        # Windows may clamp the edge to a minimum size. Check release and responsiveness, then
        # restore the starting dimensions to prove the window still handles a subsequent resize.
        $slowest = [ResizeCheck]::Drag($hwnd, (5 - $width), (25 - $height), $true)
        Write-Host "Completed drag into the minimum size; slowest step ${slowest}ms; mouse capture released."
        [ResizeCheck]::Position($hwnd, $width, $height)
    } finally {
        $timer.Stop()
        $app.Refresh()
        $cpuMs = ($app.TotalProcessorTime - $cpu).TotalMilliseconds
        $wallMs = $timer.Elapsed.TotalMilliseconds
        Write-Host ('Importer CPU {0:F0}ms over {1:F0}ms elapsed ({2:P0} of one logical core).' -f $cpuMs, $wallMs, ($cpuMs / $wallMs))
    }
} finally {
    if (!$initialDragSetting) { [ResizeCheck]::FullWindowDrag($false) }
    if ($app) {
        if ($app.HasExited) { Write-Host "Importer exited with code $($app.ExitCode)." }
        else { Stop-Process -Id $app.Id -Force }
        [void] $app.WaitForExit(5000)
        Get-Content -LiteralPath $stdout, $stderr -Tail 35
    }
    Remove-Item -LiteralPath $logDir -Recurse
}
