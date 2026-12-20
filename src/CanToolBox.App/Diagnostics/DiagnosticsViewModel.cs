using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CanToolBox.Adapters.Virtual;
using CanToolBox.Core;
using CanToolBox.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CanToolBox.App.Diagnostics;

/// <summary>One line of the diagnostics log: a request, a response or a note.</summary>
public sealed record DiagLogLine(string Time, string Direction, string Text, bool IsError);

/// <summary>One row of the results table.</summary>
public sealed record DiagResult(string Item, string Value);

/// <summary>A DoIP entity that answered vehicle identification.</summary>
public sealed record DoIpEntityRow(DoIpEntity Entity)
{
    public string Address => Entity.EndPoint.Address.ToString();

    public string LogicalAddress => DoIp.Address(Entity.LogicalAddress);

    public string Vin => Entity.Vin;

    public string Eid => Entity.EidText;

    /// <summary>Where to connect: entities answer discovery from their TCP_DATA port.</summary>
    public string HostText => Entity.EndPoint.Port == DoIp.Port ? Address : Entity.EndPoint.ToString();
}

/// <summary>A J1939 node seen on the bus: its claimed NAME and its latest DM1.</summary>
public sealed partial class J1939NodeRow(byte address) : ObservableObject
{
    public byte Address { get; } = address;

    public string AddressText => $"{Address} (0x{Address:X2})";

    [ObservableProperty]
    public partial string NameText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Dm1Text { get; set; } = string.Empty;
}

/// <summary>The Diagnostics tab: UDS, OBD-II and J1939 requests with a results table and a log.</summary>
public sealed partial class DiagnosticsViewModel : ObservableObject
{
    private const int MaxLogLines = 3_000;

    private readonly Func<IBusChannel?> _channel;
    private readonly FrameDispatcher _dispatcher;
    private readonly Action<string> _report;
    private readonly IFileDialogs _dialogs;
    private readonly ConcurrentQueue<DiagLogLine> _pendingLog = new();
    private readonly ConcurrentQueue<Action> _pendingUi = new();
    private IBusChannel? _attached;
    private J1939Node? _j1939;
    private CancellationTokenSource? _operation;
    private DateTime _lastTesterPresent;
    private DoIpConnection? _doIp;
    private DemoDoIpGateway? _demoGateway;
    private readonly Action<string?>? _databaseChosen;
    private volatile DiagnosticDatabase _database = DiagnosticDatabase.Empty;

    /// <param name="databaseChosen">Told the path when the user loads a diagnostic file, and null when they unload it.</param>
    public DiagnosticsViewModel(Func<IBusChannel?> channel, FrameDispatcher dispatcher, Action<string> report, IFileDialogs dialogs, Action<string?>? databaseChosen = null)
    {
        _databaseChosen = databaseChosen;
        _channel = channel;
        _dispatcher = dispatcher;
        _report = report;
        _dialogs = dialogs;
        var problems = new List<string>();
        Algorithms = SeedKeyAlgorithms.Load(SeedKeyAlgorithms.DefaultFolder, problems);
        SelectedAlgorithm = Algorithms[0];
        foreach (string p in problems) Log("!", "Seed-key plug-in " + p, true);
    }

    public ObservableCollection<DiagLogLine> LogLines { get; } = [];

    public ObservableCollection<DiagResult> Results { get; } = [];

    public ObservableCollection<J1939NodeRow> J1939Nodes { get; } = [];

    public IReadOnlyList<ISeedKeyAlgorithm> Algorithms { get; }

    public IReadOnlyList<string> Sessions { get; } = ["1 Default", "2 Programming", "3 Extended"];

    public IReadOnlyList<string> ObdDtcKinds { get; } = ["03 Stored", "07 Pending", "0A Permanent"];

    public string SeedKeyFolder => SeedKeyAlgorithms.DefaultFolder;

    [ObservableProperty]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    // UDS transport: ISO-TP on the bus, or DoIP.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesIsoTp))]
    public partial bool UseDoIp { get; set; }

    public bool UsesIsoTp => !UseDoIp;

    [ObservableProperty]
    public partial string DoIpHostText { get; set; } = "127.0.0.1";

    [ObservableProperty]
    public partial string DoIpTesterText { get; set; } = "0E80";

    [ObservableProperty]
    public partial string DoIpTargetText { get; set; } = "1001";

    public IReadOnlyList<string> ActivationTypes { get; } = ["00 Default", "01 WWH-OBD", "E0 Central security"];

    [ObservableProperty]
    public partial string SelectedActivationType { get; set; } = "00 Default";

    [ObservableProperty]
    public partial string DoIpStatus { get; set; } = "Not connected.";

