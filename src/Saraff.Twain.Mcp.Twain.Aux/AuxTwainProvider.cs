using System.Collections.Concurrent;
using System.Drawing.Imaging;
using Saraff.Twain.Aux.Client;
using Saraff.Twain.Aux.Contracts;
using Saraff.Twain.Aux.Transport;
using Saraff.Twain.Mcp.Core;
using CaptureColorMode = Saraff.Twain.Mcp.Core.ColorMode;

namespace Saraff.Twain.Mcp.Twain.Aux;

public sealed class AuxProviderOptions
{
    public string? HostPath { get; init; }

    public string? HostDirectory { get; init; }

    public string HostExecutableName { get; init; } = "Saraff.Twain.Mcp.Host.exe";

    public string? Bitness { get; init; }

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(20);

    public string? TransferDirectory { get; init; }

    public long MaxImageBytes { get; init; } = 512L * 1024 * 1024;
}

public sealed class AuxTwainProvider : ITwainDeviceProvider
{
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(5);
    private readonly AuxProviderOptions _options;
    private readonly OutputStore _outputStore;
    private readonly ImagePipeline _imagePipeline;
    private readonly IVideoEncoder _videoEncoder;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _disposeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, CaptureDeviceInfo> _knownDevices = new(StringComparer.OrdinalIgnoreCase);
    private readonly IReadOnlyList<string> _hostCandidates;
    private TwainAuxClient? _client;
    private int? _openSourceIndex;
    private int? _previousDefaultSource;
    private string? _resolvedHostPath;
    private int _disposed;

    public AuxTwainProvider(
        AuxProviderOptions options,
        OutputStore outputStore,
        ImagePipeline imagePipeline,
        IVideoEncoder videoEncoder)
    {
        this._options = options;
        this._outputStore = outputStore;
        this._imagePipeline = imagePipeline;
        this._videoEncoder = videoEncoder;
        this._hostCandidates = HostPathResolver.ResolveCandidates(options);
        this._resolvedHostPath = this._hostCandidates.FirstOrDefault();
    }

    public string Backend => "aux";

    public bool IsAvailable => this._hostCandidates.Any(HostPathResolver.IsExecutable);

