using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Saraff.Twain.Mcp;
using Saraff.Twain.Mcp.Core;
#if TWAIN_AUX
using Saraff.Twain.Mcp.Twain.Aux;
using Saraff.Twain.Mcp.Twain.Win32;
#endif
using Saraff.Twain.Mcp.Twain.TwainX;

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole(options =>
{
    options.LogToStandardErrorThreshold = LogLevel.Trace;
});

var outputStore = new OutputStore();
builder.Services.AddSingleton(outputStore);
builder.Services.AddSingleton<ImagePipeline>();
builder.Services.AddSingleton<IVideoEncoder, FfmpegVideoEncoder>();
builder.Services.AddSingleton(new TwainXProviderOptions
{
    DsmPath = Environment.GetEnvironmentVariable("SARAFF_TWAINX_DSM_PATH")
});
builder.Services.AddSingleton<ITwainDeviceProvider, TwainXDeviceProvider>();
#if TWAIN_AUX
builder.Services.AddSingleton(new AuxProviderOptions
{
    HostPath = Environment.GetEnvironmentVariable("SARAFF_TWAIN_MCP_HOST"),
    HostDirectory = Environment.GetEnvironmentVariable("SARAFF_TWAIN_MCP_HOST_DIR"),
    Bitness = Environment.GetEnvironmentVariable("SARAFF_TWAIN_MCP_HOST_BITNESS")
});
builder.Services.AddSingleton<ITwainDeviceProvider, AuxTwainProvider>();
builder.Services.AddSingleton(new Win32ProviderOptions
{
    DsmPath = Environment.GetEnvironmentVariable("SARAFF_TWAIN_DSM_PATH")
});
builder.Services.AddSingleton<ITwainDeviceProvider, Win32DeviceProvider>();
#endif
builder.Services.AddSingleton<CaptureBackendManager>();

builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithReadResourceHandler((request, cancellationToken) =>
        CaptureResources.ReadAsync(outputStore, request.Params?.Uri, cancellationToken))
    .WithToolsFromAssembly();

await builder.Build().RunAsync().ConfigureAwait(false);
