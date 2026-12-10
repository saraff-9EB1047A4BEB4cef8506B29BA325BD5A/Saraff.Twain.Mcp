namespace Saraff.Twain.Mcp.Core;

public sealed class CaptureBackendManager
{
    private readonly IReadOnlyList<ITwainDeviceProvider> _providers;

    public CaptureBackendManager(IEnumerable<ITwainDeviceProvider> providers)
    {
        this._providers = providers.ToArray();
    }

    public IReadOnlyList<ITwainDeviceProvider> Providers => this._providers;

    public ITwainDeviceProvider GetConfiguredProvider()
    {
        var requested = (Environment.GetEnvironmentVariable("SARAFF_TWAIN_MCP_SCANNER_BACKEND") ?? "auto")
            .Trim()
            .ToLowerInvariant();
        if (requested is not "auto")
        {
            return this.GetProvider(requested);
        }

        if (OperatingSystem.IsWindows())
        {
            var aux = this._providers.FirstOrDefault(provider => provider.Backend == "aux");
            if (aux is { IsAvailable: true })
            {
                return aux;
            }
        }

        var twainx = this._providers.FirstOrDefault(provider => provider.Backend == "twainx");
        if (twainx is { IsAvailable: true })
        {
            return twainx;
        }

        return this._providers.FirstOrDefault(provider => provider.IsAvailable)
            ?? throw new InvalidOperationException("No TWAIN provider is available.");
    }

    public ITwainDeviceProvider GetProvider(string backend)
    {
        var normalized = backend.Trim().ToLowerInvariant();
        var provider = this._providers.FirstOrDefault(item =>
            string.Equals(item.Backend, normalized, StringComparison.OrdinalIgnoreCase));
        return provider ?? throw new NotSupportedException("TWAIN backend is not available: " + backend);
    }

    public ITwainDeviceProvider GetProviderForDevice(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return this.GetConfiguredProvider();
        }

        if (deviceId.Contains(":aux:", StringComparison.OrdinalIgnoreCase))
        {
            return this.GetProvider("aux");
        }

        if (deviceId.Contains(":twainx:", StringComparison.OrdinalIgnoreCase))
        {
            return this.GetProvider("twainx");
        }

        if (deviceId.Contains(":win32:", StringComparison.OrdinalIgnoreCase))
        {
            return this.GetProvider("win32");
        }

        return this.GetConfiguredProvider();
    }

    public async Task<(ITwainDeviceProvider Provider, CaptureDeviceInfo Device)> ResolveDeviceAsync(
        string? deviceId,
        CaptureDeviceKind kind,
        CancellationToken cancellationToken)
    {
        var provider = this.GetProviderForDevice(deviceId);
        var devices = await provider.ListDevicesAsync(includeCameras: true, cancellationToken).ConfigureAwait(false);
        var device = !string.IsNullOrWhiteSpace(deviceId)
            ? devices.FirstOrDefault(item => string.Equals(item.Id, deviceId, StringComparison.OrdinalIgnoreCase))
            : devices.FirstOrDefault(item => item.Kind == kind);

        if (device is null)
        {
            throw new InvalidOperationException(
                deviceId is null
                    ? "No device of kind " + kind + " was found."
                    : "Device was not found: " + deviceId);
        }

        return (provider, device);
    }
}
