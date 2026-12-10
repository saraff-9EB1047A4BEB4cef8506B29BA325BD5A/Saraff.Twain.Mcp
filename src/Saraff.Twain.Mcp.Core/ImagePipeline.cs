using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Tiff;
using SixLabors.ImageSharp.Processing;

namespace Saraff.Twain.Mcp.Core;

public sealed record EncodedImage(byte[] Data, string MimeType, int Width, int Height);

public sealed class ImagePipeline
{
    public EncodedImage Encode(byte[] source, ImageOutputFormat format, int jpegQuality = 90)
    {
        ArgumentNullException.ThrowIfNull(source);

        using var image = Image.Load(source, out var sourceFormat);
        using var stream = new MemoryStream();
        if (format == ImageOutputFormat.Tiff)
        {
            if (sourceFormat is TiffFormat)
            {
                return new EncodedImage(source, "image/tiff", image.Width, image.Height);
            }

            image.Save(stream, new TiffEncoder());
            return new EncodedImage(stream.ToArray(), "image/tiff", image.Width, image.Height);
        }

        if (format == ImageOutputFormat.Jpeg)
        {
            image.Save(stream, new JpegEncoder { Quality = Math.Clamp(jpegQuality, 1, 100) });
            return new EncodedImage(stream.ToArray(), "image/jpeg", image.Width, image.Height);
        }

        image.Save(stream, new PngEncoder());
        return new EncodedImage(stream.ToArray(), "image/png", image.Width, image.Height);
    }

    public (int Width, int Height) Identify(byte[] source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var info = Image.Identify(source);
        return (info.Width, info.Height);
    }

    public EncodedImage DownscaleToFit(byte[] source, int maxDimension, ImageOutputFormat format, int jpegQuality = 85)
    {
        using var image = Image.Load(source);
        if (image.Width > maxDimension || image.Height > maxDimension)
        {
            var scale = Math.Min(
                maxDimension / (double)image.Width,
                maxDimension / (double)image.Height);
            image.Mutate(context => context.Resize(
                Math.Max(1, (int)Math.Round(image.Width * scale)),
                Math.Max(1, (int)Math.Round(image.Height * scale))));
        }

        using var stream = new MemoryStream();
        if (format == ImageOutputFormat.Jpeg)
        {
            image.Save(stream, new JpegEncoder { Quality = Math.Clamp(jpegQuality, 1, 100) });
            return new EncodedImage(stream.ToArray(), "image/jpeg", image.Width, image.Height);
        }

        image.Save(stream, new PngEncoder());
        return new EncodedImage(stream.ToArray(), "image/png", image.Width, image.Height);
    }
}
