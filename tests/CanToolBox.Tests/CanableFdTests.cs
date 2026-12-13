using CanToolBox.Adapters.Slcan;
using CanToolBox.Core;

namespace CanToolBox.Tests;

/// <summary>The CANable 2.0 firmware, as run by the Jhoinrch RH-02 PRO: no command replies, M1 for listen-only, Y2/Y5.</summary>
public class CanableFdChannelTests
{
    private const string CanableVersion = "b1d2e3f github.com/normaldotcom/canable2-fw";

    private static readonly DeviceInfo Device = new(SlcanAdapter.AdapterId, "FAKE", "Fake RH-02 PRO", SlcanAdapter.CapabilitiesFor(SlcanDialect.CanableFd));

    private static FakeSlcanDevice NewDevice() => new() { AnswersCommands = false, VersionReply = CanableVersion };

    [Fact]
    public async Task OpensWithoutWaitingForRepliesAndSetsFdDataRate()
    {
        using var device = NewDevice();
        await using SlcanChannel channel = SlcanChannel.Open(device, Device,
            new BusConfig { NominalBitrate = 500_000, FdEnabled = true, DataBitrate = 5_000_000 }, SlcanDialect.CanableFd);

        Assert.Equal(["C", "V", "S6", "Y5", "M0", "O"], device.Commands.Where(c => c.Length > 0));
        Assert.Same(SlcanDialect.CanableFd, channel.Dialect);
    }

    [Fact]
    public async Task VersionStartingWithAFrameLetterIsStillTheVersion()
    {
        using var device = NewDevice();
        await using SlcanChannel channel = SlcanChannel.Open(device, Device, new BusConfig(), SlcanDialect.CanableFd);
        Assert.Equal(CanableVersion, channel.FirmwareVersion);
    }

    [Fact]
    public async Task ListenOnlyUsesM1ThenO()
    {
        using var device = NewDevice();
        await using SlcanChannel channel = SlcanChannel.Open(device, Device, new BusConfig { ListenOnly = true }, SlcanDialect.CanableFd);
        Assert.Equal(["M1", "O"], device.Commands.Where(c => c.Length > 0).TakeLast(2));
    }

    [Fact]
    public void DeviceThatDoesNotAnswerVersionIsReported()
    {
        using var device = new FakeSlcanDevice { Silent = true };
        var ex = Assert.Throws<SlcanException>(() =>
            SlcanChannel.Open(device, Device, new BusConfig(), SlcanDialect.CanableFd, commandTimeout: TimeSpan.FromMilliseconds(200)));
        Assert.Contains("'V'", ex.Message);
    }

    [Fact]
    public void UnsupportedDataRateIsRefusedBeforeTalkingToTheDevice()
    {
        using var device = NewDevice();
        Assert.Throws<ArgumentException>(() =>
            SlcanChannel.Open(device, Device, new BusConfig { FdEnabled = true, DataBitrate = 4_000_000 }, SlcanDialect.CanableFd));
        Assert.Empty(device.Commands);
    }

    [Fact]
    public async Task ReceivesFdFramesAndSendsWithEcho()
    {
        using var device = NewDevice();
        await using SlcanChannel channel = SlcanChannel.Open(device, Device,
            new BusConfig { FdEnabled = true, DataBitrate = 2_000_000 }, SlcanDialect.CanableFd);

        device.SendToHost("b1239" + new string('5', 24) + "\r");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        CanFrame rx = await channel.Received.ReadAsync(cts.Token);
        Assert.Equal(FrameFormat.Fd, rx.Format);
        Assert.True(rx.BitRateSwitch);
        Assert.Equal(12, rx.Length);

        await channel.SendAsync(CanFrame.Fd(0x456, new byte[16]));
        CanFrame echo = await channel.Received.ReadAsync(cts.Token);
        Assert.Equal(FrameDirection.TxEcho, echo.Direction);
        Assert.Contains("b456A" + new string('0', 32), device.Commands);
    }
}

