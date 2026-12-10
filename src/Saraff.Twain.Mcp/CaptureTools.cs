using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Saraff.Twain.Mcp.Core;

namespace Saraff.Twain.Mcp;

[McpServerToolType]
public sealed class CaptureTools
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly CaptureBackendManager _backends;
    private readonly OutputStore _outputStore;

    public CaptureTools(CaptureBackendManager backends, OutputStore outputStore)
    {
        this._backends = backends;
        this._outputStore = outputStore;
    }

    [McpServerTool(Name = "capture_list_devices"), Description(
        "Lists TWAIN scanners and cameras. Cameras are discovered through the TWAIN file system; video support is reported separately.")]
    public async Task<CallToolResult> ListDevicesAsync(
        string? kind = "all",
        string? backend = "auto",
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var wanted = (kind ?? "all").Trim().ToLowerInvariant();
            var backendName = backend ?? "auto";
            var providers = backendName is "all" or "auto"
                ? this._backends.Providers.Where(provider => provider.IsAvailable).ToArray()
                : new[] { this._backends.GetProvider(backendName) };

            var devices = new List<CaptureDeviceInfo>();
            foreach (var provider in providers)
            {
                var listed = await provider.ListDevicesAsync(includeCameras: true, cancellationToken)
                    .ConfigureAwait(false);
                foreach (var device in listed)
                {
                    if (wanted == "all" || wanted == "scanner" && device.Kind == CaptureDeviceKind.Scanner ||
                        wanted == "camera" && device.Kind == CaptureDeviceKind.Camera)
                    {
                        devices.Add(device);
                    }
                }
            }

            var unique = devices
                .GroupBy(device => new
                {
                    device.Kind,
                    device.Name,
                    device.SourceIndex,
                    device.CameraPath
                })
                .Select(group => group.OrderByDescending(device =>
                        device.Kind == CaptureDeviceKind.Camera
                            ? device.Backend == "win32"
                            : device.Backend == "aux")
                    .ThenByDescending(device => device.Backend == "twainx")
                    .First())
                .Select(device => new
                {
                    device.Id,
                    kind = device.Kind.ToString().ToLowerInvariant(),
                    device.Backend,
                    device.Name,
                    device.SourceIndex,
                    device.CameraPath,
                    device.PreviewPath,
                    device.HasPreview,
                    device.VideoSupported,
                    device.Bitness,
                    device.IsTwain2Compatible
                })
                .ToArray();

            cancellationToken.ThrowIfCancellationRequested();
            return Text(JsonSerializer.Serialize(new { devices = unique }, JsonOptions));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Error(exception.Message);
        }
    }

    [McpServerTool(Name = "scanner_scan"), Description(
        "Acquires one or more pages from a TWAIN scanner and returns PNG/JPEG images or a TIFF file.")]
    public async Task<CallToolResult> ScanAsync(
        string? deviceId = null,
        float dpi = 300,
        string? colorMode = "color",
        bool duplex = false,
        bool feeder = false,
        int maxPages = 1,
        string? format = "png",
        string? transfer = "native",
        string? tiffCompression = null,
        bool showUi = false,
        bool saveToDisk = true,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var resolved = await this._backends.ResolveDeviceAsync(
                deviceId,
                CaptureDeviceKind.Scanner,
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (resolved.Device.Kind != CaptureDeviceKind.Scanner)
            {
                return Error("The selected device is not a scanner. Use camera_capture_photo for cameras.");
            }

            var request = new ScanRequest
            {
                DeviceId = resolved.Device.Id,
                Dpi = dpi,
                ColorMode = ParseColorMode(colorMode),
                Duplex = duplex,
                Feeder = feeder,
                MaxPages = Math.Clamp(maxPages, 1, 100),
                Format = ParseFormat(format),
                Transfer = ParseTransfer(transfer),
                TiffCompression = tiffCompression,
                ShowUi = showUi,
                SaveToDisk = saveToDisk
            };
            var result = await resolved.Provider.ScanAsync(request, cancellationToken).ConfigureAwait(false);
            return this.BuildScanResponse(result, saveToDisk, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Error(exception.Message);
        }
    }

    [McpServerTool(Name = "camera_capture_photo"), Description(
        "Captures a single image from a TWAIN camera. Cameras are selected through the TWAIN file system.")]
    public async Task<CallToolResult> CapturePhotoAsync(
        string? deviceId = null,
        string? format = "png",
        bool saveToDisk = true,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var resolved = await this._backends.ResolveDeviceAsync(
                deviceId,
                CaptureDeviceKind.Camera,
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (resolved.Device.Kind != CaptureDeviceKind.Camera)
            {
                return Error("The selected device is not a camera.");
            }

            var result = await resolved.Provider.CapturePhotoAsync(new ScanRequest
            {
                DeviceId = resolved.Device.Id,
                Format = ParseFormat(format),
                SaveToDisk = saveToDisk
            }, cancellationToken).ConfigureAwait(false);
            return this.BuildScanResponse(result, saveToDisk, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Error(exception.Message);
        }
    }

    [McpServerTool(Name = "camera_record_video"), Description(
        "Records a short MP4 from the TWAIN camera preview stream. Fails with camera_preview_not_supported when the camera has no preview entry.")]
    public async Task<CallToolResult> RecordVideoAsync(
        string? deviceId = null,
        int seconds = 5,
        int fps = 10,
        bool saveToDisk = true,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!saveToDisk)
            {
                return Error("Video recording requires saveToDisk=true.", "video_save_to_disk_required");
            }

            var resolved = await this._backends.ResolveDeviceAsync(
                deviceId,
                CaptureDeviceKind.Camera,
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (resolved.Device.Kind != CaptureDeviceKind.Camera)
            {
                return Error("The selected device is not a camera.");
            }

            if (!resolved.Device.VideoSupported)
            {
                return Error(
                    "camera_preview_not_supported: the camera has no TWAIN camera preview entry; only still images are available.",
                    errorCode: "camera_preview_not_supported");
            }

            var result = await resolved.Provider.RecordPreviewAsync(new CameraRecordRequest
            {
                DeviceId = resolved.Device.Id,
                Seconds = Math.Clamp(seconds, 1, 60),
                Fps = Math.Clamp(fps, 1, 30),
                SaveToDisk = saveToDisk
            }, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            var video = result.Success ? this._outputStore.Find(result.VideoFileId) : null;
            if (result.Success && (video is not { MimeType: "video/mp4" } || !CaptureResources.CanRead(video)))
            {
                return Error("No readable video was produced. MCP resources are limited to 32 MiB.",
                    "capture_not_delivered");
            }

            var toolResult = Text(JsonSerializer.Serialize(new
            {
                success = result.Success,
                backend = result.Backend,
                result.FrameCount,
                result.ActualFps,
                result.DurationMs,
                VideoFileId = video?.Id,
                result.ErrorCode,
                result.ErrorMessage,
                result.Warning
            }, JsonOptions));
            if (video is not null)
            {
                toolResult.Content.Add(CaptureResources.Link(video));
            }

            toolResult.IsError = result.Success ? null : true;
            return toolResult;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Error(exception.Message);
        }
    }

    [McpServerTool(Name = "capture_get_file"), Description(
        "Returns a previously saved capture by its file id. Images are embedded when small enough; video and TIFF are returned as resource links.")]
    public async Task<CallToolResult> GetFileAsync(
        string id,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (this._outputStore.Find(id) is not { Size: > 0 } capture)
            {
                return Error("Capture file was not found.", "capture_not_found");
            }

            ContentBlock delivery;
            var maxInlineBytes = GetMaxInlineBytes();
            if (CanInline(capture.MimeType) && capture.Size <= maxInlineBytes)
            {
                var bytes = await this._outputStore.ReadAsync(capture.Id, maxInlineBytes, cancellationToken)
                    .ConfigureAwait(false);
                if (bytes is null)
                {
                    return Error("Capture file was not found or has changed.", "capture_not_found");
                }

                delivery = ImageContentBlock.FromBytes(bytes, capture.MimeType);
            }
            else if (CaptureResources.CanRead(capture))
            {
                delivery = CaptureResources.Link(capture);
            }
            else
            {
                return Error("Capture exceeds MCP delivery limits.", "capture_too_large");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var result = Text(JsonSerializer.Serialize(new
            {
                id = capture.Id,
                mimeType = capture.MimeType,
                size = capture.Size
            }, JsonOptions));
            result.Content.Add(delivery);
            return result;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Error(exception.Message);
        }
    }

    [McpServerTool(Name = "capture_doctor"), Description(
        "Reports the active TWAIN backend, DSM path, available devices and camera preview support.")]
    public async Task<CallToolResult> DoctorAsync(
        string? backend = "auto",
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var provider = backend is null or "auto"
                ? this._backends.GetConfiguredProvider()
                : this._backends.GetProvider(backend);
            var doctor = await provider.GetDoctorInfoAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return Text(JsonSerializer.Serialize(new
            {
                doctor.Platform,
                doctor.Backend,
                doctor.BackendAvailable,
                doctor.HostPath,
                doctor.DsmPath,
                doctor.FileSystemSupported,
                devices = doctor.Devices.Select(device => new
                {
                    device.Id,
                    kind = device.Kind.ToString().ToLowerInvariant(),
                    device.Backend,
                    device.Name,
                    device.HasPreview,
                    device.VideoSupported
                }),
                doctor.Warnings
            }, JsonOptions));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Error(exception.Message);
        }
    }

    private CallToolResult BuildScanResponse(ScanResult result, bool saveToDisk, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var content = new List<ContentBlock>();
        var pages = new List<object>();
        long remainingInlineBytes = GetMaxInlineBytes();
        var undeliveredPageCount = 0;
        foreach (var page in result.Pages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = saveToDisk ? this.FindResource(page.FileId, page.MimeType) : null;
            var delivery = "unavailable";
            if (CanInline(page.MimeType) && page.Data.LongLength > 0 && page.Data.LongLength <= remainingInlineBytes)
            {
                content.Add(ImageContentBlock.FromBytes(page.Data, page.MimeType));
                remainingInlineBytes -= page.Data.LongLength;
                delivery = "inline";
            }
            else if (file is not null)
            {
                content.Add(CaptureResources.Link(file));
                delivery = "resource";
            }
            else
            {
                undeliveredPageCount++;
            }

            pages.Add(new
            {
                page.PageIndex,
                page.Width,
                page.Height,
                page.MimeType,
                FileId = file?.Id,
                delivery
            });
        }

        var tiff = saveToDisk ? this.FindResource(result.TiffFileId, "image/tiff") : null;
        if (tiff is not null)
        {
            content.Add(CaptureResources.Link(tiff));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var notDelivered = result.Success && content.Count == 0;
        content.Insert(0, new TextContentBlock
        {
            Text = JsonSerializer.Serialize(new
            {
                Success = result.Success && !notDelivered,
                result.Backend,
                result.PageCount,
                result.ElapsedMs,
                TiffFileId = tiff?.Id,
                result.Warning,
                ErrorCode = notDelivered ? "capture_not_delivered" : result.ErrorCode,
                ErrorMessage = notDelivered
                    ? "No capture could be delivered. Try fewer pages, a smaller image, or saveToDisk=true for resource delivery."
                    : result.ErrorMessage,
                undeliveredPageCount,
                pages
            }, JsonOptions)
        });

        return new CallToolResult
        {
            Content = content,
            IsError = result.Success && !notDelivered ? null : true
        };
    }

    private SavedCapture? FindResource(string? id, string mimeType)
    {
        var capture = this._outputStore.Find(id);
        return capture is not null && capture.MimeType == mimeType && CaptureResources.CanRead(capture) ? capture : null;
    }

    private static bool CanInline(string mimeType) => mimeType is "image/png" or "image/jpeg";

    private static int GetMaxInlineBytes()
    {
        var value = Environment.GetEnvironmentVariable("SARAFF_TWAIN_MCP_MAX_INLINE_MB");
        return int.TryParse(value, out var megabytes)
            ? Math.Clamp(megabytes, 1, 128) * 1024 * 1024
            : 8 * 1024 * 1024;
    }

    private static CallToolResult Text(string text) => new()
    {
        Content = new List<ContentBlock> { new TextContentBlock { Text = text } }
    };

    private static CallToolResult Error(string message, string? errorCode = null) => new()
    {
        Content = new List<ContentBlock>
        {
            new TextContentBlock
            {
                Text = JsonSerializer.Serialize(new
                {
                    success = false,
                    errorCode,
                    error = message
                }, JsonOptions)
            }
        },
        IsError = true
    };

    private static ColorMode ParseColorMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "gray" or "grayscale" => ColorMode.Gray,
        "bw" or "blackandwhite" or "black-white" => ColorMode.BlackAndWhite,
        _ => ColorMode.Color
    };

    private static ImageOutputFormat ParseFormat(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "jpg" or "jpeg" => ImageOutputFormat.Jpeg,
        "tif" or "tiff" => ImageOutputFormat.Tiff,
        _ => ImageOutputFormat.Png
    };

    private static TransferPreference ParseTransfer(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "memory" => TransferPreference.Memory,
        "memtiff" or "memorytiff" => TransferPreference.MemoryTiff,
        "multipagetiff" or "memorymultipagetiff" => TransferPreference.MemoryMultipageTiff,
        _ => TransferPreference.Native
    };
}
