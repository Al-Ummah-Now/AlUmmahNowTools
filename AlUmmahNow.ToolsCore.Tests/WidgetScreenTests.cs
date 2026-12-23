using AlUmmahNow.ToolsCore.Widgets;
using Xunit;

namespace AlUmmahNow.ToolsCore.Tests;

/// <summary>The widgets on a monitor that was chosen: with one, two and three of them, in every arrangement and scaling.</summary>
public class WidgetScreenTests
{
    private const WidgetSize S = WidgetSize.Small, M = WidgetSize.Medium, L = WidgetSize.Large;

    private static ScreenArea Monitor(string id, int x, int y, int width, int height, double scale = 1, bool main = false, string device = "") =>
        new(id, new PixelBox(x, y, width, height - (int)(48 * scale)), scale, main) { Whole = new PixelBox(x, y, width, height), Device = device, Name = "Screen " + id };

    private static readonly ScreenArea Main = Monitor("main", 0, 0, 2560, 1440, main: true, device: @"\\.\DISPLAY1");
    private static readonly ScreenArea Right = Monitor("right", 2560, 0, 2560, 1440, device: @"\\.\DISPLAY2");

    /// <summary>The second monitor, everywhere it can be and at every scaling; and a third beside them.</summary>
    public static TheoryData<int, int, int, int, double, bool> Others()
    {
        var data = new TheoryData<int, int, int, int, double, bool>();
        foreach (var (x, y, width, height) in new[] { (2560, 0, 2560, 1440), (-1920, 0, 1920, 1080), (300, -1080, 1920, 1080), (-3840, -700, 3840, 2160), (0, 1440, 1920, 1080), (-1440, -400, 1440, 2560) })
            foreach (var scale in new[] { 1, 1.5, 2 })
                foreach (var third in new[] { false, true }) data.Add(x, y, width, height, scale, third);
        return data;
    }

    private static List<ScreenArea> With(ScreenArea other, bool third) => third ? [Main, other, Monitor("far", 6000, -1200, 1080, 1920, 1.25)] : [Main, other];

    private static WidgetBoard Mine(params (WidgetKind Kind, WidgetSize Size, int X, int Y)[] widgets) => new()
    {
        Widgets = widgets.Select(w =>
        {
            var (width, height) = WidgetPlacer.PixelsOf(w.Size, 1);
            return new WidgetEntry { Kind = w.Kind, Size = w.Size, Spot = WidgetPlacer.SpotOf(new PixelBox(w.X, w.Y, width, height), [Main]) };
        }).ToList(),
    };

    private static WidgetBoard Own() => Mine((WidgetKind.Users, S, 2312, 24), (WidgetKind.Visits, S, 2072, 24), (WidgetKind.Costs, M, 2072, 264));

    private static List<PixelBox> Shown(WidgetBoard board, IReadOnlyList<ScreenArea> screens) => board.Boxes(board.Widgets, screens).OfType<PixelBox>().ToList();

    private static void Apart(IReadOnlyList<PixelBox> boxes)
    {
        for (var i = 0; i < boxes.Count; i++) Assert.DoesNotContain(boxes.Skip(i + 1), b => b.Overlaps(boxes[i]));
    }

    private static void AllOn(ScreenArea screen, IReadOnlyList<PixelBox> boxes) => Assert.All(boxes, b => Assert.Equal(b, WidgetPlacer.Inside(b, screen.Work)));

    private static object Places(WidgetBoard board) => string.Join(";", board.Widgets.Select(w => $"{w.Kind} {w.Size} {w.Spot?.Screen} {w.Spot?.FromRight} {w.Spot?.FromBottom} {w.Spot?.X} {w.Spot?.Y}"));

    // ---- Choosing one ----

