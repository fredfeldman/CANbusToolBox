using System.Collections.Specialized;
using CanToolBox.App;
using CanToolBox.App.Scripts;
using CanToolBox.App.Trace;
using CanToolBox.App.Transmit;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CanToolBox.Scripting;

namespace CanToolBox.Tests;

public sealed class Phase7AppTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "cantoolbox-phase7-" + Guid.NewGuid().ToString("N"));

    public Phase7AppTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void SettingsAreSavedWholeAndReadBack()
    {
        string path = Path.Combine(_folder, "sub", "settings.json");
        AppSettings settings = AppSettings.Load(path);
        Assert.Empty(settings.DbcFiles);
        Assert.Equal(path, settings.StorePath);

        settings.DbcFiles.Add(@"C:\cars\demo.dbc");
        settings.NetworkBridges.Add("socketcand://10.0.0.2/can0");
        settings.Save();
        settings.NetworkBridges.Add("cannelloni://10.0.0.3");
        settings.Save(); // over an existing file

        Assert.Equal(["settings.json"], Directory.GetFiles(Path.GetDirectoryName(path)!).Select(Path.GetFileName));
        AppSettings again = AppSettings.Load(path);
        Assert.Equal([@"C:\cars\demo.dbc"], again.DbcFiles);
        Assert.Equal(["socketcand://10.0.0.2/can0", "cannelloni://10.0.0.3"], again.NetworkBridges);
    }

    [Fact]
    public void UnreadableSettingsAreKeptAsBadAndDefaultsUsed()
    {
        string path = Path.Combine(_folder, "settings.json");
        File.WriteAllText(path, "{ \"DbcFiles\": [ \"a.dbc\", ");
        AppSettings settings = AppSettings.Load(path);
        Assert.Empty(settings.DbcFiles);
        Assert.False(File.Exists(path));
        Assert.Equal("{ \"DbcFiles\": [ \"a.dbc\", ", File.ReadAllText(path + ".bad"));

        settings.DbcFiles.Add("b.dbc");
        settings.Save();
        Assert.Equal(["b.dbc"], AppSettings.Load(path).DbcFiles);
        Assert.True(File.Exists(path + ".bad"));
    }

    [Fact]
    public void NullListsInSettingsReadAsEmpty()
    {
        string path = Path.Combine(_folder, "settings.json");
        File.WriteAllText(path, """{ "DbcFiles": null, "NetworkBridges": [ null, "socketcand://h/can0" ] }""");
        AppSettings settings = AppSettings.Load(path);
        Assert.NotNull(settings.DbcFiles);
        Assert.Empty(settings.DbcFiles);
        Assert.Equal(["socketcand://h/can0"], settings.NetworkBridges);
        settings.DbcFiles.Add("x.dbc"); // usable at once

        File.WriteAllText(path, "null");
        Assert.Empty(AppSettings.Load(path).NetworkBridges);
    }

    [Fact]
    public void TransmitListIsSavedAndReadBack()
    {
        SynchronizationContext? previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null); // saves happen at once, not posted
        try
        {
            string path = Path.Combine(_folder, "transmit.json");
            var reports = new List<string>();
            var first = new TransmitViewModel(() => null, reports.Add, new DbcSet(), path);
            Assert.Equal(2, first.Items.Count); // the examples
            first.Items.Add(new TransmitItem { FrameText = "7DF#02010D", CycleMs = 250, Burst = 3, Comment = "speed", Enabled = false });
            Assert.True(File.Exists(path)); // adding a row saves the list

            var second = new TransmitViewModel(() => null, reports.Add, new DbcSet(), path);
            TransmitItem last = second.Items[^1];
            Assert.Equal(3, second.Items.Count);
            Assert.Equal(("7DF#02010D", 250.0, 3, "speed", false), (last.FrameText, last.CycleMs, last.Burst, last.Comment, last.Enabled));
            second.Items.RemoveAt(0);
            second.Shutdown();
            Assert.Equal(2, new TransmitViewModel(() => null, reports.Add, new DbcSet(), path).Items.Count);
            Assert.Empty(reports);
            Assert.Equal(["transmit.json"], Directory.GetFiles(_folder).Select(Path.GetFileName));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public void BrokenTransmitListIsKeptAndNullEntriesSkipped()
    {
        SynchronizationContext? previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            string path = Path.Combine(_folder, "transmit.json");
            var reports = new List<string>();
            File.WriteAllText(path, "[ { \"Enabled\": true, ");
            var vm = new TransmitViewModel(() => null, reports.Add, new DbcSet(), path);
            Assert.Equal(2, vm.Items.Count);
            Assert.Contains("transmit.json.bad", Assert.Single(reports));
            Assert.True(File.Exists(path + ".bad"));

            File.WriteAllText(path, """[ null, { "Enabled": true, "Frame": null, "CycleMs": 10, "Burst": 0, "Comment": null } ]""");
            vm = new TransmitViewModel(() => null, reports.Add, new DbcSet(), path);
            TransmitItem item = Assert.Single(vm.Items);
            Assert.Equal((string.Empty, 1, string.Empty), (item.FrameText, item.Burst, item.Comment));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public async Task ScriptConsoleOutputIsCappedAndCountsWhatWasDropped()
    {
        await using var dispatcher = new FrameDispatcher();
        var scripts = new ScriptsViewModel(() => null, new DbcSet(), dispatcher, _ => { });
        for (int i = 0; i < ScriptsViewModel.MaxPendingLines + 5_000; i++)
        {
            scripts.Write(new ScriptOutput("Chatty.csx", ScriptOutputKind.Print, $"line {i}", DateTime.Now));
        }

        Assert.Equal(ScriptsViewModel.MaxPendingLines, scripts.PendingLines);
        scripts.Refresh();
        Assert.Equal("line 0", scripts.ConsoleLines[0].Text);
        Assert.Contains(scripts.ConsoleLines, l => l.Text.Contains("lines dropped", StringComparison.Ordinal) && l.Text.Contains(5_000.ToString("N0"), StringComparison.Ordinal));

        int ticks = 0;
        while (scripts.PendingLines > 0 && ticks++ < 100) scripts.Refresh();
        Assert.Equal(0, scripts.PendingLines);
        Assert.InRange(scripts.ConsoleLines.Count, 1, 5_000);
        Assert.Equal($"line {ScriptsViewModel.MaxPendingLines - 1}", scripts.ConsoleLines[^1].Text);
    }

    [Fact]
    public async Task StopDropsTheConsoleBacklog()
    {
        await using var dispatcher = new FrameDispatcher();
        var scripts = new ScriptsViewModel(() => null, new DbcSet(), dispatcher, _ => { });
        for (int i = 0; i < 10_000; i++) scripts.Write(new ScriptOutput("Chatty.csx", ScriptOutputKind.Print, "x", DateTime.Now));
        scripts.ResetConsoleCommand.Execute(null);
        Assert.True(scripts.PendingLines <= 2);
        scripts.Refresh();
        Assert.Contains(scripts.ConsoleLines, l => l.Text.Contains("not shown", StringComparison.Ordinal));
    }

    [Fact]
    public void LongListsAreTrimmedWithOneNotification()
    {
        var list = new RangeObservableCollection<int>();
        var events = new List<NotifyCollectionChangedAction>();
        list.CollectionChanged += (_, e) => events.Add(e.Action);

        list.AppendTrimmed([1, 2, 3], max: 10, keep: 8);
        Assert.Equal([NotifyCollectionChangedAction.Add, NotifyCollectionChangedAction.Add, NotifyCollectionChangedAction.Add], events);

        events.Clear();
        list.AppendTrimmed(Enumerable.Range(4, 9).ToList(), max: 10, keep: 8); // 12 items: trimmed to the newest 8
        Assert.Equal([NotifyCollectionChangedAction.Reset], events);
        Assert.Equal(Enumerable.Range(5, 8), list);

        events.Clear();
        list.ReplaceAll([42]);
        Assert.Equal([NotifyCollectionChangedAction.Reset], events);
        Assert.Equal([42], list);
    }

    [Fact]
    public void CrashLogKeepsTimeSourceAndTheWholeException()
    {
        string path = Path.Combine(_folder, "logs", "crash.log");
        Exception ex;
        try
        {
            throw new InvalidOperationException("outer", new FormatException("inner"));
        }
        catch (InvalidOperationException caught)
        {
            ex = caught;
        }

        CrashLog.Write("Testing", ex, path);
        CrashLog.Write("Again", null, path);
        string text = File.ReadAllText(path);
        Assert.Contains("Testing", text);
        Assert.Contains("InvalidOperationException: outer", text);
        Assert.Contains("FormatException: inner", text);
        Assert.Contains(nameof(CrashLogKeepsTimeSourceAndTheWholeException), text); // the stack trace
        Assert.Contains("Again", text);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}", text);
    }
}
