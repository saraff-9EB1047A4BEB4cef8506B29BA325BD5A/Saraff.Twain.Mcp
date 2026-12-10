namespace Saraff.Twain.Mcp.Core;

public sealed record CaptureDeviceInfo
{
    public required string Id { get; init; }

    public required string Backend { get; init; }

    public required string Name { get; init; }

    public CaptureDeviceKind Kind { get; init; }

    public int SourceIndex { get; init; }

    public string? CameraPath { get; init; }

    public string? PreviewPath { get; init; }

    public bool HasPreview { get; init; }

    public bool VideoSupported => this.Kind == CaptureDeviceKind.Camera && this.HasPreview;

    public string? Bitness { get; init; }

    public bool IsTwain2Compatible { get; init; }
}
