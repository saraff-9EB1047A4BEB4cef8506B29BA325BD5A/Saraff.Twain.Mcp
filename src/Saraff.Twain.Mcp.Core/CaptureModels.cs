namespace Saraff.Twain.Mcp.Core;

public sealed record ScanRequest
{
    public string? DeviceId { get; init; }

    public float Dpi { get; init; } = 300;

    public ColorMode ColorMode { get; init; } = ColorMode.Color;

    public bool Duplex { get; init; }

    public bool Feeder { get; init; }

    public int MaxPages { get; init; } = 1;

    public ImageOutputFormat Format { get; init; } = ImageOutputFormat.Png;

    public TransferPreference Transfer { get; init; } = TransferPreference.Native;

    public string? TiffCompression { get; init; }

    public bool ShowUi { get; init; }

    public bool SaveToDisk { get; init; } = true;

    public string? OutputDirectory { get; init; }

    public int JpegQuality { get; init; } = 90;
}

public sealed record ScanPage
{
    public required byte[] Data { get; init; }

    public required string MimeType { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    public int PageIndex { get; init; }

    public string? FileId { get; init; }

    public string? FilePath { get; init; }
}

public sealed record ScanResult
{
    public bool Success { get; init; }

    public required string Backend { get; init; }

    public IReadOnlyList<ScanPage> Pages { get; init; } = Array.Empty<ScanPage>();

    public int PageCount { get; init; }

    public long ElapsedMs { get; init; }

    public string? TiffFileId { get; init; }

    public string? TiffFilePath { get; init; }

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    public string? Warning { get; init; }
}

public sealed record CameraRecordRequest
{
    public string? DeviceId { get; init; }

    public int Seconds { get; init; } = 5;

    public int Fps { get; init; } = 10;

    public bool SaveToDisk { get; init; } = true;

    public string? OutputDirectory { get; init; }

    public int JpegQuality { get; init; } = 90;
}

public sealed record CameraRecordResult
{
    public bool Success { get; init; }

    public required string Backend { get; init; }

    public int FrameCount { get; init; }

    public double ActualFps { get; init; }

    public int DurationMs { get; init; }

    public string? VideoFileId { get; init; }

    public string? VideoFilePath { get; init; }

    public IReadOnlyList<ScanPage> Frames { get; init; } = Array.Empty<ScanPage>();

    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    public string? Warning { get; init; }
}

public sealed record DoctorInfo
{
    public required string Platform { get; init; }

    public required string Backend { get; init; }

    public bool BackendAvailable { get; init; }

    public string? HostPath { get; init; }

    public string? DsmPath { get; init; }

    public bool FileSystemSupported { get; init; }

    public IReadOnlyList<CaptureDeviceInfo> Devices { get; init; } = Array.Empty<CaptureDeviceInfo>();

    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}
