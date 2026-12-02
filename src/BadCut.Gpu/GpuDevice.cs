using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace BadCut.Gpu;

/// <summary>
/// The Direct3D 11 device BadCUT renders with. Uses the real GPU; falls back to WARP (Windows' built-in software
/// rasterizer) when there is none, e.g. on CI machines. Set BADCUT_GPU=warp to force WARP (tests, diagnosing drivers).
/// One device context = one thread at a time: the compositor owns it.
/// </summary>
public sealed class GpuDevice : IDisposable
{
    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    /// <summary>"NVIDIA GeForce RTX 3080" or "Microsoft Basic Render Driver (WARP, software)".</summary>
    public string Description { get; }
    public bool IsSoftware { get; }

    private GpuDevice(ID3D11Device device, ID3D11DeviceContext context, string description, bool software)
    {
        Device = device;
        Context = context;
        Description = description;
        IsSoftware = software;
    }

    /// <summary>Creates the device, or returns null with the reason (not Windows, no D3D11 at all).</summary>
    public static GpuDevice? TryCreate(out string reason)
    {
        if (!OperatingSystem.IsWindows()) { reason = "Direct3D 11 needs Windows"; return null; }
        bool forceWarp = string.Equals(Environment.GetEnvironmentVariable("BADCUT_GPU"), "warp", StringComparison.OrdinalIgnoreCase);
        var drivers = forceWarp ? new[] { DriverType.Warp } : new[] { DriverType.Hardware, DriverType.Warp };
        reason = "";
        foreach (var driver in drivers)
        {
            var hr = D3D11.D3D11CreateDevice(null, driver, DeviceCreationFlags.BgraSupport, [FeatureLevel.Level_11_0],
                out ID3D11Device? device, out ID3D11DeviceContext? context);
            if (hr.Failure || device == null || context == null) { reason += $"{driver}: 0x{hr.Code:X8}. "; continue; }
            string name;
            using (var dxgi = device.QueryInterface<IDXGIDevice>())
            using (var adapter = dxgi.GetAdapter())
                name = adapter.Description.Description;
            bool software = driver == DriverType.Warp;
            reason = software ? (forceWarp ? "WARP forced by BADCUT_GPU=warp" : "no hardware D3D11 device: " + reason) : "";
            return new GpuDevice(device, context, software ? $"{name} (WARP, software)" : name, software);
        }
        reason = "Direct3D 11 unavailable: " + reason;
        return null;
    }

    public void Dispose()
    {
        Context.ClearState();
        Context.Dispose();
        Device.Dispose();
    }
}
