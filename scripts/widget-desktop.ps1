# The desktop widgets on a real Windows desktop: pictures of it, and checks of what only Windows can show (that they stand behind
# the other windows and survive Show desktop, dragging, the menus, closing the main window, quitting from the tray, scaling).
# Run by review-frames.yml (windows_widgets) on a runner that is thrown away: it changes the resolution, the wallpaper and the
# desktop's icons, so never run it on a computer someone uses.
# -Part scaling is only the last part, for a screen whose scaling can be changed (a remote session's cannot).
# The app runs in its demo mode with made-up figures and never asks a server. Everything lands in -Out: PNGs, results.txt, logs.
param([Parameter(Mandatory)][string]$Exe, [Parameter(Mandatory)][string]$Out, [int]$Width = 2560, [int]$Height = 1440, [ValidateSet('all', 'scaling')][string]$Part = 'all')
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This changes the desktop it runs on: only for a CI runner' }
Add-Type -AssemblyName System.Drawing, System.Windows.Forms
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

public static class Desk
{
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct Mode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        public short SpecVersion, DriverVersion, Size, DriverExtra;
        public int Fields, X, Y, Orientation, FixedOutput;
        public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Form;
        public short LogPixels;
        public int Bits, Width, Height, Flags, Frequency, IcmMethod, IcmIntent, Media, Dither, R1, R2, PanWidth, PanHeight;
    }
    delegate bool Each(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(Each each, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr window, StringBuilder name, int most);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr window, StringBuilder text, int most);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] public static extern int GetWindowLongW(IntPtr window, int index);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(Point at);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr window, int how);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] public static extern bool PostMessageW(IntPtr window, uint message, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettingsW(string device, int index, ref Mode mode);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ChangeDisplaySettingsW(ref Mode mode, int flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, IntPtr w, string l, uint flags, uint wait, out IntPtr result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool SystemParametersInfoW(uint action, uint param, string value, uint flags);

    [StructLayout(LayoutKind.Sequential)] struct IconId { public int Size; public IntPtr Window; public uint Id; public Guid Guid; }
    [DllImport("shell32.dll")] static extern int Shell_NotifyIconGetRect(ref IconId id, out Rect rect);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("gdi32.dll")] static extern uint GetPixel(IntPtr dc, int x, int y);

    /// 0 is found and 1 is found under the arrow; anything else is an error
    public static bool TrayIcon(IntPtr window, uint number)
    {
        var id = new IconId { Size = Marshal.SizeOf(typeof(IconId)), Window = window, Id = number };
        Rect rect; var answer = Shell_NotifyIconGetRect(ref id, out rect);
        return answer == 0 || answer == 1;
    }
    public static int Brightness(int x, int y)
    {
        ThisThreadPhysical();
        var dc = GetDC(IntPtr.Zero); var c = GetPixel(dc, x, y); ReleaseDC(IntPtr.Zero, dc);
        return (int)((c & 255) + (c >> 8 & 255) + (c >> 16 & 255)) / 3;
    }

    // The scaling of a display, as Settings changes it: two undocumented kinds of a documented call
    [StructLayout(LayoutKind.Sequential)] struct Scaling { public int Type, Size; public uint Low; public int High; public uint Id; public int A, B, C; }
    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint paths, byte[] path, ref uint modes, byte[] mode, IntPtr topology);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref Scaling packet);
    [DllImport("user32.dll")] static extern int DisplayConfigSetDeviceInfo(ref Scaling packet);

    public static void Physical() { if (!SetProcessDpiAwarenessContext(new IntPtr(-4))) SetThreadDpiAwarenessContext(new IntPtr(-4)); }
    public static void ThisThreadPhysical() { SetThreadDpiAwarenessContext(new IntPtr(-4)); }
    /// Tells every window that Windows' own colours changed
    public static void Colours() { IntPtr result; SendMessageTimeoutW(new IntPtr(0xFFFF), 0x1A, IntPtr.Zero, "ImmersiveColorSet", 2, 3000, out result); }
    public static int[] Screen() { ThisThreadPhysical(); return new[] { GetSystemMetrics(0), GetSystemMetrics(1) }; }

    public static string Class(IntPtr window) { var name = new StringBuilder(256); GetClassNameW(window, name, 256); return name.ToString(); }
    public static string Title(IntPtr window) { var text = new StringBuilder(1024); GetWindowTextW(window, text, 1024); return text.ToString(); }
    public static int Owner(IntPtr window) { uint id; GetWindowThreadProcessId(window, out id); return (int)id; }

    /// All top-level windows, the front one first
    public static List<IntPtr> All()
    {
        var all = new List<IntPtr>();
        EnumWindows(delegate(IntPtr w, IntPtr d) { all.Add(w); return true; }, IntPtr.Zero);
        return all;
    }

    public static IntPtr At(int x, int y) { ThisThreadPhysical(); return GetAncestor(WindowFromPoint(new Point { X = x, Y = y }), 2); }

    public static List<string> Modes()
    {
        var modes = new List<string>();
        var mode = new Mode { Size = (short)Marshal.SizeOf(typeof(Mode)) };
        for (var i = 0; EnumDisplaySettingsW(null, i, ref mode); i++) { var name = mode.Width + "x" + mode.Height; if (!modes.Contains(name)) modes.Add(name); }
        return modes;
    }

    public static int Resolution(int width, int height)
    {
        var mode = new Mode { Size = (short)Marshal.SizeOf(typeof(Mode)) };
        EnumDisplaySettingsW(null, -1, ref mode);
        mode.Width = width; mode.Height = height; mode.Fields = 0x180000;
        return ChangeDisplaySettingsW(ref mode, 0);
    }

    /// 0 when it took; the steps are 100, 125, 150, 175, 200 and so on, counted from the one Windows recommends
    public static int Scale(int percent)
    {
        var steps = new List<int> { 100, 125, 150, 175, 200, 225, 250, 300, 350 };
        uint paths, modes;
        const uint active = 2;
        var error = GetDisplayConfigBufferSizes(active, out paths, out modes);
        if (error != 0) return error;
        var path = new byte[paths * 72]; var mode = new byte[modes * 64];
        error = QueryDisplayConfig(active, ref paths, path, ref modes, mode, IntPtr.Zero);
        if (error != 0) return error;
        var packet = new Scaling { Type = -3, Size = 32, Low = BitConverter.ToUInt32(path, 0), High = BitConverter.ToInt32(path, 4), Id = BitConverter.ToUInt32(path, 8) };
        error = DisplayConfigGetDeviceInfo(ref packet);
        if (error != 0) return error;
        packet.A = steps.IndexOf(percent) + packet.A;
        if (packet.A > packet.C) return -1;
        packet.Type = -4; packet.Size = 24;
        return DisplayConfigSetDeviceInfo(ref packet);
    }

    static void Mouse(uint flags, int x, int y)
    {
        ThisThreadPhysical();
        mouse_event(flags | 0x8001, (uint)((x * 65536L + 32768) / GetSystemMetrics(0)), (uint)((y * 65536L + 32768) / GetSystemMetrics(1)), 0, UIntPtr.Zero);
    }
    public static void Move(int x, int y) { Mouse(0, x, y); }
    public static void Down(int x, int y) { Mouse(2, x, y); }
    public static void Up(int x, int y) { Mouse(4, x, y); }
    public static void Right(int x, int y) { Mouse(8, x, y); Mouse(16, x, y); }
}
'@
[Desk]::Physical()
$Exe = (Resolve-Path $Exe).Path
$Out = (New-Item -ItemType Directory -Force $Out).FullName
$frames = Join-Path $env:RUNNER_TEMP 'widget-frames'
$script:failed = 0
function Note([string]$line) { Write-Output $line; Add-Content (Join-Path $Out 'results.txt') $line }
function Check([string]$what, [bool]$ok, [string]$seen = '') {
  Note ("{0}  {1}{2}" -f ($(if ($ok) { 'PASS' } else { 'FAIL' })), $what, $(if ($seen) { " ($seen)" } else { '' }))
  if (-not $ok) { $script:failed++ }
}
function Wait-For([scriptblock]$is, [int]$seconds = 30) {
  $until = (Get-Date).AddSeconds($seconds)
  while ((Get-Date) -lt $until) { if (& $is) { return $true }; Start-Sleep -Milliseconds 200 }
  return [bool](& $is)
}
function Shoot([string]$name) {
  [Desk]::ThisThreadPhysical()
  $size = [Desk]::Screen()
  $picture = [System.Drawing.Bitmap]::new($size[0], $size[1])
  $canvas = [System.Drawing.Graphics]::FromImage($picture)
  $canvas.CopyFromScreen(0, 0, 0, 0, $picture.Size)
  $canvas.Dispose()
  $picture.Save((Join-Path $Out "$name.png"), [System.Drawing.Imaging.ImageFormat]::Png)
  $picture.Dispose()
}
function Widgets { @([Desk]::All() | Where-Object { [Desk]::Class($_) -eq 'AlUmmahNowToolsWidget' -and [Desk]::IsWindowVisible($_) }) }
function Hub { [Desk]::All() | Where-Object { [Desk]::Class($_) -eq 'AlUmmahNowToolsWidgets' } | Select-Object -First 1 }
# The app's other windows: its main one
function Main-Windows { @([Desk]::All() | Where-Object { [Desk]::IsWindowVisible($_) -and [Desk]::Owner($_) -eq $script:app.Id -and [Desk]::Class($_) -notlike 'AlUmmahNowTools*' -and [Desk]::Title($_) }) }
function Box($window) { $r = [Desk+Rect]::new(); [void][Desk]::GetWindowRect($window, [ref]$r); $r }
# Why the app thinks nobody can see its widgets: "None" when somebody can
function Unseen([string]$why, [int]$seconds = 20) { Wait-For { [Desk]::Title((Hub)) -eq $why } $seconds }
# The pointer comes to rest on a part of a widget: x and y from its panel's corner, x from the side it is read from
function Rest-On($window, [int]$x, [int]$y, [bool]$rightToLeft = $false) {
  $r = Box $window
  $at = $(if ($rightToLeft) { $r.Right - 12 - $x } else { $r.Left + 12 + $x })
  [Desk]::Move($at - 4, $r.Top + 12 + $y); Start-Sleep -Milliseconds 300; [Desk]::Move($at, $r.Top + 12 + $y); Start-Sleep -Milliseconds 900
}
# None of these stands on another: the panels, without the shadow of 12 around each
function Apart($boxes, [int]$percent = 100) {
  $shadow = [int](12 * $percent / 100)
  $boxes = @($boxes)
  for ($a = 0; $a -lt $boxes.Count; $a++) { for ($b = $a + 1; $b -lt $boxes.Count; $b++) {
    if ($boxes[$a].Left + $shadow -lt $boxes[$b].Right - $shadow -and $boxes[$b].Left + $shadow -lt $boxes[$a].Right - $shadow -and $boxes[$a].Top + $shadow -lt $boxes[$b].Bottom - $shadow -and $boxes[$b].Top + $shadow -lt $boxes[$a].Bottom - $shadow) { return $false }
  } }
  return $true
}
function Places { (Widgets | ForEach-Object { $r = Box $_; "$([Desk]::Title($_).Split(',')[0].Split('،')[0]) $($r.Left),$($r.Top),$($r.Right - $r.Left)" } | Sort-Object) -join '; ' }
function Menus { @([Desk]::All() | Where-Object { [Desk]::Class($_) -eq '#32768' -and [Desk]::IsWindowVisible($_) }) }
# The tray icon's menu, with its presets open: the second of its items. Enter opens a submenu in both directions
function Open-Presets {
  [Desk]::Move($screen[0] - 260, $screen[1] - 60); Start-Sleep -Milliseconds 300
  [void][Desk]::PostMessageW((Hub), 0x8002, [IntPtr]::Zero, [IntPtr]0x7B); [void](Wait-For { (Menus).Count -eq 1 } 5); Start-Sleep -Milliseconds 400
  [System.Windows.Forms.SendKeys]::SendWait('{DOWN 2}{ENTER}'); [void](Wait-For { (Menus).Count -eq 2 } 5); Start-Sleep -Milliseconds 500
}
# The tray's list of screens, under the presets: "Main screen" is chosen when it opens, and the screens follow
function Open-Screens {
  [Desk]::Move($screen[0] - 260, $screen[1] - 60); Start-Sleep -Milliseconds 300
  [void][Desk]::PostMessageW((Hub), 0x8002, [IntPtr]::Zero, [IntPtr]0x7B); [void](Wait-For { (Menus).Count -eq 1 } 5); Start-Sleep -Milliseconds 400
  [System.Windows.Forms.SendKeys]::SendWait('{DOWN 3}{ENTER}'); [void](Wait-For { (Menus).Count -eq 2 } 5); Start-Sleep -Milliseconds 500
}
# This desktop as two monitors side by side for the app (TOOLS_DEMO_SCREENS): a runner has only one. The second is at 125%
function Screens([bool]$second = $true) {
  $half = [int]($screen[0] / 2)
  $lines = @("desk|Desk 27|0|0|$half|$($screen[1])|1|1")
  if ($second) { $lines += "side|Side 24|$half|0|$half|$($screen[1])|1.25|0" }
  Set-Content $script:screensFile $lines
  # What Windows tells every window when a monitor comes or goes
  if (Hub) { [void][Desk]::PostMessageW((Hub), 0x7E, [IntPtr]32, [IntPtr]::Zero) }
}
# How many widgets are whole on one half: 0 is the left one
function On-Half([int]$at) {
  $half = [int]($screen[0] / 2); $shadow = 15
  @(Widgets | Where-Object { $r = Box $_; $r.Left + $shadow -ge $at * $half -and $r.Right - $shadow -le ($at + 1) * $half }).Count
}
function Click([int]$x, [int]$y) { [Desk]::Move($x, $y); Start-Sleep -Milliseconds 400; [Desk]::Down($x, $y); Start-Sleep -Milliseconds 80; [Desk]::Up($x, $y) }
# One of them, counted from the first, which is chosen when it opens: 0 to 5, and 6 is My layout
function Choose-Preset([int]$at) {
  Open-Presets
  [System.Windows.Forms.SendKeys]::SendWait($(if ($at) { "{DOWN $at}{ENTER}" } else { '{ENTER}' })); Start-Sleep -Milliseconds 900
}
function Named([string]$start) { Widgets | Where-Object { [Desk]::Title($_).StartsWith($start) } | Select-Object -First 1 }
# The pointer over nothing
function Park { $size = [Desk]::Screen(); [Desk]::Move([int]($size[0] * 0.1), [int]($size[1] * 0.85)) }
# One part of the run: what goes wrong in it is a failed check, and the next part still runs
function Part([string]$name, [scriptblock]$do) {
  Note "-- $name"
  try { & $do } catch { Check $name $false "$_ at line $($_.InvocationInfo.ScriptLineNumber)" }
}
# The wallpaper, and Windows' own light or dark with it
function Wallpaper([string]$which) {
  $colours = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize'
  if (-not (Test-Path $colours)) { [void](New-Item $colours -Force) }
  foreach ($name in 'SystemUsesLightTheme', 'AppsUseLightTheme') { Set-ItemProperty $colours $name ([int]($which -eq 'light')) -Type DWord }
  [Desk]::Colours()
  # 1 | 2: saved, and told to every window
  [void][Desk]::SystemParametersInfoW(20, 0, (Join-Path $frames "wallpaper-$which.png"), 3)
  Start-Sleep -Milliseconds 1500
}
function Start-App([hashtable]$with = @{}, [string[]]$arguments = @('--widgets')) {
  $values = @{ TOOLS_DEMO = '1'; TOOLS_DEMO_UPDATE = 'none'; TOOLS_DEMO_LANG = 'en'; TOOLS_DEMO_THEME = 'dark'; TOOLS_DEMO_IMPORT = 'empty'; TOOLS_DEMO_WIDGETS_ON = 'medium:users,visits,costs'; TOOLS_DEMO_WIDGET_BOARD = '' } + @{}
  foreach ($key in $with.Keys) { $values[$key] = $with[$key] }
  foreach ($key in $values.Keys) { [Environment]::SetEnvironmentVariable($key, $(if ($values[$key]) { $values[$key] } else { $null })) }
  $start = @{ FilePath = $Exe; PassThru = $true; RedirectStandardOutput = (Join-Path $Out 'app.log'); RedirectStandardError = (Join-Path $Out 'app-errors.log') }
  if ($arguments.Count) { $start.ArgumentList = $arguments }
  $script:app = Start-Process @start
}
function Stop-App {
  if ($script:app -and -not $script:app.HasExited) { Stop-Process -Id $script:app.Id -Force; [void]$script:app.WaitForExit(5000) }
  Park
  Start-Sleep -Milliseconds 500
}

