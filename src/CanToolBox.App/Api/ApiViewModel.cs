using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Threading;
using CanToolBox.Integration;
using CanToolBox.Integration.Server;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CanToolBox.App.Api;

/// <summary>The Integration tab: the API server's settings, its token, whether it runs, and what clients did.</summary>
public sealed partial class ApiViewModel : ObservableObject
{
    public const int MaxActivity = 500;

    private readonly IntegrationSettings _settings;
    private readonly Func<ToolBoxBackend> _backend;
    private readonly Action _save;
    private readonly Action<string> _report;
    private readonly Dispatcher _ui;
    private readonly string _tokenPath;
    private HeadlessHost? _host;
    private ToolBoxServer? _server;
    private bool _busy;

    /// <param name="backend">Makes the backend over the app's channels and trace; called on each start.</param>
    /// <param name="tokenPath">Where the token is kept; <see cref="ApiToken.DefaultPath"/> when null.</param>
    public ApiViewModel(IntegrationSettings settings, Func<ToolBoxBackend> backend, Action save, Action<string> report, string? tokenPath = null)
    {
        _settings = settings;
        _backend = backend;
        _save = save;
        _report = report;
        _ui = Dispatcher.CurrentDispatcher;
        _tokenPath = tokenPath ?? ApiToken.DefaultPath;
        Port = settings.Port.ToString(CultureInfo.InvariantCulture);
        Permission = Permissions.FirstOrDefault(p => p.Equals(settings.Permission, StringComparison.OrdinalIgnoreCase)) ?? "Transmit";
        Mcp = settings.Mcp;
        Socketcand = settings.SocketcandPort is not null;
        SocketcandPort = (settings.SocketcandPort ?? SocketcandServer.DefaultPort).ToString(CultureInfo.InvariantCulture);
        AllowedDevices = string.Join(Environment.NewLine, settings.AllowedDevices);
    }

    public static IReadOnlyList<string> Permissions { get; } = ["Observe", "Transmit", "Control"];

    /// <summary>What clients did, newest last.</summary>
    public ObservableCollection<string> Activity { get; } = [];

    [ObservableProperty]
    public partial string Port { get; set; }

    [ObservableProperty]
    public partial string Permission { get; set; }

    [ObservableProperty]
    public partial bool Mcp { get; set; }

    [ObservableProperty]
    public partial bool Socketcand { get; set; }

    [ObservableProperty]
    public partial string SocketcandPort { get; set; }

