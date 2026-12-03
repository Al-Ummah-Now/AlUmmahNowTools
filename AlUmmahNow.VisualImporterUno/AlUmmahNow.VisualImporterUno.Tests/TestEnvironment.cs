using System.IO;
using System.Runtime.CompilerServices;
using AlUmmahNow.VisualImporterUno.Shell;
using Windows.ApplicationModel.Resources;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>
/// The process-wide state every test shares, set once before the first test of any class runs. Uno's ResourceLoader reads its
/// sources (the assemblies it looks strings up in, the language it answers in) on its first use and keeps them: set up by one
/// test class, the strings were only there when that class happened to run before any other that asked for a string (xunit does
/// not order classes), and otherwise every key came back as itself ("ImportError_unexpected") for the rest of the run.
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
    }
}
