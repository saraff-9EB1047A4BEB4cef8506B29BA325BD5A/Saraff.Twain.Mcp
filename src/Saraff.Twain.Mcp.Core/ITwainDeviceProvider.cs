namespace Saraff.Twain.Mcp.Core;

public interface ITwainDeviceProvider : IAsyncDisposable
{
    string Backend { get; }

    bool IsAvailable { get; }

    Task<IReadOnlyList<CaptureDeviceInfo>> ListDevicesAsync(
        bool includeCameras,
        CancellationToken cancellationToken = default);

    Task<ScanResult> ScanAsync(ScanRequest request, CancellationToken cancellationToken = default);

    Task<ScanResult> CapturePhotoAsync(ScanRequest request, CancellationToken cancellationToken = default);

    Task<CameraRecordResult> RecordPreviewAsync(
        CameraRecordRequest request,
        CancellationToken cancellationToken = default);

    Task<DoctorInfo> GetDoctorInfoAsync(CancellationToken cancellationToken = default);
}
