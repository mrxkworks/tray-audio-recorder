using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace TrayAudioRecorder;

internal static class TrayIconFactory
{
    public static Icon Create(RecorderState state)
    {
        Color background = state switch
        {
            RecorderState.Recording => Color.FromArgb(220, 38, 38),
            RecorderState.Paused => Color.FromArgb(217, 119, 6),
            RecorderState.Encoding => Color.FromArgb(124, 58, 237),
            _ => Color.FromArgb(37, 99, 235),
        };

        using var bitmap = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            using (var backgroundBrush = new SolidBrush(background))
                g.FillEllipse(backgroundBrush, 1f, 1f, 30f, 30f);

            // White speaker cone.
            using var whiteBrush = new SolidBrush(Color.White);
            using var speaker = new GraphicsPath();
            speaker.AddPolygon(new[]
            {
                new PointF(7.5f, 13f),
                new PointF(11.5f, 13f),
                new PointF(17f, 8.6f),
                new PointF(17f, 23.4f),
                new PointF(11.5f, 19f),
                new PointF(7.5f, 19f),
            });
            g.FillPath(whiteBrush, speaker);

            // Two sound waves on the right-hand side.
            using var wavePen = new Pen(Color.White, 1.8f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
            };
            g.DrawArc(wavePen, 16.5f, 12.7f, 5f, 6.6f, -55f, 110f);
            g.DrawArc(wavePen, 15.5f, 9.2f, 10f, 13.6f, -52f, 104f);
        }

        return IconFromBitmap(bitmap);
    }

    private static Icon IconFromBitmap(Bitmap bitmap)
    {
        IntPtr hIcon = bitmap.GetHicon();
        try
        {
            using var wrapper = Icon.FromHandle(hIcon);
            return (Icon)wrapper.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(hIcon);
        }
    }
}
