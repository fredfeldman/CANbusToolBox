using System.Diagnostics;
using System.Globalization;
using CanToolBox.Core;
using CanToolBox.Diagnostics;

namespace CanToolBox.Cli;

/// <summary>UDS on CAN: cantoolbox uds. The requests and their printing are shared with cantoolbox doip.</summary>
internal static class UdsCommands
{
    public static CliOption Names { get; } = new("names", "FILE", "A .diag file with names, units and scaling for the ECU's data identifiers, and texts for its trouble codes and routines");

    /// <summary>What to ask, whichever way the ECU is reached.</summary>
    public static IReadOnlyList<CliOption> RequestOptions { get; } =
    [
        Names,
        new("read", "DID", "Read a data identifier: hex such as F190, or its name in the --names file; give it again for more", Repeatable: true),
        new("dtcs", null, "Read the trouble codes (19 02 FF)"),
        new("timeout", "TIME", "How long to wait for each answer (default 2s)"),
    ];

    public static IReadOnlyList<CliOption> Options { get; } =
    [
        .. Devices.BusOptions,
        new("tx", "ID", "Request CAN ID, hex (default 7E0)"),
        new("rx", "ID", "Answer CAN ID, hex (default 7E8)"),
        new("extended", null, "29-bit IDs (assumed when an ID is above 7FF)"),
        .. RequestOptions,
    ];

    public static async Task<int> RunAsync(CliContext c)
    {
        DiagnosticDatabase names = c.LoadNames();
        IReadOnlyList<byte[]> requests = ParseRequests(c, names, c.Args.Values);
        if (requests.Count == 0) throw new UsageException("Say what to ask: --read DID, --dtcs or a request in hex, such as \"22 F1 90\".");
        uint tx = Id(c.Args.Get("tx") ?? "7E0", "tx");
        uint rx = Id(c.Args.Get("rx") ?? "7E8", "rx");
        bool fd = c.Args.Has("fd");
        if (c.Args.Has("listen-only")) throw new UsageException("--listen-only: a request has to be sent.");
        var options = new IsoTpOptions { TxId = tx, RxId = rx, Extended = c.Args.Has("extended") || tx > 0x7FF || rx > 0x7FF, Fd = fd, FrameLength = fd ? 64 : 8 };

        await using IBusChannel bus = await Devices.OpenAsync(c.Args, c.Adapters, c.Token);
        using var transport = new IsoTpChannel(options, (f, ct) => bus.SendAsync(f, ct));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(c.Token);
        Task pump = Task.Run(async () =>
        {
            await foreach (CanFrame f in bus.Received.ReadAllAsync(stop.Token)) transport.OnFrame(f);
        });

        try
        {
            var uds = new UdsClient(transport) { ResponseTimeout = c.Args.Duration("timeout") ?? TimeSpan.FromSeconds(2) };
            string ecu = options.Extended ? tx.ToString("X8", CultureInfo.InvariantCulture) : tx.ToString("X3", CultureInfo.InvariantCulture);
            return await SendAsync(c, uds, names, requests, ecu, () => !pump.IsCompleted) == 0 ? Cli.Ok : Cli.Failed;
        }
        finally
        {
            await stop.CancelAsync();
            try
            {
                await pump;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    /// <summary>The hex requests in order, then --read and --dtcs.</summary>
    public static IReadOnlyList<byte[]> ParseRequests(CliContext c, DiagnosticDatabase names, IEnumerable<string> texts)
    {
        var requests = new List<byte[]>();
        foreach (string text in texts)
        {
            byte[] request;
            try
            {
                request = UdsClient.ParseHex(text);
            }
            catch (FormatException ex)
            {
                throw new UsageException(ex.Message);
            }

            if (request.Length == 0) throw new UsageException("A request needs at least one byte, such as \"22 F1 90\".");
            requests.Add(request);
        }

        foreach (string text in c.Args.All("read"))
        {
            if (!names.TryFindDid(text, out ushort did))
            {
                throw new UsageException($"--read: '{text}' is not a hex data identifier such as F190{(names.IsEmpty ? "; give --names FILE to read by name" : " or a name in the --names file")}.");
            }

            requests.Add([0x22, (byte)(did >> 8), (byte)did]);
        }

        if (c.Args.Has("dtcs")) requests.Add([0x19, 0x02, 0xFF]);
        return requests;
    }

    /// <summary>Sends each request and prints its answer, with what it means below it. Returns how many failed.</summary>
    /// <param name="isOpen">Whether it is worth going on after an answer did not come.</param>
    public static async Task<int> SendAsync(CliContext c, UdsClient uds, DiagnosticDatabase names, IReadOnlyList<byte[]> requests, string ecu, Func<bool> isOpen)
    {
        int failed = 0;
        foreach (byte[] request in requests)
        {
            c.Out.WriteLine($"→ {ecu}  {UdsClient.Hex(request)}   {Uds.ServiceName(request[0])}");
            var clock = Stopwatch.StartNew();
            try
            {
                byte[] answer = await uds.RequestAsync(request, cancellationToken: c.Token);
                IReadOnlyList<DiagnosticValue> decoded = names.DescribeAnswer(request, answer);
                string text = decoded.Count == 0 && request[0] == 0x22 && answer.Length > 3 && UdsClient.AsText(answer.AsSpan(3)) is { } s ? $"   \"{s}\"" : string.Empty;
                c.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"← {UdsClient.Hex(answer)}{text}   ({clock.Elapsed.TotalMilliseconds:0} ms)"));
                foreach (DiagnosticValue v in decoded) c.Out.WriteLine($"    {v.Name} = {v.Text}");
            }
            catch (UdsNegativeResponseException ex)
            {
                c.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"← 7F {request[0]:X2} {ex.Code:X2}   negative: {Uds.NegativeResponseName(ex.Code)}   ({clock.Elapsed.TotalMilliseconds:0} ms)"));
                failed++;
            }
            catch (Exception ex) when (ex is TimeoutException or UdsTransportException)
            {
                c.Out.WriteLine("! " + ex.Message);
                failed++;
                if (!isOpen()) break;
            }
        }

        return failed;
    }

    private static uint Id(string text, string option)
    {
        string t = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text;
        return uint.TryParse(t, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint id) && id <= 0x1FFFFFFF
            ? id
            : throw new UsageException($"--{option}: '{text}' is not a hex CAN ID.");
    }
}
