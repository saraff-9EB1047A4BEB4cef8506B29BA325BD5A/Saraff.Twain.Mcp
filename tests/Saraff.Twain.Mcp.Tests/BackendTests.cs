using Saraff.Twain.Mcp.Core;

namespace Saraff.Twain.Mcp.Tests;

public sealed class CaptureBackendManagerTests
{
    [Fact]
    public void Device_Id_Selects_Backend()
    {
        var manager = new CaptureBackendManager(new ITwainDeviceProvider[]
        {
            new FakeProvider("aux"),
            new FakeProvider("twainx")
        });

        Assert.Equal("aux", manager.GetProviderForDevice("scanner:aux:0").Backend);
        Assert.Equal("twainx", manager.GetProviderForDevice("camera:twainx:0:1").Backend);
    }

    [Fact]
    public void Missing_Backend_Throws()
    {
        var manager = new CaptureBackendManager(new ITwainDeviceProvider[]
        {
            new FakeProvider("twainx")
        });

        Assert.Throws<NotSupportedException>(() => manager.GetProviderForDevice("scanner:aux:0"));
    }

    private sealed class FakeProvider(string backend) : ITwainDeviceProvider
    {
        public string Backend { get; } = backend;

        public bool IsAvailable => true;

        public Task<IReadOnlyList<CaptureDeviceInfo>> ListDevicesAsync(bool includeCameras, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CaptureDeviceInfo>>(Array.Empty<CaptureDeviceInfo>());

        public Task<ScanResult> ScanAsync(ScanRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new ScanResult { Success = false, Backend = this.Backend });

        public Task<ScanResult> CapturePhotoAsync(ScanRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new ScanResult { Success = false, Backend = this.Backend });

        public Task<CameraRecordResult> RecordPreviewAsync(CameraRecordRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new CameraRecordResult { Success = false, Backend = this.Backend });

        public Task<DoctorInfo> GetDoctorInfoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new DoctorInfo
            {
                Platform = "test",
                Backend = this.Backend,
                BackendAvailable = true
            });

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
