using System.Globalization;
using AlUmmahNow.VisualImporterUno.Shell;
using AlUmmahNow.VisualImporterUno.ViewModels;
using FluentAssertions;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>The folder scanner's problems as staff see them: a plain reason, never the exception text.</summary>
[Collection("CultureSensitive")]
public sealed class ScannerProblemTests
{
    private const string NotActive = "Failed to get sessions: The 'InvokeCoreAsync' method cannot be called if the connection is not active";

    private static void WithCulture(string name, Action test)
    {
        var culture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = new CultureInfo(name);
            test();
        }
        finally
        {
            CultureInfo.CurrentUICulture = culture;
        }
    }

    [Theory]
    [InlineData(NotActive)]
    [InlineData("Failed to get sessions: Not connected to FileScan service")]
    [InlineData("Failed to start watch: Invocation canceled due to the underlying connection being closed.")]
    public void A_dropped_connection_is_not_listed(string technical)
    {
        ScannerProblem.IsLostConnection(technical).Should().BeTrue("the scanner card shows the connection and Tools reconnects by itself");
    }

    [Fact]
    public void Other_errors_are_listed_with_a_plain_reason()
    {
        ScannerProblem.IsLostConnection("Failed to start scan: Access to the path '/Volumes/Media' is denied.").Should().BeFalse();
        ScannerProblem.IsLostConnection(null).Should().BeFalse();
        ScannerProblem.Reason(null).Should().BeNull();
        ScannerProblem.Reason(" ").Should().BeNull();
    }

    [Theory]
    [InlineData("en-US", "Failed to start scan: Access to the path '/Volumes/Media' is denied.", "The folder scanner answered with an error. Tools keeps the details in its log.")]
    [InlineData("en-US", "Failed to get scan status: Server timeout (30000.00ms) elapsed without receiving a message from the server.", "The folder scanner didn’t answer in time. Try again.")]
    [InlineData("ar", "Failed to start scan: Access to the path '/Volumes/Media' is denied.", "ردّ فاحص المجلدات بخطأ، وتحفظ الأدوات تفاصيله في سجلها.")]
    [InlineData("ar", "The operation has timed out.", "لم يردّ فاحص المجلدات في الوقت المحدد. أعد المحاولة.")]
    public void The_reason_is_localized_and_never_the_exception_text(string culture, string technical, string shown)
    {
        WithCulture(culture, () =>
        {
            var reason = ScannerProblem.Reason(technical);
            reason.Should().Be(shown);
            reason.Should().NotContain("Failed").And.NotContain("Volumes").And.NotContain("Exception");
        });
    }
}
