using AlUmmahNow.ToolsCore.Widgets;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

public class WidgetPresetTests
{
    private const WidgetSize S = WidgetSize.Small, M = WidgetSize.Medium, L = WidgetSize.Large;

    // The owner's: 2560 x 1440 at 100%, the taskbar 48 at the bottom
    private static readonly ScreenArea Owners = Screen(2560, 1440, 1);
    private static readonly ScreenArea Tiny = Screen(1920, 1080, 2);

    private static ScreenArea Screen(int width, int height, double scale) => new("main", new PixelBox(0, 0, width, height - (int)(48 * scale)), scale, true);

    private static IReadOnlyList<PixelBox> Boxes(IReadOnlyList<WidgetEntry> entries, ScreenArea screen) =>
        WidgetPlacer.Lay(entries.Select(e => (e.Size, e.Spot, (PixelBox?)null)).ToList(), [screen]).Select(b => b!.Value).ToList();

    private static List<WidgetKind> Kinds(WidgetPreset preset) => WidgetPresets.Of(preset).Select(w => w.Kind).ToList();

    // ---- What they have ----

    [Fact]
    public void All_has_every_widget() => Assert.Equal(Enum.GetValues<WidgetKind>(), Kinds(WidgetPreset.All).Order());

    [Theory]
    [InlineData(WidgetPreset.Critical, new[] { WidgetKind.Attention, WidgetKind.Health, WidgetKind.Costs, WidgetKind.Jobs, WidgetKind.Live })]
    [InlineData(WidgetPreset.Users, new[] { WidgetKind.Users, WidgetKind.Newsletter, WidgetKind.Visits })]
    [InlineData(WidgetPreset.Costs, new[] { WidgetKind.Costs, WidgetKind.Cloud })]
    [InlineData(WidgetPreset.Analytics, new[] { WidgetKind.Visits, WidgetKind.Playback, WidgetKind.Content, WidgetKind.Videos })]
    [InlineData(WidgetPreset.Minimal, new[] { WidgetKind.Attention, WidgetKind.Health })]
    public void Each_has_its_own(WidgetPreset preset, WidgetKind[] kinds) => Assert.Equal(kinds, Kinds(preset));

    [Fact]
    public void None_is_empty_or_the_same_as_another_and_none_has_a_widget_twice()
    {
        Assert.All(WidgetPresets.Ready, p => Assert.Equal(Kinds(p).Distinct(), Kinds(p)));
        Assert.All(WidgetPresets.Ready, p => Assert.NotEmpty(Kinds(p)));
        Assert.Equal(WidgetPresets.Ready.Count, WidgetPresets.Ready.Select(p => string.Join(",", Kinds(p).Order())).Distinct().Count());
        Assert.DoesNotContain(WidgetPreset.Mine, WidgetPresets.Ready);
    }

    /// <summary>Today's cost beside the budget is only in the large one.</summary>
    [Fact]
    public void Critical_shows_todays_cost() => Assert.Contains((WidgetKind.Costs, L), WidgetPresets.Of(WidgetPreset.Critical));

    // ---- Where they stand ----

    [Fact]
    public void On_the_owners_screen_every_widget_has_its_full_size()
    {
        foreach (var preset in WidgetPresets.Ready)
            Assert.Equal(WidgetPresets.Of(preset), WidgetPresets.On(preset, Owners).Select(e => (e.Kind, e.Size)));
        // Four full columns of five rows
        var boxes = Boxes(WidgetPresets.On(WidgetPreset.All, Owners), Owners);
        Assert.Equal((2560 - 24 - 4 * 464 - 3 * 16, 24, 24 + 5 * 224 + 4 * 16), (boxes.Min(b => b.X), boxes.Min(b => b.Y), boxes.Max(b => b.Bottom)));
    }

    public static TheoryData<int, int, double> Screens()
    {
        var data = new TheoryData<int, int, double>();
        foreach (var (width, height) in new[] { (2560, 1440), (1920, 1080), (3840, 2160), (1440, 2560), (1366, 768), (3440, 1440) })
            foreach (var scale in new[] { 1, 1.25, 1.5, 1.75, 2 }) data.Add(width, height, scale);
        return data;
    }

