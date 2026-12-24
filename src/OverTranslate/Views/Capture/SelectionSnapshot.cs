using System.Windows.Media;
using System.Windows.Media.Imaging;
using OverTranslate.Views.Overlay;

namespace OverTranslate.Views.Capture;

/// <summary>Frozen pixels only. A desktop picture must not keep the capture session alive.</summary>
internal sealed record SelectionSnapshot(BitmapSource Original, BitmapSource? Translation, bool ShowTranslation)
{
    public BitmapSource Current => ShowTranslation && Translation != null ? Translation : Original;

    public static SelectionSnapshot Create(
        BitmapSource background, OverlayWindow? overlay, double x, double y, bool keepBoth)
    {
        if (overlay == null) return new(background, null, false);

        // FinishText commits to InkSurface, whose normal update is scheduled for the next frame.
        // A held shortcut can take the picture and destroy the editor before that frame.
        overlay.CommitScreenshotInk();
        bool translated = overlay.HasVisibleBubbles;

        BitmapSource Flatten(bool includeTranslation)
        {
            int w = background.PixelWidth;
            int h = background.PixelHeight;
            var layer = overlay.RenderOverlayForSelection(x, y, w, h, includeTranslation);
            if (layer == null) return background;

            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                var bounds = new System.Windows.Rect(0, 0, w, h);
                dc.DrawImage(background, bounds);
                dc.DrawImage(layer, bounds);
            }
            var image = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            image.Render(visual);
            image.Freeze();
            return image;
        }

        // Copy only needs the displayed picture. A pin also keeps the other version if one exists.
        if (!keepBoth || !overlay.HasTranslationLayer)
            return new(Flatten(translated), null, false);

        return new(Flatten(false), Flatten(true), translated);
    }
}