# ---- The desktop ----
Note "Windows $([Environment]::OSVersion.Version), $((Get-CimInstance Win32_OperatingSystem).Caption)"
Note "Display modes: $([Desk]::Modes() -join ', ')"
$answer = 0
if (([Desk]::Screen() -join 'x') -ne "${Width}x$Height") { $answer = [Desk]::Resolution($Width, $Height); Start-Sleep -Seconds 3 }
$screen = [Desk]::Screen()
Note "Asked for ${Width}x${Height}: answer $answer, the screen is now $($screen[0])x$($screen[1]) at $([Desk]::GetDpiForSystem()) dpi"
Note "The desktop is run by explorer: $([bool](Get-Process explorer -ErrorAction SilentlyContinue))"
$env:TOOLS_DEMO = '1'; $env:TOOLS_DEMO_UPDATE = 'none'; $env:TOOLS_WIDGET_FRAMES = $frames
$painter = Start-Process $Exe -PassThru -RedirectStandardOutput (Join-Path $Out 'frames.log')
[void]$painter.WaitForExit(120000)
Remove-Item Env:TOOLS_WIDGET_FRAMES
if (-not (Test-Path (Join-Path $frames 'wallpaper-light.png'))) { throw 'The app did not write the wallpapers' }
Get-Content (Join-Path $frames 'monitors.txt') | ForEach-Object { Note "Monitor as the app reads it: $_" }
if ($Part -eq 'all') { Copy-Item $frames (Join-Path $Out 'renders') -Recurse }
# A few plain icons in place of the runner's own shortcuts
$desktop = [Environment]::GetFolderPath('Desktop')
Remove-Item (Join-Path $env:PUBLIC 'Desktop\*'), (Join-Path $desktop '*') -Recurse -Force -ErrorAction SilentlyContinue
foreach ($folder in 'Projects', 'Pictures') { [void](New-Item -ItemType Directory -Force (Join-Path $desktop $folder)) }
Set-Content (Join-Path $desktop 'Notes.txt') 'Notes'
Set-Content (Join-Path $desktop 'Plan.txt') 'Plan'
# The runner's own consoles
foreach ($window in [Desk]::All()) { if ([Desk]::IsWindowVisible($window) -and [Desk]::Title($window) -and [Desk]::Class($window) -notin 'Progman', 'WorkerW', 'Shell_TrayWnd') { [void][Desk]::ShowWindow($window, 0) } }
Park

