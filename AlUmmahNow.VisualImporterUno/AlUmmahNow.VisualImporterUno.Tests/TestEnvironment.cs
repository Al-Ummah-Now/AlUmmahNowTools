using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using AlUmmahNow.VisualImporterUno.Shell;
using Windows.ApplicationModel.Resources;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>
/// The process-wide state every test shares, set once before the first test of any class runs. Uno's ResourceLoader and its
/// language are process-wide, and only ImportLinesTests used to set them up (and put them back afterwards), while other classes
/// expected the resource keys themselves. xunit does not order classes, so whether a string was a text or its key depended on
/// which class ran when; in the runs that went wrong every ImportLinesTests string was its key ("ImportError_unexpected").
/// Now every test reads real strings, in the language it sets (English when it sets none).
/// </summary>
internal static class TestEnvironment
{
    [ModuleInitializer]
    internal static void Configure()
    {
        // ResourceLoader reads language settings before a desktop host exists in the test process
        Uno.WinRTFeatureConfiguration.ApplicationData.ApplicationDataPathOverride =
            Path.Combine(Path.GetTempPath(), "AlUmmahNow.VisualImporterUno.Tests", Guid.NewGuid().ToString("N"));
        // The app's strings live in its own assembly, not in the test host's
        ResourceLoader.AddLookupAssembly(typeof(Loc).Assembly);
        // The language of a string is the thread's UI culture (what the tests set), not the app's saved language choice
        Uno.WinRTFeatureConfiguration.ResourceLoader.UsePrimaryLanguageOverride = false;
        // A test that sets no language reads English, whatever the machine it runs on is set to
        CultureInfo.DefaultThreadCurrentUICulture = new CultureInfo("en-US");
    }
}
