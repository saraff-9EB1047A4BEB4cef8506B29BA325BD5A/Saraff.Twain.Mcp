using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Saraff.Twain.Mcp.Core;

namespace Saraff.Twain.Mcp;

internal static class CaptureResources
{
    private const string UriPrefix = "capture://artifact/";
    internal const int MaxReadBytes = 32 * 1024 * 1024;

    internal static bool CanRead(SavedCapture capture) => capture.Size is > 0 and <= MaxReadBytes;

    internal static ResourceLinkBlock Link(SavedCapture capture) => new()
    {
        Uri = UriPrefix + capture.Id,
        Name = capture.Id,
        MimeType = capture.MimeType,
        Size = capture.Size
    };

    internal static async ValueTask<ReadResourceResult> ReadAsync(
        OutputStore store, string? uri, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = uri?.StartsWith(UriPrefix, StringComparison.Ordinal) == true &&
            uri.Length == UriPrefix.Length + 32 ? uri[UriPrefix.Length..] : null;
        if (store.Find(id) is not { } capture)
        {
            throw NotFound();
        }

        if (capture.Size > MaxReadBytes)
        {
            throw new McpProtocolException("Capture exceeds the 32 MiB resource read limit.", McpErrorCode.InvalidParams);
        }

        var bytes = await store.ReadAsync(capture.Id, MaxReadBytes, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new ReadResourceResult
        {
            Contents = [BlobResourceContents.FromBytes(bytes ?? throw NotFound(), uri!, capture.MimeType)]
        };
    }

    private static McpProtocolException NotFound() =>
        new("Capture resource not found.", McpErrorCode.ResourceNotFound);
}
