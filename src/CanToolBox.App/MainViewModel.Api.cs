using System.Collections.Concurrent;
using System.IO;
using System.Windows.Threading;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CanToolBox.Diagnostics;
using CanToolBox.Integration;
using CanToolBox.Logging;

namespace CanToolBox.App;

/// <summary>The integration API over the app's own channels, trace, statistics and databases.</summary>
public sealed partial class MainViewModel
{
    // Read by the server's threads; replaced whenever the channel list changes on the UI thread.
    private volatile OpenChannel[] _channelSnapshot = [];
    private readonly ConcurrentDictionary<string, bool> _userDevices = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What the API sees: the channels in the Channel picker, the trace and the Per ID statistics as they are in the window.
    /// Opening, closing and loading run on the UI thread; a channel a client opens shows up in the picker like any other.
    /// </summary>
    private sealed class AppBackend(MainViewModel vm) : ToolBoxBackend
    {
        private readonly Dispatcher _ui = vm._timer.Dispatcher;

        public override IReadOnlyList<IBusAdapter> Adapters => vm._adapters;

        public override FrameDispatcher Dispatcher => vm._dispatcher;

        public override TraceBuffer Trace => vm._trace;

        public override MessageStatistics Statistics => vm._stats;

        public override BusHealthMonitor Health => vm._health;

        public override DbcSet Databases => vm._dbc;

        public override DiagnosticDatabase DiagnosticNames => vm.Diagnostics.Database;

        // The window's own sinks fill the trace, statistics and health.
        public override bool HostFeedsTrace => false;

        public override IReadOnlyDictionary<int, double> Load => vm._lastLoad;

        public override IReadOnlyList<BackendChannel> Channels =>
            [.. vm._channelSnapshot.Select(o => new BackendChannel(o.Number, DeviceCatalog.Spec(o.Device), o.Channel))];

        public override bool AllowsDevice(string spec) => vm._userDevices.ContainsKey(spec);

        public override Task<BackendChannel> OpenAsync(FoundDevice found, BusConfig config, CancellationToken cancellationToken) => OnUi(async () =>
        {
            if (vm._disposed) throw new ToolBoxException(ToolBoxErrorKind.Conflict, "The app is closing.");
            if (vm.OpenChannels.Any(o => o.Channel is LogPlaybackChannel) || (found.Adapter is LogPlaybackAdapter && vm.IsConnected))
            {
                throw new ToolBoxException(ToolBoxErrorKind.Conflict, "A log playback has to be the only channel in the app.");
            }

            BusConfig numbered = config with { Channel = OpenChannel.FreeNumber(vm.OpenChannels, vm._shownChannels) };
            IBusChannel channel = await found.Adapter.OpenAsync(found.Device, numbered, cancellationToken);
            if (vm._disposed)
            {
                await DisposeQuietlyAsync(channel);
                throw new ToolBoxException(ToolBoxErrorKind.Conflict, "The app is closing.");
            }

            OpenChannel open = vm.Adopt(channel, found.Device, numbered, makeActive: false);
            vm.StatusText = $"An API client opened channel {open.Number}: {found.Device.DisplayName}";
            return new BackendChannel(open.Number, DeviceCatalog.Spec(found.Device), channel);
        });

        public override Task CloseAsync(BackendChannel channel) => OnUi(async () =>
        {
            if (vm.OpenChannels.FirstOrDefault(o => ReferenceEquals(o.Channel, channel.Bus)) is not { } open) return 0;
            await vm.CloseChannelAsync(open);
            vm.StatusText = $"An API client closed channel {open.Number}";
            return 0;
        });

        public override async Task<DbcDatabase> LoadDatabaseAsync(string path, CancellationToken cancellationToken)
        {
            if (await OnUi(() => Task.FromResult(vm.DbcEditor.IsUnsaved(path))))
            {
                throw new ToolBoxException(ToolBoxErrorKind.Conflict, $"{Path.GetFileName(path)} has changes in the DBC tab that are not saved.");
            }

            DbcDatabase db = await Task.Run(() => DatabaseFile.Load(path), cancellationToken);
            return await OnUi(() =>
            {
                vm._dbcByPath.TryGetValue(path, out DbcDatabase? old);
                vm._dbcByPath[path] = db;
                vm.DbcEditor.OnFileReloaded(path);
                if (old is not null) vm._dbc.Replace(old, db);
                else vm._dbc.Add(db);
                vm.StatusText = $"An API client loaded {Path.GetFileName(path)}: {db.Messages.Count} messages";
                return Task.FromResult(db);
            });
        }

        // Not saved in the settings: what a client does lasts until the app closes.
        public override Task ClearDatabasesAsync() => OnUi(() =>
        {
            if (vm._dbcByPath.Keys.Any(vm.DbcEditor.IsUnsaved))
            {
                throw new ToolBoxException(ToolBoxErrorKind.Conflict, "A database has changes in the DBC tab that are not saved.");
            }

            vm._dbcByPath.Clear();
            vm._dbc.Clear();
            vm.StatusText = "An API client unloaded the databases";
            return Task.FromResult(0);
        });

        // The app owns everything here: stopping the API leaves the channels open.
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private Task<T> OnUi<T>(Func<Task<T>> action) => _ui.CheckAccess() ? action() : _ui.InvokeAsync(action).Task.Unwrap();
    }
}
