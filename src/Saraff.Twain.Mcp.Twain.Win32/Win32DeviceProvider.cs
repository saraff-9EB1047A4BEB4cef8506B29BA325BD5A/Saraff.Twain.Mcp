using System.Collections.Concurrent;
using System.Drawing.Imaging;
using Saraff.Twain.Mcp.Core;
using Twain32Session = Saraff.Twain.Twain32;

namespace Saraff.Twain.Mcp.Twain.Win32;

public sealed class Win32ProviderOptions
{
    public string? DsmPath { get; init; }

    public int MaxFrames { get; init; } = 300;

    public long MaxImageBytes { get; init; } = 512L * 1024 * 1024;
}

public sealed class Win32DeviceProvider : ITwainDeviceProvider
{
    private readonly Win32ProviderOptions _options;
    private readonly OutputStore _outputStore;
    private readonly ImagePipeline _imagePipeline;
    private readonly IVideoEncoder _videoEncoder;
    private readonly Twain32Worker _worker;
    private readonly ConcurrentDictionary<string, CaptureDeviceInfo> _knownDevices = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _disposed;

    public Win32DeviceProvider(
        Win32ProviderOptions options,
        OutputStore outputStore,
        ImagePipeline imagePipeline,
        IVideoEncoder videoEncoder)
    {
        this._options = options;
        this._outputStore = outputStore;
        this._imagePipeline = imagePipeline;
        this._videoEncoder = videoEncoder;
        this._worker = new Twain32Worker(this.CreateSession);
    }

    public string Backend => "win32";

    public bool IsAvailable => !this._disposed;

    public async Task<IReadOnlyList<CaptureDeviceInfo>> ListDevicesAsync(
        bool includeCameras,
        CancellationToken cancellationToken = default)
    {
        var result = await this._worker.InvokeAsync(
            session => Task.FromResult(this.ListDevicesCore(session, includeCameras, cancellationToken)), cancellationToken)
            .ConfigureAwait(false);
        foreach (var device in result)
        {
            this._knownDevices[device.Id] = device;
        }

        return result;
    }

