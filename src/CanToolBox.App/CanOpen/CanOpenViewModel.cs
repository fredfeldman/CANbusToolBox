using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CanToolBox.App.Diagnostics;
using CanToolBox.App.Trace;
using CanToolBox.Core;
using CanToolBox.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CanOpenProtocol = CanToolBox.Diagnostics.CanOpen;

namespace CanToolBox.App.CanOpen;

/// <summary>One node in the CANopen node table.</summary>
public sealed partial class CanOpenNodeRow(int node) : ObservableObject
{
    public int Node { get; } = node;

    [ObservableProperty]
    public partial string State { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LastSeen { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int BootUps { get; set; }

    [ObservableProperty]
    public partial int Emergencies { get; set; }

    [ObservableProperty]
    public partial string LastEmergency { get; set; } = string.Empty;
}

/// <summary>The latest value of one object received in a PDO.</summary>
public sealed partial class PdoValueRow(int node, int pdo, ushort index, byte subIndex, string name) : ObservableObject
{
    public int Node { get; } = node;
    public string Pdo { get; } = $"TPDO{pdo}";
    public string Address { get; } = $"{index:X4}sub{subIndex}";
    public string Name { get; } = name;

    [ObservableProperty]
    public partial string Value { get; set; } = string.Empty;

    [ObservableProperty]
    public partial long Count { get; set; }
}

/// <summary>The CANopen tab: NMT, SYNC, the node table, SDO read/write with an EDS, and PDO values.</summary>
public sealed partial class CanOpenViewModel : ObservableObject
{
    private const int MaxLogLines = 3_000;

    private readonly Func<IBusChannel?> _channel;
    private readonly FrameDispatcher _dispatcher;
    private readonly Action<string> _report;
    private readonly IFileDialogs _dialogs;
    private readonly ConcurrentQueue<DiagLogLine> _pendingLog = new();
    private readonly ConcurrentQueue<Action> _pendingUi = new();
    private readonly Dictionary<(int, ushort, byte), PdoValueRow> _pdoRows = [];
    private IBusChannel? _attached;
    private CanOpenMaster? _master;
    private string? _edsPath;
    private bool _edsIsDemo;
    private CancellationTokenSource? _operation;

    public CanOpenViewModel(Func<IBusChannel?> channel, FrameDispatcher dispatcher, Action<string> report, IFileDialogs dialogs)
    {
        _channel = channel;
        _dispatcher = dispatcher;
        _report = report;
        _dialogs = dialogs;
    }

    public ObservableCollection<CanOpenNodeRow> Nodes { get; } = [];

    public ObservableCollection<ObjectEntry> Objects { get; } = [];

    public ObservableCollection<PdoValueRow> PdoValues { get; } = [];

    public RangeObservableCollection<DiagLogLine> LogLines { get; } = [];

    public IReadOnlyList<string> NmtCommands { get; } = ["Start", "Stop", "Enter pre-operational", "Reset node", "Reset communication"];

    [ObservableProperty]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    /// <summary>The node SDO and PDO commands talk to (1–127).</summary>
    [ObservableProperty]
    public partial string NodeText { get; set; } = "5";

    /// <summary>The node NMT commands go to; 0 means every node.</summary>
    [ObservableProperty]
    public partial string NmtNodeText { get; set; } = "0";

    [ObservableProperty]
    public partial string IndexText { get; set; } = "1008";

    [ObservableProperty]
    public partial string SubIndexText { get; set; } = "0";

    [ObservableProperty]
    public partial string ValueText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PdoNumberText { get; set; } = "1";

    [ObservableProperty]
    public partial string EdsText { get; set; } = "No EDS loaded";

    [ObservableProperty]
    public partial string SelectedTypeText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial ObjectEntry? SelectedObject { get; set; }

    partial void OnSelectedObjectChanged(ObjectEntry? value)
    {
        if (value is null) return;
        IndexText = value.Index.ToString("X4", CultureInfo.InvariantCulture);
        SubIndexText = value.SubIndex.ToString(CultureInfo.InvariantCulture);
    }

    partial void OnIndexTextChanged(string value) => UpdateType();

    partial void OnSubIndexTextChanged(string value) => UpdateType();

    partial void OnNodeTextChanged(string value)
    {
        if (_edsPath is not null || _edsIsDemo) ApplyEds();
    }

    partial void OnIsConnectedChanged(bool value) => NotifyAll();

    partial void OnIsBusyChanged(bool value) => NotifyAll();

    /// <summary>Log lines were added, so the view can scroll to the newest.</summary>
    public event EventHandler? LinesAdded;

    /// <summary>Follows the connection and moves updates onto the screen; call from the UI timer.</summary>
    public void Refresh()
    {
        IBusChannel? channel = _channel();
        if (!ReferenceEquals(channel, _attached)) Reattach(channel);
        IsConnected = channel is not null && !channel.Device.Capabilities.IsLin;

        while (_pendingUi.TryDequeue(out Action? action)) action();
        if (_master is not null)
        {
            long now = HostClock.NowNs;
            foreach (CanOpenNodeInfo info in _master.Nodes)
            {
                CanOpenNodeRow row = NodeRow(info.Node);
                row.State = info.State is NmtState s ? CanOpenProtocol.StateName(s) : "(emergency only)";
                row.LastSeen = info.LastHeartbeatNs == 0 ? string.Empty : $"{(now - info.LastHeartbeatNs) / 1e9:0.0} s ago";
                row.BootUps = info.BootUps;
                row.Emergencies = info.Emergencies;
                row.LastEmergency = info.LastEmergency?.Text ?? string.Empty;
            }
        }

        var lines = new List<DiagLogLine>();
        while (lines.Count < 1_000 && _pendingLog.TryDequeue(out DiagLogLine? line)) lines.Add(line);
        LogLines.AppendTrimmed(lines, MaxLogLines, MaxLogLines - (MaxLogLines / 10));
        if (lines.Count > 0) LinesAdded?.Invoke(this, EventArgs.Empty);
    }

    public void Shutdown()
    {
        _operation?.Cancel();
        Reattach(null);
    }

    private bool CanRun() => IsConnected && !IsBusy;

    private bool CanStop() => IsBusy;

    /// <summary>Cancels the SDO, NMT or PDO operation that is running.</summary>
    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        if (_operation is not { IsCancellationRequested: false } operation) return;
        operation.Cancel();
        Log("!", "Stopping…", true);
    }

    private void NotifyAll()
    {
        foreach (IRelayCommand c in new IRelayCommand[] { SendNmtCommand, SendSyncCommand, ReadObjectCommand, WriteObjectCommand, ReadPdoMappingCommand, ReadAllObjectsCommand, StopCommand })
        {
            c.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task SendNmt(string? command) => Run($"NMT {command}", async (m, ct) =>
    {
        NmtCommand nmt = command switch
        {
            "Start" => NmtCommand.Start,
            "Stop" => NmtCommand.Stop,
            "Enter pre-operational" => NmtCommand.EnterPreOperational,
            "Reset node" => NmtCommand.ResetNode,
            _ => NmtCommand.ResetCommunication,
        };
        int node = ParseNode(NmtNodeText, allowAll: true);
        await m.SendNmtAsync(nmt, node, ct);
        Log("→", $"000  {(byte)nmt:X2} {node:X2}   NMT {CanOpenProtocol.CommandName(nmt)}, {(node == 0 ? "all nodes" : $"node {node}")}", false);
    });

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task SendSync() => Run("SYNC", async (m, ct) =>
    {
        await m.SendSyncAsync(ct);
        Log("→", "080   SYNC", false);
    });

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task ReadObject() => Run("SDO read", async (m, ct) =>
    {
        int node = ParseNode(NodeText, allowAll: false);
        (ushort index, byte sub) = ParseAddress();
        byte[] value = await m.UploadAsync(node, index, sub, ct);
        string text = FormatValue(node, index, sub, value);
        Log("←", $"Node {node} {index:X4}sub{sub} = {text}   [{UdsClient.Hex(value)}]", false);
        _pendingUi.Enqueue(() => ValueText = text);
    });

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task WriteObject() => Run("SDO write", async (m, ct) =>
    {
        int node = ParseNode(NodeText, allowAll: false);
        (ushort index, byte sub) = ParseAddress();
        ObjectEntry? entry = m.DictionaryFor(node)?.Find(index, sub);
        byte[] value = CanOpenValue.Parse(entry?.DataType, ValueText);
        await m.DownloadAsync(node, index, sub, value, ct);
        Log("→", $"Node {node} {index:X4}sub{sub} := {ValueText}   [{UdsClient.Hex(value)}] accepted", false);
    });

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task ReadAllObjects() => Run("Read every object in the EDS", async (m, ct) =>
    {
        int node = ParseNode(NodeText, allowAll: false);
        ObjectDictionary od = m.DictionaryFor(node) ?? throw new InvalidOperationException("Load an EDS first; it lists the objects to read.");
        int ok = 0, failed = 0;
        foreach (ObjectEntry e in od.Entries.Where(e => e.CanRead))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                byte[] value = await m.UploadAsync(node, e.Index, e.SubIndex, ct);
                Log("←", $"{e.Address}  {e.Name} = {CanOpenValue.Format(e.DataType, value)}", false);
                ok++;
            }
            catch (Exception ex) when (ex is SdoAbortException or TimeoutException or InvalidDataException)
            {
                Log("!", $"{e.Address}  {e.Name}: {ex.Message}", true);
                failed++;
            }
        }

        Log("·", $"{ok} objects read, {failed} failed", failed > 0);
    });

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task ReadPdoMapping() => Run("Read TPDO mapping", async (m, ct) =>
    {
        int node = ParseNode(NodeText, allowAll: false);
        if (!int.TryParse(PdoNumberText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pdo) || pdo is < 1 or > 512)
        {
            throw new FormatException("The PDO number is 1 to 512.");
        }

        PdoMapping mapping = await m.ReadTpdoMappingAsync(node, pdo, ct);
        ObjectDictionary? od = m.DictionaryFor(node);
        string entries = string.Join(", ", mapping.Entries.Select(e => $"{od?.Find(e.Index, e.SubIndex)?.Name ?? $"{e.Index:X4}sub{e.SubIndex}"} ({e.Bits} bits)"));
        Log("←", $"Node {node} TPDO{pdo} on {mapping.CobId & 0x7FF:X3}{(mapping.Valid ? string.Empty : " (switched off)")}: {entries}", !mapping.Valid);
    });

    [RelayCommand]
    private void LoadEds()
    {
        string? path = _dialogs.PickEdsToOpen();
        if (path is null) return;
        _edsPath = path;
        _edsIsDemo = false;
        ApplyEds();
    }

    [RelayCommand]
    private void ClearLog()
    {
        LogLines.Clear();
        while (_pendingLog.TryDequeue(out _))
        {
        }
    }

    [RelayCommand]
    private void ClearPdoValues()
    {
        PdoValues.Clear();
        _pdoRows.Clear();
    }

    private void ApplyEds()
    {
        int node = int.TryParse(NodeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n is >= 1 and <= 127 ? n : 0;
        ObjectDictionary od;
        try
        {
            od = _edsIsDemo ? DemoCanOpenNode.LoadDictionary(node) : ObjectDictionary.Load(_edsPath!, node);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            EdsText = $"Could not read the EDS: {ex.Message}";
            return;
        }

        Objects.Clear();
        foreach (ObjectEntry e in od.Entries) Objects.Add(e);
        string product = od.ProductName.Length > 0 ? od.ProductName : od.FileName;
        EdsText = $"{product}: {od.Entries.Count} objects, for node {node}{(od.Problems.Count > 0 ? $"; {od.Problems.Count} lines not understood" : string.Empty)}";
        foreach (string p in od.Problems.Take(20)) Log("!", $"EDS {p}", true);
        if (node > 0 && _master is not null)
        {
            _master.SetDictionary(node, od);
            foreach (PdoMapping mapping in od.DefaultTpdoMappings(node)) _master.SetPdoMapping(mapping);
        }

        UpdateType();
    }

    private void UpdateType()
    {
        try
        {
            (ushort index, byte sub) = ParseAddress();
            int node = ParseNode(NodeText, allowAll: false);
            ObjectEntry? e = _master?.DictionaryFor(node)?.Find(index, sub) ?? Objects.FirstOrDefault(o => o.Index == index && o.SubIndex == sub);
            SelectedTypeText = e is null ? "not in the EDS: values are hex bytes" : $"{e.Name} · {e.TypeName} · {e.Access}";
        }
        catch (FormatException)
        {
            SelectedTypeText = string.Empty;
        }
    }

    private string FormatValue(int node, ushort index, byte sub, byte[] value)
    {
        ObjectEntry? e = _master?.DictionaryFor(node)?.Find(index, sub);
        return e is null ? UdsClient.Hex(value) : CanOpenValue.Format(e.DataType, value);
    }

    private async Task Run(string title, Func<CanOpenMaster, CancellationToken, Task> body)
    {
        if (_master is not { } master) return;
        IsBusy = true;
        _operation = new CancellationTokenSource();
        try
        {
            await Task.Run(() => body(master, _operation.Token));
            _report($"{title}: done");
        }
        catch (OperationCanceledException) when (_operation.IsCancellationRequested)
        {
            Log("!", $"{title}: stopped", true);
            _report($"{title}: stopped");
        }
        catch (Exception ex) when (ex is SdoAbortException or TimeoutException or FormatException or OverflowException or ArgumentException or InvalidOperationException or InvalidDataException or IOException or OperationCanceledException)
        {
            Log("!", $"{title}: {ex.Message}", true);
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

    private void Reattach(IBusChannel? channel)
    {
        if (_master is not null)
        {
            _dispatcher.RemoveSink(_master);
            _master.Dispose();
            _master = null;
        }

        _attached = channel;
        if (channel is null || channel.Device.Capabilities.IsLin) return;
        var master = new CanOpenMaster((f, ct) => channel.SendAsync(f, ct));
        master.NodeChanged += (_, info) =>
        {
            if (info.State == NmtState.BootUp) Log("←", $"Node {info.Node} booted", false);
        };
        master.Emergency += (_, e) => Log("←", $"Node {e.Node} EMCY {e.Text}", e.Code != 0);
        master.PdoReceived += (_, values) => _pendingUi.Enqueue(() =>
        {
            foreach (PdoValue v in values)
            {
                if (!_pdoRows.TryGetValue((v.Node, v.Index, v.SubIndex), out PdoValueRow? row))
                {
                    row = new PdoValueRow(v.Node, v.Pdo, v.Index, v.SubIndex, v.Name);
                    _pdoRows.Add((v.Node, v.Index, v.SubIndex), row);
                    PdoValues.Add(row);
                }

                row.Value = v.Text;
                row.Count++;
            }
        });
        _master = master;
        _dispatcher.AddSink(master, channel.FrameChannel());

        // Start with the demo node's EDS on the demo device, so its objects and PDO are named at once.
        if (_edsPath is null && channel.Device.AdapterId == "virtual" && channel.Device.DeviceId == "demo") _edsIsDemo = true;
        if (_edsPath is not null || _edsIsDemo) ApplyEds();
    }

    private CanOpenNodeRow NodeRow(int node)
    {
        CanOpenNodeRow? row = Nodes.FirstOrDefault(r => r.Node == node);
        if (row is not null) return row;
        row = new CanOpenNodeRow(node);
        int at = 0;
        while (at < Nodes.Count && Nodes[at].Node < node) at++;
        Nodes.Insert(at, row);
        return row;
    }

    private (ushort Index, byte Sub) ParseAddress()
    {
        string i = IndexText.Trim();
        if (i.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) i = i[2..];
        if (!ushort.TryParse(i, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort index)) throw new FormatException($"The index '{IndexText}' is not 4 hex digits such as 1018.");
        string s = SubIndexText.Trim();
        bool hex = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (!byte.TryParse(hex ? s[2..] : s, hex ? NumberStyles.HexNumber : NumberStyles.Integer, CultureInfo.InvariantCulture, out byte sub)) throw new FormatException($"The sub-index '{SubIndexText}' is not 0–255.");
        return (index, sub);
    }

    private static int ParseNode(string text, bool allowAll)
    {
        if (!int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int node) || node < (allowAll ? 0 : 1) || node > 127)
        {
            throw new FormatException(allowAll ? "The NMT node is 1–127, or 0 for every node." : "The node ID is 1–127.");
        }

        return node;
    }

    private void Log(string direction, string text, bool isError) =>
        _pendingLog.Enqueue(new DiagLogLine(DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture), direction, text, isError));
}