    [Theory]
    [MemberData(nameof(Screens))]
    public void They_stay_on_the_screen_apart_and_off_the_icons(int width, int height, double scale)
    {
        var screen = Screen(width, height, scale);
        foreach (var preset in WidgetPresets.Ready)
            foreach (var iconsAtRight in new[] { false, true })
            {
                var entries = WidgetPresets.On(preset, screen, iconsAtRight);
                var boxes = Boxes(entries, screen);
                Assert.NotEmpty(boxes);
                Assert.All(boxes, b => Assert.Equal(b, WidgetPlacer.Inside(b, screen.Work)));
                Assert.All(entries.Zip(boxes), p => Assert.Equal(WidgetPlacer.PixelsOf(p.First.Size, scale), (p.Second.Width, p.Second.Height)));
                for (var i = 0; i < boxes.Count; i++) Assert.DoesNotContain(boxes.Skip(i + 1), b => b.Overlaps(boxes[i], (int)(WidgetPlacer.Gap * scale) - 2));
                var icons = (int)(WidgetPlacer.Icons * scale);
                Assert.All(boxes, b => Assert.True(iconsAtRight ? b.Right <= screen.Work.Right - icons + 1 : b.X >= icons - 1));
            }
    }

    /// <summary>The common screens have room for every widget of every preset; some of them smaller.</summary>
    [Theory]
    [InlineData(2560, 1440, 1.0)]
    [InlineData(2560, 1440, 1.25)]
    [InlineData(2560, 1440, 1.5)]
    [InlineData(1920, 1080, 1.0)]
    [InlineData(1920, 1080, 1.25)]
    [InlineData(3840, 2160, 1.5)]
    [InlineData(3840, 2160, 2.0)]
    public void Nothing_is_left_out_on_a_common_screen(int width, int height, double scale)
    {
        foreach (var preset in WidgetPresets.Ready)
            Assert.Equal(Kinds(preset).Order(), WidgetPresets.On(preset, Screen(width, height, scale)).Select(e => e.Kind).Order());
    }

    /// <summary>1080p at 200% has room for few: what matters most stays, at the size there is room for.</summary>
    [Fact]
    public void Where_there_is_no_room_the_least_important_are_left_out()
    {
        var all = WidgetPresets.On(WidgetPreset.All, Tiny).Select(e => e.Kind).ToList();
        Assert.InRange(all.Count, 4, 11);
        Assert.Contains(WidgetKind.Attention, all);
        Assert.Contains(WidgetKind.Health, all);
        Assert.Contains(WidgetKind.Costs, all);
        Assert.DoesNotContain(WidgetKind.Content, all);
        Assert.Equal(5, WidgetPresets.On(WidgetPreset.Critical, Tiny).Count);
    }

    [Fact]
    public void The_most_important_keep_their_size_longest()
    {
        var sizes = WidgetPresets.On(WidgetPreset.Critical, Screen(1920, 1080, 1.5)).ToDictionary(e => e.Kind, e => e.Size);
        Assert.All(sizes, s => Assert.True(s.Value <= sizes[WidgetKind.Attention]));
    }

    // ---- My layout ----

    private static WidgetBoard Own() => new() { Widgets = [new WidgetEntry { Kind = WidgetKind.Users, Size = S, Spot = new WidgetSpot { Screen = "main", X = 300, Y = 200 } }, new WidgetEntry { Kind = WidgetKind.Cloud, Size = L }] };

    [Fact]
    public void A_preset_never_loses_my_layout()
    {
        var board = Own();
        var mine = board.Widgets.ConvertAll(w => w.Copy());

        foreach (var preset in WidgetPresets.Ready) board.Choose(preset, Owners);
        Assert.Equal((WidgetPreset.Minimal, true), (board.Preset, board.HasMine));
        Assert.Equal(2, board.Widgets.Count);
        board.Choose(WidgetPreset.Mine, Owners);

        Assert.Equal((WidgetPreset.Mine, true), (board.Preset, board.HasMine));
        Assert.Null(board.Kept);
        Assert.Equal(mine.Select(w => (w.Kind, w.Size, w.Spot?.X, w.Spot?.Y)), board.Widgets.Select(w => (w.Kind, w.Size, w.Spot?.X, w.Spot?.Y)));
    }

    [Fact]
    public void A_preset_changed_by_hand_is_my_layout()
    {
        var board = new WidgetBoard();
        board.Choose(WidgetPreset.Critical, Owners);
        Assert.False(board.HasMine);

        board.MakeMine();
        board.Widgets.RemoveAll(w => w.Kind == WidgetKind.Live);
        board.Choose(WidgetPreset.All, Owners);
        board.Choose(WidgetPreset.Mine, Owners);

        Assert.Equal([WidgetKind.Attention, WidgetKind.Health, WidgetKind.Costs, WidgetKind.Jobs], board.Widgets.Select(w => w.Kind));
        // And the preset itself is as it always was
        board.Choose(WidgetPreset.Critical, Owners);
        Assert.Equal(5, board.Widgets.Count);
    }

    [Fact]
    public void There_is_no_going_back_to_a_layout_that_never_was()
    {
        var board = new WidgetBoard();
        board.Choose(WidgetPreset.Costs, Owners);
        board.Choose(WidgetPreset.Mine, Owners);

        Assert.Equal((WidgetPreset.Costs, 2), (board.Preset, board.Widgets.Count));
    }