    public async Task<ScanResult> ScanAsync(ScanRequest request, CancellationToken cancellationToken = default)
    {
        var started = Environment.TickCount64;
        var target = DeviceId.Parse(request.DeviceId);
        if (target.Kind == CaptureDeviceKind.Camera)
        {
            return await this.CapturePhotoAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var frames = await this._worker.InvokeAsync(
            session => Task.FromResult(this.AcquireFrames(
                session,
                target.SourceIndex,
                directory: null,
                maxFrames: Math.Clamp(request.MaxPages, 1, 100),
                video: false,
                cancellationToken)), cancellationToken)
            .ConfigureAwait(false);
        return this.BuildScanResult(frames, request, started, null);
    }

    public async Task<ScanResult> CapturePhotoAsync(ScanRequest request, CancellationToken cancellationToken = default)
    {
        var started = Environment.TickCount64;
        var target = DeviceId.Parse(request.DeviceId);
        if (target.Kind != CaptureDeviceKind.Camera)
        {
            throw new InvalidOperationException("The selected device is not a camera.");
        }

        var device = await this.GetCameraAsync(target, cancellationToken).ConfigureAwait(false);
        var directory = device.PreviewPath ?? device.CameraPath;
        var frames = await this._worker.InvokeAsync(
            session => Task.FromResult(this.AcquireFrames(
                session,
                device.SourceIndex,
                directory,
                maxFrames: 1,
                video: !string.IsNullOrWhiteSpace(device.PreviewPath),
                cancellationToken)), cancellationToken)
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

        var device = await this.GetCameraAsync(target, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(device.PreviewPath))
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
        var maxFrames = Math.Min(Math.Clamp(request.Seconds, 1, 60) * fps, this._options.MaxFrames);
        var frames = await this._worker.InvokeAsync(
            session => Task.FromResult(this.AcquireFrames(
                session,
                device.SourceIndex,
                device.PreviewPath,
                maxFrames,
                video: true,
                cancellationToken)), cancellationToken)
            .ConfigureAwait(false);
        if (frames.Count == 0)
        {
            return new CameraRecordResult
            {
                Success = false,
                Backend = this.Backend,
                ErrorCode = "preview_capture_failed",
                ErrorMessage = "The camera preview did not produce any frames."
            };
        }

        var tempDirectory = Path.Combine(
            this._outputStore.RootDirectory,
            "tmp",
            "video-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        try
        {
            var framePaths = new List<string>(frames.Count);
            for (var index = 0; index < frames.Count; index++)
            {
                var framePath = Path.Combine(tempDirectory, $"frame-{index + 1:D6}.png");
                await File.WriteAllBytesAsync(framePath, frames[index].Bytes, cancellationToken).ConfigureAwait(false);
                framePaths.Add(framePath);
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
                    FrameCount = frames.Count,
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
                FrameCount = frames.Count,
                ActualFps = fps,
                DurationMs = (int)Math.Round(frames.Count * 1000.0 / fps),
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
        try
        {
            devices = await this._worker.InvokeAsync(
                session => Task.FromResult(this.ListDevicesCore(session, includeCameras: true, cancellationToken)), cancellationToken)
                .ConfigureAwait(false);
            foreach (var device in devices)
            {
                this._knownDevices[device.Id] = device;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            warnings.Add(exception.Message);
        }

        return new DoctorInfo
        {
            Platform = "windows",
            Backend = this.Backend,
            BackendAvailable = this.IsAvailable,
            FileSystemSupported = devices.Any(device => device.Kind == CaptureDeviceKind.Camera),
            Devices = devices,
            Warnings = warnings
        };
    }

    public ValueTask DisposeAsync()
    {
        this._disposed = true;
        return this._worker.DisposeAsync();
    }

    private IReadOnlyList<CaptureDeviceInfo> ListDevicesCore(
        Twain32Session twain,
        bool includeCameras,
        CancellationToken cancellationToken)
    {
        var devices = new List<CaptureDeviceInfo>();
        for (var index = 0; index < twain.SourcesCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = twain.GetSourceProductName(index);
            var isTwain2 = twain.GetIsSourceTwain2Compatible(index);
            var cameras = includeCameras
                ? this.TryGetCameras(twain, index, name, isTwain2)
                : Array.Empty<CaptureDeviceInfo>();
            if (cameras.Count > 0)
            {
                devices.AddRange(cameras);
            }
            else
            {
                devices.Add(new CaptureDeviceInfo
                {
                    Id = $"scanner:win32:{index}",
                    Backend = this.Backend,
                    Name = name,
                    Kind = CaptureDeviceKind.Scanner,
                    SourceIndex = index,
                    IsTwain2Compatible = isTwain2
                });
            }
        }

        return devices;
    }

    private IReadOnlyList<CaptureDeviceInfo> TryGetCameras(
        Twain32Session twain,
        int sourceIndex,
        string name,
        bool isTwain2)
    {
        try
        {
            this.CloseSource(twain);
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

                twain.FileSystem.ChangeDirectory("/");
                var entries = twain.FileSystem.GetEntries();
                var cameras = entries
                    .Select((entry, index) => new { entry, index })
                    .Where(item => item.entry.FileType is Saraff.Twain.TwainFileType.Camera or Saraff.Twain.TwainFileType.CameraTop or Saraff.Twain.TwainFileType.CameraBottom)
                    .ToList();
                if (cameras.Count == 0)
                {
                    return Array.Empty<CaptureDeviceInfo>();
                }

                var previews = CameraPreviewMatcher.Match(
                    cameras.Select(item => new CameraFileSystemEntry(item.entry.Path, item.entry.DeviceGroupMask)).ToArray(),
                    entries.Where(entry => entry.FileType == Saraff.Twain.TwainFileType.CameraPreview)
                        .Select(entry => new CameraFileSystemEntry(entry.Path, entry.DeviceGroupMask)).ToArray());
                return cameras.Select((item, index) => new CaptureDeviceInfo
                {
                    Id = $"camera:win32:{sourceIndex}:{item.index}",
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
                this.CloseSource(twain);
            }
        }
        catch
        {
            return Array.Empty<CaptureDeviceInfo>();
        }
    }

    private async Task<CameraDevice> GetCameraAsync(DeviceId target, CancellationToken cancellationToken)
    {
        if (this._knownDevices.TryGetValue(target.RawId, out var known))
        {
            return new CameraDevice(known.SourceIndex, known.CameraPath, known.PreviewPath);
        }

        var devices = await this.ListDevicesAsync(includeCameras: true, cancellationToken).ConfigureAwait(false);
        var device = devices.FirstOrDefault(item =>
            item.Kind == CaptureDeviceKind.Camera &&
            string.Equals(item.Id, target.RawId, StringComparison.OrdinalIgnoreCase));
        return device is null
            ? throw new InvalidOperationException("Camera device was not found: " + target.RawId)
            : new CameraDevice(device.SourceIndex, device.CameraPath, device.PreviewPath);
    }

    private IReadOnlyList<FrameData> AcquireFrames(
        Twain32Session twain,
        int sourceIndex,
        string? directory,
        int maxFrames,
        bool video,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var frames = new List<byte[]>();
        var acquisitionFailed = false;
        try
        {
            this.CloseSource(twain);
            twain.SourceIndex = sourceIndex;
            twain.ShowUI = false;
            twain.DisableAfterAcquire = !video;
            if (!twain.OpenDataSource())
            {
                throw new InvalidOperationException("Failed to open TWAIN source " + sourceIndex + ".");
            }

            if (!string.IsNullOrWhiteSpace(directory))
            {
                if (!twain.FileSystem.IsSupported)
                {
                    throw new NotSupportedException("The TWAIN source does not support the file system.");
                }

                twain.FileSystem.ChangeDirectory(directory);
            }

            if (video)
            {
                twain.SetCap(Saraff.Twain.TwCap.XferCount, (short)-1);
            }
            else
            {
                twain.ResetCap(Saraff.Twain.TwCap.XferCount);
            }

            var stop = 0;
            Exception? error = null;
            void StopWithError(Exception exception)
            {
                Interlocked.CompareExchange(ref error, exception, null);
                Volatile.Write(ref stop, 1);
            }

            void OnEndXfer(object? sender, Twain32Session.EndXferEventArgs args)
            {
                lock (frames)
                {
                    if (cancellationToken.IsCancellationRequested || Volatile.Read(ref stop) != 0)
                    {
                        args.Cancel = true;
                        return;
                    }

                    try
                    {
                        if (args.Image is not null)
                        {
                            using var buffer = new MemoryStream();
                            args.Image.Save(buffer, ImageFormat.Png);
                            frames.Add(buffer.ToArray());
                        }
                    }
                    catch (Exception exception)
                    {
                        StopWithError(exception);
                    }

                    if (frames.Count >= maxFrames || cancellationToken.IsCancellationRequested || Volatile.Read(ref stop) != 0)
                    {
                        args.Cancel = true;
                        Volatile.Write(ref stop, 1);
                    }
                }
            }

            void OnAcquireError(object? sender, Twain32Session.AcquireErrorEventArgs args) => StopWithError(args.Exception);
            void OnStateChanged(object? sender, Twain32Session.TwainStateEventArgs args)
            {
                if ((args.TwainState & Twain32Session.TwainStateFlag.DSEnabled) == 0)
                {
                    Volatile.Write(ref stop, 1);
                }
            }

            // Acquire runs a WinForms message loop on the worker STA. Exit it there, even if
            // the source hasn't delivered a frame. Source teardown runs after Acquire unwinds.
            using var stopTimer = new System.Windows.Forms.Timer { Interval = 20 };
            stopTimer.Tick += (_, _) =>
            {
                if (System.Windows.Forms.Application.MessageLoop &&
                    (cancellationToken.IsCancellationRequested || Volatile.Read(ref stop) != 0))
                {
                    System.Windows.Forms.Application.ExitThread();
                }
            };

            twain.EndXfer += OnEndXfer;
            twain.AcquireError += OnAcquireError;
            twain.TwainStateChanged += OnStateChanged;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                stopTimer.Start();
                twain.Acquire();
            }
            finally
            {
                stopTimer.Stop();
                Volatile.Write(ref stop, 1);
                twain.EndXfer -= OnEndXfer;
                twain.AcquireError -= OnAcquireError;
                twain.TwainStateChanged -= OnStateChanged;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref error) is { } acquireError)
            {
                throw new InvalidOperationException(acquireError.Message, acquireError);
            }

            lock (frames)
            {
                return frames.Select(bytes => new FrameData(bytes)).ToArray();
            }
        }
        catch
        {
            acquisitionFailed = true;
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        finally
        {
            try
            {
                // The WinForms loop and legacy message filter belong to this acquisition.
                // Do not reuse the session after exiting that loop early.
                this._worker.CloseSession();
            }
            catch (Exception cleanupError) when (acquisitionFailed || cancellationToken.IsCancellationRequested)
            {
                System.Diagnostics.Trace.TraceWarning("TWAIN session cleanup failed: {0}", cleanupError.Message);
            }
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
                ? this._outputStore.Save(encoded.Data, ExtensionFor(request.Format), "capture", request.OutputDirectory)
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

    private void CloseSource(Twain32Session twain)
    {
        try
        {
            twain.CloseDataSource();
        }
        catch
        {
        }
    }

    private Twain32Session CreateSession() => new()
    {
        DsmPath = this._options.DsmPath ?? Environment.GetEnvironmentVariable("SARAFF_TWAIN_DSM_PATH")
    };

    private static string ExtensionFor(ImageOutputFormat format) => format switch
    {
        ImageOutputFormat.Jpeg => ".jpg",
        ImageOutputFormat.Tiff => ".tiff",
        _ => ".png"
    };

    private sealed record FrameData(byte[] Bytes);

    private sealed record CameraDevice(int SourceIndex, string? CameraPath, string? PreviewPath);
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
        if (parts.Length < 3 || parts[1] != "win32")
        {
            throw new ArgumentException("Invalid win32 device id: " + value, nameof(value));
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
