using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Windows.Threading;
using CanToolBox.App;
using CanToolBox.Integration;

namespace CanToolBox.Tests;

/// <summary>Phase 16 step 3: the API served from the app, over the window's own channels and trace.</summary>
[Collection(BusyTests.Name)]
public sealed class AppIntegrationTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Runs <paramref name="body"/> on an STA thread with a running dispatcher, as the window does.</summary>
    private static Task OnUiThread(Func<Task> body)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    await body();
                    done.TrySetResult();
                }
                catch (Exception ex)
                {
                    done.TrySetException(ex);
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return done.Task;
    }

    private static async Task<T> Until<T>(Func<Task<T>> get, Func<T, bool> done)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            T value = await get();
            if (done(value) || clock.Elapsed > TimeSpan.FromSeconds(10)) return value;
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task SettingsKeepTheServerOffUntilStarted()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ctb-api-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "settings.json");
            AppSettings fresh = AppSettings.Load(path);
            Assert.False(fresh.Integration.Enabled);
            Assert.Equal(47800, fresh.Integration.Port);
            Assert.Equal("Transmit", fresh.Integration.Permission);
            Assert.Equal(["virtual:*"], fresh.Integration.AllowedDevices);

            File.WriteAllText(path, """{ "Integration": { "Enabled": true, "Port": 99999, "SocketcandPort": 0, "AllowedDevices": null } }""");
            AppSettings odd = AppSettings.Load(path);
            Assert.True(odd.Integration.Enabled);
            Assert.Equal(47800, odd.Integration.Port);
            Assert.Null(odd.Integration.SocketcandPort);
            Assert.Empty(odd.Integration.AllowedDevices);

            File.WriteAllText(path, """{ "Integration": null }""");
            Assert.NotNull(AppSettings.Load(path).Integration);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public Task ClientsSeeAndUseTheWindowsChannels() => OnUiThread(async () =>
    {
        string dir = Path.Combine(Path.GetTempPath(), "ctb-api-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // Every file the app keeps goes to the test's folder; port 1 is refused, so pick a free one.
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            File.WriteAllText(Path.Combine(dir, "settings.json"), $$"""{ "Integration": { "Port": {{port}}, "Permission": "Control" } }""");

            var vm = new MainViewModel(new DbcEditorFileChoiceTests.NoDialogs(), dir);
            try
            {
                Assert.Equal(string.Empty, vm.Api.StatusBarText);
                await vm.Api.StartCommand.ExecuteAsync(null);
                Assert.True(vm.Api.IsRunning, vm.Api.Status);
                Assert.Equal("API: 0 clients", vm.Api.StatusBarText);
                Assert.True(AppSettings.Load(Path.Combine(dir, "settings.json")).Integration.Enabled);
                string token = File.ReadAllText(Path.Combine(dir, "api-token")).Trim();

                using var http = new HttpClient { BaseAddress = new Uri(vm.Api.Address) };
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

                // A channel a client opens shows in the window's channel list, and its frames in the window's trace.
                HttpResponseMessage opened = await http.PostAsJsonAsync("api/v1/channels", new { device = "virtual:demo" });
                Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
                ChannelDto? channel = await opened.Content.ReadFromJsonAsync<ChannelDto>(Json);
                Assert.Equal(1, channel!.Channel);
                Assert.Single(vm.OpenChannels);
                Assert.Same(vm.OpenChannels[0], vm.ActiveChannel);

                TracePageDto page = await Until(async () => (await http.GetFromJsonAsync<TracePageDto>("api/v1/frames?filter=0C0&limit=5", Json))!, p => p.Frames.Count == 5);
                Assert.Equal(5, page.Frames.Count);
                Assert.True(page.Frames[1].Seq > page.Frames[0].Seq);

                HttpResponseMessage loaded = await http.PostAsJsonAsync("api/v1/databases", new { path = DatabaseImportTests.Sample("demo.dbc") });
                Assert.Equal(HttpStatusCode.OK, loaded.StatusCode);
                List<SignalValueDto> rpm = await Until(async () => (await http.GetFromJsonAsync<List<SignalValueDto>>("api/v1/signals?names=EngineSpeed", Json))!, v => v.Count > 0);
                Assert.Equal("rpm", rpm[0].Unit);

                // What it did is in the activity list; the settings file keeps no DBC a client loaded.
                await Until(() => Task.FromResult(vm.Api.Activity.Count), n => n >= 2);
                Assert.Contains(vm.Api.Activity, a => a.Contains("open channel", StringComparison.Ordinal));
                Assert.Empty(AppSettings.Load(Path.Combine(dir, "settings.json")).DbcFiles);

                Assert.Equal(HttpStatusCode.NoContent, (await http.DeleteAsync("api/v1/channels/1")).StatusCode);
                Assert.Empty(vm.OpenChannels);

                await vm.Api.StopCommand.ExecuteAsync(null);
                Assert.False(vm.Api.IsRunning);
                Assert.False(AppSettings.Load(Path.Combine(dir, "settings.json")).Integration.Enabled);
                await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("api/v1/status"));
            }
            finally
            {
                await vm.DisposeAsync();
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    });
}