public class SlcanDiscoveryTests
{
    [Theory]
    [InlineData(@"USB\VID_16D0&PID_117E\0123456789AB", 0x16D0, 0x117E)]
    [InlineData(@"USB\VID_10C4&PID_EA60\IC-9700_00000001_A", 0x10C4, 0xEA60)]
    [InlineData(@"FTDIBUS\VID_0403+PID_6001+A12345B\0000", 0x0403, 0x6001)]
    public void ReadsUsbIds(string pnpId, int vid, int pid)
    {
        Assert.True(SerialPortCatalog.TryParseUsbIds(pnpId, out ushort v, out ushort p));
        Assert.Equal(vid, v);
        Assert.Equal(pid, p);
    }

    [Fact]
    public void BluetoothPortHasNoUsbIds() =>
        Assert.False(SerialPortCatalog.TryParseUsbIds(@"BTHENUM\{00001101-0000-1000-8000-00805F9B34FB}_LOCALMFG&0000\7&254E24AB&0&000000000000_00000002", out _, out _));

    [Theory]
    [InlineData("USB Serial Device (COM5)", "COM5")]
    [InlineData("Silicon Labs CP210x USB to UART Bridge (COM12)", "COM12")]
    [InlineData("Some device", null)]
    public void FindsPortNameInDescription(string description, string? port) =>
        Assert.Equal(port, SerialPortCatalog.PortNameFromDescription(description));

    [Fact]
    public void RecognisedAdaptersComeFirstAndBluetoothIsLeftOut()
    {
        SerialPortInfo[] ports =
        [
            new("COM3", "USB Serial Device (COM3)", 0x03F0, 0x098D, @"USB\VID_03F0&PID_098D&MI_04\6&862FE20&0&0004"),
            new("COM4", "Standard Serial over Bluetooth link (COM4)", null, null, @"BTHENUM\{00001101}\7&1"),
            new("COM9", "Silicon Labs CP210x USB to UART Bridge (COM9)", 0x10C4, 0xEA60, @"USB\VID_10C4&PID_EA60\X"),
            new("COM14", "USB Serial Device (COM14)", 0x16D0, 0x117E, @"USB\VID_16D0&PID_117E\0123456789AB"),
        ];

        IReadOnlyList<DeviceInfo> devices = SlcanAdapter.Describe(ports);

        Assert.Equal(["COM14", "COM3", "COM9"], devices.Select(d => d.DeviceId));
        DeviceInfo rh02 = devices[0];
        Assert.Equal("CANable 2.0 FD / RH-02 PRO on COM14", rh02.DisplayName);
        Assert.Equal("canable2", rh02.Properties[SlcanAdapter.DialectProperty]);
        Assert.Equal("16D0:117E", rh02.Properties[SlcanAdapter.UsbIdProperty]);
        Assert.True(rh02.Capabilities.SupportsFd);
        Assert.Equal([2_000_000, 5_000_000], rh02.Capabilities.FixedDataBitrates!);

        DeviceInfo radio = devices[2];
        Assert.StartsWith("SLCAN? Silicon Labs CP210x", radio.DisplayName);
        Assert.False(radio.Capabilities.SupportsFd);
    }

    [Fact]
    public void DialectOptionOverridesDetection()
    {
        var device = new DeviceInfo(SlcanAdapter.AdapterId, "COM9", "x", SlcanAdapter.CapabilitiesFor(SlcanDialect.Lawicel))
        {
            Properties = new Dictionary<string, string> { [SlcanAdapter.DialectProperty] = "lawicel" },
        };

        Assert.Same(SlcanDialect.Lawicel, SlcanAdapter.ResolveDialect(device, new BusConfig()));
        Assert.Same(SlcanDialect.CanableFd, SlcanAdapter.ResolveDialect(device,
            new BusConfig { AdapterOptions = new Dictionary<string, string> { [SlcanAdapter.DialectOption] = "canable2" } }));
        Assert.Throws<ArgumentException>(() => SlcanAdapter.ResolveDialect(device,
            new BusConfig { AdapterOptions = new Dictionary<string, string> { [SlcanAdapter.DialectOption] = "nope" } }));
    }
}
