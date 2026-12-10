using System.Collections.Concurrent;
using Saraff.Twain.Mcp.Core;
using Saraff.TwainX;
using TwainXSession = Saraff.TwainX.TwainX;

namespace Saraff.Twain.Mcp.Twain.TwainX;

public sealed class TwainXProviderOptions
{
    public string? DsmPath { get; init; }

    public int AcquisitionTimeoutMs { get; init; } = 5 * 60 * 1000;

    public long MaxImageBytes { get; init; } = 512L * 1024 * 1024;
}

public sealed class TwainXDeviceProvider : ITwainDeviceProvider
{
    private readonly TwainXProviderOptions _options;
    private readonly OutputStore _outputStore;
    private readonly ImagePipeline _imagePipeline;
    private readonly IVideoEncoder _videoEncoder;
    private readonly TwainXWorker _worker;
    private readonly ConcurrentDictionary<string, CaptureDeviceInfo> _knownDevices = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _disposed;

    public TwainXDeviceProvider(
        TwainXProviderOptions options,
        OutputStore outputStore,
        ImagePipeline imagePipeline,
        IVideoEncoder videoEncoder)
    {
        this._options = options;
        this._outputStore = outputStore;
        this._imagePipeline = imagePipeline;
        this._videoEncoder = videoEncoder;
        this._worker = new TwainXWorker(this.CreateSession);
    }

    public string Backend => "twainx";

    public bool IsAvailable => !this._disposed;

