// Codex - GPT-6
using System.Text;
using Moq;

namespace ViewsTests;

public class ImageViewOverlayTests
{
    [Theory]
    [InlineData (false)]
    [InlineData (true)]
    public void MovingDialog_RestoresExposedImageCells (bool kitty)
    {
        StringBuilder sent = new ();
        using AnsiOutput output = new (bytes =>
                                       {
                                           sent.Append (Encoding.UTF8.GetString (bytes));

                                           return true;
                                       });
        output.IsLegacyConsole = true;
        ISizeMonitor monitor = Mock.Of<ISizeMonitor> (m => m.InitialSizeReceived == true);
        using ApplicationImpl app = new (new AnsiComponentFactory (output: output, sizeMonitor: monitor));
        app.Init ();
        output.IsLegacyConsole = false;
        DriverImpl driver = (DriverImpl)app.Driver!;
        driver.SetKittyGraphicsSupport (new () { IsSupported = kitty, Resolution = new (2, 8) });
        driver.SetSixelSupport (new () { IsSupported = true, Resolution = new (2, 8), MaxPaletteColors = 64 });
        using Runnable root = new ();
        Color [,] pixels = new Color [40, 80];

        for (var y = 0; y < 80; y++)
        {
            for (var x = 0; x < 40; x++)
            {
                pixels [x, y] = x < 20 ? Color.Blue : Color.Red;
            }
        }

        root.Add (new ImageView { Width = 20, Height = 10, Image = pixels });
        SessionToken main = app.Begin (root)!;
        app.LayoutAndDraw ();
        Rectangle bounds = Assert.Single (driver.GetOutputBuffer ().GetRasterImages ()).DestinationCells;
        Assert.Equal (new Rectangle (0, 0, 20, 10), bounds);
        using Dialog dialog = new ();
        dialog.ShadowStyle = ShadowStyles.Transparent;
        dialog.Width = 8;
        dialog.Height = 5;
        SessionToken modal = app.Begin (dialog)!;

        Rectangle previous = Rectangle.Empty;
        Point [] positions = [new (1, 1), new (6, 3), new (18, 5), new (21, 5), new (2, 2)];

        foreach (Point position in positions)
        {
            dialog.X = position.X;
            dialog.Y = position.Y;
            sent.Clear ();
            app.LayoutAndDraw ();
            Assert.Equal (position, dialog.FrameToScreen ().Location);
            VerifyClip (dialog.Border.FrameToScreen ());
        }

        sent.Clear ();
        app.End (modal);
        app.LayoutAndDraw ();
        VerifyClip (Rectangle.Empty);
        app.End (main);

        void VerifyClip (Rectangle covered)
        {
            RasterImageCommand image = Assert.Single (driver.GetOutputBuffer ().GetRasterImages ());
            Assert.Equal (bounds, image.DestinationCells);
            string data = sent.ToString ();

            // Rio retains dialog glyphs over Sixel unless the text layer is cleared first.
            if (!previous.IsEmpty && bounds.Contains (previous.Location) && !covered.Contains (previous.Location))
            {
                string cursor = EscSeqUtils.CSI_SetCursorPosition (previous.Top + 1, previous.Left + 1);
                int clear = data.IndexOf (cursor + "\u001b[39m\u001b[49m ", StringComparison.Ordinal);
                int paint = data.IndexOf (kitty ? "\u001b_Ga=" : "\u001bP0;", StringComparison.Ordinal);
                Assert.True (clear >= 0 && clear < paint, $"Expected a text clear at {previous.Location} before painting the image.");
            }

            previous = covered;

            foreach (Rectangle clip in image.Clip!.GetRectangles ())
            {
                Rectangle part = Rectangle.Intersect (clip, bounds);

                if (part.IsEmpty)
                {
                    continue;
                }

                string cursor = EscSeqUtils.CSI_SetCursorPosition (part.Y + 1, part.X + 1);
                string header = kitty ? "\u001b_Ga=" : $"\u001bP0;0;0q\"1;1;{part.Width * 2};{part.Height * 8}#";
                Assert.True (data.Contains (cursor + header), $"Missing placement {part} for dialog {covered}");
            }

            for (var row = 0; row < bounds.Height; row++)
            {
                for (var col = 0; col < bounds.Width; col++)
                {
                    Assert.True (covered.Contains (col, row) != image.Clip!.Contains (col, row),
                                 $"Dialog {covered}, cell ({col},{row}), clip {string.Join (", ", image.Clip.GetRectangles ())}");
                }
            }
        }
    }

