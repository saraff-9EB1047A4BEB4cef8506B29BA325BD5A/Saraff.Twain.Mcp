using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Saraff.Twain.Mcp.Core;

public sealed record SavedCapture(string Id, string FilePath, string MimeType, long Size);

public sealed class OutputStore
{
    private readonly ConcurrentDictionary<string, (SavedCapture Capture, byte[] Hash)> _issued =
        new(StringComparer.Ordinal);

    public OutputStore(string? rootDirectory = null)
    {
        this.RootDirectory = Path.GetFullPath(
            rootDirectory ??
            Environment.GetEnvironmentVariable("SARAFF_TWAIN_MCP_OUTPUT_DIR") ??
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Saraff.Twain.Mcp",
                "captures"));
        EnsureDirectory(this.RootDirectory, create: true);
    }

    public string RootDirectory { get; }

    public SavedCapture Save(byte[] data, string extension, string prefix, string? directory = null)
    {
        ArgumentNullException.ThrowIfNull(data);

        var relativeDirectory = string.IsNullOrWhiteSpace(directory)
            ? DateTime.UtcNow.ToString("yyyyMMdd")
            : SanitizeRelativeDirectory(directory);
        var suffix = NormalizeExtension(extension);
        if (suffix.Length == 1 || !suffix.Skip(1).All(char.IsAsciiLetterOrDigit))
        {
            throw new ArgumentException("Invalid capture file extension.", nameof(extension));
        }

        var targetDirectory = Path.Combine(this.RootDirectory, relativeDirectory);
        EnsureDirectory(targetDirectory, create: true);

        var safePrefix = SanitizeFileName(prefix);
        var fileName = safePrefix + "-" + Guid.NewGuid().ToString("N") + suffix;
        var fullPath = Path.Combine(targetDirectory, fileName);
        var hash = SHA256.HashData(data);
        using (var stream = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(data);
        }

        SavedCapture capture;
        do
        {
            var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            capture = new SavedCapture(id, fullPath, GetMimeType(suffix), data.LongLength);
        } while (!this._issued.TryAdd(capture.Id, (capture, hash)));

        return capture;
    }

    public string? Resolve(string? id) => Find(id)?.FilePath;

    public SavedCapture? Find(string? id)
    {
        if (id is not { Length: 32 } || !this._issued.TryGetValue(id, out var entry))
        {
            return null;
        }

        try
        {
            return IsAvailable(entry.Capture) ? entry.Capture : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public async Task<byte[]?> ReadAsync(string? id, int maxBytes, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Find(id) is not { } capture || capture.Size <= 0 || capture.Size > maxBytes ||
            !this._issued.TryGetValue(capture.Id, out var entry))
        {
            return null;
        }

        try
        {
            await using var stream = new FileStream(capture.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 4096, useAsync: true);
            if (!IsAvailable(capture) || stream.Length != capture.Size)
            {
                return null;
            }

            var data = new byte[(int)capture.Size];
            await stream.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
            // Only return the bytes originally saved, even if a local process replaced the file.
            var matches = SHA256.HashData(data).AsSpan().SequenceEqual(entry.Hash);
            cancellationToken.ThrowIfCancellationRequested();
            return matches ? data : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
    }

    public static string GetMimeType(string? extension) => NormalizeExtension(extension) switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".tif" or ".tiff" => "image/tiff",
        ".mp4" => "video/mp4",
        ".bmp" => "image/bmp",
        _ => "application/octet-stream"
    };

    public static string NormalizeExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return ".bin";
        }

        var value = extension.Trim();
        return value.StartsWith('.') ? value.ToLowerInvariant() : "." + value.ToLowerInvariant();
    }

    private static bool IsAvailable(SavedCapture capture)
    {
        EnsureDirectory(Path.GetDirectoryName(capture.FilePath)!, create: false);
        var file = new FileInfo(capture.FilePath);
        return (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
            file.Length == capture.Size;
    }

    private static void EnsureDirectory(string path, bool create)
    {
        path = Path.TrimEndingDirectorySeparator(path);
        if (Path.GetDirectoryName(path) is { } parent)
        {
            EnsureDirectory(parent, create);
        }

        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (FileNotFoundException) when (create)
        {
            Directory.CreateDirectory(path);
            attributes = File.GetAttributes(path);
        }
        catch (DirectoryNotFoundException) when (create)
        {
            Directory.CreateDirectory(path);
            attributes = File.GetAttributes(path);
        }

        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
        {
            throw new IOException("Capture storage requires ordinary directories, not links or reparse points.");
        }
    }

    private static string SanitizeRelativeDirectory(string value)
    {
        var parts = value
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(part => part is not "." and not "..")
            .Select(SanitizeFileName)
            .ToArray();
        return parts.Length == 0 ? DateTime.UtcNow.ToString("yyyyMMdd") : Path.Combine(parts);
    }

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (var character in value)
        {
            builder.Append(invalid.Contains(character) ? '_' : character);
        }

        var result = builder.ToString().Trim().TrimEnd('.', ' ');
        return string.IsNullOrWhiteSpace(result) ? "capture" : result;
    }
}
