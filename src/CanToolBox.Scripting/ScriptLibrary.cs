namespace CanToolBox.Scripting;

/// <summary>Scripts kept as .csx files in one folder.</summary>
public sealed class ScriptLibrary
{
    public const string Extension = ".csx";
    private const string ExamplesMarker = ".examples-added";

    public ScriptLibrary(string folder)
    {
        Folder = folder;
        Directory.CreateDirectory(folder);
    }

    /// <summary>Documents\CANbusToolBox\Scripts.</summary>
    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "CANbusToolBox", "Scripts");

    public string Folder { get; }

    /// <summary>Script names (file names without .csx), sorted.</summary>
    public IReadOnlyList<string> List() =>
        Directory.EnumerateFiles(Folder, "*" + Extension)
            .Select(Path.GetFileNameWithoutExtension)
            .OfType<string>()
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public string Load(string name) => File.ReadAllText(PathOf(name));

    public void Save(string name, string code) => File.WriteAllText(PathOf(name), code);

    public void Delete(string name) => File.Delete(PathOf(name));

    public void Rename(string name, string newName)
    {
        if (string.Equals(name, newName, StringComparison.Ordinal)) return;
        File.Move(PathOf(name), PathOf(newName));
    }

    public bool Exists(string name) => File.Exists(PathOf(name));

    /// <summary>"New script", "New script 2", … whichever is free.</summary>
    public string FreeName(string baseName = "New script")
    {
        if (!Exists(baseName)) return baseName;
        for (int i = 2; ; i++)
        {
            string name = $"{baseName} {i}";
            if (!Exists(name)) return name;
        }
    }

    /// <summary>
    /// Writes each example once: the first time the library is used, and new examples after an update.
    /// The marker file lists the examples already added, so deleted ones stay deleted.
    /// </summary>
    public void AddExamplesOnce()
    {
        string marker = Path.Combine(Folder, ExamplesMarker);
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(marker))
        {
            string[] lines = File.ReadAllLines(marker);
            if (lines.Length > 0 && lines[0] == MarkerHeader) added.UnionWith(lines.Skip(1));
            else added.UnionWith(FirstExamples); // written by an older version, which had only these
        }

        bool changed = false;
        foreach ((string name, string code) in Examples)
        {
            if (!added.Add(name)) continue;
            changed = true;
            if (!Exists(name)) Save(name, code);
        }

        if (changed || !File.Exists(marker)) File.WriteAllLines(marker, [MarkerHeader, .. added.Order(StringComparer.OrdinalIgnoreCase)]);
    }

    private const string MarkerHeader = "# Example scripts already added (deleted ones are not added again). Delete this file to add them all again.";

    /// <summary>The examples of the first version, whose marker file did not list names.</summary>
    private static readonly string[] FirstExamples =
        ["Hello", "Engine with counter and checksum", "Watch a signal", "Answer an OBD speed request", "Sequence with await", "Count frames per ID"];

    /// <summary>The script's file path. Throws for names a file cannot have.</summary>
    public string PathOf(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.StartsWith('.'))
        {
            throw new ArgumentException($"'{name}' cannot be a script name; leave out \\ / : * ? \" < > |.", nameof(name));
        }

        return Path.Combine(Folder, name.Trim() + Extension);
    }

    public static IReadOnlyDictionary<string, string> Examples { get; } = new Dictionary<string, string>
    {
        ["Hello"] = """
            // Prints once, then every second, and finishes when the timer is cancelled.
            Print("Hello from a script. Connected: " + IsConnected);
            var timer = Every(1000, () => Print($"{Now:0.0} s"));
            After(5500, () =>
            {
                timer.Cancel();
                Print("Timer cancelled, so the script finishes.");
            });

            """,
        ["Engine with counter and checksum"] = """
            // Sends EngineData every 10 ms with a rolling counter and a checksum,
            // the way the demo ECU does. Needs samples/demo.dbc loaded.
            var engine = Message("EngineData");
            int counter = 0;
            Every(10, () =>
            {
                engine["EngineSpeed"] = 2000 + 1000 * Math.Sin(Now);
                engine["Throttle"] = 50 + 40 * Math.Sin(Now * 3);
                engine["AliveCounter"] = counter++ & 0x0F;
                int sum = 0;
                for (int i = 0; i < 7; i++) sum += engine.Data[i];
                engine.Data[7] = (byte)(sum ^ 0xFF);
                Send(engine);
            });

            """,
        ["Watch a signal"] = """
            // Prints when the vehicle speed goes over a limit and when it comes back down.
            // Needs samples/demo.dbc and the "Virtual: demo traffic" device.
            const double Limit = 90;
            bool above = false;
            OnMessage("VehicleSpeed", m =>
            {
                double speed = m["Speed"];
                if (!above && speed > Limit)
                {
                    above = true;
                    Print($"{speed} km/h: over {Limit}");
                }
                else if (above && speed < Limit - 5)
                {
                    above = false;
                    Print($"{speed} km/h: back under");
                }
            });

            """,
        ["Answer an OBD speed request"] = """
            // Answers OBD-II requests for vehicle speed (mode 01, PID 0D) sent to 7DF, from 7E8.
            // The speed comes from the last VehicleSpeed frame seen (samples/demo.dbc), or 42.
            OnFrame(0x7DF, request =>
            {
                var d = request.Data.Span;
                if (d.Length >= 3 && d[1] == 0x01 && d[2] == 0x0D)
                {
                    byte speed = (byte)Math.Clamp(Signal("VehicleSpeed.Speed") ?? 42, 0, 255);
                    Send(CanFrame.Classic(0x7E8, new byte[] { 0x03, 0x41, 0x0D, speed, 0x55, 0x55, 0x55, 0x55 }));
                    Print($"Answered a speed request: {speed} km/h");
                }
            });

            """,
        ["Sequence with await"] = """
            // Sends ten frames 50 ms apart, then finishes on its own.
            for (int i = 0; i < 10; i++)
            {
                Send($"100#{i:X2}");
                await Delay(50);
            }

            Print("Sequence sent");

            """,
        ["Count frames per ID"] = """
            // Counts received frames per ID for five seconds, then prints the busiest ones.
            var counts = new Dictionary<uint, int>();
            OnFrame(f =>
            {
                if (!f.IsError) counts[f.Id] = counts.GetValueOrDefault(f.Id) + 1;
            });
            await Delay(5000);
            foreach (var (id, n) in counts.OrderByDescending(kv => kv.Value).Take(10))
            {
                Print($"{id:X3}: {n} frames");
            }

            Stop();

            """,
        ["UDS requests"] = """
            // Talks UDS to the demo ECU on "Virtual: demo traffic" (7E0 → 7E8) and prints every exchange.
            var uds = OpenUds(0x7E0, 0x7E8, log: true);
            Print("VIN: " + Encoding.ASCII.GetString(await uds.ReadDataAsync(0xF190)));
            await uds.StartSessionAsync(3);
            await uds.UnlockAsync(1, SeedKey("Demo"));
            var (_, dtcs) = await uds.ReadDtcsAsync();
            foreach (var dtc in dtcs) Print(dtc);
            try
            {
                await uds.ReadDataAsync(0x1234);
            }
            catch (UdsNegativeResponseException ex)
            {
                Print("As expected: " + ex.Message);
            }

            // Any request as bytes:
            Print(Hex(await uds.RequestAsync(Bytes("22 F1 89"))));

            """,
        ["Flash the demo ECU"] = """
            // Flashes 8 KB into the demo ECU at 0x20000, reads it back to compare, and resets the ECU.
            // For a real file: var image = LoadFirmware(@"C:\firmware\app.hex");
            var data = new byte[8192];
            for (int i = 0; i < data.Length; i++) data[i] = (byte)(i * 7);
            var image = FirmwareImage.FromBytes(0x20000, data);

            var flasher = new UdsFlasher(OpenUds(0x7E0, 0x7E8));
            string lastStep = "";
            var progress = new Progress<FlashProgress>(p =>
            {
                if (p.Step == lastStep) return;
                lastStep = p.Step;
                Print($"{p.Fraction:P0}  {p.Step}");
            });
            await flasher.FlashAsync(image, new FlashOptions { SeedKey = SeedKey("Demo"), VerifyByUpload = true }, progress);
            Print($"Flashed {image}, CRC-32 {FirmwareImage.Crc32(data):X8}");

            """,
    };
}
