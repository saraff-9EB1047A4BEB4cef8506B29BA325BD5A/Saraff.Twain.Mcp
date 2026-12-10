using System.Diagnostics;

namespace Saraff.Twain.Mcp.Core;

public sealed record VideoEncodingResult(
    bool Success,
    string? OutputPath,
    string? ErrorCode,
    string? ErrorMessage);

public interface IVideoEncoder
{
    Task<VideoEncodingResult> EncodeAsync(
        IReadOnlyList<string> framePaths,
        int fps,
        string outputPath,
        CancellationToken cancellationToken = default);
}

public sealed class FfmpegVideoEncoder : IVideoEncoder
{
    public async Task<VideoEncodingResult> EncodeAsync(
        IReadOnlyList<string> framePaths,
        int fps,
        string outputPath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (framePaths.Count == 0)
        {
            return new VideoEncodingResult(false, null, "no_frames", "No preview frames were captured.");
        }

        var ffmpeg = this.FindFfmpeg();
        if (ffmpeg is null)
        {
            return new VideoEncodingResult(
                false,
                null,
                "ffmpeg_not_found",
                "FFmpeg was not found. Set SARAFF_TWAIN_MCP_FFMPEG to the ffmpeg executable path.");
        }

        var workingDirectory = Path.GetDirectoryName(framePaths[0]);
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return new VideoEncodingResult(false, null, "invalid_frames", "Frame directory is not available.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpeg,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        startInfo.ArgumentList.Add("-y");
        startInfo.ArgumentList.Add("-nostdin");
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-loglevel");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-framerate");
        startInfo.ArgumentList.Add(Math.Max(1, fps).ToString());
        startInfo.ArgumentList.Add("-start_number");
        startInfo.ArgumentList.Add("1");
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add("frame-%06d.png");
        startInfo.ArgumentList.Add("-frames:v");
        startInfo.ArgumentList.Add(framePaths.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("-c:v");
        startInfo.ArgumentList.Add("libx264");
        startInfo.ArgumentList.Add("-pix_fmt");
        startInfo.ArgumentList.Add("yuv420p");
        startInfo.ArgumentList.Add("-movflags");
        startInfo.ArgumentList.Add("+faststart");
        startInfo.ArgumentList.Add(outputPath);

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return new VideoEncodingResult(false, null, "ffmpeg_start_failed", "Could not start FFmpeg.");
            }

            process.StandardInput.Close();
            var errorTask = process.StandardError.ReadToEndAsync();
            var outputTask = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                }

                await process.WaitForExitAsync().ConfigureAwait(false);
                await Task.WhenAll(errorTask, outputTask).ConfigureAwait(false);
                throw;
            }

            await outputTask.ConfigureAwait(false);
            var error = await errorTask.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                return new VideoEncodingResult(
                    false,
                    null,
                    "ffmpeg_failed",
                    "FFmpeg exited with code " + process.ExitCode + ": " + error);
            }

            return new VideoEncodingResult(true, outputPath, null, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new VideoEncodingResult(false, null, "ffmpeg_failed", exception.Message);
        }
    }

    private string? FindFfmpeg()
    {
        var configured = Environment.GetEnvironmentVariable("SARAFF_TWAIN_MCP_FFMPEG");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return File.Exists(configured) ? configured : null;
        }

        var fileName = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim(), fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
            }
        }

        return null;
    }
}
