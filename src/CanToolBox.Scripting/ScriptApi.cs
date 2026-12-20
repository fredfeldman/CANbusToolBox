using System.Globalization;
using System.Reflection;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CanToolBox.Diagnostics;

namespace CanToolBox.Scripting;

/// <summary>
/// What a script can use, without a prefix: <c>Send(...)</c>, <c>OnFrame(...)</c>, <c>Every(...)</c> and so on.
/// Everything runs on the script's own thread, one thing at a time.
/// </summary>
public class ScriptApi
{
    private readonly ScriptRunner _runner;

    internal ScriptApi(ScriptRunner runner) => _runner = runner;

    /// <summary>Cancelled when the script is stopped; pass it to long waits.</summary>
    public CancellationToken Stopping => _runner.Stopping;

    /// <summary>Seconds since the script started.</summary>
    public double Now => _runner.Loop.Now;

    /// <summary>Whether a bus is connected, so <see cref="Send(CanFrame)"/> has somewhere to go.</summary>
    public bool IsConnected => _runner.Host.Channel is not null;

    /// <summary>The loaded DBC files.</summary>
    public DbcSet Dbc => _runner.Host.Dbc;

    /// <summary>Writes a line to the script console.</summary>
    public void Print(object? value) => _runner.Write(ScriptOutputKind.Print, Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null");

    /// <summary>Queues a frame for sending. Frames go out in the order they were queued.</summary>
    public void Send(CanFrame frame) => _runner.Enqueue(frame);

    /// <summary>Sends a frame written as for cansend, such as <c>"123#DEADBEEF"</c> or <c>"18FEF100#FF"</c>.</summary>
    public void Send(string frameText)
    {
        if (!CandumpText.TryParse(frameText, out CanFrame? frame, out string? error)) throw new FormatException($"'{frameText}': {error}");
        _runner.Enqueue(frame);
    }

    public void Send(SignalMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        _runner.Enqueue(message.ToFrame());
    }

    /// <summary>
    /// Sends a DBC message with some signals set and the rest at their start values:
    /// <c>Send("VehicleSpeed", new { Speed = 50, Gear = 3 })</c>.
    /// </summary>
    public void Send(string messageName, object values)
    {
        SignalMessage m = Message(messageName);
        foreach ((string name, double value) in Values(values)) m[name] = value;
        _runner.Enqueue(m.ToFrame());
    }

    /// <summary>Sends a frame and waits until the adapter has taken it.</summary>
    public Task SendAsync(CanFrame frame) => _runner.SendNowAsync(frame);

    /// <summary>A DBC message to fill in and send, starting from its signals' start values.</summary>
    public SignalMessage Message(string name)
    {
        DbcMessage m = FindMessage(name);
        return SignalMessage.Build(m);
    }

    /// <summary>Calls <paramref name="handler"/> for every frame received.</summary>
    public void OnFrame(Action<CanFrame> handler) => _runner.AddHandler(null, null, handler);

    /// <summary>Calls <paramref name="handler"/> for frames with this ID (11- or 29-bit).</summary>
    public void OnFrame(uint id, Action<CanFrame> handler) => _runner.AddHandler(id, null, handler);

    /// <summary>Calls <paramref name="handler"/> for every received frame of a DBC message, decoded.</summary>
    public void OnMessage(string name, Action<SignalMessage> handler)
    {
        DbcMessage m = FindMessage(name);
        _runner.AddHandler(null, m, f => handler(SignalMessage.Received(m, f)));
    }

    /// <summary>
    /// The latest received value of a signal, as <c>"Message.Signal"</c> or just <c>"Signal"</c>;
    /// null when it has not been received yet.
    /// </summary>
    public double? Signal(string name) => _runner.LatestSignal(name);

    /// <summary>Runs <paramref name="action"/> every <paramref name="milliseconds"/> until the script stops or the timer is cancelled.</summary>
    public ScriptTimer Every(double milliseconds, Action action)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(milliseconds, 0.1);
        return _runner.Loop.AddTimer(milliseconds / 1000, milliseconds / 1000, action);
    }

