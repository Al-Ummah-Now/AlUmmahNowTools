using System.Runtime.InteropServices;

namespace AlUmmahNow.ToolsCore;

public static class AppLanguage
{
    public const string Device = "device";

    public static string Resolve(string choice, string? primary)
    {
        if (choice is "en" or "ar") return choice;
        return string.Equals(primary?.Split('-', '_', '.', '@', ':')[0], "ar", StringComparison.OrdinalIgnoreCase) ? "ar" : "en";
    }

    // Read the OS, independent of the UI culture the shell overrides for resource lookup.
    public static string? Primary()
    {
        if (OperatingSystem.IsWindows())
        {
            const uint name = 8; // MUI_LANGUAGE_NAME
            uint length = 0;
            GetUserPreferredUILanguages(name, out _, null, ref length);
            var languages = new char[length];
            return length > 0 && GetUserPreferredUILanguages(name, out _, languages, ref length)
                ? new string(languages).Split('\0')[0] : null;
        }
        if (OperatingSystem.IsMacOS())
        {
            var list = CFLocaleCopyPreferredLanguages();
            if (list == IntPtr.Zero) return null;
            try
            {
                if (CFArrayGetCount(list) == 0) return null;
                var buffer = new byte[256];
                return CFStringGetCString(CFArrayGetValueAtIndex(list, 0), buffer, buffer.Length, 0x08000100)
                    ? System.Text.Encoding.UTF8.GetString(buffer).TrimEnd('\0') : null;
            }
            finally { CFRelease(list); }
        }
        return new[] { "LANGUAGE", "LC_ALL", "LC_MESSAGES", "LANG" }
            .Select(Environment.GetEnvironmentVariable).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetUserPreferredUILanguages(uint flags, out uint count, [Out] char[]? names, ref uint length);

    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    [DllImport(CoreFoundation)] private static extern IntPtr CFLocaleCopyPreferredLanguages();
    [DllImport(CoreFoundation)] private static extern nint CFArrayGetCount(IntPtr list);
    [DllImport(CoreFoundation)] private static extern IntPtr CFArrayGetValueAtIndex(IntPtr list, nint index);
    [DllImport(CoreFoundation)] [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CFStringGetCString(IntPtr value, [Out] byte[] bytes, nint length, uint encoding);
    [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr value);
}
