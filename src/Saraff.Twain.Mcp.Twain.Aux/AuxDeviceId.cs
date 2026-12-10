using Saraff.Twain.Mcp.Core;

namespace Saraff.Twain.Mcp.Twain.Aux;

internal sealed record DeviceId(
    CaptureDeviceKind Kind,
    int SourceIndex,
    int EntryIndex,
    string? CameraPath,
    string? PreviewPath)
{
    public static DeviceId Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("A device id is required.", nameof(value));
        }

        var parts = value.Split(':');
        if (parts.Length < 3 || parts[1] != "aux")
        {
            throw new ArgumentException("Invalid aux device id: " + value, nameof(value));
        }

        if (!int.TryParse(parts[2], out var sourceIndex) || sourceIndex < 0)
        {
            throw new ArgumentException("Invalid source index in device id: " + value, nameof(value));
        }

        if (parts[0] == "camera")
        {
            if (parts.Length < 4 || !int.TryParse(parts[3], out var entryIndex) || entryIndex < 0)
            {
                throw new ArgumentException("Invalid camera entry index in device id: " + value, nameof(value));
            }

            return new DeviceId(CaptureDeviceKind.Camera, sourceIndex, entryIndex, null, null);
        }

        if (parts[0] == "scanner")
        {
            return new DeviceId(CaptureDeviceKind.Scanner, sourceIndex, -1, null, null);
        }

        throw new ArgumentException("Invalid device kind in device id: " + value, nameof(value));
    }
}

internal static class HostPathResolver
{
    public static string? Resolve(AuxProviderOptions options) =>
        ResolveCandidates(options).FirstOrDefault();

    public static IReadOnlyList<string> ResolveCandidates(AuxProviderOptions options)
    {
        var candidates = new List<string>();

        var explicitPath = Environment.GetEnvironmentVariable("SARAFF_TWAIN_MCP_HOST");
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            Add(candidates, ResolveIfDirectory(explicitPath, options));
            return candidates;
        }

        if (!string.IsNullOrWhiteSpace(options.HostPath))
        {
            Add(candidates, ResolveIfDirectory(options.HostPath, options));
            return candidates;
        }

        var directory = Environment.GetEnvironmentVariable("SARAFF_TWAIN_MCP_HOST_DIR");
        if (string.IsNullOrWhiteSpace(directory))
        {
            directory = options.HostDirectory;
        }

        if (string.IsNullOrWhiteSpace(directory))
        {
            directory = Path.Combine(AppContext.BaseDirectory, "hosts");
        }

        Add(candidates, ResolveIfDirectory(directory, options));

        var net48Directory = Environment.GetEnvironmentVariable("SARAFF_TWAIN_MCP_HOST_DIR_NET48");
        if (string.IsNullOrWhiteSpace(net48Directory))
        {
            net48Directory = Path.Combine(AppContext.BaseDirectory, "hosts-net48");
        }

        Add(candidates, ResolveIfDirectory(net48Directory, options));
        return candidates;
    }

    private static void Add(List<string> candidates, string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) &&
            !candidates.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            candidates.Add(path);
        }
    }

    public static bool IsExecutable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (File.Exists(path))
        {
            return true;
        }

        if (!Directory.Exists(path))
        {
            return false;
        }

        return new[] { "x64", "x86" }
            .Select(bitness => Path.Combine(path, bitness, "Saraff.Twain.Mcp.Host.exe"))
            .Any(File.Exists);
    }

    private static string? ResolveIfDirectory(string path, AuxProviderOptions options)
    {
        if (!Directory.Exists(path))
        {
            return File.Exists(path) ? path : null;
        }

        var explicitBitness = Environment.GetEnvironmentVariable("SARAFF_TWAIN_MCP_HOST_BITNESS")
            ?? options.Bitness;
        if (!string.IsNullOrWhiteSpace(explicitBitness) && !explicitBitness.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            var candidate = Path.Combine(path, explicitBitness, options.HostExecutableName);
            return File.Exists(candidate) ? candidate : null;
        }

        var preferred = Environment.Is64BitProcess ? "x64" : "x86";
        var preferredPath = Path.Combine(path, preferred, options.HostExecutableName);
        if (File.Exists(preferredPath))
        {
            return preferredPath;
        }

        var fallback = preferred == "x64" ? "x86" : "x64";
        var fallbackPath = Path.Combine(path, fallback, options.HostExecutableName);
        return File.Exists(fallbackPath) ? fallbackPath : null;
    }
}