    [Theory]
    [MemberData(nameof(Others))]
    public void A_preset_goes_to_the_chosen_screen_and_stays_that_preset(int x, int y, int width, int height, double scale, bool third)
    {
        var other = Monitor("other", x, y, width, height, scale);
        var screens = With(other, third);
        foreach (var preset in WidgetPresets.Ready)
        {
            var board = new WidgetBoard();
            board.Choose(preset, Main);
            board.ChooseScreen("other", screens);

            Assert.Equal((preset, "other"), (board.Preset, board.Screen));
            Assert.Null(board.Kept);
            var boxes = Shown(board, screens);
            Assert.Equal(board.Widgets.Count, boxes.Count);
            AllOn(other, boxes);
            Apart(boxes);
            // Laid out for its size: what it would be if that were the only screen
            Assert.Equal(WidgetPresets.On(preset, other).Select(w => (w.Kind, w.Size)), board.Widgets.Select(w => (w.Kind, w.Size)));

            // And another one chosen after it is there too
            board.Choose(WidgetPreset.Costs, WidgetScreens.Chosen(board.Screen, screens));
            AllOn(other, Shown(board, screens));
            board.ChooseScreen(null, screens);
            AllOn(Main, Shown(board, screens));
            Assert.Null(board.Screen);
        }
    }

    [Theory]
    [MemberData(nameof(Others))]
    public void My_layout_keeps_its_arrangement_on_the_chosen_screen(int x, int y, int width, int height, double scale, bool third)
    {
        var other = Monitor("other", x, y, width, height, scale);
        var screens = With(other, third);
        var board = Own();
        board.ChooseScreen("other", screens);

        var boxes = Shown(board, screens);
        Assert.Equal(3, boxes.Count);
        Assert.Equal(WidgetPreset.Mine, board.Preset);
        AllOn(other, boxes);
        Apart(boxes);
        // In the same corner, at the same distances from each other
        Assert.InRange(boxes[0].Right, other.Work.Right - 24 * scale - 1, other.Work.Right - 24 * scale + 1);
        Assert.InRange(boxes[0].X - boxes[1].X, 240 * scale - 1, 240 * scale + 1);
        Assert.InRange(boxes[2].Y - boxes[0].Y, 240 * scale - 1, 240 * scale + 1);
        Assert.Equal(WidgetPlacer.PixelsOf(M, scale), (boxes[2].Width, boxes[2].Height));

        // Back again, they are where they were
        board.ChooseScreen(null, screens);
        Assert.Equal([new(2312, 24, 224, 224), new(2072, 24, 224, 224), new(2072, 264, 464, 224)], Shown(board, screens));
    }

    [Fact]
    public void Those_dragged_to_several_screens_come_together_and_none_over_another()
    {
        var board = Own();
        board.Widgets.Add(new WidgetEntry { Kind = WidgetKind.Live, Size = M, Spot = WidgetPlacer.SpotOf(new PixelBox(2560 + 2072, 24, 464, 224), [Main, Right]) });
        board.ChooseScreen("right", [Main, Right]);

        var boxes = Shown(board, [Main, Right]);
        AllOn(Right, boxes);
        Apart(boxes);
        // The one that was there did not move; the others are still a group beside it
        Assert.Equal(new PixelBox(4632, 24, 464, 224), boxes[3]);
        Assert.Equal((240, 240), (boxes[0].X - boxes[1].X, boxes[2].Y - boxes[0].Y));
    }

    [Fact]
    public void The_kept_layout_goes_along_while_a_preset_is_on()
    {
        var board = Own();
        board.Choose(WidgetPreset.Minimal, Main);
        board.ChooseScreen("right", [Main, Right]);
        board.Choose(WidgetPreset.Mine, Right);

        Assert.Equal([new(4872, 24, 224, 224), new(4632, 24, 224, 224), new(4632, 264, 464, 224)], Shown(board, [Main, Right]));
    }

    [Fact]
    public void New_ones_and_all_that_are_arranged_again_go_to_the_chosen_screen()
    {
        var board = Own();
        board.ChooseScreen("right", [Main, Right]);
        board.Widgets.Add(new WidgetEntry { Kind = WidgetKind.Jobs });
        AllOn(Right, Shown(board, [Main, Right]));
        Apart(Shown(board, [Main, Right]));

        board.Widgets.ForEach(w => w.Spot = null);
        AllOn(Right, Shown(board, [Main, Right]));
    }