    /// <summary>Devices clients may open besides those the user opened, one a line: <c>pcan:usb1</c>, <c>virtual:*</c>.</summary>
    [ObservableProperty]
    public partial string AllowedDevices { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusBarText))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand))]
    public partial bool IsRunning { get; set; }

    [ObservableProperty]
    public partial string Status { get; set; } = "Off. Clients on this PC can use the tool box once you start it.";

    [ObservableProperty]
    public partial string Address { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusBarText))]
    public partial int Clients { get; set; }

    /// <summary>For the status bar: empty while the server is off.</summary>
    public string StatusBarText => IsRunning ? string.Create(CultureInfo.InvariantCulture, $"API: {Clients} client{(Clients == 1 ? string.Empty : "s")}") : string.Empty;

    /// <summary>The line that adds this server to Claude Code.</summary>
    public string ClaudeCommand => $"claude mcp add --transport http cantoolbox {Address}mcp --header \"Authorization: Bearer {ReadToken() ?? "<token>"}\"";

    /// <summary>Starts the server at app start when it was running last time.</summary>
    public Task StartIfEnabledAsync() => _settings.Enabled ? StartAsync() : Task.CompletedTask;

    private bool CanStart() => !IsRunning && !_busy;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        if (!TryReadSettings(out string? problem))
        {
            Status = problem!;
            return;
        }

        _busy = true;
        StartCommand.NotifyCanExecuteChanged();
        try
        {
            string token = ApiToken.LoadOrCreate(_tokenPath);
            var host = new HeadlessHost(
                new HeadlessHostOptions
                {
                    Permission = Enum.Parse<ToolBoxPermission>(_settings.Permission, ignoreCase: true),
                    AllowedDevices = _settings.AllowedDevices,
                    ClientName = "api",
                },
                _backend());
            host.Activity += OnActivity;
            try
            {
                _server = await ToolBoxServer.StartAsync(host, new ToolBoxServerOptions { Port = _settings.Port, Token = token, Mcp = _settings.Mcp, SocketcandPort = _settings.SocketcandPort });
            }
            catch
            {
                host.Activity -= OnActivity;
                await host.DisposeAsync();
                throw;
            }

            _host = host;
            Address = _server.Address.ToString();
            IsRunning = true;
            _settings.Enabled = true;
            _save();
            Status = $"Serving {Address}api/v1 with the {_settings.Permission} permission"
                + (_settings.Mcp ? $"; MCP at {Address}mcp" : string.Empty)
                + (_server.SocketcandPort is { } sp ? string.Create(CultureInfo.InvariantCulture, $"; socketcand on 127.0.0.1:{sp} (can0 = channel 1)") : string.Empty)
                + ". Only programs on this PC that have the token can connect.";
            OnPropertyChanged(nameof(ClaudeCommand));
            _report("Integration API started");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException or InvalidOperationException)
        {
            Status = $"Could not start: {ex.Message}";
        }
        finally
        {
            _busy = false;
            StartCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanStop() => IsRunning && !_busy;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task StopAsync()
    {
        _settings.Enabled = false;
        _save();
        await ShutdownAsync();
        Status = "Off.";
        _report("Integration API stopped");
    }

    /// <summary>Stops the server; the app's channels stay open.</summary>
    public async Task ShutdownAsync()
    {
        ToolBoxServer? server = _server;
        HeadlessHost? host = _host;
        _server = null;
        _host = null;
        IsRunning = false;
        Clients = 0;
        if (server is not null) await server.DisposeAsync();
        if (host is not null)
        {
            host.Activity -= OnActivity;
            await host.DisposeAsync();
        }
    }

    [RelayCommand]
    private async Task ApplyAsync()
    {
        if (!TryReadSettings(out string? problem))
        {
            Status = problem!;
            return;
        }

        _save();
        if (IsRunning)
        {
            await ShutdownAsync();
            await StartAsync();
        }
        else
        {
            Status = "Saved. Start the server to use them.";
        }
    }

    [RelayCommand]
    private void RenewToken()
    {
        try
        {
            ApiToken.Renew(_tokenPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Could not make a new token: {ex.Message}";
            return;
        }

        OnPropertyChanged(nameof(ClaudeCommand));
        _ = ApplyAsync();
        Status = "New token made: clients that used the old one have to be given the new one.";
    }

    [RelayCommand]
    private void CopyToken()
    {
        string? token = ReadToken();
        if (token is null)
        {
            Status = "There is no token yet: start the server once.";
            return;
        }

        System.Windows.Clipboard.SetText(token);
        Status = "Token copied.";
    }

    [RelayCommand]
    private void CopyClaudeCommand()
    {
        System.Windows.Clipboard.SetText(ClaudeCommand);
        Status = "Command copied: run it in a terminal to add the tool box to Claude Code.";
    }

    [RelayCommand]
    private void ClearActivity() => Activity.Clear();

    /// <summary>On the UI timer: the client count.</summary>
    public void Refresh()
    {
        if (_server is { } s) Clients = s.Clients;
    }

    private string? ReadToken()
    {
        try
        {
            return File.Exists(_tokenPath) ? File.ReadAllText(_tokenPath).Trim() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private bool TryReadSettings(out string? problem)
    {
        problem = null;
        if (!int.TryParse(Port, NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
        {
            problem = "The port is a number from 1 to 65535.";
            return false;
        }

        int? sc = null;
        if (Socketcand)
        {
            if (!int.TryParse(SocketcandPort, NumberStyles.None, CultureInfo.InvariantCulture, out int s) || s is < 1 or > 65535 || s == port)
            {
                problem = "The socketcand port is a number from 1 to 65535, not the API's port.";
                return false;
            }

            sc = s;
        }

        _settings.Port = port;
        _settings.Permission = Permission;
        _settings.Mcp = Mcp;
        _settings.SocketcandPort = sc;
        _settings.AllowedDevices = AllowedDevices.Split(['\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        return true;
    }

    private void OnActivity(object? sender, ActivityDto a)
    {
        string line = $"{a.Time.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}  {a.Operation}{(a.Detail.Length > 0 ? ": " + a.Detail : string.Empty)}{(a.Ok ? string.Empty : "  (failed)")}";
        _ui.BeginInvoke(() =>
        {
            Activity.Add(line);
            while (Activity.Count > MaxActivity) Activity.RemoveAt(0);
        });
    }
}
