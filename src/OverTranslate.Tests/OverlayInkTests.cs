using System.Windows.Media;
using OverTranslate.Services;
using Xunit;

namespace OverTranslate.Tests;

public class OverlayInkTests
{
    [Theory]
    [InlineData(223, 52, 72, false)]
    [InlineData(65, 37, 124, false)]
    [InlineData(169, 27, 133, false)]
    [InlineData(255, 219, 68, true)]
    [InlineData(138, 226, 208, true)]
    public void Only_colours_that_would_disappear_into_white_take_a_dark_edge(byte r, byte g, byte b, bool pale)
    {
        var colour = Color.FromRgb(r, g, b);
        var rim = pale ? Colors.Black : Colors.White;
        Assert.Equal(new OverlayInk(colour), OverlayInk.OnSolid(colour, rim));
        Assert.Equal(new OverlayInk(colour, rim), OverlayInk.OnSolid(colour, colour));

        var mixed = new OverlayInk.Contrast(colour);
        Tile(ref mixed, colour, 6);
        Tile(ref mixed, rim, 30);
        Assert.Equal(new OverlayInk(colour, rim), mixed.Choose());
    }

    [Theory]
    [InlineData(0xFFDC68, 0x1C2734, null)]
    [InlineData(0xFFDC68, 0x159B91, null)]
    [InlineData(0xFFDC68, 0xDADCDC, 0x000000)]
    [InlineData(0xF98486, 0x159B91, null)]
    [InlineData(0xFFA4AE, 0x159B91, null)]
    [InlineData(0xFFC4CF, 0x159B91, null)]
    [InlineData(0xFFBE18, 0x159B91, null)]
    [InlineData(0xFFF3B8, 0x159B91, null)]
    [InlineData(0xF76569, 0xFFFFFF, null)]
    [InlineData(0xF36165, 0x159B91, 0xFFFFFF)]
    [InlineData(0xDF3448, 0x787878, 0xFFFFFF)]
    [InlineData(0xF98486, 0xF98486, 0xFFFFFF)]
    [InlineData(0xFF7313, 0xFF7313, 0xFFFFFF)]
    [InlineData(0xFFDC68, 0xFFFFFF, 0x000000)]
    public void Solid_and_repaired_surfaces_agree_on_coloured_ink(int foreground, int background, int? edge)
    {
        static Color Rgb(int rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        var face = Rgb(foreground);
        var paper = Rgb(background);
        var expected = new OverlayInk(face, edge is int value ? Rgb(value) : null);
        Assert.Equal(expected, OverlayInk.OnSolid(face, paper));

        var probe = new OverlayInk.Contrast(face);
        Tile(ref probe, paper, 16);
        Assert.Equal(expected, probe.Choose());
        Assert.Equal(expected, probe.Choose(new OverlayInk(face, Colors.Black)));
    }

    [Fact]
    public void The_same_red_needs_help_only_where_its_strokes_cross_the_grey_transition()
    {
        var red = Color.FromRgb(223, 52, 72);
        var grey = Color.FromRgb(120, 120, 120);
        var probe = new OverlayInk.Contrast(red);
        for (int i = 0; i < 100; i++) Tile(ref probe, i % 2 == 0 ? Colors.Black : Colors.White, 15);
        Tile(ref probe, grey, 1);
        Assert.Equal(new OverlayInk(red), probe.Choose());
        Tile(ref probe, grey, 10);
        Assert.Equal(new OverlayInk(red, Colors.White), probe.Choose());
    }

    [Fact]
    public void A_grey_transition_needs_support_when_the_same_strokes_cross_light_and_dark_areas()
    {
        var ink = Color.FromRgb(223, 52, 72);
        foreach (var left in new[] { Colors.White, Colors.Black })
        {
            var probe = new OverlayInk.Contrast(ink);
            for (int i = 0; i < 10; i++)
            {
                Tile(ref probe, left, 10);
                Tile(ref probe, Colors.White, 10);
            }
            Assert.Equal(new OverlayInk(ink), probe.Choose());
            Tile(ref probe, Color.FromRgb(100, 100, 100), 10);
            Tile(ref probe, Color.FromRgb(140, 140, 140), 10);
            var expected = left == Colors.Black ? new OverlayInk(ink, Colors.White) : new OverlayInk(ink);
            Assert.Equal(expected, probe.Choose());
        }
    }

    [Fact]
    public void A_single_readable_polarity_beats_an_outline_on_either_background()
    {
        foreach (var face in new[] { Colors.White, Colors.Black })
        {
            var other = face == Colors.White ? Colors.Black : Colors.White;
            var probe = new OverlayInk.Contrast(face);
            Tile(ref probe, face, 20);
            Assert.Equal(new OverlayInk(other), probe.Choose(new OverlayInk(face, other)));
            Assert.Equal(new OverlayInk(other), OverlayInk.OnSolid(face, face));
        }
    }

    [Fact]
    public void A_local_collision_can_hide_one_letter_but_an_isolated_speck_does_not()
    {
        var probe = new OverlayInk.Contrast(Colors.Black);
        for (int i = 0; i < 100; i++) Tile(ref probe, Colors.White, 12);
        Tile(ref probe, Colors.Black, 1);
        Assert.Equal(new OverlayInk(Colors.Black), probe.Choose());
        Tile(ref probe, Colors.Black, 8);
        Assert.Equal(new OverlayInk(Colors.Black, Colors.White), probe.Choose());
    }

    [Fact]
    public void Mixed_background_prefers_the_safer_body_and_keeps_it_through_a_near_tie()
    {
        var mostlyDark = new OverlayInk.Contrast(Colors.Black);
        Tile(ref mostlyDark, Colors.Black, 30);
        Tile(ref mostlyDark, Colors.White, 10);
        var whiteOnBlack = new OverlayInk(Colors.White, Colors.Black);
        Assert.Equal(whiteOnBlack, mostlyDark.Choose());

        var split = new OverlayInk.Contrast(Colors.Black);
        Tile(ref split, Colors.Black, 24);
        Tile(ref split, Colors.White, 25);
        Assert.Equal(whiteOnBlack, split.Choose(whiteOnBlack));
        Assert.Equal(new OverlayInk(Colors.Black, Colors.White), split.Choose());
    }

    [Fact]
    public void An_ambiguous_patch_does_not_start_a_rim_or_flicker_between_refreshes()
    {
        var ink = Color.FromRgb(249, 132, 134);
        var edge = new OverlayInk(ink, Colors.White);
        var probe = new OverlayInk.Contrast(ink);
        for (int tile = 0; tile < 10; tile++)
        {
            probe.Sample(ink.R, ink.G, ink.B, 1);
            for (int i = 0; i < 9; i++) probe.Sample(0, 0, 0, 1);
            probe.EndTile();
        }
        Assert.Equal(new OverlayInk(ink), probe.Choose());
        Assert.Equal(edge, probe.Choose(edge));
        for (int i = 0; i < 10; i++) Tile(ref probe, Colors.Black, 16);
        Assert.Equal(new OverlayInk(ink), probe.Choose(edge));
    }

    private static void Tile(ref OverlayInk.Contrast probe, Color paper, int pixels)
    {
        for (int i = 0; i < pixels; i++) probe.Sample(paper.R, paper.G, paper.B, 1);
        probe.EndTile();
    }
}