    public async Task<IReadOnlyList<CaptureDeviceInfo>> ListDevicesAsync(
        bool includeCameras,
        CancellationToken cancellationToken = default)
    {
        var result = await this._worker.InvokeAsync(
            session => this.ListDevicesCoreAsync(session, includeCameras, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        this.Remember(result.Devices);
        return result.Devices;
    }

    public async Task<ScanResult> ScanAsync(ScanRequest request, CancellationToken cancellationToken = default)
    {
        var started = Environment.TickCount64;
        var target = DeviceId.Parse(request.DeviceId);
        if (target.Kind == CaptureDeviceKind.Camera)
        {
            return await this.CapturePhotoAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var scan = await this._worker.InvokeAsync(
            session => this.ScanCoreAsync(session, target.SourceIndex, request, cancellationToken), cancellationToken)
            .ConfigureAwait(false);

        return this.BuildScanResult(scan.Frames, request, started, scan.Warning);
    }

    public async Task<ScanResult> CapturePhotoAsync(ScanRequest request, CancellationToken cancellationToken = default)
    {
        var started = Environment.TickCount64;
        var target = DeviceId.Parse(request.DeviceId);
        if (target.Kind != CaptureDeviceKind.Camera)
        {
            throw new InvalidOperationException("The selected device is not a camera.");
        }

        var device = await this.GetCameraDeviceAsync(target, cancellationToken).ConfigureAwait(false);
        var directory = device.CameraPath ?? device.PreviewPath;
        var frames = await this._worker.InvokeAsync(
            session => this.AcquireOnceAsync(session, device.SourceIndex, directory, maxPages: 1, request, cancellationToken),
            cancellationToken)
            .ConfigureAwait(false);
        return this.BuildScanResult(frames, request, started, null);
    }

    public async Task<CameraRecordResult> RecordPreviewAsync(
        CameraRecordRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!request.SaveToDisk)
        {
            return new CameraRecordResult
            {
                Success = false,
                Backend = this.Backend,
                ErrorCode = "video_save_to_disk_required",
                ErrorMessage = "Video recording requires SaveToDisk=true."
            };
        }

        var target = DeviceId.Parse(request.DeviceId);
        if (target.Kind != CaptureDeviceKind.Camera)
        {
            throw new InvalidOperationException("The selected device is not a camera.");
        }

        var device = await this.GetCameraDeviceAsync(target, cancellationToken).ConfigureAwait(false);
        if (!device.HasPreview || string.IsNullOrWhiteSpace(device.PreviewPath))
        {
            return new CameraRecordResult
            {
                Success = false,
                Backend = this.Backend,
                ErrorCode = "camera_preview_not_supported",
                ErrorMessage = "The selected camera has no TWAIN camera preview stream."
            };
        }

        var fps = Math.Clamp(request.Fps, 1, 30);
        var seconds = Math.Clamp(request.Seconds, 1, 60);
        var maxFrames = Math.Min(seconds * fps, 300);
        var tempDirectory = Path.Combine(
            this._outputStore.RootDirectory,
            "tmp",
            "video-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);

        var framePaths = new List<string>(maxFrames);
        try
        {
            var frameRequest = new ScanRequest
            {
                DeviceId = request.DeviceId,
                Format = ImageOutputFormat.Png,
                SaveToDisk = false,
                JpegQuality = request.JpegQuality
            };

            for (var index = 0; index < maxFrames; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var frames = await this._worker.InvokeAsync(
                    session => this.AcquireOnceAsync(
                        session,
                        device.SourceIndex,
                        device.PreviewPath,
                        maxPages: 1,
                        frameRequest,
                        cancellationToken), cancellationToken).ConfigureAwait(false);
                if (frames.Count == 0)
                {
                    break;
                }

                var framePath = Path.Combine(tempDirectory, $"frame-{index + 1:D6}.png");
                var png = this._imagePipeline.Encode(frames[0].Bytes, ImageOutputFormat.Png);
                await File.WriteAllBytesAsync(framePath, png.Data, cancellationToken).ConfigureAwait(false);
                framePaths.Add(framePath);

                if (index + 1 < maxFrames)
                {
                    await Task.Delay(Math.Max(1, 1000 / fps), cancellationToken).ConfigureAwait(false);
                }
            }

            if (framePaths.Count == 0)
            {
                return new CameraRecordResult
                {
                    Success = false,
                    Backend = this.Backend,
                    ErrorCode = "preview_capture_failed",
                    ErrorMessage = "The camera preview did not produce any frames."
                };
            }

            var videoPath = Path.Combine(tempDirectory, "preview.mp4");
            var encoding = await this._videoEncoder.EncodeAsync(framePaths, fps, videoPath, cancellationToken)
                .ConfigureAwait(false);
            if (!encoding.Success || !File.Exists(videoPath))
            {
                return new CameraRecordResult
                {
                    Success = false,
                    Backend = this.Backend,
                    FrameCount = framePaths.Count,
                    ErrorCode = encoding.ErrorCode ?? "video_encoding_failed",
                    ErrorMessage = encoding.ErrorMessage
                };
            }

            var video = this._outputStore.Save(
                await File.ReadAllBytesAsync(videoPath, cancellationToken).ConfigureAwait(false),
                ".mp4",
                "preview-video",
                request.OutputDirectory);
            return new CameraRecordResult
            {
                Success = true,
                Backend = this.Backend,
                FrameCount = framePaths.Count,
                ActualFps = fps,
                DurationMs = (int)Math.Round(framePaths.Count * 1000.0 / fps),
                VideoFileId = video.Id,
                VideoFilePath = video.FilePath
            };
        }
        finally
        {
            try
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
            catch
            {
            }
        }
    }

    public async Task<DoctorInfo> GetDoctorInfoAsync(CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();
        IReadOnlyList<CaptureDeviceInfo> devices = Array.Empty<CaptureDeviceInfo>();
        var fileSystemSupported = false;
        try
        {
            var result = await this._worker.InvokeAsync(
                session => this.ListDevicesCoreAsync(session, includeCameras: true, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            devices = result.Devices;
            fileSystemSupported = result.FileSystemSupported;
            warnings.AddRange(result.Warnings);
            this.Remember(devices);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            warnings.Add(exception.Message);
        }

        return new DoctorInfo
        {
            Platform = RuntimeInformation.PlatformName,
            Backend = this.Backend,
            BackendAvailable = this.IsAvailable,
            DsmPath = this._options.DsmPath ?? Environment.GetEnvironmentVariable("SARAFF_TWAINX_DSM_PATH"),
            FileSystemSupported = fileSystemSupported,
            Devices = devices,
            Warnings = warnings
        };
    }

    public ValueTask DisposeAsync()
    {
        this._disposed = true;
        return this._worker.DisposeAsync();
    }

    private async Task<CameraDevice> GetCameraDeviceAsync(DeviceId target, CancellationToken cancellationToken)
    {
        if (this._knownDevices.TryGetValue(target.RawId, out var known))
        {
            return new CameraDevice(
                known.SourceIndex,
                known.CameraPath,
                known.PreviewPath,
                known.HasPreview);
        }

        var devices = await this.ListDevicesAsync(includeCameras: true, cancellationToken).ConfigureAwait(false);
        var device = devices.FirstOrDefault(item =>
            item.Kind == CaptureDeviceKind.Camera &&
            item.SourceIndex == target.SourceIndex &&
            item.Id == target.RawId);
        if (device is null)
        {
            throw new InvalidOperationException("Camera device was not found: " + target.RawId);
        }

        return new CameraDevice(device.SourceIndex, device.CameraPath, device.PreviewPath, device.HasPreview);
    }

    private async Task<ListResult> ListDevicesCoreAsync(
        TwainXSession twain,
        bool includeCameras,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var devices = new List<CaptureDeviceInfo>();
        var warnings = new List<string>();
        var fileSystemSupported = false;
        try
        {
            this.CloseSource(twain);
            for (var index = 0; index < twain.SourcesCount; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = twain.GetSourceProductName(index);
                var isTwain2 = twain.GetIsSourceTwain2Compatible(index);
                var cameras = includeCameras
                    ? this.TryGetCameras(twain, index, name, isTwain2, warnings, ref fileSystemSupported)
                    : Array.Empty<CaptureDeviceInfo>();
                if (cameras.Count > 0)
                {
                    devices.AddRange(cameras);
                }
                else
                {
                    devices.Add(new CaptureDeviceInfo
                    {
                        Id = $"scanner:twainx:{index}",
                        Backend = this.Backend,
                        Name = name,
                        Kind = CaptureDeviceKind.Scanner,
                        SourceIndex = index,
                        IsTwain2Compatible = isTwain2
                    });
                }
            }

            return new ListResult(devices, warnings, fileSystemSupported);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            warnings.Add(exception.Message);
            return new ListResult(devices, warnings, fileSystemSupported);
        }
    }

    private IReadOnlyList<CaptureDeviceInfo> TryGetCameras(
        TwainXSession twain,
        int sourceIndex,
        string name,
        bool isTwain2,
        List<string> warnings,
        ref bool fileSystemSupported)
    {
        try
        {
            twain.SourceIndex = sourceIndex;
            if (!twain.OpenDataSource())
            {
                return Array.Empty<CaptureDeviceInfo>();
            }

            try
            {
                if (!twain.FileSystem.IsSupported)
                {
                    return Array.Empty<CaptureDeviceInfo>();
                }

                fileSystemSupported = true;
                twain.FileSystem.ChangeDirectory("/");
                var entries = twain.FileSystem.GetEntries();
                var cameras = entries
                    .Select((entry, index) => new { entry, index })
                    .Where(item => item.entry.FileType is TwainFileType.Camera or TwainFileType.CameraTop or TwainFileType.CameraBottom)
                    .ToList();
                if (cameras.Count == 0)
                {
                    return Array.Empty<CaptureDeviceInfo>();
                }

                var previews = CameraPreviewMatcher.Match(
                    cameras.Select(item => new CameraFileSystemEntry(item.entry.Path, item.entry.DeviceGroupMask)).ToArray(),
                    entries.Where(entry => entry.FileType == TwainFileType.CameraPreview)
                        .Select(entry => new CameraFileSystemEntry(entry.Path, entry.DeviceGroupMask)).ToArray());
                return cameras.Select((item, index) => new CaptureDeviceInfo
                {
                    Id = $"camera:twainx:{sourceIndex}:{item.index}",
                    Backend = this.Backend,
                    Name = name,
                    Kind = CaptureDeviceKind.Camera,
                    SourceIndex = sourceIndex,
                    CameraPath = item.entry.Path,
                    PreviewPath = previews[index],
                    HasPreview = previews[index] is not null,
                    IsTwain2Compatible = isTwain2
                }).ToArray();
            }
            finally
            {
                try
                {
                    twain.CloseDataSource();
                }
                catch
                {
                }
            }
        }
        catch (Exception exception)
        {
            warnings.Add("Camera discovery for source " + sourceIndex + " failed: " + exception.Message);
            return Array.Empty<CaptureDeviceInfo>();
        }
    }

    private Task<ScanCoreResult> ScanCoreAsync(
        TwainXSession twain,
        int sourceIndex,
        ScanRequest request,
        CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        var frames = this.AcquireFrames(
            twain,
            sourceIndex,
            directory: null,
            request,
            warnings,
            cancellationToken);
        return Task.FromResult(new ScanCoreResult(
            frames,
            warnings.Count == 0 ? null : string.Join("; ", warnings)));
    }

    private Task<IReadOnlyList<FrameData>> AcquireOnceAsync(
        TwainXSession twain,
        int sourceIndex,
        string? directory,
        int maxPages,
        ScanRequest request,
        CancellationToken cancellationToken)
    {
        var pageRequest = request with { MaxPages = maxPages };
        return Task.FromResult<IReadOnlyList<FrameData>>(
            this.AcquireFrames(twain, sourceIndex, directory, pageRequest, new List<string>(), cancellationToken));
    }

    private IReadOnlyList<FrameData> AcquireFrames(
        TwainXSession twain,
        int sourceIndex,
        string? directory,
        ScanRequest request,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var frames = new List<byte[]>();
        var maxPages = request.MaxPages > 0 ? request.MaxPages : int.MaxValue;
        Exception? error = null;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acquiring = false;

        void OnEndXfer(object? sender, TwainXSession.EndXferEventArgs args)
        {
            lock (frames)
            {
                if (!acquiring || error is not null || cancellationToken.IsCancellationRequested || frames.Count >= maxPages)
                {
                    args.Cancel = true;
                    return;
                }

                try
                {
                    using var buffer = new MemoryStream();
                    args.Stream.CopyTo(buffer);
                    frames.Add(buffer.ToArray());
                }
                catch (Exception exception)
                {
                    error = exception;
                }

                // Let the library reset pending transfers and disable the source before signalling completion.
                args.Cancel = error is not null || cancellationToken.IsCancellationRequested || frames.Count >= maxPages;
            }
        }

        void OnAcquireCompleted(object? sender, EventArgs args) => completed.TrySetResult();
        void OnAcquireError(object? sender, TwainXSession.AcquireErrorEventArgs args)
        {
            lock (frames)
            {
                error ??= args.Exception;
            }

            completed.TrySetResult();
        }
        void OnStateChanged(object? sender, TwainXSession.TwainStateEventArgs args)
        {
            lock (frames)
            {
                // A source can close its UI without ever delivering a transfer.
                if (acquiring && frames.Count == 0 && error is null &&
                    (args.TwainState & TwainXSession.TwainStateFlag.DSEnabled) == 0)
                {
                    completed.TrySetResult();
                }
            }
        }

        var acquisitionFailed = false;
        twain.EndXfer += OnEndXfer;
        twain.AcquireCompleted += OnAcquireCompleted;
        twain.AcquireError += OnAcquireError;
        twain.TwainStateChanged += OnStateChanged;
        try
        {
            twain.ShowUI = request.ShowUi;
            // This applies after a transfer batch, not after each page in the batch.
            twain.DisableAfterAcquire = true;
            this.CloseSource(twain);
            twain.SourceIndex = sourceIndex;
            if (!twain.OpenDataSource())
            {
                throw new InvalidOperationException("Failed to open TWAIN data source " + sourceIndex + ".");
            }

            if (!string.IsNullOrWhiteSpace(directory))
            {
                if (!twain.FileSystem.IsSupported)
                {
                    throw new NotSupportedException("The TWAIN source does not support the file system.");
                }

                twain.FileSystem.ChangeDirectory(directory);
            }

            this.ApplyCapabilities(twain, request, warnings);
            cancellationToken.ThrowIfCancellationRequested();
            lock (frames)
            {
                acquiring = true;
            }

            twain.Acquire();

            var deadline = Environment.TickCount64 + this._options.AcquisitionTimeoutMs;
            while (!completed.Task.IsCompleted)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var remaining = deadline - Environment.TickCount64;
                if (remaining <= 0)
                {
                    throw new TimeoutException("Timed out waiting for TWAIN acquisition to finish.");
                }

                this._worker.PumpMessages();
                completed.Task.Wait((int)Math.Min(remaining, 20), cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            lock (frames)
            {
                if (error is not null)
                {
                    throw new InvalidOperationException(error.Message, error);
                }

                return frames.Select(bytes => new FrameData(bytes)).ToArray();
            }
        }
        catch
        {
            acquisitionFailed = true;
            throw;
        }
        finally
        {
            lock (frames)
            {
                acquiring = false;
            }

            twain.EndXfer -= OnEndXfer;
            twain.AcquireCompleted -= OnAcquireCompleted;
            twain.AcquireError -= OnAcquireError;
            twain.TwainStateChanged -= OnStateChanged;
            try
            {
                var sourceClosed = false;
                try
                {
                    sourceClosed = !acquisitionFailed && twain.CloseDataSource();
                }
                finally
                {
                    if (!sourceClosed)
                    {
                        // Closing the DSM also disables an enabled source; CloseDataSource alone cannot.
                        twain.CloseDSM();
                    }
                }
            }
            catch (Exception cleanupError) when (acquisitionFailed)
            {
                System.Diagnostics.Trace.TraceWarning("TWAIN source cleanup failed: {0}", cleanupError.Message);
            }
        }
    }

    private void CloseSource(TwainXSession twain)
    {
        try
        {
            twain.CloseDataSource();
        }
        catch
        {
        }
    }

    private void ApplyCapabilities(TwainXSession twain, ScanRequest request, List<string> warnings)
    {
        try
        {
            if (twain.Capabilities.XResolution.IsSupported(TwQC.Set))
            {
                twain.Capabilities.XResolution.Set(request.Dpi);
            }

            if (twain.Capabilities.YResolution.IsSupported(TwQC.Set))
            {
                twain.Capabilities.YResolution.Set(request.Dpi);
            }

            if (twain.Capabilities.PixelType.IsSupported(TwQC.Set))
            {
                twain.Capabilities.PixelType.Set(request.ColorMode switch
                {
                    ColorMode.Gray => TwPixelType.Gray,
                    ColorMode.BlackAndWhite => TwPixelType.BW,
                    _ => TwPixelType.RGB
                });
            }

            if (twain.Capabilities.FeederEnabled.IsSupported(TwQC.Set))
            {
                twain.Capabilities.FeederEnabled.Set(request.Feeder);
            }

            if (twain.Capabilities.DuplexEnabled.IsSupported(TwQC.Set))
            {
                twain.Capabilities.DuplexEnabled.Set(request.Duplex);
            }
        }
        catch (Exception exception)
        {
            warnings.Add(exception.Message);
        }
    }

    private ScanResult BuildScanResult(
        IReadOnlyList<FrameData> frames,
        ScanRequest request,
        long started,
        string? warning)
    {
        var pages = new List<ScanPage>();
        var maxPages = request.MaxPages > 0 ? request.MaxPages : int.MaxValue;
        foreach (var frame in frames.Take(maxPages))
        {
            var encoded = this._imagePipeline.Encode(frame.Bytes, request.Format, request.JpegQuality);
            var saved = request.SaveToDisk
                ? this._outputStore.Save(encoded.Data, ExtensionFor(request.Format), "scan", request.OutputDirectory)
                : null;
            pages.Add(new ScanPage
            {
                Data = encoded.Data,
                MimeType = encoded.MimeType,
                Width = encoded.Width,
                Height = encoded.Height,
                PageIndex = pages.Count,
                FileId = saved?.Id,
                FilePath = saved?.FilePath
            });
        }

        return new ScanResult
        {
            Success = pages.Count > 0,
            Backend = this.Backend,
            Pages = pages,
            PageCount = pages.Count,
            ElapsedMs = Environment.TickCount64 - started,
            Warning = warning,
            ErrorCode = pages.Count == 0 ? "no_images" : null,
            ErrorMessage = pages.Count == 0 ? "The TWAIN source did not return an image." : null
        };
    }

    private TwainXSession CreateSession() => new()
    {
        DsmPath = this._options.DsmPath ?? Environment.GetEnvironmentVariable("SARAFF_TWAINX_DSM_PATH")
    };

    private void Remember(IReadOnlyList<CaptureDeviceInfo> devices)
    {
        foreach (var device in devices)
        {
            this._knownDevices[device.Id] = device;
        }
    }

    private static string ExtensionFor(ImageOutputFormat format) => format switch
    {
        ImageOutputFormat.Jpeg => ".jpg",
        ImageOutputFormat.Tiff => ".tiff",
        _ => ".png"
    };

    private sealed record FrameData(byte[] Bytes);

    private sealed record ListResult(
        IReadOnlyList<CaptureDeviceInfo> Devices,
        IReadOnlyList<string> Warnings,
        bool FileSystemSupported);

    private sealed record ScanCoreResult(IReadOnlyList<FrameData> Frames, string? Warning);

    private sealed record CameraDevice(int SourceIndex, string? CameraPath, string? PreviewPath, bool HasPreview);
}

internal sealed record DeviceId(CaptureDeviceKind Kind, int SourceIndex, int EntryIndex, string RawId)
{
    public static DeviceId Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("A device id is required.", nameof(value));
        }

        var parts = value.Split(':');
        if (parts.Length < 3 || parts[1] != "twainx")
        {
            throw new ArgumentException("Invalid twainx device id: " + value, nameof(value));
        }

        if (!int.TryParse(parts[2], out var sourceIndex) || sourceIndex < 0)
        {
            throw new ArgumentException("Invalid source index in device id: " + value, nameof(value));
        }

        if (parts[0] == "camera")
        {
            var entryIndex = parts.Length >= 4 && int.TryParse(parts[3], out var parsed) ? parsed : -1;
            return new DeviceId(CaptureDeviceKind.Camera, sourceIndex, entryIndex, value);
        }

        if (parts[0] == "scanner")
        {
            return new DeviceId(CaptureDeviceKind.Scanner, sourceIndex, -1, value);
        }

        throw new ArgumentException("Invalid device kind in device id: " + value, nameof(value));
    }
}

internal static class RuntimeInformation
{
    public static string PlatformName =>
        OperatingSystem.IsWindows() ? "windows" :
        OperatingSystem.IsLinux() ? "linux" :
        OperatingSystem.IsMacOS() ? "macos" : "unknown";
}