    [ObservableProperty]
    public partial bool IsDoIpConnected { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DemoGatewayButtonText))]
    public partial bool IsDemoGatewayRunning { get; set; }

    public string DemoGatewayButtonText => IsDemoGatewayRunning ? "Stop demo gateway" : "Start demo gateway";

    public ObservableCollection<DoIpEntityRow> DoIpEntities { get; } = [];

    [ObservableProperty]
    public partial bool HasDoIpEntities { get; set; }

    [ObservableProperty]
    public partial DoIpEntityRow? SelectedDoIpEntity { get; set; }

    // ISO-TP addressing.
    [ObservableProperty]
    public partial string RequestIdText { get; set; } = "7E0";

    [ObservableProperty]
    public partial string ResponseIdText { get; set; } = "7E8";

    [ObservableProperty]
    public partial bool Extended { get; set; }

    [ObservableProperty]
    public partial bool UseFd { get; set; }

    public IReadOnlyList<IsoTpAddressing> AddressingModes { get; } = [IsoTpAddressing.Normal, IsoTpAddressing.Extended, IsoTpAddressing.Mixed];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesAddressBytes), nameof(TargetAddressLabel), nameof(UsesSourceAddress))]
    public partial IsoTpAddressing Addressing { get; set; }

    /// <summary>The ECU's address (extended) or the address extension (mixed), hex.</summary>
    [ObservableProperty]
    public partial string TargetAddressText { get; set; } = "40";

    /// <summary>Our own address in extended addressing, hex.</summary>
    [ObservableProperty]
    public partial string TesterAddressText { get; set; } = "F1";

    public bool UsesAddressBytes => Addressing != IsoTpAddressing.Normal;

    public bool UsesSourceAddress => Addressing == IsoTpAddressing.Extended;

    public string TargetAddressLabel => Addressing == IsoTpAddressing.Mixed ? "AE" : "ECU addr.";

    [ObservableProperty]
    public partial string BlockSizeText { get; set; } = "0";

    [ObservableProperty]
    public partial string SeparationTimeText { get; set; } = "0";

    [ObservableProperty]
    public partial bool Padding { get; set; } = true;

    // UDS.
    [ObservableProperty]
    public partial string SelectedSession { get; set; } = "3 Extended";

    [ObservableProperty]
    public partial bool KeepAlive { get; set; }

    [ObservableProperty]
    public partial string SecurityLevelText { get; set; } = "1";

    [ObservableProperty]
    public partial ISeedKeyAlgorithm? SelectedAlgorithm { get; set; }

    [ObservableProperty]
    public partial string DidText { get; set; } = "F190";

    [ObservableProperty]
    public partial string WriteDataText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string RoutineText { get; set; } = "0202";

    [ObservableProperty]
    public partial string RawRequestText { get; set; } = "22 F1 90";

    // Names for DIDs, trouble codes and routines.

    /// <summary>The names loaded from a .diag file. Safe to read from any thread.</summary>
    public DiagnosticDatabase Database => _database;

    /// <summary>The loaded file's data identifiers, to pick one from.</summary>
    public ObservableCollection<DiagnosticDid> KnownDids { get; } = [];

    [ObservableProperty]
    public partial DiagnosticDid? SelectedDid { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UnloadDatabaseCommand), nameof(ReadAllDidsCommand))]
    public partial bool HasDatabase { get; set; }

    [ObservableProperty]
    public partial string DatabaseText { get; set; } = "No names loaded.";

    // Flashing.
    [ObservableProperty]
    public partial string FirmwarePath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string BinaryAddressText { get; set; } = "20000";

    [ObservableProperty]
    public partial string FirmwareInfo { get; set; } = "Pick an Intel HEX, S-record or binary file.";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FlashCommand))]
    public partial FirmwareImage? Firmware { get; set; }

    [ObservableProperty]
    public partial bool FlashSession { get; set; } = true;

    [ObservableProperty]
    public partial bool FlashUnlock { get; set; } = true;

    [ObservableProperty]
    public partial bool FlashVerify { get; set; } = true;

    [ObservableProperty]
    public partial bool FlashReset { get; set; } = true;

    [ObservableProperty]
    public partial string EraseRoutineText { get; set; } = "FF00";

    [ObservableProperty]
    public partial string CheckRoutineText { get; set; } = "FF01";

    [ObservableProperty]
    public partial double FlashPercent { get; set; }

    [ObservableProperty]
    public partial string FlashStep { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string UploadAddressText { get; set; } = "10000";

    [ObservableProperty]
    public partial string UploadSizeText { get; set; } = "1000";

    // OBD-II.
    [ObservableProperty]
    public partial string SelectedObdDtcKind { get; set; } = "03 Stored";

    [ObservableProperty]
    public partial string PidText { get; set; } = "0C";

    // J1939.
    [ObservableProperty]
    public partial string SourceAddressText { get; set; } = "F9";

    [ObservableProperty]
    public partial string J1939DestinationText { get; set; } = "FF";

    /// <summary>Follows the connection, keeps the session alive and moves log lines onto the screen; call from the UI timer.</summary>
    public void Refresh()
    {
        IBusChannel? channel = _channel();
        if (!ReferenceEquals(channel, _attached)) Reattach(channel);
        IsConnected = channel is not null;

        // Not while an operation runs: a TesterPresent in the middle of a segmented transfer would break it off
        // at the ECU, and the operation's own requests keep the session alive meanwhile.
        if (KeepAlive && !IsBusy && DateTime.UtcNow - _lastTesterPresent > TimeSpan.FromSeconds(2))
        {
            if (UseDoIp && _doIp is { } connection)
            {
                _lastTesterPresent = DateTime.UtcNow;
                _ = SendTesterPresentAsync(connection);
            }
            else if (!UseDoIp && channel is not null)
            {
                _lastTesterPresent = DateTime.UtcNow;
                _ = SendTesterPresentAsync(channel);
            }
        }

        while (_pendingUi.TryDequeue(out Action? action)) action();
        int added = 0;
        while (added < 1_000 && _pendingLog.TryDequeue(out DiagLogLine? line))
        {
            LogLines.Add(line);
            added++;
        }

        if (LogLines.Count > MaxLogLines)
        {
            for (int i = LogLines.Count - MaxLogLines; i > 0; i--) LogLines.RemoveAt(0);
        }

        if (added > 0) LinesAdded?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Log lines were added, so the view can scroll to the newest.</summary>
    public event EventHandler? LinesAdded;

    public void Shutdown()
    {
        _operation?.Cancel();
        Reattach(null);
        DoIpConnection? connection = _doIp;
        _doIp = null;
        connection?.Dispose();
        DemoDoIpGateway? gateway = _demoGateway;
        _demoGateway = null;
        gateway?.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>OBD-II and J1939: they need the bus.</summary>
    private bool CanRun() => IsConnected && !IsBusy;

    /// <summary>UDS and flashing: they need the bus or a DoIP connection, as chosen.</summary>
    private bool CanRunUds() => !IsBusy && (UseDoIp ? IsDoIpConnected : IsConnected);

    private bool CanReadAllDids() => CanRunUds() && KnownDids.Count > 0;

    private bool CanFlash() => CanRunUds() && Firmware is not null;

    private bool CanStop() => IsBusy;

    private bool CanConnectDoIp() => !IsDoIpConnected && !IsBusy;

    private bool CanDisconnectDoIp() => IsDoIpConnected && !IsBusy;

    private bool CanDiscover() => !IsBusy;

    partial void OnIsConnectedChanged(bool value) => NotifyAll();

    partial void OnIsBusyChanged(bool value) => NotifyAll();

    partial void OnUseDoIpChanged(bool value) => NotifyAll();

    partial void OnIsDoIpConnectedChanged(bool value) => NotifyAll();

    partial void OnSelectedDoIpEntityChanged(DoIpEntityRow? value)
    {
        if (value is not null) DoIpHostText = value.HostText;
    }

    partial void OnSourceAddressTextChanged(string value) => Reattach(_attached);

    private void NotifyAll()
    {
        foreach (IRelayCommand c in new IRelayCommand[]
        {
            StartSessionCommand, ResetCommand, UnlockCommand, ReadDidCommand, ReadAllDidsCommand, WriteDidCommand, ReadUdsDtcsCommand, ClearUdsDtcsCommand,
            StartRoutineCommand, RoutineResultsCommand, SendRawCommand, ReadVinCommand, SupportedPidsCommand, ReadPidCommand,
            ReadAllPidsCommand, ReadObdDtcsCommand, ClearObdDtcsCommand, FreezeFrameCommand, ClaimAddressCommand,
            RequestAddressClaimsCommand, RequestDm1Command, RequestDm2Command, ClearDm2Command, FlashCommand, UploadCommand, StopCommand,
            DiscoverDoIpCommand, ConnectDoIpCommand, DisconnectDoIpCommand,
        })
        {
            c.NotifyCanExecuteChanged();
        }
    }

    // ---- UDS ----------------------------------------------------------------------------------

    [RelayCommand(CanExecute = nameof(CanRunUds))]
    private Task StartSession() => RunUds("Session", async (uds, ct) =>
    {
        byte session = byte.Parse(SelectedSession.AsSpan(0, 1), CultureInfo.InvariantCulture);
        (TimeSpan P2, TimeSpan P2Star)? timing = await uds.StartSessionAsync(session, ct);
        Result("Session", Uds.SessionName(session));
        if (timing is { } t)
        {
            Result("P2", $"{t.P2.TotalMilliseconds:0} ms");
            Result("P2*", $"{t.P2Star.TotalMilliseconds:0} ms");
        }
    });

    [RelayCommand(CanExecute = nameof(CanRunUds))]
    private Task Reset() => RunUds("ECU reset", async (uds, ct) =>
    {
        await uds.ResetAsync(1, ct);
        Result("ECU reset", "done (hard reset)");
    });

    [RelayCommand(CanExecute = nameof(CanRunUds))]
    private Task Unlock() => RunUds("Security access", async (uds, ct) =>
    {
        if (SelectedAlgorithm is not { } algorithm) throw new InvalidOperationException("Pick a seed→key algorithm.");
        byte level = ParseByte(SecurityLevelText, "security level", hex: false);
        byte[] seed = await uds.RequestSeedAsync(level, ct);
        Result("Seed", UdsClient.Hex(seed));
        if (seed.All(b => b == 0))
        {
            Result("Level " + level, "already unlocked");
            return;
        }

        byte[] key = algorithm.ComputeKey(level, seed);
        Result("Key", $"{UdsClient.Hex(key)} ({algorithm.Name})");
        await uds.SendKeyAsync(level, key, ct);
        Result("Level " + level, "unlocked");
    });

    [RelayCommand(CanExecute = nameof(CanRunUds))]
    private Task ReadDid() => ReadDids("Read DID", () => ParseDids(DidText));

    [RelayCommand(CanExecute = nameof(CanReadAllDids))]
    private Task ReadAllDids() => ReadDids("Read all DIDs", () => [.. _database.Dids.Select(d => d.Id)]);

    private Task ReadDids(string title, Func<IReadOnlyList<ushort>> dids) => RunUds(title, async (uds, ct) =>
    {
        DiagnosticDatabase database = _database;
        foreach (ushort did in dids())
        {
            string name = database.DidTitle(did);
            try
            {
                foreach (DiagnosticValue v in database.Decode(did, await uds.ReadDataAsync(did, ct))) Result(v.Name.Length > 0 ? $"{name} · {v.Name}" : name, v.Text);
            }
            catch (UdsNegativeResponseException ex)
            {
                Result(name, ex.Message);
            }
        }
    });

    /// <summary>Loads the names for the ECU's identifiers, trouble codes and routines. Says what is wrong and keeps the old ones when the file is bad.</summary>
    public bool LoadDatabase(string path, bool remember = true)
    {
        DiagnosticDatabase database;
        try
        {
            database = DiagnosticDatabase.Load(path);
        }
        catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _report($"Cannot load {Path.GetFileName(path)}: {ex.Message}");
            Log("!", $"Cannot load {Path.GetFileName(path)}: {ex.Message}", true);
            return false;
        }

        SetDatabase(database, $"{Path.GetFileName(path)}: {database}");
        _report($"Loaded {DatabaseText}");
        if (remember) _databaseChosen?.Invoke(path);
        return true;
    }

    private void SetDatabase(DiagnosticDatabase database, string text)
    {
        _database = database;
        SelectedDid = null;
        KnownDids.Clear();
        foreach (DiagnosticDid d in database.Dids) KnownDids.Add(d);
        DatabaseText = text;
        HasDatabase = !ReferenceEquals(database, DiagnosticDatabase.Empty);
        ReadAllDidsCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void BrowseDatabase()
    {
        if (_dialogs.PickDiagnosticsToOpen() is { } path) LoadDatabase(path);
    }

    [RelayCommand(CanExecute = nameof(HasDatabase))]
    private void UnloadDatabase()
    {
        SetDatabase(DiagnosticDatabase.Empty, "No names loaded.");
        _report("Diagnostic names unloaded");
        _databaseChosen?.Invoke(null);
    }

    partial void OnSelectedDidChanged(DiagnosticDid? value)
    {
        if (value is not null) DidText = value.Id.ToString("X4", CultureInfo.InvariantCulture);
    }

    /// <summary>What to write: "text" in quotes, =VALUE by the loaded names, or hex bytes.</summary>
    private static byte[] ParseWriteData(DiagnosticDatabase database, ushort did, string text)
    {
        string t = text.Trim();
        if (t.StartsWith('=')) return database.Encode(did, t[1..]);
        byte[] data = t.StartsWith('"') ? Encoding.ASCII.GetBytes(t.Trim('"')) : UdsClient.ParseHex(t);
        return data.Length > 0 ? data : throw new FormatException("Type what to write: hex bytes, \"text\", or =VALUE for an identifier in the loaded file.");
    }

    [RelayCommand(CanExecute = nameof(CanRunUds))]
    private Task WriteDid() => RunUds("Write DID", async (uds, ct) =>
    {
        ushort did = ParseDids(DidText).Single();
        DiagnosticDatabase database = _database;
        byte[] data = ParseWriteData(database, did, WriteDataText);
        await uds.WriteDataAsync(did, data, ct);
        Result(database.DidTitle(did), $"written: {UdsClient.Hex(data)}");
    });

    [RelayCommand(CanExecute = nameof(CanRunUds))]
    private Task ReadUdsDtcs() => RunUds("Read DTCs", async (uds, ct) =>
    {
        (byte mask, IReadOnlyList<UdsDtc> dtcs) = await uds.ReadDtcsAsync(0xFF, ct);
        Result("Availability mask", $"0x{mask:X2}");
        if (dtcs.Count == 0) Result("DTCs", "none");
        foreach (DiagnosticValue v in dtcs.Select(_database.Describe)) Result(v.Name, v.Text);
    });

    [RelayCommand(CanExecute = nameof(CanRunUds))]
    private Task ClearUdsDtcs() => RunUds("Clear DTCs", async (uds, ct) =>
    {
        await uds.ClearDtcsAsync(0xFFFFFF, ct);
        Result("DTCs", "cleared");
    });

    [RelayCommand(CanExecute = nameof(CanRunUds))]
    private Task StartRoutine() => RunUds("Routine", async (uds, ct) =>
    {
        ushort id = ParseDids(RoutineText).Single();
        byte[] status = await uds.RoutineAsync(1, id, null, ct);
        Result(RoutineTitle(id), "started" + (status.Length > 0 ? $", status {UdsClient.Hex(status)}" : string.Empty));
    });

    [RelayCommand(CanExecute = nameof(CanRunUds))]
    private Task RoutineResults() => RunUds("Routine", async (uds, ct) =>
    {
        ushort id = ParseDids(RoutineText).Single();
        byte[] status = await uds.RoutineAsync(3, id, null, ct);
        Result(RoutineTitle(id), "results: " + (status.Length > 0 ? UdsClient.Hex(status) : "(none)"));
    });

    private string RoutineTitle(ushort id) => _database.RoutineName(id) is { } name ? $"Routine {id:X4} {name}" : $"Routine {id:X4}";

    [RelayCommand(CanExecute = nameof(CanRunUds))]
    private Task SendRaw() => RunUds("Request", async (uds, ct) =>
    {
        byte[] request = UdsClient.ParseHex(RawRequestText);
        if (request.Length == 0) throw new FormatException("Type the request as hex bytes, such as 22 F1 90.");
        byte[] response = await uds.RequestAsync(request, cancellationToken: ct);
        Result(Uds.ServiceName(request[0]), UdsClient.Hex(response));
        foreach (DiagnosticValue v in _database.DescribeAnswer(request, response)) Result("  " + v.Name, v.Text);
    });

    // ---- Flashing -----------------------------------------------------------------------------

    partial void OnFirmwarePathChanged(string value) => LoadFirmware();

    partial void OnBinaryAddressTextChanged(string value)
    {
        if (Path.GetExtension(FirmwarePath).Equals(".bin", StringComparison.OrdinalIgnoreCase)) LoadFirmware();
    }

    private void LoadFirmware()
    {
        Firmware = null;
        if (string.IsNullOrWhiteSpace(FirmwarePath))
        {
            FirmwareInfo = "Pick an Intel HEX, S-record or binary file.";
            return;
        }

        try
        {
            FirmwareImage image = FirmwareImage.Load(FirmwarePath.Trim().Trim('"'), ParseAddress(BinaryAddressText, "address"));
            Firmware = image;
            FirmwareInfo = image.ToString();
        }
        catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException or ArgumentException)
        {
            FirmwareInfo = ex.Message;
        }
    }

    [RelayCommand]
    private void BrowseFirmware()
    {
        if (_dialogs.PickFirmwareToOpen() is { } path) FirmwarePath = path;
    }

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop() => _operation?.Cancel();

    [RelayCommand(CanExecute = nameof(CanFlash))]
    private Task Flash() => RunUds("Flash", async (uds, ct) =>
    {
        FirmwareImage image = Firmware ?? throw new InvalidOperationException("Pick a firmware file first.");
        var options = new FlashOptions
        {
            ExtendedSessionFirst = FlashSession,
            Session = FlashSession ? (byte)2 : null,
            SecurityLevel = FlashUnlock ? ParseByte(SecurityLevelText, "security level", hex: false) : null,
            SeedKey = SelectedAlgorithm,
            EraseRoutine = OptionalRoutine(EraseRoutineText),
            CheckRoutine = OptionalRoutine(CheckRoutineText),
            VerifyByUpload = FlashVerify,
            ResetAfter = FlashReset,
        };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        string lastStep = string.Empty;
        var progress = new InlineProgress<FlashProgress>(p =>
        {
            if (p.Step != lastStep)
            {
                lastStep = p.Step;
                Log("·", p.Step, false);
            }

            _pendingUi.Enqueue(() =>
            {
                FlashPercent = p.Fraction * 100;
                FlashStep = $"{p.Step}  ({p.Done:N0} of {p.Total:N0} bytes)";
            });
        });
        _pendingUi.Enqueue(() =>
        {
            FlashPercent = 0;
            FlashStep = "Starting";
        });
        var flasher = new UdsFlasher(uds);
        try
        {
            await flasher.FlashAsync(image, options, progress, ct);
        }
        catch (Exception ex)
        {
            _pendingUi.Enqueue(() => FlashStep = $"Stopped at: {lastStep}");
            const string partial = "the ECU may hold a part of the image.";
            if (ex is OperationCanceledException) throw new OperationCanceledException(flasher.MemoryChanged ? "Flashing was stopped; " + partial : "Flashing was stopped before anything was erased.");
            if (flasher.MemoryChanged)
            {
                // Any failure once erasing began, not only a stop, can leave the ECU half programmed.
                Result("Warning", "Flashing failed after erasing began: " + partial);
                Log("!", "Flashing failed after erasing began: " + partial, true);
            }

            throw;
        }

        double seconds = clock.Elapsed.TotalSeconds;
        Result("Flashed", image.ToString());
        foreach (FirmwareSegment s in image.Segments) Result($"{s.Address:X8}", $"{s.Data.Length:N0} bytes, CRC-32 {FirmwareImage.Crc32(s.Data):X8}");
        Result("Time", $"{seconds:0.0} s, {image.TotalBytes / Math.Max(seconds, 0.001) / 1024:0.0} KB/s");
        _pendingUi.Enqueue(() => FlashStep = $"Done in {seconds:0.0} s");
    });

    [RelayCommand(CanExecute = nameof(CanRunUds))]
    private Task Upload()
    {
        uint address;
        uint size;
        try
        {
            address = ParseAddress(UploadAddressText, "address");
            size = ParseAddress(UploadSizeText, "size");
            if (size == 0) throw new FormatException("The size must be more than 0.");
        }
        catch (FormatException ex)
        {
            _report(ex.Message);
            return Task.CompletedTask;
        }

        if (_dialogs.PickBinaryToSave($"ecu-{address:X8}-{size:X}.bin") is not { } path) return Task.CompletedTask;
        return RunUds("Upload", async (uds, ct) =>
        {
            var progress = new InlineProgress<long>(done => _pendingUi.Enqueue(() =>
            {
                FlashPercent = 100.0 * done / size;
                FlashStep = $"Read {done:N0} of {size:N0} bytes";
            }));
            byte[] data = await uds.UploadAsync(address, size, progress, cancellationToken: ct);
            await File.WriteAllBytesAsync(path, data, ct);
            Result("Saved", $"{size:N0} bytes from {address:X8} to {path}");
            Result("CRC-32", $"{FirmwareImage.Crc32(data):X8}");
            Result("First bytes", UdsClient.Hex(data.AsSpan(0, Math.Min(32, data.Length))));
        });
    }

    private static ushort? OptionalRoutine(string text) => string.IsNullOrWhiteSpace(text) ? null : ParseDids(text).Single();

    /// <summary>A hex address or size, such as 20000 or 0x20000.</summary>
    private static uint ParseAddress(string text, string what)
    {
        string t = text.Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) t = t[2..];
        if (!uint.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint value)) throw new FormatException($"The {what} '{text}' is not a hex number.");
        return value;
    }

    /// <summary>Reports at once on the calling thread, unlike <see cref="Progress{T}"/>.</summary>
    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    // ---- OBD-II -------------------------------------------------------------------------------

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task ReadVin() => RunObd("VIN", async (obd, ct) => Result("VIN", await obd.ReadVinAsync(ct) ?? "(no answer)"));

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task SupportedPids() => RunObd("Supported PIDs", async (obd, ct) =>
    {
        IReadOnlyDictionary<uint, IReadOnlyList<byte>> all = await obd.SupportedPidsAsync(ct);
        if (all.Count == 0) Result("ECUs", "no answer");
        foreach ((uint ecu, IReadOnlyList<byte> pids) in all)
        {
            Result($"ECU {ecu:X3}", string.Join(" ", pids.Select(p => p.ToString("X2", CultureInfo.InvariantCulture))));
        }
    });

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task ReadPid() => RunObd("PID", async (obd, ct) =>
    {
        byte pid = ParseByte(PidText, "PID", hex: true);
        IReadOnlyList<ObdValue> values = await obd.ReadPidAsync(pid, ct);
        if (values.Count == 0) Result($"PID {pid:X2}", "no answer");
        foreach (ObdValue v in values) Result($"{v.EcuId:X3} {v.Pid:X2} {v.Name}", v.Text);
    });

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task ReadAllPids() => RunObd("All PIDs", async (obd, ct) =>
    {
        IReadOnlyDictionary<uint, IReadOnlyList<byte>> all = await obd.SupportedPidsAsync(ct);
        foreach (byte pid in all.Values.SelectMany(p => p).Distinct().Order())
        {
            foreach (ObdValue v in await obd.ReadPidAsync(pid, ct)) Result($"{v.EcuId:X3} {v.Pid:X2} {v.Name}", v.Text);
        }
    });

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task ReadObdDtcs() => RunObd("OBD DTCs", async (obd, ct) =>
    {
        byte mode = byte.Parse(SelectedObdDtcKind.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        IReadOnlyList<(uint EcuId, string Dtc)> dtcs = await obd.ReadDtcsAsync(mode, ct);
        if (dtcs.Count == 0) Result(SelectedObdDtcKind, "none");
        foreach ((uint ecu, string dtc) in dtcs) Result($"ECU {ecu:X3}", _database.DtcText(dtc) is { } text ? $"{dtc}  {text}" : dtc);
    });

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task ClearObdDtcs() => RunObd("Clear OBD DTCs", async (obd, ct) =>
    {
        IReadOnlyList<uint> ecus = await obd.ClearDtcsAsync(ct);
        Result("Cleared by", ecus.Count == 0 ? "no ECU answered" : string.Join(", ", ecus.Select(e => e.ToString("X3", CultureInfo.InvariantCulture))));
    });

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task FreezeFrame() => RunObd("Freeze frame", async (obd, ct) =>
    {
        int found = 0;
        foreach (byte pid in new byte[] { 0x02, 0x04, 0x05, 0x0C, 0x0D, 0x11 })
        {
            foreach (ObdValue v in await obd.ReadFreezeFrameAsync(pid, 0, ct))
            {
                string text = pid == 0x02 && v.Text.Length >= 5 ? "DTC " + Obd.FormatDtc(Convert.ToUInt16(v.Text.Replace(" ", string.Empty, StringComparison.Ordinal), 16)) : v.Text;
                Result($"{v.EcuId:X3} {pid:X2} {(pid == 0x02 ? "Freeze frame DTC" : v.Name)}", text);
                found++;
            }
        }

        if (found == 0) Result("Freeze frame", "none stored");
    });

    // ---- J1939 --------------------------------------------------------------------------------

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task ClaimAddress() => RunJ1939("Address claim", async (node, ct) =>
    {
        bool ok = await node.ClaimAddressAsync(ct);
        Result("Address " + node.Address, ok ? "claimed" : "lost to a node with a lower NAME");
    });

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task RequestAddressClaims() => RunJ1939("Address claims", async (node, ct) =>
    {
        await node.RequestAddressClaimsAsync(J1939Node.Global, ct);
        await Task.Delay(500, ct);
        foreach ((byte address, J1939Name name) in node.Claims.OrderBy(kv => kv.Key)) Result($"Address {address}", name.ToString());
        if (node.Claims.Count == 0) Result("Address claims", "none");
    });

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task RequestDm1() => RequestDm(J1939Dm.Dm1, "DM1 active");

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task RequestDm2() => RequestDm(J1939Dm.Dm2, "DM2 previously active");

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task ClearDm2() => RunJ1939("DM3", async (node, ct) =>
    {
        await node.RequestAsync(J1939Dm.Dm3, ParseByte(J1939DestinationText, "destination", hex: true), ct);
        Result("DM3", "sent: clear previously active codes");
    });

    private Task RequestDm(uint pgn, string title) => RunJ1939(title, async (node, ct) =>
    {
        byte destination = ParseByte(J1939DestinationText, "destination", hex: true);
        var answers = await node.RequestDiagnosticsAsync(pgn, destination, TimeSpan.FromSeconds(1.5), ct);
        if (answers.Count == 0) Result(title, "no answer");
        foreach ((byte source, J1939DiagnosticMessage m) in answers)
        {
            Result($"Node {source}", m.LampText);
            foreach (J1939Dtc d in m.Dtcs) Result($"Node {source}", d.ToString());
        }
    });

    // ---- plumbing -----------------------------------------------------------------------------

    private IsoTpOptions TransportOptions() => new()
    {
        TxId = ParseId(RequestIdText, "request ID"),
        RxId = ParseId(ResponseIdText, "response ID"),
        Extended = Extended,
        Addressing = Addressing,
        TargetAddress = Addressing == IsoTpAddressing.Normal ? (byte)0 : ParseByte(TargetAddressText, Addressing == IsoTpAddressing.Mixed ? "address extension" : "ECU address", hex: true),
        SourceAddress = Addressing == IsoTpAddressing.Extended ? ParseByte(TesterAddressText, "tester address", hex: true) : (byte)0,
        Fd = UseFd,
        FrameLength = UseFd ? 64 : 8,
        Padding = Padding ? (byte)0xCC : null,
        BlockSize = ParseByte(BlockSizeText, "block size", hex: false),
        SeparationTime = ParseByte(SeparationTimeText, "STmin", hex: false),
    };

    private Task RunUds(string title, Func<UdsClient, CancellationToken, Task> body)
    {
        if (!UseDoIp) return RunUdsOnBus(title, body);
        return RunCore(title, async ct =>
        {
            DoIpConnection connection = _doIp ?? throw new InvalidOperationException("Connect to the DoIP entity first.");
            using DoIpChannel transport = connection.OpenChannel(DoIp.ParseAddress(DoIpTargetText, "target address"));
            var uds = new UdsClient(transport);
            uds.Exchanged += (_, e) => LogExchange(e.Request, e.Response, e.Error, e.Duration);
            await body(uds, ct);
        });
    }

    private Task RunUdsOnBus(string title, Func<UdsClient, CancellationToken, Task> body) => Run(title, async (channel, ct) =>
    {
        using var transport = new IsoTpChannel(TransportOptions(), (f, c) => channel.SendAsync(f, c));
        transport.Problem += (_, p) => Log("!", p, true);
        var uds = new UdsClient(transport);
        uds.Exchanged += (_, e) => LogExchange(e.Request, e.Response, e.Error, e.Duration);
        _dispatcher.AddSink(transport, channel.FrameChannel());
        try
        {
            await body(uds, ct);
        }
        finally
        {
            _dispatcher.RemoveSink(transport);
        }
    });

    private Task RunObd(string title, Func<ObdClient, CancellationToken, Task> body) => Run(title, async (channel, ct) =>
    {
        using var obd = new ObdClient((f, c) => channel.SendAsync(f, c), new IsoTpOptions { TxId = 0x7E0, RxId = 0x7E8, Padding = Padding ? (byte)0xCC : null });
        obd.Exchanged += (_, e) =>
        {
            Log("→", $"7DF  {UdsClient.Hex(e.Request)}", false);
            if (e.Responses.Count == 0) Log("←", "no answer", false);
            foreach (ObdResponse r in e.Responses) Log("←", $"{r.EcuId:X3}  {UdsClient.Hex(r.Data)}", false);
        };
        _dispatcher.AddSink(obd, channel.FrameChannel());
        try
        {
            await body(obd, ct);
        }
        finally
        {
            _dispatcher.RemoveSink(obd);
        }
    });

    private Task RunJ1939(string title, Func<J1939Node, CancellationToken, Task> body) => Run(title, async (_, ct) =>
    {
        J1939Node node = _j1939 ?? throw new InvalidOperationException("Not connected.");
        await body(node, ct);
    });

    private Task Run(string title, Func<IBusChannel, CancellationToken, Task> body)
    {
        if (_channel() is not { } channel) return Task.CompletedTask;
        return RunCore(title, ct => body(channel, ct));
    }

    private async Task RunCore(string title, Func<CancellationToken, Task> body)
    {
        Results.Clear();
        IsBusy = true;
        _operation = new CancellationTokenSource();
        Log("·", title, false);
        try
        {
            CancellationToken token = _operation.Token;
            await Task.Run(() => body(token));
            _report($"{title}: done");
        }
        catch (Exception ex) when (ex is UdsNegativeResponseException or TimeoutException or UdsTransportException or FormatException or ArgumentException or InvalidOperationException or InvalidDataException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            Result(title, ex.Message);
            Log("!", ex.Message, true);
            _report($"{title}: {ex.Message}");
        }
        finally
        {
            _operation.Dispose();
            _operation = null;
            IsBusy = false;
            Refresh();
        }
    }

    private async Task SendTesterPresentAsync(IBusChannel channel)
    {
        try
        {
            using var transport = new IsoTpChannel(TransportOptions(), (_, _) => ValueTask.CompletedTask);
            await channel.SendAsync(transport.SingleFrame([0x3E, 0x80]));
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException or IOException)
        {
            KeepAlive = false;
            Log("!", "Tester present stopped: " + ex.Message, true);
        }
    }

    private async Task SendTesterPresentAsync(DoIpConnection connection)
    {
        try
        {
            using DoIpChannel transport = connection.OpenChannel(DoIp.ParseAddress(DoIpTargetText, "target address"));
            await transport.SendAsync(new byte[] { 0x3E, 0x80 });
        }
        catch (Exception ex) when (ex is FormatException or UdsTransportException or OperationCanceledException)
        {
            KeepAlive = false;
            Log("!", "Tester present stopped: " + ex.Message, true);
        }
    }

    // ---- DoIP ---------------------------------------------------------------------------------

    [RelayCommand(CanExecute = nameof(CanDiscover))]
    private Task DiscoverDoIp() => RunCore("DoIP discovery", async ct =>
    {
        var found = new List<DoIpEntity>(await DoIpDiscovery.DiscoverAsync(new DoIpDiscoveryOptions(), ct));
        if (_demoGateway?.Gateway.UdpEndPoint is { Port: not DoIp.Port } demo)
        {
            // The demo gateway had to take another port: ask it there too.
            found.AddRange(await DoIpDiscovery.DiscoverAsync(new DoIpDiscoveryOptions { Address = demo.Address, Port = demo.Port, Listen = TimeSpan.FromMilliseconds(500) }, ct));
        }

        if (found.Count == 0) Result("DoIP entities", "none answered (UDP 13400, every network and this PC)");
        foreach (DoIpEntity e in found)
        {
            Result(e.EndPoint.ToString(), $"{DoIp.Address(e.LogicalAddress)}, VIN {e.Vin}, EID {e.EidText}");
            try
            {
                DoIpEntityStatus status = await DoIpDiscovery.GetEntityStatusAsync(e.EndPoint, TimeSpan.FromMilliseconds(500), ct);
                Result("  status", status.ToString());
            }
            catch (Exception ex) when (ex is TimeoutException or DoIpException or SocketException)
            {
                Result("  status", ex.Message);
            }
        }

        _pendingUi.Enqueue(() =>
        {
            DoIpEntities.Clear();
            foreach (DoIpEntity e in found) DoIpEntities.Add(new DoIpEntityRow(e));
            HasDoIpEntities = DoIpEntities.Count > 0;
            if (DoIpEntities.Count == 1) SelectedDoIpEntity = DoIpEntities[0];
        });
    });

    [RelayCommand(CanExecute = nameof(CanConnectDoIp))]
    private Task ConnectDoIp() => RunCore("DoIP connect", async ct =>
    {
        (string host, int port) = DoIp.ParseHost(DoIpHostText);
        var options = new DoIpConnectionOptions
        {
            Host = host,
            Port = port,
            TesterAddress = DoIp.ParseAddress(DoIpTesterText, "tester address"),
            ActivationType = ParseByte(SelectedActivationType[..2], "activation type", hex: true),
        };
        Log("→", $"DoIP connect to {host}:{port}, routing activation for tester {DoIp.Address(options.TesterAddress)}", false);
        DoIpConnection connection = await DoIpConnection.ConnectAsync(options, ct);
        connection.Traffic += OnDoIpTraffic;
        connection.Closed += (_, why) => _pendingUi.Enqueue(() => OnDoIpClosed(connection, why));
        string status = $"Connected to {host}:{port}: entity {DoIp.Address(connection.Activation.EntityAddress)}, tester {DoIp.Address(options.TesterAddress)}.";
        Log("←", "DoIP routing " + connection.Activation, false);
        Result("Routing", connection.Activation.ToString());
        _pendingUi.Enqueue(() =>
        {
            _doIp = connection;
            IsDoIpConnected = connection.IsOpen;
            DoIpStatus = status;
        });
    });

    [RelayCommand(CanExecute = nameof(CanDisconnectDoIp))]
    private async Task DisconnectDoIp()
    {
        DoIpConnection? connection = _doIp;
        _doIp = null;
        IsDoIpConnected = false;
        DoIpStatus = "Not connected.";
        if (connection is null) return;
        await connection.DisposeAsync();
        Log("·", "DoIP connection closed", false);
    }

    [RelayCommand]
    private async Task ToggleDemoGateway()
    {
        if (_demoGateway is { } running)
        {
            _demoGateway = null;
            IsDemoGatewayRunning = false;
            await running.DisposeAsync();
            Log("·", "Demo DoIP gateway stopped", false);
            _report("Demo DoIP gateway stopped");
            return;
        }

        try
        {
            DemoDoIpGateway gateway = DemoDoIpGateway.StartOnFreePort(IPAddress.Loopback);
            gateway.Gateway.Log += (_, text) => Log("·", "Demo gateway: " + text, false);
            _demoGateway = gateway;
            IsDemoGatewayRunning = true;
            int port = gateway.Gateway.TcpEndPoint.Port;
            UseDoIp = true;
            if (!IsDoIpConnected)
            {
                DoIpHostText = port == DoIp.Port ? "127.0.0.1" : $"127.0.0.1:{port}";
                DoIpTargetText = DemoDoIpGateway.EngineAddress.ToString("X4", CultureInfo.InvariantCulture);
            }

            string text = $"Demo DoIP gateway on 127.0.0.1:{port}: gateway 0x1000, engine ECU 0x1001, body controller 0x1002";
            Log("·", text, false);
            _report(text);
        }
        catch (SocketException ex)
        {
            Log("!", "Demo DoIP gateway: " + ex.Message, true);
            _report("Demo DoIP gateway: " + ex.Message);
        }
    }

    private void OnDoIpTraffic(object? sender, DoIpTraffic traffic)
    {
        // Requests and answers show as UDS lines; the rest of DoIP shows here.
        if (traffic.Message.PayloadType is DoIp.DiagnosticMessage or DoIp.DiagnosticAck) return;
        Log(traffic.Sent ? "→" : "←", "DoIP " + traffic.Message, traffic.Message.PayloadType is DoIp.GenericNack or DoIp.DiagnosticNack);
    }

    private void OnDoIpClosed(DoIpConnection connection, string why)
    {
        if (!ReferenceEquals(connection, _doIp)) return;
        _doIp = null;
        IsDoIpConnected = false;
        DoIpStatus = why;
        Log("!", why, true);
        _ = connection.DisposeAsync().AsTask();
    }

    private void Reattach(IBusChannel? channel)
    {
        if (_j1939 is not null)
        {
            _dispatcher.RemoveSink(_j1939);
            _j1939.Dispose();
            _j1939 = null;
        }

        _attached = channel;
        if (channel is null) return;
        byte address;
        try
        {
            address = ParseByte(SourceAddressText, "source address", hex: true);
        }
        catch (FormatException)
        {
            return;
        }

        var node = new J1939Node((f, c) => channel.SendAsync(f, c), J1939Name.Build(0x1CA5, 0x7FF, function: 130, industryGroup: 0, arbitraryAddressCapable: false), address);
        node.AddressClaimed += (_, e) => _pendingUi.Enqueue(() => NodeRow(e.Address).NameText = e.Name.ToString());
        node.MessageReceived += (_, m) =>
        {
            if (m.Pgn != J1939Dm.Dm1 || m.Data.Length < 2) return;
            J1939DiagnosticMessage dm1 = J1939Dm.Parse(m.Data);
            string text = dm1.LampText + (dm1.Dtcs.Count == 0 ? ", no codes" : ": " + string.Join("; ", dm1.Dtcs));
            _pendingUi.Enqueue(() => NodeRow(m.Source).Dm1Text = text);
        };
        node.Problem += (_, p) => Log("!", "J1939: " + p, true);
        _j1939 = node;
        _dispatcher.AddSink(node, channel.FrameChannel());
    }

    private J1939NodeRow NodeRow(byte address)
    {
        J1939NodeRow? row = J1939Nodes.FirstOrDefault(r => r.Address == address);
        if (row is not null) return row;
        row = new J1939NodeRow(address);
        int at = 0;
        while (at < J1939Nodes.Count && J1939Nodes[at].Address < address) at++;
        J1939Nodes.Insert(at, row);
        return row;
    }

    private void LogExchange(byte[] request, byte[]? response, string? error, TimeSpan duration)
    {
        Log("→", $"{Short(request)}   {Uds.ServiceName(request[0])}", false);
        if (response is [Uds.NegativeResponse, _, byte code, ..]) Log("←", $"{Short(response)}   negative: {Uds.NegativeResponseName(code)}  ({duration.TotalMilliseconds:0} ms)", true);
        else if (response is not null) Log("←", $"{Short(response)}   ({duration.TotalMilliseconds:0} ms)", false);
        else if (error is not null) Log("!", error, true);
    }

    /// <summary>Hex of the first 32 bytes, and the length when there are more.</summary>
    private static string Short(byte[] bytes) =>
        bytes.Length <= 32 ? UdsClient.Hex(bytes) : $"{UdsClient.Hex(bytes.AsSpan(0, 32))} … ({bytes.Length:N0} bytes)";

    private void Result(string item, string value) => _pendingUi.Enqueue(() => Results.Add(new DiagResult(item, value)));

    private void Log(string direction, string text, bool isError) =>
        _pendingLog.Enqueue(new DiagLogLine(DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture), direction, text, isError));

    [RelayCommand]
    private void ClearLog()
    {
        LogLines.Clear();
        while (_pendingLog.TryDequeue(out _))
        {
        }
    }

    private static uint ParseId(string text, string what)
    {
        string t = text.Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) t = t[2..];
        if (!uint.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint id) || id > 0x1FFFFFFF) throw new FormatException($"The {what} '{text}' is not a hex CAN ID.");
        return id;
    }

    private static byte ParseByte(string text, string what, bool hex)
    {
        string t = text.Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            t = t[2..];
            hex = true;
        }

        if (!byte.TryParse(t, hex ? NumberStyles.HexNumber : NumberStyles.Integer, CultureInfo.InvariantCulture, out byte b)) throw new FormatException($"The {what} '{text}' is not a number from 0 to {(hex ? "FF" : "255")}.");
        return b;
    }

    /// <summary>"F190", "F190 F18C" or "F190,0x0100".</summary>
    private static List<ushort> ParseDids(string text)
    {
        var dids = new List<ushort>();
        foreach (string part in text.Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            string t = part.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? part[2..] : part;
            if (!ushort.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort did)) throw new FormatException($"'{part}' is not a hex identifier such as F190.");
            dids.Add(did);
        }

        if (dids.Count == 0) throw new FormatException("Type an identifier such as F190.");
        return dids;
    }
}