    /// <summary>Runs <paramref name="action"/> once, after <paramref name="milliseconds"/>.</summary>
    public ScriptTimer After(double milliseconds, Action action) => _runner.Loop.AddTimer(Math.Max(0, milliseconds) / 1000, 0, action);

    /// <summary>Waits without blocking the script's handlers and timers: <c>await Delay(100);</c></summary>
    public Task Delay(double milliseconds)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.None);
        CancellationTokenRegistration registration = default;
        ScriptTimer timer = After(milliseconds, () =>
        {
            registration.Dispose();
            done.TrySetResult();
        });
        registration = Stopping.Register(() =>
        {
            timer.Cancel();
            done.TrySetCanceled(Stopping);
        });
        return done.Task;
    }

    /// <summary>
    /// An ISO-TP connection (normal addressing): <c>var tp = OpenIsoTp(0x7E0, 0x7E8);</c> then
    /// <c>await tp.SendAsync(bytes)</c> and <c>await tp.ReceiveAsync(TimeSpan.FromSeconds(1))</c>.
    /// It lasts until the script ends.
    /// </summary>
    public IsoTpChannel OpenIsoTp(uint txId, uint rxId, bool extended = false, bool fd = false) =>
        OpenIsoTp(new IsoTpOptions { TxId = txId, RxId = rxId, Extended = extended, Fd = fd, FrameLength = fd ? 64 : 8 });

    /// <summary>An ISO-TP connection with every setting: block size, STmin, padding, timeouts ….</summary>
    public IsoTpChannel OpenIsoTp(IsoTpOptions options)
    {
        var channel = new IsoTpChannel(options, _runner.SendForClientAsync);
        channel.Problem += (_, problem) => _runner.Write(ScriptOutputKind.Error, "ISO-TP: " + problem);
        return _runner.Attach(channel);
    }

    /// <summary>
    /// A UDS client: <c>var uds = OpenUds();</c> (7E0 → 7E8) then <c>await uds.ReadDataAsync(0xF190)</c>,
    /// <c>await uds.StartSessionAsync(3)</c>, <c>await uds.UnlockAsync(1, SeedKey("Demo"))</c> and so on.
    /// With <paramref name="log"/>, every request and response is printed.
    /// </summary>
    public UdsClient OpenUds(uint txId = 0x7E0, uint rxId = 0x7E8, bool extended = false, bool fd = false, bool log = false) =>
        OpenUds(new IsoTpOptions { TxId = txId, RxId = rxId, Extended = extended, Fd = fd, FrameLength = fd ? 64 : 8 }, log);

    public UdsClient OpenUds(IsoTpOptions options, bool log = false)
    {
        var uds = new UdsClient(OpenIsoTp(options));
        if (log) uds.Exchanged += (_, e) => _runner.Write(ScriptOutputKind.Info, DescribeExchange(e));
        return uds;
    }

    /// <summary>
    /// A UDS client over DoIP (ISO 13400), no bus needed: <c>var uds = await OpenDoIpAsync("192.168.0.10", 0x1001);</c>
    /// connects, activates routing for <paramref name="tester"/> and talks to the ECU at <paramref name="target"/>.
    /// Write "host:port" when the port is not 13400. The connection lasts until the script ends.
    /// </summary>
    public async Task<UdsClient> OpenDoIpAsync(string host, ushort target, ushort tester = DoIp.DefaultTesterAddress, byte activationType = 0, bool log = false)
    {
        DoIpConnection connection = await ConnectDoIpAsync(host, tester, activationType).ConfigureAwait(false);
        var uds = new UdsClient(connection.OpenChannel(target));
        if (log) uds.Exchanged += (_, e) => _runner.Write(ScriptOutputKind.Info, DescribeExchange(e));
        return uds;
    }

    /// <summary>
    /// A DoIP connection with routing activated, for several ECUs: <c>var doip = await ConnectDoIpAsync("127.0.0.1");</c>
    /// then <c>doip.OpenUds(0x1001)</c>, <c>doip.OpenUds(0x1002)</c>. It lasts until the script ends.
    /// </summary>
    public async Task<DoIpConnection> ConnectDoIpAsync(string host, ushort tester = DoIp.DefaultTesterAddress, byte activationType = 0)
    {
        (string name, int port) = DoIp.ParseHost(host);
        DoIpConnection connection = await DoIpConnection.ConnectAsync(new DoIpConnectionOptions { Host = name, Port = port, TesterAddress = tester, ActivationType = activationType }, Stopping).ConfigureAwait(false);
        connection.Closed += (_, why) =>
        {
            if (_runner.IsRunning) _runner.Write(ScriptOutputKind.Error, "DoIP: " + why);
        };
        return _runner.Own(connection);
    }

    /// <summary>
    /// Measurement and calibration with an A2L file over XCP on CAN (or CCP with <paramref name="ccp"/>), connected:
    /// <c>var ecu = await OpenXcpAsync("demo-xcp.a2l");</c> then <c>(await ecu.ReadAsync("EngineSpeed")).Value</c>,
    /// <c>await ecu.WriteAsync("IdleSpeedTarget", [900])</c>, or <c>ecu.Sample += …</c> and
    /// <c>await ecu.StartAsync(["EngineSpeed"])</c> for DAQ. The CAN IDs come from the A2L. It lasts until the script ends.
    /// </summary>
    public async Task<CalibrationSession> OpenXcpAsync(string a2lPath, bool ccp = false)
    {
        A2lFile a2l = A2l.Load(a2lPath);
        ICalibrationClient client = _runner.Attach(CalibrationSession.CreateClient(a2l, _runner.SendForClientAsync, ccp ? true : a2l.Xcp is null ? null : false));
        var session = new CalibrationSession(a2l, client);
        await client.ConnectAsync(Stopping).ConfigureAwait(false);
        return session;
    }

    /// <summary>An OBD-II client asking 7DF and listening on 7E8–7EF: <c>await OpenObd().ReadVinAsync()</c>.</summary>
    public ObdClient OpenObd() => _runner.Attach(new ObdClient(_runner.SendForClientAsync));

    /// <summary>
    /// A seed→key algorithm by name, or by part of its name: the built-in ones and those from DLLs
    /// in Documents\CANbusToolBox\SeedKey.
    /// </summary>
    public ISeedKeyAlgorithm SeedKey(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        IReadOnlyList<ISeedKeyAlgorithm> all = Algorithms.Value;
        return all.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? all.FirstOrDefault(a => a.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"No seed→key algorithm is called '{name}'. There are: {string.Join("; ", all.Select(a => a.Name))}.");
    }

    /// <summary>
    /// Names for an ECU's data identifiers, trouble codes and routines: <c>var names = LoadDiagnostics("engine.diag");</c>
    /// then <c>names.Decode(0x0100, await uds.ReadDataAsync(0x0100))[0].Value</c> or <c>names.DtcText(dtc.Code)</c>.
    /// </summary>
    public DiagnosticDatabase LoadDiagnostics(string path) => DiagnosticDatabase.Load(path);

    /// <summary>A firmware file (Intel HEX, S-record, or a binary placed at <paramref name="binaryAddress"/>) for <see cref="UdsFlasher"/>.</summary>
    public FirmwareImage LoadFirmware(string path, uint binaryAddress = 0) => FirmwareImage.Load(path, binaryAddress);

    /// <summary>Hex bytes as "22 F1 90".</summary>
    public string Hex(byte[] bytes) => UdsClient.Hex(bytes);

    /// <summary>Parses "22 F1 90" or "22F190" into bytes.</summary>
    public byte[] Bytes(string hex) => UdsClient.ParseHex(hex);

    private static readonly Lazy<IReadOnlyList<ISeedKeyAlgorithm>> Algorithms = new(() => SeedKeyAlgorithms.Load(SeedKeyAlgorithms.DefaultFolder));

    private static string DescribeExchange(UdsExchange e)
    {
        string request = $"→ {UdsClient.Hex(e.Request.AsSpan(0, Math.Min(e.Request.Length, 16)))}{(e.Request.Length > 16 ? $" … ({e.Request.Length} bytes)" : string.Empty)}";
        if (e.Error is not null) return $"{request}   ! {e.Error}";
        if (e.Response is null) return request;
        string response = UdsClient.Hex(e.Response.AsSpan(0, Math.Min(e.Response.Length, 16))) + (e.Response.Length > 16 ? $" … ({e.Response.Length} bytes)" : string.Empty);
        return $"{request}   ← {response}  ({e.Duration.TotalMilliseconds:0} ms)";
    }

    /// <summary>
    /// Runs one test: <c>await Test("ECU answers", async () => { … });</c>. A failed <see cref="Check"/>, a
    /// <c>WaitFor…</c> that times out, or any exception ends the test (not the script) and marks it failed.
    /// Returns whether it passed. The command line writes the tests to JUnit and HTML reports.
    /// </summary>
    public async Task<bool> Test(string name, Func<Task> body)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(body);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        TestOutcome outcome;
        string? message = null;
        try
        {
            await body();
            outcome = TestOutcome.Passed;
        }
        catch (TestFailedException ex)
        {
            outcome = TestOutcome.Failed;
            message = ex.Message;
        }
        catch (OperationCanceledException) when (Stopping.IsCancellationRequested)
        {
            throw; // the script is being stopped: not a result of the test
        }
        catch (Exception ex)
        {
            outcome = TestOutcome.Error;
            message = $"{ex.GetType().Name}: {ex.Message}";
        }

        var result = new TestResult(name, outcome, clock.Elapsed, message);
        _runner.AddTestResult(result);
        _runner.Write(
            result.Passed ? ScriptOutputKind.Info : ScriptOutputKind.Error,
            result.Passed
                ? string.Create(CultureInfo.InvariantCulture, $"PASS  {name} ({clock.Elapsed.TotalMilliseconds:0} ms)")
                : $"{(outcome == TestOutcome.Failed ? "FAIL" : "ERROR")}  {name}: {message}");
        return result.Passed;
    }

    /// <summary>A test without awaits.</summary>
    public Task<bool> Test(string name, Action body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Test(name, () =>
        {
            body();
            return Task.CompletedTask;
        });
    }

    /// <summary>Fails the test when <paramref name="condition"/> is false: <c>Check(speed &gt; 0, "speed is reported")</c>.</summary>
    public void Check(bool condition, string what)
    {
        if (!condition) throw new TestFailedException($"Check failed: {what}");
    }

    /// <summary>Fails the test unless <paramref name="value"/> is from <paramref name="min"/> to <paramref name="max"/>.</summary>
    public void CheckRange(double? value, double min, double max, string what)
    {
        if (value is not double v) throw new TestFailedException($"{what}: no value");
        if (double.IsNaN(v) || v < min || v > max)
        {
            throw new TestFailedException(string.Create(CultureInfo.InvariantCulture, $"{what} = {v:G6}, expected {min:G6} to {max:G6}"));
        }
    }

    /// <summary>Fails the test unless the two are equal: <c>CheckEqual("62 F1 90", Hex(answer[..3]), "response")</c>.</summary>
    public void CheckEqual<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new TestFailedException($"{what} = {Show(actual)}, expected {Show(expected)}");
        }
    }

    /// <summary>
    /// The next frame received with this ID; the test fails when none comes in time. Start waiting before
    /// sending what it answers: <c>var answer = WaitForFrame(0x7E8); Send("7DF#02010D"); var f = await answer;</c>
    /// </summary>
    public Task<CanFrame> WaitForFrame(uint id, double timeoutMs = 1000) =>
        WaitFor(id, _ => true, timeoutMs, string.Create(CultureInfo.InvariantCulture, $"frame {id:X3}"));

    /// <summary>The next frame received that <paramref name="match"/> accepts; the test fails when none comes in time.</summary>
    public Task<CanFrame> WaitForFrame(Func<CanFrame, bool> match, double timeoutMs = 1000, string what = "matching frame")
    {
        ArgumentNullException.ThrowIfNull(match);
        return WaitFor(null, match, timeoutMs, what);
    }

    /// <summary>
    /// Waits until a received signal (<c>"Message.Signal"</c> or <c>"Signal"</c>) meets <paramref name="condition"/>,
    /// and returns its value: <c>await WaitForSignal("EngineSpeed", v =&gt; v &gt; 800, 2000)</c>. At once when it already does.
    /// </summary>
    public async Task<double> WaitForSignal(string name, Func<double, bool> condition, double timeoutMs = 1000)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(condition);
        if (Signal(name) is double now && condition(now)) return now;
        await WaitFor(null, _ => Signal(name) is double v && condition(v), timeoutMs, $"value of {name} that meets the condition");
        return Signal(name) ?? double.NaN;
    }

    /// <summary>Waits until a signal is received at all, and returns its value.</summary>
    public Task<double> WaitForSignal(string name, double timeoutMs = 1000) => WaitForSignal(name, _ => true, timeoutMs);

    private Task<CanFrame> WaitFor(uint? id, Func<CanFrame, bool> match, double timeoutMs, string what)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(timeoutMs);
        var done = new TaskCompletionSource<CanFrame>();
        ScriptRunner.Handler? handler = null;
        ScriptTimer? timer = null;
        CancellationTokenRegistration registration = default;

        // Handlers and timers run on the script's thread, so only one of them gets here first.
        void Finish()
        {
            if (handler is not null) _runner.RemoveHandler(handler);
            timer?.Cancel();
            registration.Dispose();
        }

        handler = _runner.AddHandler(id, null, frame =>
        {
            if (done.Task.IsCompleted || !match(frame)) return;
            Finish();
            done.TrySetResult(frame);
        });
        timer = After(timeoutMs, () =>
        {
            if (done.Task.IsCompleted) return;
            Finish();
            done.TrySetException(new TestFailedException(string.Create(CultureInfo.InvariantCulture, $"No {what} within {timeoutMs:0.###} ms.")));
        });
        registration = Stopping.Register(() => done.TrySetCanceled(Stopping));
        return done.Task;
    }

    private static string Show<T>(T value) => value switch
    {
        null => "null",
        string s => $"\"{s}\"",
        byte[] b => UdsClient.Hex(b),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    /// <summary>Ends the script after the current handler.</summary>
    public void Stop() => _runner.StopFromScript();

    private DbcMessage FindMessage(string name)
    {
        if (Dbc.IsEmpty) throw new InvalidOperationException("No DBC is loaded; load one with DBC… first.");
        foreach (DbcDatabase db in Dbc.Databases)
        {
            if (db.FindByName(name) is { } m) return m;
        }

        throw new KeyNotFoundException($"No DBC message is called '{name}'.");
    }

    private static IEnumerable<(string Name, double Value)> Values(object values)
    {
        if (values is IEnumerable<KeyValuePair<string, double>> pairs)
        {
            foreach (KeyValuePair<string, double> kv in pairs) yield return (kv.Key, kv.Value);
            yield break;
        }

        foreach (PropertyInfo p in values.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            yield return (p.Name, Convert.ToDouble(p.GetValue(values), CultureInfo.InvariantCulture));
        }
    }
}
