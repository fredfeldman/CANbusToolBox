using System.Globalization;
using CanToolBox.Core;
using CanToolBox.Diagnostics;

namespace CanToolBox.Cli;

/// <summary>Measurement and calibration: cantoolbox xcp.</summary>
internal static class XcpCommands
{
    public static IReadOnlyList<CliOption> Options { get; } =
    [
        .. Devices.BusOptions,
        new("a2l", "FILE", "The ECU's A2L file: names, addresses, conversions and the CAN IDs"),
        new("ccp", null, "Use CCP instead of XCP (the default when the A2L describes only CCP)"),
        new("cro", "ID", "Command CAN ID, hex (XCP CAN_ID_MASTER, CCP CRO), instead of the A2L's"),
        new("dto", "ID", "Answer CAN ID, hex (XCP CAN_ID_SLAVE, CCP DTO), instead of the A2L's"),
        new("station", "ADDR", "CCP station address, hex (default: the A2L's)"),
        new("list", null, "List the A2L's measurements and characteristics"),
        new("read", "NAME", "Read a measurement or characteristic; give it again for more (reads come before writes)", Repeatable: true),
        new("write", "NAME=VALUE", "Write a characteristic (VALUE, or VALUE,VALUE… for a block, curve or map; text for ASCII); give it again for more", Repeatable: true),
        new("measure", "NAMES", "Measure these (comma-separated) by DAQ until Ctrl+C or --duration"),
        new("event", "N", "DAQ event channel (default 0)"),
        new("prescaler", "N", "Send every Nth event (default 1)"),
        new("poll", "TIME", "Measure by reading every TIME (such as 100ms) instead of DAQ"),
        new("duration", "TIME", "Stop measuring after this long"),
        new("csv", "FILE", "Also write the measured values to this CSV file"),
        new("timeout", "TIME", "How long to wait for each answer (default 500ms)"),
    ];

