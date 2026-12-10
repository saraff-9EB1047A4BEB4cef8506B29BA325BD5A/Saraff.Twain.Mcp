using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Saraff.Twain.Mcp.Core;

namespace Saraff.Twain.Mcp.Tests;

public sealed class OutputStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "saraff-twain-mcp-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Save_And_Resolve_RoundTrips()
    {
        var store = new OutputStore(this._root);
        var saved = store.Save(new byte[] { 1, 2, 3 }, ".png", "scan");

        Assert.True(File.Exists(saved.FilePath));
        Assert.Equal(saved.FilePath, store.Resolve(saved.Id));
    }

    [Fact]
    public void Resolve_Rejects_Path_Traversal()
    {
        var store = new OutputStore(this._root);
        Assert.Null(store.Resolve("../outside.png"));
        Assert.Null(store.Resolve("..\\outside.png"));
    }

    [Fact]
    public void Resolve_Rejects_Missing_File()
    {
        var store = new OutputStore(this._root);
        Assert.Null(store.Resolve("missing.png"));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(this._root, recursive: true);
        }
        catch
        {
        }
    }
}

public sealed class ImagePipelineTests
{
    [Fact]
    public void Encode_Png_And_Jpeg()
    {
        using var image = new Image<Rgba32>(4, 3, new Rgba32(10, 20, 30));
        using var source = new MemoryStream();
        image.SaveAsPng(source);

        var pipeline = new ImagePipeline();
        var png = pipeline.Encode(source.ToArray(), ImageOutputFormat.Png);
        var jpeg = pipeline.Encode(source.ToArray(), ImageOutputFormat.Jpeg, 80);

        Assert.Equal("image/png", png.MimeType);
        Assert.Equal("image/jpeg", jpeg.MimeType);
        Assert.Equal(4, png.Width);
        Assert.Equal(3, png.Height);
        Assert.True(png.Data.Length > 0);
        Assert.True(jpeg.Data.Length > 0);
    }

    [Fact]
    public void DownscaleToFit_Respects_MaxDimension()
    {
        using var image = new Image<Rgba32>(100, 50, new Rgba32(1, 2, 3));
        using var source = new MemoryStream();
        image.SaveAsPng(source);

        var pipeline = new ImagePipeline();
        var resized = pipeline.DownscaleToFit(source.ToArray(), 20, ImageOutputFormat.Png);

        Assert.Equal(20, resized.Width);
        Assert.Equal(10, resized.Height);
    }
}

public sealed class FfmpegVideoEncoderTests
{
    [Fact]
    public async Task Empty_Frames_Returns_Error()
    {
        var encoder = new FfmpegVideoEncoder();
        var result = await encoder.EncodeAsync(Array.Empty<string>(), 10, "out.mp4");
        Assert.False(result.Success);
        Assert.Equal("no_frames", result.ErrorCode);
    }
}
