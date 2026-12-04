using System.Globalization;
using System.Runtime.InteropServices;
using CanToolBox.Core;

namespace CanToolBox.Adapters.Plin;

/// <summary>PEAK LIN interfaces (PCAN-USB Pro FD LIN channels, PLIN-USB) through the PLIN-API.</summary>
public sealed class PlinAdapter : IBusAdapter
{
    public const string AdapterId = "plin";

    private readonly Lazy<string?> _loadError = new(() => NativeLibrary.TryLoad(PlinNative.Library, typeof(PlinAdapter).Assembly, null, out _)
        ? null
        : "The PLIN-API is not installed. Install PEAK's PLIN driver package, which includes PLinApi.dll.");

    public string Id => AdapterId;

    public string DisplayName => "PEAK PLIN (LIN)";

    public bool IsAvailable => _loadError.Value is null;

    public string? UnavailableReason => _loadError.Value;

    internal static AdapterCapabilities Capabilities { get; } = new()
    {
        IsLin = true,
        HardwareTimestamps = true,
        ListenOnly = true,
        FixedNominalBitrates = LinBus.Bitrates,
    };

    public ValueTask<IReadOnlyList<DeviceInfo>> EnumerateAsync(CancellationToken cancellationToken = default)
    {
        var devices = new List<DeviceInfo>();
        if (!IsAvailable) return ValueTask.FromResult<IReadOnlyList<DeviceInfo>>(devices);
        ushort[] handles = new ushort[16];
        if (PlinNative.GetAvailableHardware(handles, (ushort)(handles.Length * sizeof(ushort)), out int count) != PlinNative.Ok) return ValueTask.FromResult<IReadOnlyList<DeviceInfo>>(devices);
        foreach (ushort handle in handles.Take(Math.Min(count, handles.Length)))
        {
            string name = PlinNative.GetName(handle) ?? "PLIN";
            int? device = PlinNative.GetInt(handle, PlinNative.HwpDeviceNumber);
            int? channel = PlinNative.GetInt(handle, PlinNative.HwpChannelNumber);
            string display = $"{name}{(device is int d ? $" #{d}" : string.Empty)} LIN{channel?.ToString(CultureInfo.InvariantCulture) ?? string.Empty}";
            devices.Add(new DeviceInfo(AdapterId, handle.ToString(CultureInfo.InvariantCulture), display, Capabilities));
        }

        return ValueTask.FromResult<IReadOnlyList<DeviceInfo>>(devices);
    }

    public ValueTask<IBusChannel> OpenAsync(DeviceInfo device, BusConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(config);
        if (!IsAvailable) throw new InvalidOperationException(UnavailableReason);
        ushort handle = ushort.Parse(device.DeviceId, CultureInfo.InvariantCulture);
        return ValueTask.FromResult<IBusChannel>(PlinChannel.Open(handle, device, config));
    }
}
