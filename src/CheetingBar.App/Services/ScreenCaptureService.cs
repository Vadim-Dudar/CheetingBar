using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;
using CheetingBar.Core.Interfaces;
using CheetingBar.Core.Models;

namespace CheetingBar.App.Services;

/// <summary>
/// Captures the monitor under the mouse cursor into a RAM-only JPEG buffer.
/// Windows with WDA_EXCLUDEFROMCAPTURE (CheetingBar overlay &amp; settings) are automatically excluded.
/// </summary>
public sealed class ScreenCaptureService : IScreenCaptureService
{
    private const int MaxCaptureWidthPx = 1920;
    private const int MaxPayloadBytes = 3_500_000;

    private static readonly ImageCodecInfo? JpegCodec =
        ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);

    public Task<CapturedScreenImage?> CaptureActiveScreenAsync(CancellationToken ct = default)
    {
        return Task.Run(() => CaptureActiveScreenCore(ct), ct);
    }

    private static CapturedScreenImage? CaptureActiveScreenCore(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var screen = Screen.FromPoint(Cursor.Position);
        var bounds = screen.Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return null;
        }

        using var rawBitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(rawBitmap))
        {
            graphics.CopyFromScreen(
                bounds.Left,
                bounds.Top,
                0,
                0,
                bounds.Size,
                CopyPixelOperation.SourceCopy);
        }

        ct.ThrowIfCancellationRequested();

        Bitmap targetBitmap = rawBitmap;
        Bitmap? resizedBitmap = null;

        try
        {
            if (rawBitmap.Width > MaxCaptureWidthPx)
            {
                int targetWidth = MaxCaptureWidthPx;
                int targetHeight = Math.Max(1, (int)Math.Round(rawBitmap.Height * (MaxCaptureWidthPx / (double)rawBitmap.Width)));
                resizedBitmap = new Bitmap(targetWidth, targetHeight, PixelFormat.Format24bppRgb);
                using var g = Graphics.FromImage(resizedBitmap);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(rawBitmap, 0, 0, targetWidth, targetHeight);
                targetBitmap = resizedBitmap;
            }

            ct.ThrowIfCancellationRequested();

            byte[] jpegBytes = EncodeJpegUnderLimit(targetBitmap);
            return new CapturedScreenImage(jpegBytes, targetBitmap.Width, targetBitmap.Height, "image/jpeg");
        }
        finally
        {
            resizedBitmap?.Dispose();
        }
    }

    private static byte[] EncodeJpegUnderLimit(Bitmap bitmap)
    {
        ReadOnlySpan<long> qualities = [82L, 65L, 48L];
        byte[] lastBytes = Array.Empty<byte>();

        foreach (var quality in qualities)
        {
            lastBytes = EncodeJpeg(bitmap, quality);
            if (lastBytes.Length <= MaxPayloadBytes)
            {
                return lastBytes;
            }
        }

        return lastBytes;
    }

    private static byte[] EncodeJpeg(Bitmap bitmap, long quality)
    {
        using var ms = new MemoryStream();
        if (JpegCodec is null)
        {
            bitmap.Save(ms, ImageFormat.Jpeg);
            return ms.ToArray();
        }

        using var encoderParams = new EncoderParameters(1);
        encoderParams.Param[0] = new EncoderParameter(Encoder.Quality, quality);
        bitmap.Save(ms, JpegCodec, encoderParams);
        return ms.ToArray();
    }
}