try {
 if ($Part -eq 'all') {
  # ---- Every preset on whole desktops, and each theme over the other wallpaper ----
  $desktops = foreach ($preset in @('all', 12), @('critical', 5), @('users', 3), @('costs', 2), @('analytics', 4), @('minimal', 2)) {
    foreach ($look in @('en', 'dark'), @('ar', 'dark'), @('en', 'light')) { , @($preset[0], $preset[1], $look[0], $look[1], $look[1]) }
  }
  $desktops += , @('all', 12, 'ar', 'light', 'light')
  foreach ($look in @('en', 'dark', 'light'), @('ar', 'dark', 'light'), @('en', 'light', 'dark')) { $desktops += , (@('all', 12) + $look) }
  foreach ($one in $desktops) {
    $layout, $count, $lang, $theme, $wall = $one
    Part "$layout, $lang, $theme, on a $wall wallpaper" {
    Wallpaper $wall
    Start-App @{ TOOLS_DEMO_LANG = $lang; TOOLS_DEMO_THEME = $theme; TOOLS_DEMO_WIDGETS_ON = $layout }
    $up = Wait-For { (Widgets).Count -eq $count } 60
    Check "$count widgets are on the desktop: $layout, $lang $theme on a $wall wallpaper" $up "$((Widgets).Count)"
    [void](Wait-For { @(Widgets | Where-Object { [Desk]::Title($_) -match '\d|[\u0660-\u0669]' }).Count -eq $count } 30)
    Start-Sleep -Seconds 2
    Shoot "desktop-$layout-$lang-$theme-on-$wall-wallpaper"
    if ($lang -eq 'en' -and $theme -eq 'dark' -and $wall -eq 'dark') {
      Check 'started for the widgets, the main window stays closed' ((Main-Windows).Count -eq 0) ((Main-Windows | ForEach-Object { [Desk]::Title($_) }) -join '; ')
      Check 'they did not take the focus' ((Widgets) -notcontains [Desk]::GetForegroundWindow())
      $styles = Widgets | ForEach-Object { [Desk]::GetWindowLongW($_, -20) }
      Check 'they are not on the taskbar or in Alt+Tab, and never take the focus' (@($styles | Where-Object { ($_ -band 0x80) -and ($_ -band 0x8000000) -and -not ($_ -band 0x40000) }).Count -eq $count)
      $boxes = @(); foreach ($w in Widgets) { $r = Box $w; $boxes += $r; Note "      $([Desk]::Title($w).Split(',')[0]): $($r.Left),$($r.Top) to $($r.Right),$($r.Bottom)" }
      $apart = Apart $boxes
      $left = ($boxes | ForEach-Object { $_.Left } | Measure-Object -Minimum).Minimum; $foot = ($boxes | ForEach-Object { $_.Bottom } | Measure-Object -Maximum).Maximum
      Check 'none stands on another, on the desktop''s icons or under the taskbar' ($apart -and $left -gt 200 -and $foot -le $screen[1] - 40) "apart: $apart, from $left on, down to $foot"
      if ($layout -eq 'all') { Check 'they have words for a screen reader' ([Desk]::Title((Named 'Users')) -like 'Users, All accounts: *K, *') ([Desk]::Title((Named 'Users'))) }
    }
    if ($layout -eq 'all' -and $theme -eq $wall) {
      # The exact figures under the pointer
      $rtl = $lang -eq 'ar'
      $names = $(if ($rtl) { @{ costs = 'التكاليف'; visits = 'زيارات الموقع'; cloud = 'استخدام Cloudflare'; videos = 'الأكثر مشاهدة' } } else { @{ costs = 'Costs'; visits = 'Site visits'; cloud = 'Cloudflare usage'; videos = 'Top videos' } })
      foreach ($spot in @(@('costs', 175, 160), @('visits', 190, 150), @('cloud', 150, 210), @('videos', 160, 300))) {
        Rest-On (Named $names[$spot[0]]) $spot[1] $spot[2] $rtl
        Shoot "hover-$($spot[0])-$lang-$theme"
      }
      Park
    }
    Stop-App
    }
  }

  # ---- Presets: the first start, the tray's submenu, and the person's own layout beside them ----
  Part 'presets' {
  Wallpaper 'dark'
  $board = Join-Path $env:RUNNER_TEMP 'first.json'
  Remove-Item $board -ErrorAction SilentlyContinue
  function Saved { Get-Content $board -Raw | ConvertFrom-Json }
  Start-App @{ TOOLS_DEMO_WIDGET_BOARD = $board; TOOLS_DEMO_WIDGETS_ON = '' } @()
  Check 'the first start puts Critical on the desktop' ((Wait-For { (Widgets).Count -eq 5 } 60) -and (Saved).Preset -eq 'Critical') "$((Widgets).Count) widgets, $((Saved).Preset)"
  Start-Sleep -Seconds 2
  Shoot 'first-start-en-dark'
  foreach ($window in Main-Windows) { [void][Desk]::PostMessageW($window, 0x10, [IntPtr]::Zero, [IntPtr]::Zero) }
  Start-Sleep -Seconds 2
  Open-Presets
  Check 'the tray menu has the presets in a submenu' ((Menus).Count -eq 2) "$((Menus).Count) menus"
  Shoot 'tray-presets-en-dark'
  [System.Windows.Forms.SendKeys]::SendWait('{ESC}{ESC}'); Start-Sleep -Milliseconds 600
  # Moved by a person: the preset becomes My layout
  $r = Box (Named 'Jobs'); $x = $r.Left + 205; $y = $r.Top + 122
  [Desk]::Move($x, $y); [Desk]::Down($x, $y)
  for ($i = 1; $i -le 20; $i++) { [Desk]::Move($x - 30 * $i, $y + 15 * $i); Start-Sleep -Milliseconds 25 }
  [Desk]::Up($x - 600, $y + 300); Start-Sleep -Milliseconds 900
  Park
  $mine = Places
  Check 'moving a widget makes it My layout' ((Saved).Preset -eq 'Mine' -and (Box (Named 'Jobs')).Left -lt $r.Left - 500) "$((Saved).Preset); $mine"
  Choose-Preset 5
  Check 'Minimal, chosen in the tray, has two widgets' ((Wait-For { (Widgets).Count -eq 2 } 10) -and (Saved).Preset -eq 'Minimal') "$((Widgets).Count) widgets, $((Saved).Preset)"
  Choose-Preset 6
  Check 'My layout, chosen again, is as it was left' ((Wait-For { (Widgets).Count -eq 5 } 10) -and (Places) -eq $mine) (Places)
  Open-Presets
  Shoot 'tray-presets-my-layout-en-dark'
  [System.Windows.Forms.SendKeys]::SendWait('{ESC}{ESC}'); Start-Sleep -Milliseconds 600
  Choose-Preset 2
  [void](Wait-For { (Widgets).Count -eq 3 } 10)
  $users = Places
  Stop-App
  # How often they update, set while it is closed, is not a preset's to change
  $saved = Saved; $saved.Pace = 'Manual'; Set-Content $board ($saved | ConvertTo-Json -Depth 9)
  Start-App @{ TOOLS_DEMO_WIDGET_BOARD = $board }
  Check 'after a restart the preset is the same' ((Wait-For { (Widgets).Count -eq 3 } 60) -and (Places) -eq $users -and (Saved).Preset -eq 'Users') "$((Saved).Preset); $(Places)"
  Start-Sleep -Seconds 2
  Choose-Preset 6
  Check 'and My layout is still beside it' ((Wait-For { (Widgets).Count -eq 5 } 10) -and (Places) -eq $mine) (Places)
  Check 'a preset leaves how often they update alone' ((Saved).Pace -eq 'Manual') "$((Saved).Pace)"
  Stop-App
  }

  # ---- Which monitor they are on, on a desktop that stands for two ----
  Part 'two screens' {
  Wallpaper 'dark'
  $script:screensFile = Join-Path $env:RUNNER_TEMP 'screens.txt'
  # The wallpaper once for each half, and a line where one monitor ends
  $wall = [System.Drawing.Image]::FromFile((Join-Path $frames 'wallpaper-dark.png'))
  $both = [System.Drawing.Bitmap]::new($screen[0], $screen[1]); $canvas = [System.Drawing.Graphics]::FromImage($both); $half = [int]($screen[0] / 2)
  foreach ($at in 0, 1) { $canvas.DrawImage($wall, [System.Drawing.Rectangle]::new($at * $half, 0, $half, $screen[1]), [int]($wall.Width / 4), 0, [int]($wall.Width / 2), $wall.Height, [System.Drawing.GraphicsUnit]::Pixel) }
  $canvas.FillRectangle([System.Drawing.Brushes]::Black, $half - 6, 0, 12, $screen[1])
  $canvas.Dispose(); $wall.Dispose()
  $path = Join-Path $env:RUNNER_TEMP 'two-screens.png'; $both.Save($path, [System.Drawing.Imaging.ImageFormat]::Png); $both.Dispose()
  [void][Desk]::SystemParametersInfoW(20, 0, $path, 3); Start-Sleep -Milliseconds 1500
  $board = Join-Path $env:RUNNER_TEMP 'screens.json'
  function Saved { Get-Content $board -Raw | ConvertFrom-Json }
  foreach ($lang in 'en', 'ar') {
    # In Arabic with their places locked: that is for dragging, not for a choice of a screen
    Set-Content $board $(if ($lang -eq 'ar') { '{"Widgets":[],"Locked":true}' } else { '{"Widgets":[]}' })
    Screens
    Start-App @{ TOOLS_DEMO_PAGE = 'widgets'; TOOLS_DEMO_LANG = $lang; TOOLS_DEMO_WIDGETS_ON = 'critical'; TOOLS_DEMO_WIDGET_BOARD = $board; TOOLS_DEMO_SCREENS = $script:screensFile } @()
    [void](Wait-For { (Main-Windows).Count -gt 0 -and (Widgets).Count -eq 5 } 60); Start-Sleep -Seconds 4
    $main = (Main-Windows)[0]
    [void][Desk]::SetWindowPos($main, [IntPtr]::Zero, 20, 20, 1230, 1340, 0); [void][Desk]::SetForegroundWindow($main); Start-Sleep -Seconds 2
    Check "$lang, two screens: they begin on the main one" ((On-Half 0) -eq 5) (Places)
    $first = Places
    Shoot "screens-page-$lang-dark"
    $r = Box $main
    if ($lang -eq 'en') {
      # The second monitor in the page's picture
      Click ($r.Left + 8 + 535) ($r.Top + 31 + 337)
    } else {
      Open-Screens
      Check 'the tray menu has the screens in a submenu' ((Menus).Count -eq 2) "$((Menus).Count) menus"
      Shoot "screens-tray-$lang-dark"
      [System.Windows.Forms.SendKeys]::SendWait('{DOWN 2}{ENTER}')
    }
    $there = Wait-For { (On-Half 1) -eq 5 } 10
    Start-Sleep -Seconds 1; Park; Start-Sleep -Seconds 1
    Check "$lang, the second one chosen: all are there, and the preset is the same" ($there -and (Saved).Preset -eq 'Critical' -and (Saved).Screen -eq 'side') "$((Saved).Preset), $((Saved).Screen); $(Places)"
    Check "$lang, as large as its scaling asks, and apart" ((Apart @(Widgets | ForEach-Object { Box $_ }) 125) -and @(Widgets | Where-Object { $r2 = Box $_; [math]::Abs($r2.Right - $r2.Left - 610) -le 3 }).Count -eq 5) (Places)
    Shoot "screens-on-the-second-$lang-dark"
    $second = Places
    if ($lang -eq 'en') {
      # The button under the choices
      Click ($r.Left + 8 + 765) ($r.Top + 31 + 404)
      $numbers = { @([Desk]::All() | Where-Object { [Desk]::Class($_) -eq 'Static' -and [Desk]::IsWindowVisible($_) -and [Desk]::Owner($_) -eq $script:app.Id }) }
      Check 'a number is on each screen' (Wait-For { (& $numbers).Count -eq 2 } 3) ((& $numbers | ForEach-Object { [Desk]::Title($_) }) -join ', ')
      Start-Sleep -Milliseconds 700; Shoot "screens-numbers-$lang-dark"
      Check 'and gone after a moment' (Wait-For { (& $numbers).Count -eq 0 } 5)
    }
    [void][Desk]::SetWindowPos($main, [IntPtr]::Zero, 20, 900, 1230, 500, 0)
    [void][Desk]::PostMessageW($main, 0x10, [IntPtr]::Zero, [IntPtr]::Zero); Start-Sleep -Seconds 2
    Screens $false
    $guests = Wait-For { (On-Half 0) -eq 5 } 10; Start-Sleep -Seconds 1
    Check "$lang, unplugged: they are on the main screen, and the choice is kept" ($guests -and (Places) -eq $first -and (Saved).Screen -eq 'side') "$((Saved).Screen); $(Places)"
    Shoot "screens-unplugged-$lang-dark"
    Screens
    [void](Wait-For { (On-Half 1) -eq 5 } 10); Start-Sleep -Seconds 1
    Check "$lang, back again: each is where it was on the second" ((Places) -eq $second) (Places)
    # One alone, from its own menu
    $r = Box (Named $(if ($lang -eq 'ar') { 'المهام' } else { 'Jobs' }))
    [Desk]::Move($r.Left + 300, $r.Top + 140); Start-Sleep -Milliseconds 500; [Desk]::Right($r.Left + 300, $r.Top + 140); [void](Wait-For { (Menus).Count -eq 1 } 5); Start-Sleep -Milliseconds 400
    [System.Windows.Forms.SendKeys]::SendWait('{UP 7}{ENTER}'); [void](Wait-For { (Menus).Count -eq 2 } 5); Start-Sleep -Milliseconds 500
    Shoot "screens-menu-$lang-dark"
    [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
    $alone = Wait-For { (On-Half 0) -eq 1 } 10; Start-Sleep -Seconds 1; Park
    Check "$lang, one widget sent to the first screen: that one only, and it is My layout now" ($alone -and (On-Half 1) -eq 4 -and (Saved).Preset -eq 'Mine') "$((Saved).Preset); $(Places)"
    Start-Sleep -Seconds 1; Shoot "screens-one-moved-$lang-dark"
    Stop-App
  }
  }
  $env:TOOLS_DEMO_PAGE = $null; $env:TOOLS_DEMO_SCREENS = $null

  # ---- Behind the other windows, and Show desktop ----
  Part 'other windows and Show desktop' {
  Wallpaper 'dark'
  Start-App @{}
  [void](Wait-For { (Widgets).Count -eq 3 } 60)
  Start-Sleep -Seconds 3
  Start-Process explorer.exe $env:USERPROFILE
  [void](Wait-For { [Desk]::All() | Where-Object { [Desk]::Class($_) -eq 'CabinetWClass' -and [Desk]::IsWindowVisible($_) } } 20)
  Start-Sleep -Seconds 2
  $explorer = [Desk]::All() | Where-Object { [Desk]::Class($_) -eq 'CabinetWClass' } | Select-Object -First 1
  if ($explorer) {
    $visits = Box (Named 'Site visits')
    # Over part of the users and the visits
    [void][Desk]::SetWindowPos($explorer, [IntPtr]::Zero, $visits.Left - 1000, 180, 1250, 760, 0)
    [void][Desk]::SetForegroundWindow($explorer)
    Start-Sleep -Seconds 2
    $x = $visits.Left + 100; $y = $visits.Top + 60
    Check 'an ordinary window covers them' ([Desk]::At($x, $y) -eq $explorer) ([Desk]::Class([Desk]::At($x, $y)))
    Shoot 'desktop-en-dark-with-a-window'
    [Desk]::Move($visits.Right - 60, $visits.Bottom - 60); Start-Sleep -Milliseconds 300
    [Desk]::Down($visits.Right - 60, $visits.Bottom - 60); [Desk]::Up($visits.Right - 60, $visits.Bottom - 60)
    Start-Sleep -Seconds 1
    Check 'a click on one leaves the other window in front, with the focus' ([Desk]::At($x, $y) -eq $explorer -and [Desk]::GetForegroundWindow() -eq $explorer) ([Desk]::Class([Desk]::GetForegroundWindow()))
    Park
    $shell = New-Object -ComObject Shell.Application
    $shell.ToggleDesktop()
    Start-Sleep -Seconds 2
    $on = @(Widgets | Where-Object { $r = Box $_; [Desk]::At([int](($r.Left + $r.Right) / 2), [int](($r.Top + $r.Bottom) / 2)) -eq $_ }).Count
    Check 'Show desktop (what Win+D does) leaves them on show' ($on -eq 3) "$on of 3; in front is $([Desk]::Class([Desk]::GetForegroundWindow()))"
    Shoot 'show-desktop-en-dark'
    $shell.ToggleDesktop()
    Start-Sleep -Seconds 2
    [void][Desk]::SetForegroundWindow($explorer)
    Start-Sleep -Seconds 2
    Check 'after it they go behind the other window again' ([Desk]::At($x, $y) -eq $explorer) ([Desk]::Class([Desk]::At($x, $y)))
    # A window over the whole screen: nobody can see them, so nothing is asked for them until it goes
    [void][Desk]::ShowWindow($explorer, 3)
    Check 'covered by a full window, they rest' (Unseen 'Covered') ([Desk]::Title((Hub)))
    [void][Desk]::PostMessageW($explorer, 0x10, [IntPtr]::Zero, [IntPtr]::Zero)
    Check 'in sight again, they go on' (Unseen 'None') ([Desk]::Title((Hub)))
    # What Windows says when the computer is locked, and when it is opened again
    [void][Desk]::PostMessageW((Hub), 0x2B1, [IntPtr]7, [IntPtr]::Zero)
    Check 'told that the computer is locked, they rest' (Unseen 'Locked') ([Desk]::Title((Hub)))
    [void][Desk]::PostMessageW((Hub), 0x2B1, [IntPtr]8, [IntPtr]::Zero)
    Check 'told that it is open again, they go on' (Unseen 'None') ([Desk]::Title((Hub)))
  } else { Check 'a window of another program opened' $false }
  }

  # ---- The pointer: the buttons, the menu, dragging ----
  Part 'the pointer' {
  $users = Named 'Users'; $r = Box $users
  [Desk]::Move($r.Left + 200, $r.Top + 120); Start-Sleep -Milliseconds 300; [Desk]::Move($r.Left + 205, $r.Top + 122); Start-Sleep -Seconds 1
  Shoot 'pointer-over-en-dark'
  [Desk]::Right($r.Left + 205, $r.Top + 122); Start-Sleep -Seconds 1
  Check 'the right button opens a menu' ([bool]([Desk]::All() | Where-Object { [Desk]::Class($_) -eq '#32768' -and [Desk]::IsWindowVisible($_) }))
  Shoot 'menu-en-dark'
  # Its last submenu: how often they update
  [System.Windows.Forms.SendKeys]::SendWait('{DOWN 6}{RIGHT}'); Start-Sleep -Milliseconds 900
  Check 'its submenus open with the keyboard' (@([Desk]::All() | Where-Object { [Desk]::Class($_) -eq '#32768' -and [Desk]::IsWindowVisible($_) }).Count -eq 2)
  Shoot 'menu-update-en-dark'
  [System.Windows.Forms.SendKeys]::SendWait('{ESC}{ESC}'); Start-Sleep -Milliseconds 700
  $fromX = $r.Left + 205; $fromY = $r.Top + 122
  [Desk]::Move($fromX, $fromY); [Desk]::Down($fromX, $fromY)
  # Left by 600, and up to a few pixels from the top edge's margin: it snaps to it
  for ($i = 1; $i -le 20; $i++) { [Desk]::Move($fromX - 30 * $i, $fromY + [int]($i / 3)); Start-Sleep -Milliseconds 25 }
  [Desk]::Up($fromX - 600, $fromY + 6); Start-Sleep -Milliseconds 800
  $moved = Box $users
  Check 'dragging moves it, and it snaps to the margin' ([math]::Abs($moved.Left - ($r.Left - 600)) -le 16 -and $moved.Top -eq $r.Top) "$($r.Left),$($r.Top) to $($moved.Left),$($moved.Top)"
  Park; Start-Sleep -Seconds 1
  Shoot 'dragged-en-dark'
  }

  # ---- The tray, and quitting from it ----
  Part 'the tray' {
  Check 'its icon is in the tray' ([Desk]::TrayIcon((Hub), 1))
  [Desk]::Move($screen[0] - 260, $screen[1] - 60); Start-Sleep -Milliseconds 300
  [void][Desk]::PostMessageW((Hub), 0x8002, [IntPtr]::Zero, [IntPtr]0x7B); Start-Sleep -Seconds 1
  Shoot 'tray-menu-en-dark'
  $r = Box ([Desk]::All() | Where-Object { [Desk]::Class($_) -eq '#32768' -and [Desk]::IsWindowVisible($_) } | Select-Object -First 1)
  Check 'the menu is dark on a dark Windows' ([Desk]::Brightness($r.Right - 12, $r.Top + 12) -lt 90) "$([Desk]::Brightness($r.Right - 12, $r.Top + 12)) of 255"
  [System.Windows.Forms.SendKeys]::SendWait('{UP}{ENTER}')
  $ended = Wait-For { $script:app.HasExited } 20
  Check 'Quit in the tray menu ends the app and takes the widgets away' ($ended -and (Widgets).Count -eq 0)
  Stop-App
  }

  # ---- With the main window: closing it leaves them, the tray brings it back ----
  Part 'the main window' {
  Start-App @{ TOOLS_DEMO_PAGE = 'widgets'; TOOLS_DEMO_WIDGETS_ON = 'critical' } @()
  $open = Wait-For { (Main-Windows).Count -gt 0 -and (Widgets).Count -eq 5 } 60
  Check 'started by a person, the window opens with the widgets' $open
  Start-Sleep -Seconds 4
  $main = (Main-Windows)[0]
  [void][Desk]::SetWindowPos($main, [IntPtr]::Zero, 420, 130, 1416, 1119, 0); Start-Sleep -Seconds 2
  Shoot 'tools-widgets-page-en-dark'
  # Its Use button under Minimal
  $r = Box $main; $x = $r.Left + 8 + 780; $y = $r.Top + 31 + 672
  [void][Desk]::SetForegroundWindow($main); [Desk]::Move($x, $y); Start-Sleep -Milliseconds 400; [Desk]::Down($x, $y); Start-Sleep -Milliseconds 80; [Desk]::Up($x, $y)
  Check 'a preset chosen on the page is on the desktop' (Wait-For { (Widgets).Count -eq 2 } 10) "$((Widgets).Count) widgets"
  Start-Sleep -Seconds 1; Shoot 'tools-widgets-page-minimal-en-dark'
  [void][Desk]::PostMessageW($main, 0x10, [IntPtr]::Zero, [IntPtr]::Zero); Start-Sleep -Seconds 3
  Check 'closing the main window leaves the widgets and the app' (-not $script:app.HasExited -and (Widgets).Count -eq 2 -and -not [Desk]::IsWindowVisible($main)) "ended: $($script:app.HasExited), widgets: $((Widgets).Count), window: $([Desk]::IsWindowVisible($main))"
  Shoot 'main-window-closed-en-dark'
  if (-not $script:app.HasExited) {
    [void][Desk]::PostMessageW((Hub), 0x8002, [IntPtr]::Zero, [IntPtr]0x400)
    Check 'the tray icon brings the window back' (Wait-For { [Desk]::IsWindowVisible($main) } 10)
  }
  Stop-App
  $env:TOOLS_DEMO_PAGE = $null
  }

  # ---- How often they update, in the app's settings ----
  Part 'the settings' {
  foreach ($lang in 'en', 'ar') {
    Start-App @{ TOOLS_DEMO_PAGE = 'settings'; TOOLS_DEMO_SETTINGS = 'widgets'; TOOLS_DEMO_LANG = $lang } @()
    [void](Wait-For { (Main-Windows).Count -gt 0 -and (Widgets).Count -eq 3 } 60); Start-Sleep -Seconds 4
    $main = (Main-Windows)[0]
    [void][Desk]::SetWindowPos($main, [IntPtr]::Zero, 420, 130, 1400, 1080, 0); [void][Desk]::SetForegroundWindow($main); Start-Sleep -Seconds 2
    $r = Box $main
    $x = $(if ($lang -eq 'ar') { $r.Right - 8 - 430 } else { $r.Left + 8 + 430 })
    [Desk]::Move($x, $r.Top + 31 + 252); Start-Sleep -Milliseconds 400
    [Desk]::Down($x, $r.Top + 31 + 252); Start-Sleep -Milliseconds 80; [Desk]::Up($x, $r.Top + 31 + 252); Start-Sleep -Seconds 2
    Shoot "tools-settings-$lang-dark"
    Stop-App
  }
  $env:TOOLS_DEMO_PAGE = $null; $env:TOOLS_DEMO_SETTINGS = $null
  }

  # ---- Arabic: the page beside its widgets, and the menu ----
  Part 'Arabic' {
  Start-App @{ TOOLS_DEMO_PAGE = 'widgets'; TOOLS_DEMO_LANG = 'ar'; TOOLS_DEMO_WIDGETS_ON = 'critical' } @()
  [void](Wait-For { (Main-Windows).Count -gt 0 -and (Widgets).Count -eq 5 } 60); Start-Sleep -Seconds 4
  [void][Desk]::SetWindowPos((Main-Windows)[0], [IntPtr]::Zero, 420, 130, 1416, 1119, 0); Start-Sleep -Seconds 2
  Shoot 'tools-widgets-page-ar-dark'
  $r = Box (Named 'المهام')
  [Desk]::Move($r.Left + 240, $r.Top + 122); Start-Sleep -Milliseconds 500
  [Desk]::Right($r.Left + 240, $r.Top + 122); Start-Sleep -Seconds 1
  Shoot 'menu-ar-dark'
  [System.Windows.Forms.SendKeys]::SendWait('{ESC}'); Start-Sleep -Milliseconds 600
  Open-Presets
  Shoot 'tray-presets-ar-dark'
  [System.Windows.Forms.SendKeys]::SendWait('{ESC}{ESC}'); Start-Sleep -Milliseconds 600
  Stop-App
  $env:TOOLS_DEMO_PAGE = $null
  }

  # ---- Locked, with clicks going through ----
  Part 'locked, and on top' {
  $board = Join-Path $env:RUNNER_TEMP 'widgets.json'
  Set-Content $board '{"Widgets":[{"Kind":"Users","Size":"Small"},{"Kind":"Visits","Size":"Large"},{"Kind":"Costs","Size":"Large"}],"Locked":true,"ClickThrough":true}'
  Start-App @{ TOOLS_DEMO_WIDGET_BOARD = $board }
  [void](Wait-For { (Widgets).Count -eq 3 } 60); Start-Sleep -Seconds 3
  $r = Box (Named 'Costs')
  $under = [Desk]::At($r.Left + 200, $r.Top + 200)
  Check 'locked with click-through, a click reaches the desktop' ((Widgets) -notcontains $under) ([Desk]::Class($under))
  Shoot 'sizes-en-dark'
  Check 'their places are saved' ((Get-Content $board -Raw) -match '"FromRight": true')
  Stop-App
  Set-Content $board '{"Widgets":[{"Kind":"Users"},{"Kind":"Visits"},{"Kind":"Costs"}],"OnTop":true,"Pace":"Manual"}'
  Start-App @{ TOOLS_DEMO_WIDGET_BOARD = $board }
  [void](Wait-For { (Widgets).Count -eq 3 } 60); Start-Sleep -Seconds 2
  Check 'Keep on top puts them over the other windows' (@(Widgets | Where-Object { [Desk]::GetWindowLongW($_, -20) -band 8 }).Count -eq 3)
  Stop-App
  }
 }

  # ---- Scaling, changed while they are on the desktop ----
  Part 'scaling' {
  Start-App @{}
  [void](Wait-For { (Widgets).Count -eq 3 } 60); Start-Sleep -Seconds 2
  $first = (Widgets | ForEach-Object { $r = Box $_; "$($r.Left),$($r.Top)" } | Sort-Object) -join '; '
  foreach ($percent in 125, 150, 175, 200) {
    $error1 = [Desk]::Scale($percent)
    if ($error1 -ne 0) { Note "SKIP  scaling to $percent% is not possible on this runner (answer $error1)"; continue }
    Start-Sleep -Seconds 4
    $boxes = Widgets | ForEach-Object { Box $_ }
    # The panel and its shadow: 464 + 24 effective pixels wide
    $right = @($boxes | Where-Object { [math]::Abs(($_.Right - $_.Left) - 488 * $percent / 100) -le 2 }).Count
    Check "at $percent% they grow with it and stay on the screen" ($right -eq 3 -and @($boxes | Where-Object { $_.Right -gt $screen[0] -or $_.Left -lt 0 -or $_.Bottom -gt $screen[1] }).Count -eq 0) (($boxes | ForEach-Object { "$($_.Left),$($_.Top) $($_.Right - $_.Left)x$($_.Bottom - $_.Top)" }) -join '; ')
    Check "at $percent% none stands on another" (Apart $boxes $percent)
    Shoot "scaling-$percent-en-dark"
  }
  if ([Desk]::Scale(100) -eq 0) {
    Start-Sleep -Seconds 4
    $after = (Widgets | ForEach-Object { $r = Box $_; "$($r.Left),$($r.Top)" } | Sort-Object) -join '; '
    Check 'back at 100% each is where it was' ($after -eq $first) "$first, then $after"
  }
  Stop-App
  }

  # ---- A preset while the scaling changes: it stays, laid out again for the room there is ----
  foreach ($one in @('all', 12), @('critical', 5)) {
    $preset, $whole = $one
    Part "scaling, $preset" {
    if ([Desk]::Scale(125) -ne 0) { Note 'SKIP  scaling is not possible here'; return }
    [void][Desk]::Scale(100); Start-Sleep -Seconds 2
    Start-App @{ TOOLS_DEMO_WIDGETS_ON = $preset }
    [void](Wait-For { (Widgets).Count -eq $whole } 60); Start-Sleep -Seconds 2
    $first = Places
    Shoot "scaling-$preset-100-en-dark"
    foreach ($percent in 125, 150, 175) {
      if ([Desk]::Scale($percent) -ne 0) { Note "SKIP  scaling to $percent% is not possible on this runner"; continue }
      Start-Sleep -Seconds 4
      $boxes = @(Widgets | ForEach-Object { Box $_ })
      $inside = @($boxes | Where-Object { $_.Left -ge 0 -and $_.Top -ge 0 -and $_.Right -le $screen[0] -and $_.Bottom -le $screen[1] - 40 * $percent / 100 }).Count
      # Critical always has room for all of its own here; All leaves out the least important ones when it must
      Check "$preset at $percent%: $($boxes.Count) of $whole, inside the screen and apart" ($inside -eq $boxes.Count -and (Apart $boxes $percent) -and $boxes.Count -ge $(if ($preset -eq 'all' -and $percent -gt 125) { 6 } else { $whole })) (Places)
      Shoot "scaling-$preset-$percent-en-dark"
    }
    [void][Desk]::Scale(100); Start-Sleep -Seconds 4
    Check "$preset back at 100% is whole again, each where it was" ((Places) -eq $first) (Places)
    Stop-App
    }
  }
} finally {
  Stop-App
}
Note "$($script:failed) checks failed"
if ($script:failed) { exit 1 }