    // ---- Another screen ----

    [Fact]
    public void The_preset_stays_when_the_screen_changes()
    {
        var board = Own();
        board.Choose(WidgetPreset.All, Owners);

        Assert.False(board.Fit(Owners));
        Assert.True(board.Fit(Tiny));
        Assert.Equal(WidgetPreset.All, board.Preset);
        Assert.True(board.Widgets.Count < 12);
        Assert.True(board.Fit(Owners));
        Assert.Equal(WidgetPresets.Of(WidgetPreset.All), board.Widgets.Select(w => (w.Kind, w.Size)));
        Assert.NotNull(board.Kept);
    }

    [Fact]
    public void My_layout_is_not_arranged_for_another_screen()
    {
        var board = Own();
        Assert.False(board.Fit(Tiny));
        Assert.Equal(L, board.Widgets[1].Size);
    }

    // ---- What a preset leaves alone ----

    [Fact]
    public void Only_what_is_on_the_desktop_is_asked_for_and_the_pace_stays()
    {
        var board = new WidgetBoard { Pace = WidgetPace.NearRealTime, Opacity = 90, Locked = true };
        board.Choose(WidgetPreset.Minimal, Owners);

        Assert.True(board is { Pace: WidgetPace.NearRealTime, Opacity: 90, Locked: true });
        Assert.Equal([WidgetKind.Attention, WidgetKind.Health], board.Widgets.Select(w => w.Ask.Kind));
    }

    [Fact]
    public void A_period_goes_with_the_widget_into_every_layout()
    {
        var board = Own();
        board.SetDays(WidgetKind.Users, 90);
        board.SetDays(WidgetKind.Playback, 30);

        board.Choose(WidgetPreset.Costs, Owners);
        board.Choose(WidgetPreset.Analytics, Owners);
        Assert.Equal(30, board.Find(WidgetKind.Playback)!.Ask.Days);
        board.Choose(WidgetPreset.Users, Owners);
        Assert.Equal(90, board.Find(WidgetKind.Users)!.Ask.Days);
        board.SetDays(WidgetKind.Users, 7);
        board.Choose(WidgetPreset.Mine, Owners);
        Assert.Equal(7, board.Find(WidgetKind.Users)!.Ask.Days);
    }

    // ---- After a restart ----

    [Fact]
    public void The_preset_my_layout_and_the_periods_are_there_after_a_restart()
    {
        var path = Path.Combine(Temp.Folder(), "widgets.json");
        var board = Own();
        board.SetDays(WidgetKind.Videos, 90);
        board.Choose(WidgetPreset.Critical, Owners);
        board.Save(path);

        var read = WidgetBoard.Load(path);

        Assert.Equal(WidgetPreset.Critical, read.Preset);
        Assert.False(read.Fit(Owners));
        Assert.Equal(90, read.DaysOf(WidgetKind.Videos));
        read.Choose(WidgetPreset.Mine, Owners);
        Assert.Equal([(WidgetKind.Users, S), (WidgetKind.Cloud, L)], read.Widgets.Select(w => (w.Kind, w.Size)));
        Assert.True(read.Widgets[0].Spot is { X: 300, Y: 200 });
        read.Save(path);
        Assert.Equal((WidgetPreset.Mine, 2), (WidgetBoard.Load(path).Preset, WidgetBoard.Load(path).Widgets.Count));
    }

    [Fact]
    public void A_board_from_before_there_were_presets_is_my_layout()
    {
        var path = Path.Combine(Temp.Folder(), "widgets.json");
        File.WriteAllText(path, "{\"Widgets\":[{\"Kind\":\"Costs\",\"Size\":\"Large\"}],\"Pace\":\"Hour\"}");

        var board = WidgetBoard.Load(path);

        Assert.True(board is { Preset: WidgetPreset.Mine, HasMine: true, Pace: WidgetPace.Hour });
        Assert.Single(board.Widgets);
    }

    [Fact]
    public void With_a_preset_of_a_later_version_my_layout_comes_back()
    {
        var path = Path.Combine(Temp.Folder(), "widgets.json");
        File.WriteAllText(path, "{\"Preset\":\"Ramadan\",\"Widgets\":[{\"Kind\":\"Costs\"}],\"Kept\":[{\"Kind\":\"Users\"},{\"Kind\":\"Live\"}],\"Periods\":{\"Users\":90,\"Users2\":7,\"Videos\":13}}");

        var board = WidgetBoard.Load(path);

        Assert.Equal((WidgetPreset.Mine, null), (board.Preset, board.Kept));
        Assert.Equal([WidgetKind.Users, WidgetKind.Live], board.Widgets.Select(w => w.Kind));
        Assert.Equal([(WidgetKind.Users, 90)], board.Periods.Select(p => (p.Key, p.Value)));
    }
}