    [Fact]
    public void Without_a_choice_all_is_as_before()
    {
        var board = new WidgetBoard();
        board.Choose(WidgetPreset.Critical, Main);
        Assert.Equal(WidgetPresets.On(WidgetPreset.Critical, Main).Select(w => (w.Kind, w.Size, w.Spot!.X, w.Spot.Y)), board.Widgets.Select(w => (w.Kind, w.Size, w.Spot!.X, w.Spot.Y)));
        AllOn(Main, Shown(board, [Right, Main]));
        board.Widgets.Clear();
        board.Widgets.Add(new WidgetEntry { Kind = WidgetKind.Jobs });
        Assert.Equal([new(2072, 24, 464, 224)], Shown(board, [Right, Main]));
    }

    [Fact]
    public void A_screen_that_is_not_there_cannot_be_chosen()
    {
        var board = Own();
        var before = Places(board);
        board.ChooseScreen("gone", [Main, Right]);
        Assert.Equal((null, before), (board.Screen, Places(board)));
    }

    [Fact]
    public void The_main_screen_is_whichever_is_main()
    {
        var board = Own();
        board.ChooseScreen(null, [Main, Right]);
        ScreenArea[] swapped = [Main with { Primary = false }, Right with { Primary = true }];
        AllOn(Right, Shown(board, swapped));

        // Chosen by itself, it is that monitor also when another becomes the main one
        board.ChooseScreen("main", [Main, Right]);
        AllOn(Main, Shown(board, swapped));
        board.Choose(WidgetPreset.Critical, Main);
        board.ChooseScreen(null, [Main, Right]);
        AllOn(Right, Shown(board, swapped));
    }

    // ---- Little room ----

    [Fact]
    public void Where_not_all_fit_none_is_put_over_another_and_the_sizes_and_the_others_are_kept()
    {
        var small = Monitor("small", 2560, 0, 1366, 768, 1.5);
        var board = Mine((WidgetKind.Users, L, 2072, 24), (WidgetKind.Visits, L, 1592, 24), (WidgetKind.Costs, L, 1112, 24), (WidgetKind.Jobs, M, 2072, 504));
        board.ChooseScreen("small", [Main, small]);

        // The main screen has the ones the small one has no room for
        var both = board.Boxes(board.Widgets, [Main, small]);
        Assert.DoesNotContain(null, both);
        Apart(both.OfType<PixelBox>().ToList());
        Assert.Contains(both, b => WidgetPlacer.ScreenOf(b!.Value, [Main, small]).Id == "small");
        Assert.All(board.Widgets, w => Assert.Equal("small", w.Spot!.Screen));

        // With that screen alone, the others wait: none is lost, and none is over another
        var alone = board.Boxes(board.Widgets, [small with { Primary = true }]);
        Assert.Contains(null, alone);
        Apart(alone.OfType<PixelBox>().ToList());
        Assert.Equal([L, L, L, M], board.Widgets.Select(w => w.Size));
        board.ChooseScreen(null, [Main, small]);
        AllOn(Main, Shown(board, [Main, small]));
        Assert.Equal(4, Shown(board, [Main, small]).Count);
    }

    // ---- One widget ----

    [Theory]
    [MemberData(nameof(Others))]
    public void One_widget_goes_alone_and_beside_those_that_are_there(int x, int y, int width, int height, double scale, bool third)
    {
        var other = Monitor("other", x, y, width, height, scale);
        var screens = With(other, third);
        var board = Own();
        Assert.True(board.SendTo(WidgetKind.Users, other, screens));
        Assert.True(board.SendTo(WidgetKind.Costs, other, screens));

        var boxes = Shown(board, screens);
        Apart(boxes);
        AllOn(other, [boxes[0], boxes[2]]);
        Assert.Equal(new PixelBox(2072, 24, 224, 224), boxes[1]);
        Assert.Null(board.Screen);
    }

    [Fact]
    public void One_widget_stays_where_it_is_when_the_other_screen_is_full()
    {
        var tiny = Monitor("tiny", 2560, 0, 500, 300);
        var board = Own();
        Assert.True(board.SendTo(WidgetKind.Costs, tiny, [Main, tiny]));
        var before = Places(board);
        Assert.False(board.SendTo(WidgetKind.Users, tiny, [Main, tiny]));
        Assert.False(board.SendTo(WidgetKind.Live, tiny, [Main, tiny]));
        Assert.Equal(before, Places(board));
    }

    // ---- Unplugged, and back ----

