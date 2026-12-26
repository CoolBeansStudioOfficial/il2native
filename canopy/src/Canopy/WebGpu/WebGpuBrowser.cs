using System.Runtime.Versioning;

namespace Canopy.WebGpu;

/// <summary>
/// The graphics cards of the browser that Canopy runs in, as WebAssembly. Nothing has to be installed or served beside the
/// application: the browser has WebGPU, and Canopy carries the little JavaScript it needs. A browser cannot wait, so its cards
/// are run with <c>RunAsync</c>.
/// </summary>
[SupportedOSPlatform("browser")]
public sealed class WebGpuBrowser : IDisposable
{
    readonly List<GpuDevice> devices = [];

    WebGpuBrowser()
    {
    }

    public static async Task<WebGpuBrowser> OpenAsync()
    {
        await BrowserGpu.LoadAsync();
        var browser = new WebGpuBrowser();
        var known = new HashSet<string>();
        foreach (var preference in (string[])["high-performance", "low-power"])
        {
            var name = await BrowserGpu.DescribeAsync(preference);
            if (name.Length > 0 && known.Add(name)) browser.devices.Add(new(name, 0, isDedicated: false, () => BrowserGpu.OpenAsync(preference), blocks: false));
        }

        return browser;
    }

    /// <summary>The graphics cards, the fastest first. There are none if the browser has no WebGPU for this machine.</summary>
    public IReadOnlyList<Device> Devices => devices;

    public void Dispose()
    {
        foreach (var device in devices) device.Dispose();
    }
}