    public async Task<IReadOnlyList<CaptureDeviceInfo>> ListDevicesAsync(
        bool includeCameras,
        CancellationToken cancellationToken = default)
    {
        using var operation = this.LinkOperation(cancellationToken);
        cancellationToken = operation.Token;
        await this._gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var client = await this.EnsureClientAsync(cancellationToken).ConfigureAwait(false);
            await this.EnsureDsmOpenAsync(client, cancellationToken).ConfigureAwait(false);
            var sources = await client.GetSourcesAsync(cancellationToken).ConfigureAwait(false);
            var devices = new List<CaptureDeviceInfo>();

            foreach (var source in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var cameras = includeCameras
                    ? await this.TryGetCamerasAsync(
                        await this.EnsureClientAsync(cancellationToken).ConfigureAwait(false), source, cancellationToken)
                        .ConfigureAwait(false)
                    : Array.Empty<CaptureDeviceInfo>();

                if (cameras.Count > 0)
                {
                    devices.AddRange(cameras);
                }
                else
                {
                    devices.Add(new CaptureDeviceInfo
                    {
                        Id = $"scanner:aux:{source.Index}",
                        Backend = this.Backend,
                        Name = source.ProductName,
                        Kind = CaptureDeviceKind.Scanner,
                        SourceIndex = source.Index,
                        Bitness = client.Info.Bitness,
                        IsTwain2Compatible = source.IsTwain2Compatible
                    });
                }
            }

            foreach (var device in devices)
            {
                this._knownDevices[device.Id] = device;
            }

            return devices;
        }
        finally
        {
            this._gate.Release();
        }
    }

    public async Task<ScanResult> ScanAsync(ScanRequest request, CancellationToken cancellationToken = default)
    {
        using var operation = this.LinkOperation(cancellationToken);
        cancellationToken = operation.Token;
        var started = Environment.TickCount64;
        await this._gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var client = await this.EnsureClientAsync(cancellationToken).ConfigureAwait(false);
            var target = DeviceId.Parse(request.DeviceId);
            if (target.Kind == CaptureDeviceKind.Camera)
            {
                return await this.CaptureCameraPhotoLockedAsync(client, target, request, started, cancellationToken)
                    .ConfigureAwait(false);
            }

            return await this.ScanLockedAsync(client, target.SourceIndex, request, started, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            this._gate.Release();
        }
    }

    public async Task<ScanResult> CapturePhotoAsync(ScanRequest request, CancellationToken cancellationToken = default)
    {
        using var operation = this.LinkOperation(cancellationToken);
        cancellationToken = operation.Token;
        var started = Environment.TickCount64;
        await this._gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var client = await this.EnsureClientAsync(cancellationToken).ConfigureAwait(false);
            var target = DeviceId.Parse(request.DeviceId);
            if (target.Kind != CaptureDeviceKind.Camera)
            {
                throw new InvalidOperationException("The selected device is not a camera.");
            }

            return await this.CaptureCameraPhotoLockedAsync(client, target, request, started, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            this._gate.Release();
        }
    }

    public async Task<CameraRecordResult> RecordPreviewAsync(
        CameraRecordRequest request,
        CancellationToken cancellationToken = default)
    {
        using var operation = this.LinkOperation(cancellationToken);
        cancellationToken = operation.Token;
        cancellationToken.ThrowIfCancellationRequested();
        if (!request.SaveToDisk)
        {
            return new CameraRecordResult
            {
                Success = false,
                Backend = this.Backend,
                ErrorCode = "video_save_to_disk_required",
                ErrorMessage = "Video recording requires saveToDisk=true."
            };
        }

        await this._gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var client = await this.EnsureClientAsync(cancellationToken).ConfigureAwait(false);
            var target = DeviceId.Parse(request.DeviceId);
            if (target.Kind != CaptureDeviceKind.Camera)
            {
                throw new InvalidOperationException("The selected device is not a camera.");
            }

            target = await this.ResolveCameraLockedAsync(client, target, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(target.PreviewPath))
            {
                return new CameraRecordResult
                {
                    Success = false,
                    Backend = this.Backend,
                    ErrorCode = "camera_preview_not_supported",
                    ErrorMessage = "The selected camera has no TWAIN camera preview stream."
                };
            }

            client = await this.EnsureClientAsync(cancellationToken).ConfigureAwait(false);
            var fps = Math.Clamp(request.Fps, 1, 30);
            var seconds = Math.Clamp(request.Seconds, 1, 60);
            var frameCount = Math.Min(seconds * fps, 300);
            var tempDirectory = Path.Combine(
                this._outputStore.RootDirectory,
                "tmp",
                "video-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDirectory);

            var framePaths = new List<string>(frameCount);
            try
            {
                var frames = await this.CapturePreviewFramesLockedAsync(
                    client,
                    target,
                    frameCount,
                    TimeSpan.FromSeconds(seconds + 10),
                    cancellationToken).ConfigureAwait(false);
                for (var index = 0; index < frames.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var encoded = this._imagePipeline.Encode(frames[index], ImageOutputFormat.Png);
                    var framePath = Path.Combine(tempDirectory, $"frame-{index + 1:D6}.png");
                    await File.WriteAllBytesAsync(framePath, encoded.Data, cancellationToken).ConfigureAwait(false);
                    framePaths.Add(framePath);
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

                var outputPath = Path.Combine(tempDirectory, "preview.mp4");
                var encoding = await this._videoEncoder.EncodeAsync(framePaths, fps, outputPath, cancellationToken)
                    .ConfigureAwait(false);
                if (!encoding.Success || !File.Exists(outputPath))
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

                var videoBytes = await File.ReadAllBytesAsync(outputPath, cancellationToken).ConfigureAwait(false);
                var video = this._outputStore.Save(videoBytes, ".mp4", "preview-video", request.OutputDirectory);
                return new CameraRecordResult
                {
                    Success = true,
                    Backend = this.Backend,
                    FrameCount = framePaths.Count,
                    ActualFps = fps,
                    DurationMs = (int)Math.Round(framePaths.Count * 1000.0 / fps),
                    VideoFileId = video.Id,
                    VideoFilePath = video.FilePath,
                    Warning = framePaths.Count < seconds * fps
                        ? "The recording contains fewer frames than requested. Duration reflects MP4 playback."
                        : null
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
        finally
        {
            this._gate.Release();
        }
    }

    public async Task<DoctorInfo> GetDoctorInfoAsync(CancellationToken cancellationToken = default)
    {
        using var operation = this.LinkOperation(cancellationToken);
        cancellationToken = operation.Token;
        var warnings = new List<string>();
        var devices = Array.Empty<CaptureDeviceInfo>();
        var fileSystemSupported = false;
        string? dsmPath = null;
        var available = this.IsAvailable;

        if (!available)
        {
            warnings.Add("Aux host executable was not found.");
        }
        else
        {
            try
            {
                await this._gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var client = await this.EnsureClientAsync(cancellationToken).ConfigureAwait(false);
                    dsmPath = client.Info.DsmPath;
                    await this.EnsureDsmOpenAsync(client, cancellationToken).ConfigureAwait(false);
                    var sources = await client.GetSourcesAsync(cancellationToken).ConfigureAwait(false);
                    var list = new List<CaptureDeviceInfo>();
                    foreach (var source in sources)
                    {
                        var cameras = await this.TryGetCamerasAsync(
                            await this.EnsureClientAsync(cancellationToken).ConfigureAwait(false), source, cancellationToken,
                            () => fileSystemSupported = true).ConfigureAwait(false);
                        if (cameras.Count > 0)
                        {
                            list.AddRange(cameras);
                        }
                        else
                        {
                            list.Add(new CaptureDeviceInfo
                            {
                                Id = $"scanner:aux:{source.Index}",
                                Backend = this.Backend,
                                Name = source.ProductName,
                                Kind = CaptureDeviceKind.Scanner,
                                SourceIndex = source.Index,
                                Bitness = client.Info.Bitness,
                                IsTwain2Compatible = source.IsTwain2Compatible
                            });
                        }
                    }

                    devices = list.ToArray();
                }
                finally
                {
                    this._gate.Release();
                }
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                warnings.Add(exception.Message);
            }
        }

        return new DoctorInfo
        {
            Platform = RuntimeInformation.PlatformName,
            Backend = this.Backend,
            BackendAvailable = available,
            HostPath = this._resolvedHostPath,
            DsmPath = dsmPath,
            FileSystemSupported = fileSystemSupported,
            Devices = devices,
            Warnings = warnings
        };
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref this._disposed, 1) != 0)
        {
            await this._disposeCompletion.Task.ConfigureAwait(false);
            return;
        }

        try
        {
            await this._lifetime.CancelAsync().ConfigureAwait(false);
            await this._gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (this._client is { } client)
                {
                    await this.DisposeClientAsync(client, abort: false).ConfigureAwait(false);
                }
            }
            finally
            {
                this._gate.Release();
            }
        }
        finally
        {
            this._lifetime.Dispose();
            this._disposeCompletion.TrySetResult();
        }
    }

    private CancellationTokenSource LinkOperation(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref this._disposed) != 0, this);
        return CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this._lifetime.Token);
    }

    private async Task<ScanResult> ScanLockedAsync(
        TwainAuxClient client,
        int sourceIndex,
        ScanRequest request,
        long started,
        CancellationToken cancellationToken)
    {
        var results = new List<(TransferResult Result, byte[]? Bytes, Exception? ReadError)>();
        var maxPages = request.MaxPages > 0 ? request.MaxPages : int.MaxValue;
        var accepting = true;
        string? warning;
        Task? acquireTask = null;
        EventHandler<TransferResult> handler = (_, result) =>
        {
            using (result.Image)
            {
                lock (results)
                {
                    if (!accepting || results.Count >= maxPages)
                    {
                        return;
                    }

                    try
                    {
                        results.Add((result, string.IsNullOrWhiteSpace(result.Error) ? GetResultBytes(result) : null, null));
                    }
                    catch (Exception exception)
                    {
                        results.Add((result, null, exception));
                    }
                }
            }
        };

        client.TransferCompleted += handler;
        try
        {
            await this.SelectSourceAndOpenAsync(client, sourceIndex, cancellationToken).ConfigureAwait(false);
            warning = await this.ApplyScannerCapabilitiesAsync(client, request, cancellationToken).ConfigureAwait(false);
            var acquire = new AcquireRequest
            {
                Mode = ToTransferMode(request.Transfer),
                ShowUI = request.ShowUi,
                DisableAfterAcquire = true,
                Transfer = new TransferOptions
                {
                    NativeFormat = request.Transfer is TransferPreference.MemoryTiff or TransferPreference.MemoryMultipageTiff
                        ? NativeImageFormat.Tiff
                        : NativeImageFormat.Bmp,
                    TiffCompression = request.TiffCompression,
                    MaxNativeImageBytes = this._options.MaxImageBytes,
                    MaxTiffBytes = this._options.MaxImageBytes
                }
            };

            cancellationToken.ThrowIfCancellationRequested();
            acquireTask = client.AcquireAsync(acquire);
            await acquireTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (results)
            {
                accepting = false;
            }

            try
            {
                await this.StopCaptureAsync(client, acquireTask, callbackStopRequested: false).ConfigureAwait(false);
            }
            finally
            {
                client.TransferCompleted -= handler;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var pages = new List<ScanPage>();
        string? tiffFileId = null;
        string? tiffFilePath = null;
        foreach (var (result, bytes, readError) in results)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(result.Error))
            {
                throw new InvalidOperationException(result.Error);
            }

            if (bytes is null)
            {
                throw new InvalidOperationException("The scanner returned no readable image data.", readError);
            }

            if (request.SaveToDisk && result.Format == NativeImageFormat.Tiff && result.PageCount > 1)
            {
                var tiff = this._outputStore.Save(bytes, ".tiff", "scan", request.OutputDirectory);
                tiffFileId = tiff.Id;
                tiffFilePath = tiff.FilePath;
            }

            var encoded = this._imagePipeline.Encode(bytes, request.Format, request.JpegQuality);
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
            PageCount = results.Sum(item => Math.Max(1, item.Result.PageCount)),
            ElapsedMs = Environment.TickCount64 - started,
            TiffFileId = tiffFileId,
            TiffFilePath = tiffFilePath,
            Warning = warning,
            ErrorCode = pages.Count == 0 ? "no_images" : null,
            ErrorMessage = pages.Count == 0 ? "The scanner did not return an image." : null
        };
    }

    private async Task<ScanResult> CaptureCameraPhotoLockedAsync(
        TwainAuxClient client,
        DeviceId target,
        ScanRequest request,
        long started,
        CancellationToken cancellationToken)
    {
        target = await this.ResolveCameraLockedAsync(client, target, cancellationToken).ConfigureAwait(false);
        string? previewWarning = null;
        IReadOnlyList<byte[]> frames = Array.Empty<byte[]>();
        if (!string.IsNullOrWhiteSpace(target.PreviewPath))
        {
            try
            {
                client = await this.EnsureClientAsync(cancellationToken).ConfigureAwait(false);
                frames = await this.CapturePreviewFramesLockedAsync(
                    client, target, 1, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
                if (frames.Count == 0)
                {
                    previewWarning = "The preview did not return an image; tried the still-camera path.";
                }
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                previewWarning = "Preview capture failed; tried the still-camera path: " + exception.Message;
            }
        }

        if (frames.Count == 0)
        {
            client = await this.EnsureClientAsync(cancellationToken).ConfigureAwait(false);
            frames = await this.CaptureCameraFramesLockedAsync(
                client, target.SourceIndex, target.CameraPath, preview: false, 1, TimeSpan.FromSeconds(15), cancellationToken)
                .ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (frames.Count == 0)
        {
            return new ScanResult
            {
                Success = false,
                Backend = this.Backend,
                ErrorCode = "camera_capture_failed",
                ErrorMessage = "The camera did not return an image.",
                ElapsedMs = Environment.TickCount64 - started,
                Warning = previewWarning
            };
        }

        var encoded = this._imagePipeline.Encode(frames[0], request.Format, request.JpegQuality);
        var saved = request.SaveToDisk
            ? this._outputStore.Save(encoded.Data, ExtensionFor(request.Format), "camera", request.OutputDirectory)
            : null;
        return new ScanResult
        {
            Success = true,
            Backend = this.Backend,
            Pages = new[]
            {
                new ScanPage
                {
                    Data = encoded.Data,
                    MimeType = encoded.MimeType,
                    Width = encoded.Width,
                    Height = encoded.Height,
                    PageIndex = 0,
                    FileId = saved?.Id,
                    FilePath = saved?.FilePath
                }
            },
            PageCount = 1,
            ElapsedMs = Environment.TickCount64 - started,
            Warning = previewWarning
        };
    }

    private Task<IReadOnlyList<byte[]>> CapturePreviewFramesLockedAsync(
        TwainAuxClient client,
        DeviceId target,
        int maxFrames,
        TimeSpan timeout,
        CancellationToken cancellationToken) => this.CaptureCameraFramesLockedAsync(
            client, target.SourceIndex, target.PreviewPath, preview: true, maxFrames, timeout, cancellationToken);

    private async Task<IReadOnlyList<byte[]>> CaptureCameraFramesLockedAsync(
        TwainAuxClient client,
        int sourceIndex,
        string? directory,
        bool preview,
        int maxFrames,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return Array.Empty<byte[]>();
        }

        var frames = new List<byte[]>(maxFrames);
        var enough = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepting = true;
        Task? acquireTask = null;

        EventHandler<TransferResult> onTransfer = (_, result) =>
        {
            using (result.Image)
            {
                lock (frames)
                {
                    if (!accepting || frames.Count >= maxFrames || !string.IsNullOrWhiteSpace(result.Error))
                    {
                        return;
                    }

                    try
                    {
                        frames.Add(GetResultBytes(result));
                    }
                    catch (Exception exception) when (exception is IOException or InvalidOperationException or ArgumentException
                        or System.Runtime.InteropServices.ExternalException)
                    {
                        return;
                    }

                    if (frames.Count == maxFrames)
                    {
                        stop.TrySetResult();
                        enough.TrySetResult();
                    }
                }
            }
        };

        // Aux invokes this after delivering the native frame, while the host STA can still stop the transfer.
        EventHandler<EndXferEventArgs> onEndXfer = (_, args) =>
        {
            if (stop.Task.IsCompleted)
            {
                args.Cancel = true;
            }
        };

        client.TransferCompleted += onTransfer;
        client.EndXfer += onEndXfer;
        try
        {
            await this.SelectSourceAndOpenAsync(client, sourceIndex, cancellationToken).ConfigureAwait(false);
            if (!await client.IsFileSystemSupportedAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new NotSupportedException("The camera source does not support TWAIN file system.");
            }

            await client.ChangeFileSystemDirectoryAsync(directory, cancellationToken).ConfigureAwait(false);
            await this.TrySetCapabilityAsync(client, "XferCount", new CapabilityValue
            {
                Kind = CapabilityValueKind.Int,
                IntValue = preview ? -1 : 1
            }, new List<string>(), cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            acquireTask = client.AcquireAsync(new AcquireRequest
            {
                Mode = TransferMode.Native,
                ShowUI = false,
                DisableAfterAcquire = !preview,
                Transfer = new TransferOptions
                {
                    NativeFormat = NativeImageFormat.Bmp,
                    MaxNativeImageBytes = this._options.MaxImageBytes
                }
            });

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            try
            {
                await WaitForCameraFramesAsync(enough.Task, acquireTask, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                // At the deadline, use the frames already received, even if the RPC is still pending.
            }
        }
        finally
        {
            bool limitReached;
            lock (frames)
            {
                accepting = false;
                limitReached = enough.Task.IsCompleted;
                stop.TrySetResult();
            }

            try
            {
                await this.StopCaptureAsync(client, acquireTask, limitReached).ConfigureAwait(false);
            }
            finally
            {
                client.TransferCompleted -= onTransfer;
                client.EndXfer -= onEndXfer;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return frames;
    }

    private static async Task WaitForCameraFramesAsync(Task framesReady, Task acquireTask, CancellationToken cancellationToken)
    {
        await Task.WhenAny(framesReady, acquireTask).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!framesReady.IsCompleted)
        {
            // An RPC fault is terminal, but a successful response need not mean transfers have finished.
            await acquireTask.ConfigureAwait(false);
            await framesReady.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task StopCaptureAsync(TwainAuxClient client, Task? acquireTask, bool callbackStopRequested)
    {
        using var cleanup = new CancellationTokenSource(CleanupTimeout);
        try
        {
            if (acquireTask is { IsCompleted: false })
            {
                if (!callbackStopRequested)
                {
                    await client.CancelAcquireAsync(cleanup.Token).WaitAsync(cleanup.Token).ConfigureAwait(false);
                }

                try
                {
                    await acquireTask.WaitAsync(cleanup.Token).ConfigureAwait(false);
                }
                catch when (acquireTask.IsCompleted && !cleanup.IsCancellationRequested)
                {
                    // A completed, failed acquisition can still leave an open source to close.
                }
            }

            await this.CloseSourceAsync(client, cleanup.Token).ConfigureAwait(false);
        }
        catch
        {
            await this.DisposeClientAsync(client, abort: true).ConfigureAwait(false);
        }
        finally
        {
            if (acquireTask is not null)
            {
                _ = ObserveFailureAsync(acquireTask);
            }
        }
    }

    private async Task DisposeClientAsync(TwainAuxClient client, bool abort)
    {
        if (ReferenceEquals(this._client, client))
        {
            this._client = null;
            this._openSourceIndex = null;
            this._previousDefaultSource = null;
        }

        var disposeTask = Task.Run(async () =>
        {
            if (abort)
            {
                // The host queues Cancel/Close on the same STA as Acquire; a stuck driver cannot service them.
                try
                {
                    client.Services.Resolve<IAuxTransport>().Kill();
                }
                catch
                {
                }
            }

            await client.DisposeAsync().ConfigureAwait(false);
        });
        try
        {
            await disposeTask.WaitAsync(DisposeTimeout).ConfigureAwait(false);
        }
        catch
        {
            _ = ObserveFailureAsync(disposeTask);
        }
    }

    private static async Task ObserveFailureAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task<IReadOnlyList<CaptureDeviceInfo>> TryGetCamerasAsync(
        TwainAuxClient client,
        SourceInfo source,
        CancellationToken cancellationToken,
        Action? onFileSystemSupported = null)
    {
        var keepSourceOpen = false;
        try
        {
            try
            {
                await this.SelectSourceAndOpenAsync(client, source.Index, cancellationToken).ConfigureAwait(false);
                if (!await client.IsFileSystemSupportedAsync(cancellationToken).ConfigureAwait(false))
                {
                    return Array.Empty<CaptureDeviceInfo>();
                }

                onFileSystemSupported?.Invoke();
                await client.ChangeFileSystemDirectoryAsync("/", cancellationToken).ConfigureAwait(false);
                var entries = await client.GetFileSystemEntriesAsync(cancellationToken).ConfigureAwait(false);
                var cameras = entries
                    .Select((entry, index) => new { entry, index })
                    .Where(item => item.entry.FileType is FileSystemEntryType.Camera or FileSystemEntryType.CameraTop or FileSystemEntryType.CameraBottom)
                    .ToList();
                if (cameras.Count == 0)
                {
                    return Array.Empty<CaptureDeviceInfo>();
                }

                keepSourceOpen = false;
                var previews = MatchPreviews(entries, cameras.Select(item => item.entry));
                return cameras.Select((item, index) => new CaptureDeviceInfo
                {
                    Id = $"camera:aux:{source.Index}:{item.index}",
                    Backend = this.Backend,
                    Name = source.ProductName,
                    Kind = CaptureDeviceKind.Camera,
                    SourceIndex = source.Index,
                    CameraPath = item.entry.Path,
                    PreviewPath = previews[index],
                    HasPreview = previews[index] is not null,
                    Bitness = client.Info.Bitness,
                    IsTwain2Compatible = source.IsTwain2Compatible
                }).ToArray();
            }
            finally
            {
                if (!keepSourceOpen)
                {
                    await this.StopCaptureAsync(client, null, callbackStopRequested: false).ConfigureAwait(false);
                }
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return Array.Empty<CaptureDeviceInfo>();
        }
    }

    private async Task<DeviceId> ResolveCameraLockedAsync(
        TwainAuxClient client,
        DeviceId target,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"camera:aux:{target.SourceIndex}:{target.EntryIndex}";
        if (this._knownDevices.TryGetValue(cacheKey, out var known))
        {
            return target with
            {
                CameraPath = known.CameraPath,
                PreviewPath = known.PreviewPath
            };
        }

        try
        {
            await this.SelectSourceAndOpenAsync(client, target.SourceIndex, cancellationToken).ConfigureAwait(false);
            if (!await client.IsFileSystemSupportedAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new NotSupportedException("The camera source does not support TWAIN file system.");
            }

            await client.ChangeFileSystemDirectoryAsync("/", cancellationToken).ConfigureAwait(false);
            var entries = await client.GetFileSystemEntriesAsync(cancellationToken).ConfigureAwait(false);
            if (target.EntryIndex < 0 || target.EntryIndex >= entries.Length)
            {
                throw new InvalidOperationException("Camera entry was not found in the TWAIN file system.");
            }

            var entry = entries[target.EntryIndex];
            if (entry.FileType is not (FileSystemEntryType.Camera or FileSystemEntryType.CameraTop or FileSystemEntryType.CameraBottom))
            {
                throw new InvalidOperationException("The selected TWAIN file system entry is not a camera.");
            }

            var cameras = entries.Where(item => item.FileType is FileSystemEntryType.Camera or FileSystemEntryType.CameraTop or FileSystemEntryType.CameraBottom).ToArray();
            var previews = MatchPreviews(entries, cameras);
            return target with
            {
                CameraPath = entry.Path,
                PreviewPath = previews[Array.IndexOf(cameras, entry)]
            };
        }
        finally
        {
            await this.StopCaptureAsync(client, null, callbackStopRequested: false).ConfigureAwait(false);
        }
    }

    private static string?[] MatchPreviews(IEnumerable<FileSystemEntryDto> entries, IEnumerable<FileSystemEntryDto> cameras)
        => CameraPreviewMatcher.Match(
            cameras.Select(entry => new CameraFileSystemEntry(entry.Path, entry.DeviceGroupMask)).ToArray(),
            entries.Where(entry => entry.FileType == FileSystemEntryType.CameraPreview)
                .Select(entry => new CameraFileSystemEntry(entry.Path, entry.DeviceGroupMask)).ToArray());

    private async Task<string?> ApplyScannerCapabilitiesAsync(
        TwainAuxClient client,
        ScanRequest request,
        CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        await this.TrySetCapabilityAsync(client, "XResolution", new CapabilityValue
        {
            Kind = CapabilityValueKind.Float,
            FloatValue = request.Dpi
        }, warnings, cancellationToken).ConfigureAwait(false);
        await this.TrySetCapabilityAsync(client, "YResolution", new CapabilityValue
        {
            Kind = CapabilityValueKind.Float,
            FloatValue = request.Dpi
        }, warnings, cancellationToken).ConfigureAwait(false);
        await this.TrySetCapabilityAsync(client, "IPixelType", new CapabilityValue
        {
            Kind = CapabilityValueKind.Int,
            IntValue = ToPixelType(request.ColorMode)
        }, warnings, cancellationToken).ConfigureAwait(false);
        await this.TrySetCapabilityAsync(client, "FeederEnabled", new CapabilityValue
        {
            Kind = CapabilityValueKind.Bool,
            BoolValue = request.Feeder
        }, warnings, cancellationToken).ConfigureAwait(false);
        await this.TrySetCapabilityAsync(client, "DuplexEnabled", new CapabilityValue
        {
            Kind = CapabilityValueKind.Bool,
            BoolValue = request.Duplex
        }, warnings, cancellationToken).ConfigureAwait(false);
        await this.TrySetCapabilityAsync(client, "XferCount", new CapabilityValue
        {
            Kind = CapabilityValueKind.Int,
            IntValue = request.MaxPages > 0 ? Math.Min(request.MaxPages, short.MaxValue) : -1
        }, warnings, cancellationToken).ConfigureAwait(false);

        return warnings.Count == 0 ? null : string.Join("; ", warnings);
    }

    private async Task TrySetCapabilityAsync(
        TwainAuxClient client,
        string name,
        CapabilityValue value,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        try
        {
            await client.Host.SetCapabilityAsync(new SetCapabilityRequest
            {
                Name = name,
                Operation = CapabilityOperation.Set,
                Value = value
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            warnings.Add(name + ": " + exception.Message);
        }
    }

    private async Task<TwainAuxClient> EnsureClientAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (this._client is not null)
        {
            return this._client;
        }

        if (!this.IsAvailable)
        {
            throw new FileNotFoundException(
                "Aux host was not found. Build hosts and set SARAFF_TWAIN_MCP_HOST or SARAFF_TWAIN_MCP_HOST_DIR.");
        }

        var failures = new List<Exception>();
        foreach (var candidate in this._hostCandidates)
        {
            if (!HostPathResolver.IsExecutable(candidate))
            {
                continue;
            }

            try
            {
                var client = await TwainAuxClient.ConnectAsync(new TwainAuxClientOptions
                {
                    HostPath = candidate,
                    HostExecutableName = this._options.HostExecutableName,
                    ConnectTimeout = this._options.ConnectTimeout,
                    TransferDirectory = this._options.TransferDirectory,
                    MaxNativeImageBytes = this._options.MaxImageBytes
                }, cancellationToken).ConfigureAwait(false);
                this._resolvedHostPath = candidate;
                this._client = client;
                return client;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                failures.Add(new InvalidOperationException(
                    "Aux host failed to start: " + candidate, exception));
            }
        }

        throw new AggregateException("No Aux host could be started.", failures);
    }

    private async Task SelectSourceAndOpenAsync(
        TwainAuxClient client,
        int sourceIndex,
        CancellationToken cancellationToken)
    {
        if (this._openSourceIndex == sourceIndex)
        {
            var state = await client.GetStateAsync(cancellationToken).ConfigureAwait(false);
            if (state.IsSourceOpen)
            {
                return;
            }
        }

        await this.CloseSourceAsync(client, cancellationToken).ConfigureAwait(false);
        await this.EnsureDsmOpenAsync(client, cancellationToken).ConfigureAwait(false);
        try
        {
            var previousDefault = await client.Host.GetDefaultSourceAsync(EmptyRequest.Instance, cancellationToken)
                .ConfigureAwait(false);
            if (previousDefault >= 0 && previousDefault != sourceIndex)
            {
                this._previousDefaultSource = previousDefault;
            }
        }
        catch (StreamJsonRpc.RemoteInvocationException) when (!cancellationToken.IsCancellationRequested)
        {
            // Some DSMs do not expose a persistent default source.
        }

        await client.Host.SetDefaultSourceAsync(
            new SetSourceRequest { Index = sourceIndex },
            cancellationToken).ConfigureAwait(false);

        if (!await client.OpenDataSourceAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Failed to open TWAIN data source " + sourceIndex + ".");
        }

        this._openSourceIndex = sourceIndex;
    }

    private async Task EnsureDsmOpenAsync(TwainAuxClient client, CancellationToken cancellationToken)
    {
        var state = await client.GetStateAsync(cancellationToken).ConfigureAwait(false);
        if (!state.IsDsmOpen)
        {
            await client.OpenDsmAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task CloseSourceAsync(TwainAuxClient client, CancellationToken cancellationToken)
    {
        var state = await client.GetStateAsync(cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (state.IsSourceOpen &&
            !await client.CloseDataSourceAsync(cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false))
        {
            // A preview can leave the source enabled after Acquire returns. CloseDSM disables it first.
            await client.CloseDsmAsync(cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        this._openSourceIndex = null;
        if (this._previousDefaultSource is { } previousDefault)
        {
            await this.EnsureDsmOpenAsync(client, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
            await client.Host.SetDefaultSourceAsync(new SetSourceRequest { Index = previousDefault }, cancellationToken)
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            this._previousDefaultSource = null;
        }
    }

    private static byte[] GetResultBytes(TransferResult result)
    {
        if (result.Data is { Length: > 0 })
        {
            return result.Data;
        }

        if (result.Image is not null)
        {
            using var stream = new MemoryStream();
            result.Image.Save(stream, ImageFormat.Png);
            return stream.ToArray();
        }

        if (!string.IsNullOrWhiteSpace(result.FilePath) && File.Exists(result.FilePath))
        {
            return File.ReadAllBytes(result.FilePath);
        }

        throw new InvalidOperationException(result.Error ?? "The scanner returned no image data.");
    }

    private static TransferMode ToTransferMode(TransferPreference preference) => preference switch
    {
        TransferPreference.Memory => TransferMode.Memory,
        TransferPreference.MemoryTiff => TransferMode.MemoryTiff,
        TransferPreference.MemoryMultipageTiff => TransferMode.MemoryMultipageTiff,
        _ => TransferMode.Native
    };

    private static long ToPixelType(CaptureColorMode mode) => mode switch
    {
        CaptureColorMode.Gray => 1,
        CaptureColorMode.BlackAndWhite => 0,
        _ => 2
    };

    private static string ExtensionFor(ImageOutputFormat format) => format switch
    {
        ImageOutputFormat.Jpeg => ".jpg",
        ImageOutputFormat.Tiff => ".tiff",
        _ => ".png"
    };
}

internal static class RuntimeInformation
{
    public static string PlatformName =>
        OperatingSystem.IsWindows() ? "windows" :
        OperatingSystem.IsLinux() ? "linux" :
        OperatingSystem.IsMacOS() ? "macos" : "unknown";
}