    /// <summary>A place is kept from the nearest corner: on a taller main screen those from the lower half must not end at its foot, apart from the others.</summary>
    [Theory]
    [InlineData(1280, 1440, 1.25)]
    [InlineData(1920, 1080, 1)]
    [InlineData(2560, 1440, 1.5)]
    public void Unplugged_they_keep_their_arrangement(int width, int height, double scale)
    {
        var other = Monitor("other", 2560, 0, width, height, scale);
        var board = Mine((WidgetKind.Users, M, 2072, 24), (WidgetKind.Costs, S, 2312, 264), (WidgetKind.Live, S, 2072, 264), (WidgetKind.Jobs, M, 2072, 504));
        var before = Shown(board, [Main]);
        board.ChooseScreen("other", [Main, other]);
        Assert.Contains(board.Widgets, w => w.Spot!.FromBottom);
        Assert.Contains(board.Widgets, w => !w.Spot!.FromBottom);

        var folder = Directory.CreateTempSubdirectory("widget-unplugged").FullName;
        try
        {
            var path = Path.Combine(folder, "widgets.json");
            board.Save(path);
            Assert.Equal(before, Shown(WidgetBoard.Load(path), [Main]));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        // Not known in a board from before: they are on the main screen all the same, and apart
        foreach (var widget in board.Widgets) (widget.Spot!.Across, widget.Spot.Down) = (null, null);
        var boxes = Shown(board, [Main]);
        Assert.Equal(before.Count, boxes.Count);
        AllOn(Main, boxes);
        Apart(boxes);
    }

    [Theory]
    [MemberData(nameof(Others))]
    public void Unplugged_they_are_on_the_main_screen_and_back_in_their_own_places_with_it(int x, int y, int width, int height, double scale, bool third)
    {
        var other = Monitor("other", x, y, width, height, scale);
        var screens = With(other, third);
        var without = screens.Where(s => s.Id != "other").ToList();
        var board = Own();
        // One stands on the main screen by hand, where the guests would like to be
        board.ChooseScreen("other", screens);
        board.Widgets.Add(new WidgetEntry { Kind = WidgetKind.Jobs, Size = M, Spot = WidgetPlacer.SpotOf(new PixelBox(2072, 24, 464, 224), [Main]) });
        var (saved, before) = (Places(board), Shown(board, screens));

        var guests = Shown(board, without);
        Assert.Equal(4, guests.Count);
        AllOn(Main, guests);
        Apart(guests);
        Assert.Equal(new PixelBox(2072, 24, 464, 224), guests[3]);
        Assert.False(board.Fit(WidgetScreens.Chosen(board.Screen, without)));

        Assert.Equal(("other", saved), (board.Screen, Places(board)));
        // It comes back in another place of the list, connected elsewhere
        var back = screens.AsEnumerable().Reverse().Select((s, i) => s with { Device = @"\\.\DISPLAY" + (7 + i) }).ToList();
        Assert.False(board.Adopt(back));
        Assert.Equal(before, Shown(board, back));
    }

    [Fact]
    public void A_preset_on_an_unplugged_screen_is_laid_out_for_the_main_one_and_again_for_its_own()
    {
        var portrait = Monitor("portrait", -1080, -300, 1080, 1920, 1.5);
        var board = new WidgetBoard();
        board.Choose(WidgetPreset.All, Main);
        board.ChooseScreen("portrait", [Main, portrait]);
        var there = Places(board);

        Assert.True(WidgetScreens.Away(board.Screen, [Main]));
        Assert.True(board.Fit(WidgetScreens.Chosen(board.Screen, [Main])));
        AllOn(Main, Shown(board, [Main]));
        Assert.Equal((WidgetPreset.All, "portrait", 12), (board.Preset, board.Screen, board.Widgets.Count));
        Assert.True(board.Fit(WidgetScreens.Chosen(board.Screen, [Main, portrait])));
        Assert.Equal(there, Places(board));
    }

    [Fact]
    public void Another_resolution_or_scaling_and_back_leaves_all_as_it_was()
    {
        var board = Own();
        board.ChooseScreen("right", [Main, Right]);
        var before = Shown(board, [Main, Right]);
        foreach (var changed in new[] { Right with { Scale = 2 }, Monitor("right", 2560, 0, 1280, 720), Monitor("right", 2560, 0, 1440, 2560, 1.5) })
        {
            var boxes = Shown(board, [Main, changed]);
            Assert.Equal(3, boxes.Count);
            Apart(boxes);
        }
        Assert.Equal(before, Shown(board, [Main, Right]));
    }

    // ---- What is saved ----

    [Fact]
    public void The_choice_is_there_after_a_restart()
    {
        var path = Path.Combine(Temp.Folder(), "widgets.json");
        var board = Own();
        board.ChooseScreen("right", [Main, Right]);
        board.Save(path);
        var read = WidgetBoard.Load(path);
        Assert.Equal(("right", "Screen right", Places(board)), (read.Screen, read.ScreenName, Places(read)));
    }

    [Theory]
    [InlineData("""{"Widgets":[{"Kind":"Costs","Size":"Medium","Spot":{"Screen":"\\\\.\\DISPLAY1","FromRight":true,"X":24,"Y":24}},{"Kind":"Users","Size":"Small","Spot":{"Screen":"\\\\.\\DISPLAY2","FromRight":true,"X":24,"Y":24}}]}""")]
    [InlineData("""{"Screen":7,"ScreenName":[],"Widgets":[{"Kind":"Costs","Size":"Medium","Spot":{"Screen":"\\\\.\\DISPLAY1","FromRight":true,"X":24,"Y":24}},{"Kind":"Users","Size":"Small","Spot":{"Screen":"\\\\.\\DISPLAY2","FromRight":true,"X":24,"Y":24}}]}""")]
    public void A_board_from_before_opens_with_each_widget_on_its_own_screen(string saved)
    {
        var path = Path.Combine(Temp.Folder(), "widgets.json");
        File.WriteAllText(path, saved);
        var board = WidgetBoard.Load(path);
        PixelBox[] places = [new(2072, 24, 464, 224), new(4872, 24, 224, 224)];
        Assert.Null(board.Screen);
        Assert.Equal(places, Shown(board, [Main, Right]));

        // The second monitor is away at the first start: its widget is not taken for another's
        Assert.True(board.Adopt([Main]));
        Assert.Equal(["", @"\\.\DISPLAY2"], board.Widgets.Select(w => w.Spot!.Screen));
        Assert.True(board.Adopt([Main, Right]));
        Assert.Equal(["", "right"], board.Widgets.Select(w => w.Spot!.Screen));
        Assert.False(board.Adopt([Main, Right]));
        Assert.Equal(places, Shown(board, [Main, Right]));
        // Windows has given the names the other way round
        Assert.Equal(places, Shown(board, [Main with { Device = Right.Device }, Right with { Device = Main.Device }]));
    }

    // ---- The picture and the numbers ----

    [Fact]
    public void They_are_numbered_from_left_to_right_and_from_the_top()
    {
        ScreenArea[] screens = [Main, Right, Monitor("above", 0, -1080, 1920, 1080), Monitor("left", -1080, 200, 1080, 1920)];
        Assert.Equal([("left", 1), ("above", 2), ("main", 3), ("right", 4)], WidgetScreens.Numbered(screens).Select(s => (s.Id, s.Number)));
        Assert.Equal(WidgetScreens.Numbered(screens), WidgetScreens.Numbered(screens.Reverse()));
    }

    [Theory]
    [MemberData(nameof(Others))]
    public void The_picture_has_the_real_arrangement(int x, int y, int width, int height, double scale, bool third)
    {
        var screens = With(Monitor("other", x, y, width, height, scale), third);
        var picture = WidgetScreens.Picture(screens, 360, 150);
        Assert.All(picture, p => Assert.True(p.X >= -0.01 && p.Y >= -0.01 && p.X + p.Width <= 360.01 && p.Y + p.Height <= 150.01));
        var one = picture[0].Width / screens[0].Whole.Width;
        Assert.All(picture, p =>
        {
            Assert.Equal(p.Screen.Whole.Width * one, p.Width, 6);
            Assert.Equal(p.Screen.Whole.Height * one, p.Height, 6);
        });
        Assert.Equal(x * one, picture[1].X - picture[0].X, 6);
        Assert.Equal(y * one, picture[1].Y - picture[0].Y, 6);
        Assert.Empty(WidgetScreens.Picture([], 360, 150));
    }
}
