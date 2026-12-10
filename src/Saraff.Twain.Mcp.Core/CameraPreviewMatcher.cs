namespace Saraff.Twain.Mcp.Core;

public sealed record CameraFileSystemEntry(string Path, uint DeviceGroupMask);

public static class CameraPreviewMatcher
{
    public static string?[] Match(
        IReadOnlyList<CameraFileSystemEntry> cameras,
        IReadOnlyList<CameraFileSystemEntry> previews)
    {
        var matches = new string?[cameras.Count];
        var paths = StringComparer.OrdinalIgnoreCase;
        var used = new HashSet<string>(paths);

        // Prefer an explicit path match. A grouping mask is useful only when it
        // identifies a unique camera and a unique remaining preview.
        for (var index = 0; index < cameras.Count; index++)
        {
            var camera = cameras[index];
            var expected = camera.Path.TrimEnd('/') + " Preview";
            if (cameras.Count(item => paths.Equals(item.Path.TrimEnd('/'), camera.Path.TrimEnd('/'))) != 1)
            {
                continue;
            }

            var candidates = previews.Where(item => paths.Equals(item.Path, expected)).Take(2).ToArray();
            if (candidates.Length == 1 &&
                (camera.DeviceGroupMask == 0 || candidates[0].DeviceGroupMask == 0 ||
                    camera.DeviceGroupMask == candidates[0].DeviceGroupMask) &&
                used.Add(candidates[0].Path))
            {
                matches[index] = candidates[0].Path;
            }
        }

        for (var index = 0; index < cameras.Count; index++)
        {
            var mask = cameras[index].DeviceGroupMask;
            if (matches[index] is not null || mask == 0 || cameras.Count(item => item.DeviceGroupMask == mask) != 1)
            {
                continue;
            }

            var candidates = previews.Where(item => item.DeviceGroupMask == mask).Take(2).ToArray();
            if (candidates.Length == 1 &&
                !cameras.Any(camera => paths.Equals(camera.Path.TrimEnd('/') + " Preview", candidates[0].Path)) &&
                used.Add(candidates[0].Path))
            {
                matches[index] = candidates[0].Path;
            }
        }

        return matches;
    }
}
