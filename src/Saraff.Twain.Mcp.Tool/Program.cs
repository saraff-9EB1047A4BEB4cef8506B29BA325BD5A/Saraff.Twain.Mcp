using System.Diagnostics;

var isWindows = OperatingSystem.IsWindows();
var rid = isWindows ? "win-x64" : OperatingSystem.IsLinux() ? "linux-x64" : null;
if (rid is null)
{
    Console.Error.WriteLine("saraff-twain-mcp: unsupported operating system.");
    return 1;
}

var root = AppContext.BaseDirectory;
var executableName = isWindows ? "Saraff.Twain.Mcp.exe" : "Saraff.Twain.Mcp";
var candidates = new[]
{
    Path.Combine(root, "server", rid, executableName),
    Path.GetFullPath(Path.Combine(root, "..", "..", "any", "server", rid, executableName))
};
var serverPath = candidates.FirstOrDefault(File.Exists);
if (serverPath is null)
{
    Console.Error.WriteLine("saraff-twain-mcp: server payload was not found: " + string.Join(", ", candidates));
    return 1;
}

if (!isWindows)
{
    try
    {
        File.SetUnixFileMode(
            serverPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }
    catch
    {
    }
}

var startInfo = new ProcessStartInfo
{
    FileName = serverPath,
    WorkingDirectory = Path.GetDirectoryName(serverPath) ?? root,
    UseShellExecute = false,
    RedirectStandardInput = true,
    RedirectStandardOutput = true,
    RedirectStandardError = true
};

using var child = new Process { StartInfo = startInfo };
try
{
    if (!child.Start())
    {
        Console.Error.WriteLine("saraff-twain-mcp: failed to start the server.");
        return 1;
    }
}
catch (Exception exception)
{
    Console.Error.WriteLine("saraff-twain-mcp: " + exception.Message);
    return 1;
}

Console.CancelKeyPress += (_, args) =>
{
    args.Cancel = true;
    TryKill(child);
};
AppDomain.CurrentDomain.ProcessExit += (_, _) => TryKill(child);

var stdout = child.StandardOutput.BaseStream.CopyToAsync(Console.OpenStandardOutput());
var stderr = child.StandardError.BaseStream.CopyToAsync(Console.OpenStandardError());
_ = Task.Run(async () =>
{
    try
    {
        await Console.OpenStandardInput().CopyToAsync(child.StandardInput.BaseStream).ConfigureAwait(false);
    }
    catch
    {
    }
    finally
    {
        try
        {
            child.StandardInput.Close();
        }
        catch
        {
        }
    }
});

await child.WaitForExitAsync().ConfigureAwait(false);
await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
return child.ExitCode;

static void TryKill(Process process)
{
    try
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
        }
    }
    catch
    {
    }
}
