using System.Buffers.Binary;
using Saraff.Twain.Mcp.Core;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Saraff.Twain.Mcp.Tests;

public sealed class CaptureRegressionTests
{
    [Fact]
    public void Preview_Is_Assigned_Only_To_Its_Camera()
    {
        var matches = CameraPreviewMatcher.Match(
            [new("/camera A", 1), new("/camera B", 1), new("/camera C", 4)],
            [new("/camera B Preview", 1), new("/live C", 4)]);

        Assert.Equal(new string?[] { null, "/camera B Preview", "/live C" }, matches);
    }

    [Fact]
    public void Preview_With_Ambiguous_Mask_Is_Not_Assigned()
    {
        var matches = CameraPreviewMatcher.Match(
            [new("/camera A", 2), new("/camera B", 2)], [new("/live", 2)]);

        Assert.All(matches, Assert.Null);
    }

    [Fact]
    public void Preview_With_Conflicting_Path_And_Mask_Is_Not_Assigned()
    {
        var matches = CameraPreviewMatcher.Match(
            [new("/camera A", 1), new("/camera B", 2)], [new("/camera A Preview", 2)]);

        Assert.All(matches, Assert.Null);
    }

    [Fact]
    public void Png_Is_Reencoded_As_Tiff_And_Real_Tiff_Can_Pass_Through()
    {
        using var image = new Image<Rgba32>(3, 2);
        using var png = new MemoryStream();
        image.SaveAsPng(png);
        var pipeline = new ImagePipeline();

        var tiff = pipeline.Encode(png.ToArray(), ImageOutputFormat.Tiff);

        Assert.Equal("image/tiff", tiff.MimeType);
        Assert.True(BinaryPrimitives.ReadUInt32LittleEndian(tiff.Data) is 0x002A4949 or 0x2A004D4D);
        Assert.Equal((3, 2), pipeline.Identify(tiff.Data));
        Assert.Same(tiff.Data, pipeline.Encode(tiff.Data, ImageOutputFormat.Tiff).Data);
    }

    [Fact]
    public void Capture_Store_Resolves_Only_Issued_Ids()
    {
        var root = Path.Combine(Path.GetTempPath(), "saraff-twain-mcp-regression", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new OutputStore(root);
            var capture = store.Save([1, 2, 3], ".png", "scan");

            Assert.Equal(capture.FilePath, store.Resolve(capture.Id));
            Assert.Null(store.Resolve(capture.FilePath));
            Assert.Null(store.Resolve(Path.GetRelativePath(root, capture.FilePath)));
            Assert.Null(new OutputStore(root).Resolve(capture.Id));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Capture_Store_Does_Not_Return_Replaced_Bytes()
    {
        var root = Path.Combine(Path.GetTempPath(), "saraff-twain-mcp-regression", Guid.NewGuid().ToString("N"));
        try
        {
            var store = new OutputStore(root);
            var capture = store.Save([1, 2, 3], ".png", "scan");
            Assert.Equal(new byte[] { 1, 2, 3 }, await store.ReadAsync(capture.Id, 3));
            Assert.Null(await store.ReadAsync(capture.Id, 2));

            await File.WriteAllBytesAsync(capture.FilePath, [4, 5, 6]);

            Assert.Null(await store.ReadAsync(capture.Id, 3));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
