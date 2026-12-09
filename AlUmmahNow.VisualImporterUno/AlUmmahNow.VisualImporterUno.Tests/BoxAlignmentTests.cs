using AlUmmahNow.VisualImporterUno.Shell;
using FluentAssertions;
using Microsoft.UI.Xaml;
using Xunit;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>
/// A text box given an alignment of its own after Uno has laid it out (the channel box in Arabic, Tools #153). A TextBox
/// can't be created in this test host, so this checks the assignments the box gets.
/// </summary>
public sealed class BoxAlignmentTests
{
    [Fact]
    public void Start_on_a_box_at_its_default_goes_through_another_value_so_the_box_is_laid_out_again()
    {
        // Left is the default and the same value as Start: Start alone would change nothing
        BoxAlignment.Steps(local: null, current: TextAlignment.Left, wanted: TextAlignment.Start)
            .Should().Equal(TextAlignment.Right, TextAlignment.Start);
        BoxAlignment.Steps(local: null, current: TextAlignment.Right, wanted: TextAlignment.Right)
            .Should().Equal(TextAlignment.Left, TextAlignment.Right);
    }

    [Fact]
    public void A_different_value_is_set_once_and_one_already_set_is_left_alone()
    {
        BoxAlignment.Steps(local: TextAlignment.Start, current: TextAlignment.Start, wanted: TextAlignment.Right)
            .Should().Equal(TextAlignment.Right);
        BoxAlignment.Steps(local: TextAlignment.Start, current: TextAlignment.Start, wanted: TextAlignment.Start).Should().BeEmpty();
    }
}
