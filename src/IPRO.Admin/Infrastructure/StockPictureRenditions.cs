using SkiaSharp;

namespace IPRO.Admin.Infrastructure;

// 780: what an uploaded stock picture is stored as. Two JPEG files: the picture itself, no longer than 1,920 pixels on
// its long side, and a 1,280 x 356 strip cut from its middle, the 3.6 : 1 shape a newsletter's banner is drawn for.
// Both are redrawn, so neither carries the camera data (place, device) the original may hold.
public static class StockPictureRenditions
{
    public const int LongEdge = 1920;
    public const int StripWidth = 1280;
    public const int StripHeight = 356;
    public const int JpegQuality = 84;
    // A picture is opened in full before it is redrawn: four bytes a pixel. 40 million pixels is 160 MB for a moment,
    // on a screen only a SuperAdmin reaches; a camera's largest photograph fits, a file built to exhaust memory does not.
    public const long MaxPixels = 40_000_000;

    public sealed record Made(byte[] Full, byte[] Strip, int Width, int Height);

    // Null with the sentence to show when the file cannot become a stock picture.
    public static (Made? Made, string? Problem) Make(byte[] original)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(original));
        if (codec == null) return (null, "This file could not be read as a picture.");
        if ((long)codec.Info.Width * codec.Info.Height > MaxPixels)
            return (null, $"This picture is {codec.Info.Width:N0} by {codec.Info.Height:N0} pixels, which is too large. Save a copy no larger than 6,000 by 6,000 and upload that.");

        using var decoded = SKBitmap.Decode(codec);
        if (decoded == null) return (null, "This file could not be read as a picture.");
        using var upright = Upright(decoded, codec.EncodedOrigin);

        var (width, height) = Fit(upright.Width, upright.Height, LongEdge);
        var full = Draw(upright, new SKRectI(0, 0, upright.Width, upright.Height), width, height);

        // The widest 3.6 : 1 strip that fits, from the middle.
        var cropWidth = upright.Width;
        var cropHeight = (int)Math.Round(upright.Width * (double)StripHeight / StripWidth);
        if (cropHeight > upright.Height)
        {
            cropHeight = upright.Height;
            cropWidth = (int)Math.Round(upright.Height * (double)StripWidth / StripHeight);
        }
        var left = (upright.Width - cropWidth) / 2;
        var top = (upright.Height - cropHeight) / 2;
        var strip = Draw(upright, new SKRectI(left, top, left + cropWidth, top + cropHeight), StripWidth, StripHeight);

        return (new Made(full, strip, width, height), null);
    }

    public static (int Width, int Height) Fit(int width, int height, int longEdge)
    {
        var longest = Math.Max(width, height);
        if (longest <= longEdge) return (width, height);
        var scale = longEdge / (double)longest;
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    private static byte[] Draw(SKBitmap source, SKRectI from, int width, int height)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.White);   // a see-through picture gets a white ground: JPEG has no transparency
        using var image = SKImage.FromBitmap(source);
        using var paint = new SKPaint { IsAntialias = true };
        canvas.DrawImage(image, from, new SKRect(0, 0, width, height), new SKSamplingOptions(SKCubicResampler.Mitchell), paint);
        using var snapshot = surface.Snapshot();
        using var data = snapshot.Encode(SKEncodedImageFormat.Jpeg, JpegQuality);
        return data.ToArray();
    }

    // A phone stores a sideways photograph and a note saying which way is up. Redrawing drops the note, so the turn
    // is made here.
    private static SKBitmap Upright(SKBitmap source, SKEncodedOrigin origin)
    {
        var quarterTurn = origin is SKEncodedOrigin.RightTop or SKEncodedOrigin.LeftBottom or SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightBottom;
        var result = new SKBitmap(quarterTurn ? source.Height : source.Width, quarterTurn ? source.Width : source.Height);
        using var canvas = new SKCanvas(result);
        switch (origin)
        {
            case SKEncodedOrigin.TopRight: canvas.Translate(result.Width, 0); canvas.Scale(-1, 1); break;
            case SKEncodedOrigin.BottomRight: canvas.Translate(result.Width, result.Height); canvas.RotateDegrees(180); break;
            case SKEncodedOrigin.BottomLeft: canvas.Translate(0, result.Height); canvas.Scale(1, -1); break;
            case SKEncodedOrigin.LeftTop: canvas.RotateDegrees(90); canvas.Scale(1, -1); break;
            case SKEncodedOrigin.RightTop: canvas.Translate(result.Width, 0); canvas.RotateDegrees(90); break;
            case SKEncodedOrigin.RightBottom: canvas.Translate(result.Width, result.Height); canvas.RotateDegrees(90); canvas.Scale(-1, 1); break;
            case SKEncodedOrigin.LeftBottom: canvas.Translate(0, result.Height); canvas.RotateDegrees(270); break;
        }
        canvas.DrawBitmap(source, 0, 0);
        return result;
    }
}
