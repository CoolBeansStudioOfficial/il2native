using System.Runtime.Versioning;

namespace Canopy.WebGpu;

/// <summary>The graphics cards of the browser that Canopy runs in. They are run with <c>RunAsync</c>.</summary>
[SupportedOSPlatform("browser")]
public sealed class WebGpuBrowser : IDisposable
{
    readonly List<GpuDevice> devices = [];

    WebGpuBrowser()
    {
    }

    /// <summary>Finds the browser's graphics cards.</summary>
    public static async Task<WebGpuBrowser> OpenAsync()
    {
        await BrowserGpu.LoadAsync();
        var browser = new WebGpuBrowser();
        var known = new HashSet<string>();
        foreach (var preference in (string[])["high-performance", "low-power"])
        {
            var name = await BrowserGpu.DescribeAsync(preference);
            if (name.Length > 0 && known.Add(name)) browser.devices.Add(new(name, isDedicated: false, () => BrowserGpu.OpenAsync(preference), blocks: false));
        }

        return browser;
    }

    /// <summary>The graphics cards, the fastest first. There are none if the browser has no WebGPU for this machine.</summary>
    public IReadOnlyList<Device> Devices => devices;

    /// <summary>Closes the cards.</summary>
    public void Dispose()
    {
        foreach (var device in devices) device.Dispose();
    }
}
