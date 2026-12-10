namespace Saraff.Twain.Mcp.Core;

public enum CaptureDeviceKind
{
    Scanner,
    Camera
}

public enum ColorMode
{
    Color,
    Gray,
    BlackAndWhite
}

public enum ImageOutputFormat
{
    Png,
    Jpeg,
    Tiff
}

public enum TransferPreference
{
    Native,
    Memory,
    MemoryTiff,
    MemoryMultipageTiff
}