    [Theory]
    [InlineData (true)]
    [InlineData (false)]
    public void ReusedPixels_UpdateOneOverlay_AndClearRestoresText (bool kitty)
    {
        using IApplication app = Application.Create ();
        app.Init (DriverRegistry.Names.ANSI);
        DriverImpl driver = (DriverImpl)app.Driver!;
        driver.SetKittyGraphicsSupport (new () { IsSupported = kitty, Resolution = new (2, 4) });
        driver.SetSixelSupport (new () { IsSupported = true, Resolution = new (2, 4), MaxPaletteColors = 64 });
        using Runnable target = new ();
        target.Width = 8;
        target.Height = 5;
        target.Text = "Text";
        SessionToken token = app.Begin (target)!;
        IOutputBuffer buffer = driver.GetOutputBuffer ();
        Color [,] pixels = new Color [3, 5];
        pixels [0, 0] = Color.Red;
        ImageView overlay = new () { IsRasterOverlay = true, Width = Dim.Fill (), Height = Dim.Fill (), Image = pixels };
        target.Add (overlay);
        app.LayoutAndDraw ();
        RasterImageCommand first = Assert.Single (buffer.GetRasterImages ());
        Assert.True (first.RenderAfterText);
        Assert.Equal (new Rectangle (0, 3, 2, 2), first.DestinationCells);
        string protocol = kitty ? "\u001b_Ga=T" : "\u001bP0;1;0q";
        Assert.Contains (protocol, driver.GetOutput ().GetLastOutput ());

        pixels [0, 0] = Color.Blue;
        overlay.Height = 2;
        overlay.Image = pixels;
        Assert.True (overlay.NeedsDraw);
        app.LayoutAndDraw ();
        RasterImageCommand next = Assert.Single (buffer.GetRasterImages ());
        Assert.NotSame (first, next);
        Assert.Equal (first.Id, next.Id);
        Assert.Equal (Point.Empty, next.DestinationCells.Location);
        Assert.Equal (Color.Blue, next.Pixels! [0, 0]);
        Assert.Contains (protocol, driver.GetOutput ().GetLastOutput ());

        overlay.Image = null;
        Assert.Empty (buffer.GetRasterImages ());
        Assert.True (overlay.NeedsDraw);
        app.LayoutAndDraw ();
        Assert.Contains ("Text", driver.ToString ());
        app.End (token);
    }

    [Fact]
    public void Overlay_WithoutRasterSupport_PreservesText ()
    {
        using IApplication app = Application.Create ();
        app.Init (DriverRegistry.Names.ANSI);
        using Runnable target = new ();
        target.Text = "Text";
        target.Add (new ImageView { IsRasterOverlay = true, Width = 1, Height = 1, Image = new Color [1, 1] { { Color.Red } } });
        SessionToken token = app.Begin (target)!;
        app.LayoutAndDraw ();
        Assert.Empty (app.Driver!.GetOutputBuffer ().GetRasterImages ());
        Assert.Contains ("Text", app.Driver.ToString ());
        app.End (token);
    }

    [Theory]
    [InlineData (false)]
    [InlineData (true)]
    public void Overlay_IncludesUnderlyingRasterForBothProtocols (bool kitty)
    {
        using IApplication app = Application.Create ();
        app.Init (DriverRegistry.Names.ANSI);
        DriverImpl driver = (DriverImpl)app.Driver!;
        driver.SetKittyGraphicsSupport (new () { IsSupported = kitty, Resolution = new (1, 1) });
        driver.SetSixelSupport (new () { IsSupported = true, Resolution = new (1, 1), MaxPaletteColors = 64 });
        using Runnable target = new ();
        target.Width = 4;
        target.Height = 3;
        ImageView image = new () { Width = 1, Height = 1, Image = new Color [1, 1] { { Color.Blue } } };
        target.Add (image);
        target.Add (new ImageView { IsRasterOverlay = true, Width = Dim.Fill (), Height = 1, Image = new Color [2, 1] { { Color.Red }, { Color.Red } } });
        SessionToken token = app.Begin (target)!;
        app.LayoutAndDraw ();
        IReadOnlyList<RasterImageCommand> images = driver.GetOutputBuffer ().GetRasterImages ();
        Assert.Equal (2, images.Count);
        RasterImageCommand overlay = Assert.Single (images, command => command.RenderAfterText);
        Assert.True (overlay.Clip!.Contains (0, 0));
        Assert.True (overlay.Clip.Contains (1, 0));
        Assert.False (overlay.Clip.Contains (4, 0));
        if (kitty)
        {
            string data = driver.GetOutput ().GetLastOutput ();
            Assert.Contains ("z=-1,C=1", data);
            Assert.Contains ("z=1,C=1", data);
        }

        app.End (token);
    }

    [Fact]
    public void Overlay_TracksVisibilityAndDisposal ()
    {
        using IApplication app = Application.Create ();
        app.Init (DriverRegistry.Names.ANSI);
        DriverImpl driver = (DriverImpl)app.Driver!;
        driver.SetKittyGraphicsSupport (new () { IsSupported = true, Resolution = new (1, 1) });
        IOutputBuffer buffer = driver.GetOutputBuffer ();
        using Runnable root = new ();
        SessionToken token = app.Begin (root)!;

        ImageView target = new () { IsRasterOverlay = true };

        using (target)
        {
            target.Width = 3;
            target.Height = 2;
            root.Add (target);
            target.Image = new Color [1, 1] { { Color.Red } };
            app.LayoutAndDraw ();
            Assert.Single (buffer.GetRasterImages ());
            target.Visible = false;
            app.LayoutAndDraw ();
            Assert.Empty (buffer.GetRasterImages ());
            target.Visible = true;
            app.LayoutAndDraw ();
            Assert.Single (buffer.GetRasterImages ());
            root.Remove (target);
        }

        Assert.Empty (buffer.GetRasterImages ());
        app.End (token);
    }
}
