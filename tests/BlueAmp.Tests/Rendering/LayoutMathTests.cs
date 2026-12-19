using System.Drawing;
using BlueAmp.Views;
using Xunit;

namespace BlueAmp.Tests.Rendering;

/// The pure geometry behind the popup: where it sits relative to the taskbar, and
/// how a hand-drawn list scrolls.
public class LayoutMathTests
{
    private static readonly Rectangle Screen = new(0, 0, 1920, 1080);

    [Fact]
    public void Popup_keeps_its_bottom_right_corner_when_it_grows_above_a_bottom_taskbar()
    {
        var area = new Rectangle(0, 0, 1920, 1032);

        var small = Native.AnchorPopup(area, Native.Edge.Bottom, new Size(348, 200), 12);
        var tall  = Native.AnchorPopup(area, Native.Edge.Bottom, new Size(348, 460), 12);

        Assert.Equal(new Point(1920 - 12 - 348, 1032 - 12 - 200), small);
        Assert.Equal(small.X, tall.X);
        Assert.Equal(small.Y + 200, tall.Y + 460);   // same bottom edge
    }

    [Theory]
    [InlineData((int)Native.Edge.Top, 1560, 60)]      // grows downwards from under a top taskbar
    [InlineData((int)Native.Edge.Left, 60, 768)]      // hugs a left taskbar's bottom corner
    [InlineData((int)Native.Edge.Right, 1512, 768)]
    public void Popup_hugs_whichever_edge_has_the_taskbar(int taskbarEdge, int x, int y)
    {
        var edge = (Native.Edge)taskbarEdge;
        var area = edge switch
        {
            Native.Edge.Top   => new Rectangle(0, 48, 1920, 1032),
            Native.Edge.Left  => new Rectangle(48, 0, 1872, 1080),
            _                 => new Rectangle(0, 0, 1872, 1080)
        };

        Assert.Equal(new Point(x, y), Native.AnchorPopup(area, edge, new Size(348, 300), 12));
    }

    [Fact]
    public void Popup_taller_than_the_screen_starts_at_the_top_instead_of_above_it()
    {
        var at = Native.AnchorPopup(new Rectangle(0, 0, 1920, 1032), Native.Edge.Bottom, new Size(348, 2000), 12);

        Assert.Equal(0, at.Y);
    }

    [Fact]
    public void Auto_hidden_taskbar_is_kept_clear_even_though_the_working_area_ignores_it()
    {
        var taskbar = new Rectangle(0, 1032, 1920, 48);

        var area = Native.PopupArea(workingArea: Screen, taskbar, Native.Edge.Bottom);

        Assert.Equal(new Rectangle(0, 0, 1920, 1032), area);
    }

    [Fact]
    public void Working_area_is_used_as_is_when_the_taskbar_already_reserves_its_space()
    {
        var working = new Rectangle(0, 0, 1920, 1032);

        Assert.Equal(working, Native.PopupArea(working, new Rectangle(0, 1032, 1920, 48), Native.Edge.Bottom));
        Assert.Equal(working, Native.PopupArea(working, Rectangle.Empty, Native.Edge.Bottom));
    }

    [Theory]
    [InlineData(0, 48, 1920, 1032, (int)Native.Edge.Top)]
    [InlineData(48, 0, 1872, 1080, (int)Native.Edge.Left)]
    [InlineData(0, 0, 1872, 1080, (int)Native.Edge.Right)]
    [InlineData(0, 0, 1920, 1032, (int)Native.Edge.Bottom)]
    public void Taskbar_edge_is_inferred_from_the_working_area_inset(int x, int y, int w, int h, int expected)
    {
        Assert.Equal((Native.Edge)expected, Native.InferEdge(Screen, new Rectangle(x, y, w, h)));
    }

    [Fact]
    public void Scroll_offset_is_clamped_to_the_content()
    {
        var scroll = new ScrollModel();
        scroll.SetExtent(content: 480, viewport: 264);

        Assert.True(scroll.Needed);
        Assert.False(scroll.ScrollBy(-50));          // already at the top
        Assert.True(scroll.ScrollBy(10_000));
        Assert.Equal(216, scroll.Offset);
        Assert.True(scroll.AtEnd);
    }

    [Fact]
    public void Shrinking_the_content_pulls_the_offset_back_in_range()
    {
        var scroll = new ScrollModel();
        scroll.SetExtent(480, 264);
        scroll.ScrollTo(216);

        Assert.True(scroll.SetExtent(300, 264));
        Assert.Equal(36, scroll.Offset);

        scroll.SetExtent(200, 264);
        Assert.False(scroll.Needed);
        Assert.Equal(0, scroll.Offset);
    }

    [Fact]
    public void Reveal_scrolls_only_as_far_as_needed()
    {
        var scroll = new ScrollModel();
        scroll.SetExtent(480, 264);

        Assert.False(scroll.Reveal(48, 96));         // already visible
        Assert.True(scroll.Reveal(288, 336));        // below the viewport
        Assert.Equal(72, scroll.Offset);
        Assert.True(scroll.Reveal(0, 48));           // above it
        Assert.Equal(0, scroll.Offset);
    }

    [Fact]
    public void Thumb_spans_the_track_in_proportion_and_round_trips_through_dragging()
    {
        var scroll = new ScrollModel();
        scroll.SetExtent(1000, 250);
        var track = new Rectangle(0, 10, 4, 200);

        var top = scroll.Thumb(track, minLength: 20);
        Assert.Equal(new Rectangle(0, 10, 4, 50), top);

        scroll.ScrollTo(scroll.Max);
        var bottom = scroll.Thumb(track, 20);
        Assert.Equal(track.Bottom, bottom.Bottom);

        Assert.Equal(scroll.Max, scroll.OffsetForThumb(track, bottom.Height, bottom.Y));
        Assert.Equal(0, scroll.OffsetForThumb(track, top.Height, top.Y));
    }
}