    public static async Task<int> RunAsync(CliContext c)
    {
        c.Args.NoMoreValuesThan(0);
        string path = c.Args.Required("a2l");
        A2lFile a2l;
        try
        {
            a2l = A2l.Load(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            throw new CliException($"Cannot read {path}: {ex.Message}");
        }

        foreach (string w in a2l.Warnings.Take(10)) c.Error.WriteLine($"{Path.GetFileName(path)}: {w}");
        if (c.Args.Has("list"))
        {
            List(a2l, c.Out);
            if (!c.Args.Has("device")) return Cli.Ok;
        }

        IReadOnlyList<string> reads = c.Args.All("read");
        IReadOnlyList<string> writes = c.Args.All("write");
        string[] measure = c.Args.Get("measure") is { } m ? m.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
        if (reads.Count == 0 && writes.Count == 0 && measure.Length == 0 && !c.Args.Has("list"))
        {
            throw new UsageException("Say what to do: --list, --read NAME, --write NAME=VALUE or --measure NAMES.");
        }

        foreach (string name in reads.Concat(measure).Concat(writes.Select(w => w.Split('=', 2)[0].Trim())))
        {
            if (a2l.Find(name) is null) throw new UsageException($"The A2L has no measurement or characteristic called {name}.");
        }

        if (reads.Count == 0 && writes.Count == 0 && measure.Length == 0) return Cli.Ok;

        bool? ccp = c.Args.Has("ccp") ? true : null;
        CalibrationOptions? overrides = null;
        if (c.Args.Has("cro") || c.Args.Has("dto"))
        {
            uint cro = Hex(c.Args.Required("cro"), "cro");
            uint dto = Hex(c.Args.Required("dto"), "dto");
            overrides = new CalibrationOptions
            {
                CommandId = cro,
                ResponseId = dto,
                CommandExtended = cro > 0x7FF,
                ResponseExtended = dto > 0x7FF,
                StationAddress = (ushort)(c.Args.Get("station") is { } s ? Hex(s, "station") : a2l.Ccp?.StationAddress ?? 0),
            };
        }

        TimeSpan timeout = c.Args.Duration("timeout") ?? TimeSpan.FromMilliseconds(500);
        IBusChannel bus = await Devices.OpenAsync(c.Args, c.Adapters, c.Token);
        await using (bus)
        {
            ICalibrationClient client;
            try
            {
                client = CalibrationSession.CreateClient(a2l, (f, ct) => bus.SendAsync(f, ct), ccp, overrides);
            }
            catch (CalibrationException ex)
            {
                throw new UsageException(ex.Message);
            }

            if (client is CalibrationClientBase b)
            {
                // The A2L's IDs with this command's timeout and station.
                CalibrationOptions o = b.Options with { Timeout = timeout };
                if (c.Args.Get("station") is { } st) o = o with { StationAddress = (ushort)Hex(st, "station") };
                client.Dispose();
                client = b is CcpClient ? new CcpClient(o, (f, ct) => bus.SendAsync(f, ct)) : new XcpClient(o, (f, ct) => bus.SendAsync(f, ct));
            }

            using var pumpStop = CancellationTokenSource.CreateLinkedTokenSource(c.Token);
            Task pump = Task.Run(async () =>
            {
                await foreach (CanFrame f in bus.Received.ReadAllAsync(pumpStop.Token)) client.OnFrame(f);
            });

            var session = new CalibrationSession(a2l, client);
            try
            {
                await client.ConnectAsync(c.Token);
                c.Out.WriteLine($"Connected: {client.Description}");
                int failed = 0;
                foreach (string name in reads)
                {
                    try
                    {
                        A2lValue v = await session.ReadAsync(name, c.Token);
                        c.Out.WriteLine($"{v.Object.Name} = {v.Text}");
                    }
                    catch (CalibrationException ex)
                    {
                        c.Error.WriteLine(ex.Message);
                        failed++;
                    }
                }

                foreach (string w in writes)
                {
                    try
                    {
                        c.Out.WriteLine(await WriteAsync(session, w, c.Token));
                    }
                    catch (CalibrationException ex)
                    {
                        c.Error.WriteLine(ex.Message);
                        failed++;
                    }
                }

                if (measure.Length > 0) await MeasureAsync(c, session, measure);
                return failed == 0 ? Cli.Ok : Cli.Failed;
            }
            catch (CalibrationException ex)
            {
                throw new CliException(ex.Message);
            }
            finally
            {
                await session.DisposeAsync();
                await pumpStop.CancelAsync();
                try
                {
                    await pump;
                }
                catch (OperationCanceledException)
                {
                }

                client.Dispose();
            }
        }
    }

    private static async Task<string> WriteAsync(CalibrationSession session, string assignment, CancellationToken ct)
    {
        string[] parts = assignment.Split('=', 2);
        if (parts.Length != 2) throw new UsageException($"--write {assignment}: give NAME=VALUE.");
        A2lObject o = session.Find(parts[0].Trim());
        A2lValue result;
        if (o is A2lCharacteristic { IsText: true })
        {
            result = await session.WriteTextAsync(o.Name, parts[1], ct);
        }
        else
        {
            var values = new List<double>();
            foreach (string v in parts[1].Split(',', StringSplitOptions.TrimEntries))
            {
                if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                {
                    // A TAB_VERB text, such as D for the gear.
                    KeyValuePair<long, string> text = o.Conversion.Texts.FirstOrDefault(t => t.Value.Equals(v, StringComparison.OrdinalIgnoreCase));
                    if (text.Value is null) throw new UsageException($"--write {assignment}: '{v}' is not a number.");
                    d = o.Conversion.ToPhysical(text.Key);
                }

                values.Add(d);
            }

            result = await session.WriteAsync(o.Name, values, ct);
        }

        return $"{result.Object.Name} := {result.Text}";
    }

    private static async Task MeasureAsync(CliContext c, CalibrationSession session, string[] names)
    {
        int ev = (int)(c.Args.Number("event", 0, 65535) ?? 0);
        int prescaler = (int)(c.Args.Number("prescaler", 1, 255) ?? 1);
        TimeSpan? poll = c.Args.Duration("poll");
        TimeSpan? duration = c.Args.Duration("duration");
        StreamWriter? csv = null;
        if (c.Args.Get("csv") is { } csvPath)
        {
            try
            {
                csv = new StreamWriter(csvPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new CliException($"Cannot write {csvPath}: {ex.Message}");
            }
        }

        await using (csv)
        {
            long start = HostClock.NowNs;
            long count = 0;
            object gate = new();
            string header = "time_s," + string.Join(",", names);
            csv?.WriteLine(header);
            c.Out.WriteLine(header);
            session.Sample += (_, s) =>
            {
                string time = ((s.TimestampNs - start) / 1e9).ToString("0.000", CultureInfo.InvariantCulture);
                string row = time + "," + string.Join(",", s.Values.Select(v => Csv(v)));
                lock (gate)
                {
                    count++;
                    csv?.WriteLine(row);

                    // On the console, at most about ten rows a second.
                    if (poll is not null || count % 10 == 1) c.Out.WriteLine(row);
                }
            };

            c.Error.WriteLine(await session.StartAsync(names, ev, prescaler, poll, c.Token));
            try
            {
                await Task.Delay(duration ?? Timeout.InfiniteTimeSpan, c.Token);
            }
            catch (OperationCanceledException)
            {
            }

            await session.StopAsync(CancellationToken.None);
            lock (gate) c.Error.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{count} cycles in {(HostClock.NowNs - start) / 1e9:0.0} s"));
        }
    }

    private static string Csv(A2lValue v)
    {
        string text = v.Values.Length == 1 && v.Object.Conversion.Texts.Count == 0
            ? v.Value.ToString("G10", CultureInfo.InvariantCulture)
            : v.Text;
        return text.Contains(',', StringComparison.Ordinal) || text.Contains(' ', StringComparison.Ordinal) ? "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : text;
    }

    private static void List(A2lFile a2l, TextWriter output)
    {
        output.WriteLine($"{a2l.ProjectName} / {a2l.ModuleName}");
        if (a2l.Xcp is { } x) output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"XCP on CAN: master 0x{x.MasterId:X}, slave 0x{x.SlaveId:X}{(x.Bitrate is { } br ? $", {br / 1000} kbit/s" : string.Empty)}"));
        if (a2l.Ccp is { } p) output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"CCP: CRO 0x{p.CroId:X}, DTO 0x{p.DtoId:X}, station 0x{p.StationAddress:X4}"));
        foreach (A2lEvent e in a2l.Events) output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Event {e.Number}: {e.Name}{(e.PeriodMs > 0 ? $", {e.PeriodMs:G4} ms" : string.Empty)}"));
        output.WriteLine();
        output.WriteLine($"Measurements ({a2l.Measurements.Count}):");
        foreach (A2lMeasurement m in a2l.Measurements)
        {
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {m.Name,-24} 0x{m.Address:X8} {m.DataType,-8} {m.Unit,-6} {m.Description}"));
        }

        output.WriteLine();
        output.WriteLine($"Characteristics ({a2l.Characteristics.Count}):");
        foreach (A2lCharacteristic ch in a2l.Characteristics)
        {
            string shape = ch.Dimensions.Count > 0 ? $"{ch.Kind} {string.Join("×", ch.Dimensions)}" : ch.Count > 1 ? $"{ch.Kind} {ch.Count}" : ch.Kind;
            output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {ch.Name,-24} 0x{ch.Address:X8} {shape,-10} {ch.Unit,-6} {ch.Description}{(ch.Unsupported is { } u ? $" (not readable: {u})" : string.Empty)}"));
        }
    }

    private static uint Hex(string text, string option)
    {
        string t = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text;
        return uint.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v)
            ? v
            : throw new UsageException($"--{option}: '{text}' is not a hex number.");
    }
}
