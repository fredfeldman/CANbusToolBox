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

    /// <summary>Writes the examples the first time the library is used; later deletions are respected.</summary>
    public void AddExamplesOnce()
    {
        string marker = Path.Combine(Folder, ExamplesMarker);
        if (File.Exists(marker)) return;
        foreach ((string name, string code) in Examples)
        {
            if (!Exists(name)) Save(name, code);
        }

        File.WriteAllText(marker, "The example scripts were added once; delete this file to add them again.");
    }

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
    };
}
