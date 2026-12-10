using System.IO;
using System.Threading;
using Saraff.Twain.Aux.Contracts;
using Saraff.Twain.Aux.Host;

namespace Saraff.Twain.Mcp.Host;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        try
        {
            var options = new HostOptions
            {
                TwainPackageVersion = "1.1.0",
                NativeFormat = NativeImageFormat.Bmp,
                TransferDirectory = Path.Combine(Path.GetTempPath(), "Saraff.Twain.Mcp.Host"),
                FallbackToMemory = true,
                EnableDeviceEvents = true,
                EnableCodecPlugins = false
            };

            for (var index = 0; index < args.Length; index++)
            {
                switch (args[index])
                {
                    case "--dsm":
                        options.DsmPath = args[++index];
                        break;
                    case "--transfer":
                        options.TransferDirectory = args[++index];
                        break;
                }
            }

            Directory.CreateDirectory(options.TransferDirectory!);
#pragma warning disable VSTHRD002
            TwainAuxHost.RunAsync(options, configure: null, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
#pragma warning restore VSTHRD002
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            Environment.ExitCode = 1;
        }
    }
}
