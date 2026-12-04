using System.Diagnostics;
using CanToolBox.Core;

namespace CanToolBox.Adapters.Virtual;

/// <summary>
/// A pretend LIN cluster on the "Virtual: LIN demo" device: a master running a 100 ms schedule and two slaves.
/// Frames appear complete (header and response together), as a LIN interface reports them:
/// <list type="bullet">
/// <item>0x10, 2 bytes from the master: light command (byte 0 bit 0 = on, byte 1 = brightness %).</item>
/// <item>0x20, 4 bytes from the sensor slave: rain (0–100), light (0–255), counter, status.</item>
/// <item>0x21, 2 bytes from the switch slave: switch bits, counter; classic checksum (a LIN 1.3 slave).</item>
/// <item>0x3C/0x3D: diagnostic master request and slave response (ReadByIdentifier 0 answers the LIN product ID).</item>
/// </list>
/// A header the tool sends gets the slave's answer, or a no-response error for an ID nobody publishes.
/// A 0x10 frame the tool sends replaces the master's light command.
/// </summary>
internal sealed class DemoLinNetwork : IAsyncDisposable
{
    public const uint LightCommandId = 0x10;
    public const uint SensorId = 0x20;
    public const uint SwitchId = 0x21;
    public const byte SensorNad = 0x0A;

    private static readonly DeviceInfo NodeDevice = new(VirtualAdapter.AdapterId, "lin-demo-nodes", "Demo LIN nodes", new AdapterCapabilities { IsLin = true });

    private readonly VirtualChannel _node;
    private readonly CancellationTokenSource _cts = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Task[] _loops;
    private readonly object _lock = new();
    private byte[] _light = [0x01, 50];
    private byte[]? _diagResponse;
    private byte _counter;

    public DemoLinNetwork(VirtualBus bus)
    {
        _node = new VirtualChannel(bus, NodeDevice, new BusConfig { NominalBitrate = 19_200, ReceiveOwnMessages = false }, queueCapacity: 256);
        _loops = [Task.Run(() => ScheduleAsync(_cts.Token)), Task.Run(() => AnswerAsync(_cts.Token))];
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_loops).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        await _node.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    private CanFrame? Publish(uint id)
    {
        lock (_lock)
        {
            double s = _clock.Elapsed.TotalSeconds;
            return id switch
            {
                LightCommandId => CanFrame.Lin(id, _light.ToArray()),
                SensorId => CanFrame.Lin(id, new[] { (byte)(50 + 50 * Math.Sin(s / 4)), (byte)(128 + 127 * Math.Sin(s / 9)), _counter, (byte)0x00 }),
                SwitchId => CanFrame.Lin(id, new[] { (byte)(1 << ((int)s % 4)), _counter }, classicChecksum: true),
                LinBus.SlaveResponseId when _diagResponse is { } r => CanFrame.Lin(id, r),
                _ => null,
            };
        }
    }

    private async Task ScheduleAsync(CancellationToken ct)
    {
        uint[] schedule = [LightCommandId, SensorId, SwitchId];
        while (!ct.IsCancellationRequested)
        {
            foreach (uint id in schedule)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(30), ct).ConfigureAwait(false);
                if (Publish(id) is CanFrame frame) await _node.SendAsync(frame, ct).ConfigureAwait(false);
            }

            lock (_lock) _counter++;
        }
    }

    private async Task AnswerAsync(CancellationToken ct)
    {
        await foreach (CanFrame frame in _node.Received.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (!frame.IsLin || frame.IsError) continue;
            if (frame.IsRemote)
            {
                CanFrame answer = Publish(frame.Id) ?? CanFrame.LinErrorFrame(frame.Id, LinError.NoResponse);
                if (frame.Id == LinBus.SlaveResponseId)
                {
                    lock (_lock) _diagResponse = null;
                }

                if (answer.IsError) _node.Inject(answer);
                else await _node.SendAsync(answer, ct).ConfigureAwait(false);
                continue;
            }

            lock (_lock)
            {
                if (frame.Id == LightCommandId && frame.Length >= 2) _light = frame.Data.ToArray()[..2];
                if (frame.Id == LinBus.MasterRequestId) _diagResponse = AnswerDiagnostic(frame.Data.Span);
            }
        }
    }

    /// <summary>A node configuration request (LIN 2.x): NAD, PCI, SID 0xB2 ReadByIdentifier with identifier 0.</summary>
    private static byte[]? AnswerDiagnostic(ReadOnlySpan<byte> request)
    {
        if (request.Length < 8 || (request[0] != SensorNad && request[0] != 0x7F)) return null;
        if (request[2] == 0xB2 && request[3] == 0x00)
        {
            // Positive response: NAD, PCI 6, RSID F2, supplier ID 0x7FFF, function ID 0x0020, variant 1.
            return [SensorNad, 0x06, 0xF2, 0xFF, 0x7F, 0x20, 0x00, 0x01];
        }

        return [SensorNad, 0x03, 0x7F, request[2], 0x12, 0xFF, 0xFF, 0xFF]; // negative response: sub-function not supported
    }
}
