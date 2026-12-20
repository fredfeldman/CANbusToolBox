# CANbus Tool Box

A Windows CAN bus tool in C# / WPF on .NET 10: monitor, log, decode and send on Classic CAN, CAN FD and (later) CAN XL.

See [PLAN.md](PLAN.md) for the architecture and the roadmap.

## Build and run

Needs the .NET 10 SDK.

```powershell
dotnet build CanToolBox.slnx
dotnet test CanToolBox.slnx
dotnet run --project src/CanToolBox.App
```

To try it without hardware, pick **Virtual: demo traffic** and press Connect. **Virtual 1** and **Virtual 2** share one in-process bus. The app opens one channel at a time for now, so on its own a virtual channel only shows the frames you send.

## Monitor, record and replay

- **Trace** shows every frame; **Per ID** shows one line per ID with count, cycle time (last, min, max, average), when the data last changed, and the latest payload.
- The status bar shows Rx, Tx and error-frame counts, frames per second, bus load, and the error counters when the adapter reports them.
- **Record…** writes everything received and sent to a log until you press it again. The file extension picks the format. The **Recording** tab changes what it does (see below).
- **Open log…** shows a log in the Trace and Per ID tabs, with times from the start of the log. Disconnect first.
- **Replay to bus…** sends a log onto the connected bus with its original spacing, at the speed in the Speed box, once or looping. Frames the bus cannot carry (error frames, or FD/XL when not enabled) are left out.
- The **Log file playback…** device plays a log as if it were a live bus, so filters, Per ID, bus load and recording all work on it.

### Triggered and long recordings

Tick **Use these settings for ● Record…** in the **Recording** tab:

- **Record only**: which frames go into the file, in the filter syntax below. The triggers still see every frame.
- **Start trigger**: recording starts at the first frame that matches. **Keep before** puts that many seconds of the traffic before it into the file as well. Empty: start at once.
- **Stop trigger**: recording stops at the first frame that matches, after **Go on after** seconds. Empty: record until you press ■ Stop recording.
- A trigger is either a filter (`7DF`, `err`, `18FEF100 ch2`, `123 data=..FF`) or a condition on a signal from the loaded DBC files: `EngineSpeed > 3000`, `EngineData.Gear == 2`, `Status = Fault` (a named value, `=` or `!=` only). The operators are `=` `==` `!=` `>` `>=` `<` `<=`; values are physical values. Without a message name the signal is looked for in every message. A trigger fires while its condition is true, not only when it becomes true.
- **Re-arm**: after the stop, wait for the start trigger again and record the next event to a new file.
- **New file every … MB or … min**: split a long run. A file can go over the size by up to the writer's 64 KB buffer.
- With re-arm or splitting the files are numbered after the name you pick: `trace_001.blf`, `trace_002.blf` …, skipping names already taken. The tab lists the files and shows whether the recording is waiting, recording or stopped; the settings are kept for the next session.

### Several channels

Once a device is connected, **Connect** becomes **Add channel**: pick another device and press it to open that one too. Each channel gets the lowest free number from 1, shown in the **Ch** column of the trace and the Signals tab, and usable in the filter (`ch2`). Everything received on every channel is shown, recorded and decoded; the status bar shows bus state, load and error counters per channel.

The **Channel** picker chooses the active channel: the one the Send box, Replay to bus, the transmit list, scripts, Diagnostics and CANopen use. **Disconnect** closes the active channel and **Disconnect all** closes every one. A log playback is always the only channel. All channels share the loaded DBC and LDF files.

| Format | Extension | Read | Write | Notes |
|---|---|---|---|---|
| Vector BLF | `.blf` | ✓ | ✓ | CAN, CAN FD and error frames; compressed |
| Vector ASC | `.asc` | ✓ | ✓ | Reads hex and decimal, absolute and relative timestamps, symbolic names |
| PEAK TRC | `.trc` | ✓ (1.x, 2.x) | ✓ (2.1) | |
| ASAM MDF 4 | `.mf4` | ✓ | ✓ | Bus logging (CAN, CAN FD, error and LIN frames). Reads sorted and unsorted files, zipped blocks and list blocks |
| CSV | `.csv` | ✓ | ✓ | One row per frame; keeps CAN XL and LIN frames |
| candump | `.log` | ✓ | ✓ | `candump -L` format; channel 1 is `can0`. Keeps CAN XL |

## Bus health

The **Bus health** tab is for wiring, termination and bitrate trouble. Per channel it shows:

- **Error frames** by type (bit, stuff, form, CRC, ACK, overload) and by where in the frame they happened (arbitration, control, data, CRC, ACK, end of frame), and whether this node was sending or receiving. Each adapter's own error report (SocketCAN/gs_usb and cannelloni, PCAN, Vector) is turned into the same form, so the trace also shows "Stuff error in data field, receiving" instead of raw bytes. Adapters that report no details (Kvaser, older logs) count as "Unknown error".
- **History charts**, one value per second: bus load, error frames per second, and TEC/REC with the error-warning (96) and error-passive (128) lines. Hover for the value of a second. Up to an hour is kept; **Export CSV…** saves it.
- Average and peak load, the highest TEC and REC, the worst bus state, and how often the channel went error-passive or bus-off.
- The last 200 error frames.

An opened log is analysed too; its load is worked out at the bitrate in the connect bar.

**Bitrate detection** finds the rate of an unknown bus: pick the device in the connect bar (not connected) and press **Detect**. It opens the device listen-only at each standard rate (500k, 250k, 125k, 1M, 100k, 83.3k, 50k, 800k, 33.3k, 20k, 10k), listens up to a second, and stops at the first rate with 20 clean frames; **Try every rate** takes the best instead. **Use this bitrate** puts the rate into the connect bar. Devices without a listen-only mode are refused, because trying wrong rates on them would send error flags onto the bus. Something else on the bus has to acknowledge frames, or the senders only repeat their first frame.

The demo device runs at 500 kbit/s. Open it at another rate to see what a wrong bitrate looks like: only stuff and form errors, and the receive error counter climbing to error-passive.

## Filter syntax

Type into the Filter box; it applies to Trace and Per ID (the recording gets every frame, unless **Record only** is set in the Recording tab).

| Term | Meaning |
|---|---|
| `123`, `7DF` | 11-bit ID (up to 3 digits, or up to `7FF`) |
| `18FEF100` | 29-bit ID (8 digits) |
| `100-1FF` | ID range |
| `!7DF`, `!100-1FF` | Hide these IDs |
| `classic`, `fd`, `xl`, `lin`, `rtr`, `err` | Frame kinds |
| `std`, `ext` | 11-bit or 29-bit IDs |
| `rx`, `tx` | Direction |
| `ch2` | Channel |
| `data=11..33` | Payload starts with these bytes; `..` matches any byte |

Terms of the same kind are alternatives; different kinds must all match. `fd classic 100-1FF !123 rx` shows received Classic and FD frames with IDs 100–1FF except 123.

## Signal databases: DBC, LDF, ARXML, KCD and SYM

**DBC…** loads a DBC file, an LDF (LIN description file), an AUTOSAR system description (ARXML), a Kayak definition (KCD) or a PCAN symbol file (SYM); load several and a frame is looked up in each in turn. The files are reloaded at the next start, and loading the same file again picks up your edits. **✕** unloads them all. `samples/demo.dbc` (also copied next to the app) describes the demo device's traffic.

- **Trace** and **Per ID** show the message name and the decoded signals.
- **Signals** lists every signal seen, with its value, raw value, value-table text and when it last changed. Tick **Plot** to draw it.
- **Panels** shows signals as gauges, numeric displays, bars or XY plots (one signal against another over the last seconds, such as throttle against engine speed). Pick the kind and a `Message.Signal`, then **Add panel**; set each gauge's range and title on the panel. The layout is kept in `%APPDATA%\CANbusToolBox\panels.json` for the next start.
- **Plot** draws the ticked signals one lane each, over the last 5 s to 5 min or everything kept (50,000 values per signal). Hover for the values at a moment; Pause freezes the view.
- **Export signals…** (in the Signals tab) writes the decoded signals of every frame in the trace to a file; **Export from a log file…** does the same for a log without opening it. Pick **All signals** or **Plotted signals**. Formats: CSV with a column per signal and a row per frame (empty where a frame does not carry the signal, or the last value with **Fill gaps** ticked); CSV with a row per value (time, channel, message, signal, value, unit, value name); or MF4 with a channel group per message, for asammdf, MATLAB or CANape. Times are in seconds, as in the trace, or from the first frame of a log. With several channels each column starts with its channel number, such as `2:EngineData.EngineSpeed [rpm]`.
- In the transmit list, pick a message and press **Add from DBC**, then type physical values (or value-table texts such as `Drive`) in the signal editor beside the list. The frame is encoded for you, and a cyclic row picks up the change on its next send.

Supported: Intel and Motorola signals, signed and float signals, value tables, comments and attributes, simple and extended multiplexing, CAN FD messages, and J1939 messages, which are matched by PGN whatever the priority and source address.

**J1939** (beside **DBC…**) adds a built-in list of common J1939 parameter groups, such as EEC1, ETC1, EBC1, CCVS, ET1, EFL/P1, LFE, VEP1, AMB, IC1, HOURS, VD, DD and TSC1, with their parameters' scaling, units and the `Not available`/`Error` values. It is added after the files already loaded, so a J1939 DBC still wins. The DM1/DM2 results then name each SPN (`SPN 110 Engine Coolant Temperature, FMI 0 (above normal, most severe)`), and the CLI takes `--dbc j1939`.

ARXML, KCD and SYM files decode like DBC files but are not edited in the DBC tab; `cantoolbox convert system.arxml system.dbc` writes one as a DBC file to edit, keeping cycle times, CAN FD and start values as DBC attributes. A `.xml` file is recognised by its content. `samples/demo.arxml`, `samples/demo.kcd` and `samples/demo.sym` describe the same messages as `demo.dbc`.

- **ARXML** (AUTOSAR 4): every CAN cluster's frames, with their I-PDUs (plain, network management, multiplexed and secured) and I-signals. Scaling, value texts and units come from the compu methods: identical, linear, text table and the mixes of these. Signedness and floats come from the base types. Initial values, cycle times, descriptions, and the sending and receiving ECUs are kept. Not read: container PDUs, end-to-end protection, AUTOSAR 3 files, and LIN, FlexRay and Ethernet clusters. Only one file is read, so a reference to another file is reported.
- **KCD**: nodes, every bus's messages, notes, label sets and label groups, signed and float values, multiplexing and intervals.
- **SYM** (format 5 and 6): enums, shared signals, variables, multiplexed symbols (one section per multiplexor value), ID ranges, CAN FD types, lengths, cycle times, `/d:` start values and comments.

Big-endian bit positions are read as cantools reads them: AUTOSAR gives the least significant bit, KCD and SYM the most significant bit counted from bit 7 of byte 0. Anything that cannot be read is skipped with a warning, and the status bar shows the first one.

LDF files (LIN 1.3 to 2.2A) work the same way for LIN frames: their frames and diagnostic frames become messages shown as `LIN 20`, with each signal's scale, offset, unit and value names from its encoding type. A frame uses the classic checksum when the cluster is LIN 1.x or its publisher's `LIN_protocol` is 1.x. Schedule tables appear in the transmit list's toolbar: **Add schedule** adds a row per slot (the whole frame when the master publishes it, a header when a slave answers, and node-configuration commands such as AssignNAD or FreeFormat as master requests), with the slot time as the delay. Then **▶ Run sequence** with Repeat 0 makes the app the LIN master. `samples/ctb-demo.ldf` describes the **Virtual: LIN demo** device. Not read: signal groups, dynamic frames, and the payload of event-triggered frames.

## Reverse engineering

For a bus without a DBC file: find which bits carry what, name them, and save the result as a DBC.

- **Bits** is a sniffer: every ID with its bytes lit up while they change. Select an ID to see each bit as a grid (a row per byte, bit 7 on the left): its value, a heat map of how often it changed, and a blue frame when it changed in the last second. Hover a bit for its change count, when it last changed and the DBC signals that cover it. **Notch** ignores every bit that has changed so far (counters, checksums, sensor noise); then press the button, open the door or turn the switch, and only its bits light up. **Changing only** lists just the IDs that still change. In **Per ID**, **Show bits** opens the selected ID here.
- Select bits in the grid (click one, Shift+click another) to read their raw value, then **Define signal from selected bits…** to start a DBC signal over them.
- **DBC** edits loaded DBC files: add, change and remove messages (ID, size, sender, cycle time, comment) and signals (start bit, length, byte order, sign, float type, factor, offset, range, unit, multiplexing, value descriptions, comment). Each change takes effect at once in the trace, Signals and Plot tabs; **Save** writes the file (● marks unsaved changes, and closing the app asks before dropping them). **New DBC…** creates an empty file. The layout beside the signal list colours the message's bits by signal over the latest payload and outlines the bits the form describes; select bits there and **Use selected bits** to put them into the form. Defining a signal from the Bits, Per ID or Compare tab adds the message to the selected file when it has none for that ID. LDF files cannot be edited.
- **Compare** reads two logs, A (without the action) and B (with it), and lists by ID what tells them apart: IDs in one log only, bits that change in one log but not the other, bits constant in both but at different values, and different cycle times or lengths. Select an ID to see its bits coloured by how they compare. Record both logs for about the same time: a slow signal can look like it changes only in the longer one. **Ignore channel** matches an ID on any channel.

The DBC writer keeps everything the reader understands (nodes, value tables, senders, comments, attribute definitions and values, value descriptions, float signals, extended multiplexing), writes Windows-1252 unless a text needs UTF-8, and drops what the reader skips (environment variables, signal groups).

## Transmit list

The panel under the trace keeps a list of frames to send, written in the send box syntax below. The list is saved between sessions.

- **Send selected** sends the selected row once (Burst copies back to back).
- **▶ Start cyclic** sends every ticked row on its own cycle, in ms. Editing a row's frame while it runs changes what goes out on the next cycle.
- **▶ Run sequence** sends the ticked rows in list order. Each row's time is the pause after it. **Repeat** sets how many times the sequence runs; 0 means until stopped.
- Rows the connected bus cannot carry (LIN rows on a CAN bus, CAN rows on a LIN bus) are left out, with a note in their Problem column.

## Scripts

The **Scripts** tab runs C# scripts against the connected bus. Scripts are `.csx` files in `Documents\CANbusToolBox\Scripts`; examples are added the first time (and new ones after an update; deleted examples are not added again). Pick one and press **▶ Run** (F5); several can run at once. **■ Stop** (Shift+F5) stops the selected one. The console below shows what scripts print and their errors; double-click an error to jump to its line. The **C# >** line runs code right away and keeps variables between lines, for example `Send("123#11")` or `Signal("Speed")`.

```csharp
// Answer a request, using a DBC for the reply
OnFrame(0x7DF, request => Send("VehicleSpeed", new { Speed = 50, Gear = 3 }));

// Send a message every 10 ms with a counter and a checksum
var engine = Message("EngineData");
int counter = 0;
Every(10, () =>
{
    engine["EngineSpeed"] = 2000 + 1000 * Math.Sin(Now);
    engine["AliveCounter"] = counter++ & 0x0F;
    engine.Data[7] = (byte)(engine.Data.Take(7).Sum(b => b) ^ 0xFF);
    Send(engine);
});
```

| Member | What it does |
|---|---|
| `Print(value)` | Writes to the console |
| `Send(frame)`, `Send("123#11")`, `Send(message)`, `Send("Name", new { Signal = 1 })` | Queues a frame; frames go out in order |
| `await SendAsync(frame)` | Sends and waits until the adapter has it |
| `Message("Name")` | A DBC message to fill in: `m["Signal"] = 1.5`, `m.Data[7] = …`, `m.Id = …` |
| `OnFrame(handler)`, `OnFrame(0x123, handler)` | Called for received frames (not the ones you send) |
| `OnMessage("Name", m => …)` | Called with the decoded message: `m["Signal"]`, `m.Has(…)`, `m.Text(…)` |
| `Signal("Message.Signal")` | The latest value received, or null |
| `Every(ms, action)`, `After(ms, action)` | Timers; `.Cancel()` stops one |
| `await Delay(ms)` | Waits without blocking handlers and timers |
| `Now`, `Stopping`, `Stop()`, `IsConnected`, `Dbc` | Seconds since start, a token cancelled on stop, stop yourself, bus state, the DBC files |
| `OpenUds(0x7E0, 0x7E8, log: true)` | A UDS client: `await uds.ReadDataAsync(0xF190)`, `StartSessionAsync(3)`, `UnlockAsync(1, SeedKey("Demo"))`, `ReadDtcsAsync()`, `RoutineAsync(…)`, `DownloadAsync(address, bytes)`, `UploadAsync(address, size)`, `RequestAsync(Bytes("22 F1 90"))`. `log: true` prints every exchange |
| `OpenIsoTp(0x7E0, 0x7E8)` | A bare ISO-TP connection: `await tp.SendAsync(bytes)`, `await tp.ReceiveAsync(TimeSpan.FromSeconds(1))`. Also takes `IsoTpOptions` for block size, STmin, FD, padding |
| `OpenObd()` | An OBD-II client: `ReadVinAsync()`, `ReadPidAsync(0x0C)`, `ReadDtcsAsync(3)` |
| `LoadDiagnostics("engine.diag")` | Names from a `.diag` file: `names.Decode(0x0100, data)[0].Value`, `names.DtcText(dtc.Code)`, `names.Encode(0x0100, "812.5")` |
| `SeedKey("name")`, `LoadFirmware(path)`, `new UdsFlasher(uds).FlashAsync(image, options)` | Seed→key algorithms by name, firmware files, and the whole flash sequence |
| `Hex(bytes)`, `Bytes("22 F1 90")` | Bytes to and from hex text |

Connections opened with `OpenUds`, `OpenIsoTp` and `OpenObd` last until the script ends. A negative response throws `UdsNegativeResponseException` (with `.Code`); catch it to go on.

A script ends when its code has run and it has no handlers or timers left, when it calls `Stop()`, when you stop it, or when it throws. A loop with no `await` in it cannot be stopped until the app closes.

### Test sequences

A script becomes a test sequence with `Test` blocks. Each test passes or fails on its own: a failed check, a wait that times out or an exception fails that test, and the script goes on with the next. In the app the console shows `PASS` and `FAIL` lines; on the command line, `cantoolbox test` writes JUnit and HTML reports and sets the exit code. [samples/demo-tests.csx](samples/demo-tests.csx) tests the demo bus.

```csharp
await Test("ECU reports its VIN", async () =>
{
    byte[] vin = await OpenUds().ReadDataAsync(0xF190);
    CheckEqual("CTBDEMO0123456789", Encoding.ASCII.GetString(vin), "VIN");
});

await Test("OBD speed answers", async () =>
{
    var answer = WaitForFrame(0x7E8, 500); // start waiting before sending what it answers
    Send("7DF#02010D5555555555");
    CheckEqual((byte)0x41, (await answer).Data.Span[1], "service");
});
```

| Member | What it does |
|---|---|
| `await Test("name", async () => …)` | Runs one test and records whether it passed; returns true when it did |
| `Check(condition, "what")` | Fails the test when the condition is false |
| `CheckRange(value, min, max, "what")`, `CheckEqual(expected, actual, "what")` | Fails the test with both values in the message |
| `await WaitForFrame(0x7E8, ms)`, `WaitForFrame(f => …, ms)` | The next received frame with that ID (or that matches); fails the test when none comes in time |
| `await WaitForSignal("Speed", v => v > 50, ms)` | Waits until a received signal meets the condition, and returns its value |

## Command line

`cantoolbox` does the main jobs without the window, for bench PCs and CI. It uses the same adapters, log formats, triggers and scripts as the app. Build it with the solution; it is in `src/CanToolBox.Cli/bin/<configuration>/net10.0/`.

```powershell
cantoolbox devices
cantoolbox record --device virtual:demo -o trace.blf --duration 10m --split-min 1
cantoolbox record --device pcan:usb1 --bitrate 250k -o fault.mf4 --start err --pre 5 --stop err --post 2 --rearm
cantoolbox convert trace.asc trace.blf
cantoolbox convert system.arxml system.dbc
cantoolbox export trace.mf4 signals.csv --dbc powertrain.dbc
cantoolbox replay trace.blf --device slcan:COM5 --bitrate 500k --speed 2
cantoolbox run blink.csx --device virtual:demo --dbc samples\demo.dbc
cantoolbox test samples\demo-tests.csx --device virtual:demo --dbc samples\demo.dbc --junit results.xml --html results.html
cantoolbox detect-bitrate --device pcan:usb1
cantoolbox health trace.blf --bitrate 250k --errors 20 --csv health.csv
cantoolbox health --device virtual:demo --duration 1m --fail-on-errors
cantoolbox uds --device virtual:demo --names samples\demo-ecu.diag --read "Engine speed" --read F190 --dtcs
cantoolbox doip-discover
cantoolbox doip 192.168.0.10 --target 1001 "10 03" "22 F1 90" "19 02 FF"
cantoolbox doip-gateway --verbose
cantoolbox doip-gateway --device pcan:usb1 --bitrate 500k --route 1001=7E0:7E8 --address 0.0.0.0
cantoolbox xcp --device virtual:demo --a2l samples\demo-xcp.a2l --read IdleSpeedTarget --write IdleSpeedTarget=900 --measure EngineSpeed,CoolantTemp --duration 10s --csv daq.csv
cantoolbox serve --device virtual:demo --dbc samples\demo.dbc --socketcand-port 29536
cantoolbox mcp --device virtual:demo --dbc samples\demo.dbc
```

| Command | What it does |
|---|---|
| `devices` | Lists each adapter's devices as `adapter:id`, the text `--device` takes |
| `record` | Records until Ctrl+C, `--duration` or the stop trigger. Takes the Recording tab's settings: `--filter`, `--start`, `--stop`, `--pre`, `--post`, `--rearm`, `--split-mb`, `--split-min` |
| `convert IN OUT` | Converts between BLF, MF4, ASC, TRC, CSV and candump, keeping times and the start time; `--filter` keeps some frames only. Also writes an ARXML, KCD or SYM file as a DBC file |
| `export IN OUT` | Decodes a log's signals with `--dbc` files to CSV (a column per signal, or `--long` for a row per value) or MF4 |
| `replay LOG` | Sends a log onto a bus with its timing; `--speed`, `--loop`, `--filter`, `--duration` |
| `run SCRIPT` | Runs a script as the Scripts tab does, until it ends, Ctrl+C or `--timeout` |
| `test SCRIPT` | Runs a test sequence; `--junit` and `--html` write reports, `--timeout` (default 10 min) limits the run |
| `detect-bitrate` | Finds the bus's bitrate by listening (listen-only) at each standard rate; `--rates 500k,250k` tries only those, `--listen` sets the time per rate, `--all` tries every rate. Exit code 1 when no rate fits |
| `health [LOG]` | Bus health of a log, or of a live bus with `--device` until `--duration` or Ctrl+C: error frames by type and position, load, error counters and states. `--errors N` lists the last N error frames, `--csv` writes the one-second history, `--fail-on-errors` exits with 1 after any error frame, error-passive or bus-off |
| `doip-discover` | Vehicle identification over UDP 13400: every network's broadcast and this PC, or `--address` only; `--vin` asks for one VIN. Prints each entity's logical address, VIN, EID, status and power mode. Exit code 1 when none answers |
| `uds [REQUEST …]` | Sends UDS requests (hex) to an ECU over ISO-TP (`--tx`, `--rx`: 7E0 and 7E8 by default), then reads each `--read DID` and, with `--dtcs`, the trouble codes. `--names FILE` decodes the answers with a `.diag` file and lets `--read` take names. Exit code 1 after a negative answer or a timeout |
| `doip HOST [REQUEST …]` | Connects to a DoIP entity (`host` or `host:port`), activates routing (`--tester`, default 0E80; `--activation`) and sends each request (hex) to `--target` (default: the entity itself), printing the answers; `--names`, `--read` and `--dtcs` work as for `uds`. Exit code 1 after a negative answer or a timeout, 3 when the connection or routing is refused |
| `doip-gateway` | Runs a DoIP gateway until `--duration` or Ctrl+C: the demo ECU behind it, or a real bus with `--device` and one `--route LOGICAL=REQ:RESP` per ECU (normal addressing). Listens on 127.0.0.1:13400 unless `--address` and `--port` say otherwise |
| `xcp` | Measurement and calibration with `--a2l`: `--list` what the A2L has, `--read NAME`, `--write NAME=VALUE` (`V,V,…` for a block, curve or map; text for ASCII or a value-table entry), `--measure A,B` by DAQ on `--event` (or `--poll 100ms`) until `--duration` or Ctrl+C, with `--csv`. XCP on CAN, or `--ccp`; the CAN IDs come from the A2L or `--cro`/`--dto`/`--station`. Exit code 1 when a read or write is refused |
| `serve` | Serves the integration API (HTTP, WebSocket and MCP, and socketcand with `--socketcand-port`) on 127.0.0.1 until `--duration` or Ctrl+C; see *Integration API* |
| `mcp` | The MCP server on stdin and stdout, for AI assistants that start it themselves; see *Integration API* |

`--device` takes `adapter:id` from `devices` (`virtual:demo`, `slcan:COM5`, `pcan:…`), part of a device's name, a `socketcand://host/can0` or `cannelloni://host` URL, or a log file, which then plays as the bus (`--playback-speed 0` for as fast as possible). The bus options are `--bitrate` (500k by default, 19.2k on LIN), `--fd`, `--data-bitrate` and `--listen-only`. `run`, `test` and `record` load DBC and LDF files with `--dbc`, given once per file; `run` and `test` record the bus with `--log FILE`. `cantoolbox COMMAND --help` lists every option.

Exit codes: 0 done (and every test passed), 1 a test or the script failed, 2 a mistake on the command line, 3 something could not be done (no such device, a file that cannot be read).

## Diagnostics

The **Diagnostics** tab talks to ECUs. Connect to **Virtual: demo traffic** to try it without a car: that device has a demo ECU that answers everything below.

- **UDS over ISO-TP**: set the request and response IDs (7E0/7E8 by default; 29-bit and CAN FD if the channel has FD on). Then start a session, reset the ECU, unlock a security level, read one or more DIDs (`F190 F18C`), write a DID (hex bytes, `"text"` in quotes, or `=VALUE` by the loaded names), read and clear DTCs, start a routine and read its results, or send any request as hex bytes. **Tester present** keeps a session open by sending `3E 80` every 2 s. BS and STmin are what we ask the ECU for when it sends us long answers. **Addressing** is Normal (the CAN ID alone), Extended (every frame starts with the receiver's address: the ECU's going out, the tester's coming back, as BMW-style 6F1/6xx buses use) or Mixed (every frame starts with the same address extension both ways). The demo device's body controller uses extended addressing: request ID 6F1, response ID 640, ECU address 40, tester address F1.
- **Names** for one ECU's data identifiers, trouble codes and routines come from a `.diag` text file (**Load…**, or `--names` on the command line); see *Diagnostic names* below.
- **OBD-II**: the VIN, supported PIDs, one PID or all of them decoded, stored/pending/permanent DTCs, clearing them, and the freeze frame. Requests go to 7DF and every ECU that answers on 7E8–7EF is listed.
- **J1939**: claim our address, ask every node for its address claim, request DM1/DM2 from one node or all (`FF`), and clear DM2 with DM3. The table on the right keeps each node's NAME and latest DM1. Trouble codes show the SPN's name from the built-in J1939 list, and the FMI's meaning.

Every request and response is in the log at the bottom right, with negative responses spelled out.

### Diagnostic names

A `.diag` file is plain text that says what an ECU's data identifiers hold and what its trouble codes mean. With one loaded, the Diagnostics tab lists the identifiers by name, **Read all DIDs** reads every one, and answers show as `0100 Engine speed  812.5 rpm` and `P0301-00  Cylinder 1 misfire detected` instead of bytes. The app loads the file again at the next start; **✕** unloads it.

```
ecu "Demo engine ECU"
did 0100 "Engine speed" u16 factor 0.25 unit "rpm"
did F190 "VIN" ascii 17
did 0300 "Variant coding"
  field "Cruise control" u1 at 0.0 values 0="off" 1="on"
  field "Language" u8 at 1 values 0="English" 1="German" 2="French"
  field "Coding version" u16 le
dtc P0301-00 "Cylinder 1 misfire detected"
dtc U0100 "Lost communication with the engine controller"   # every failure type
routine 0202 "Self test"
```

- **Types:** `u1`–`u64`, `s1`–`s64`, `f32`, `f64`, `ascii`, `bcd` and `hex` (these three with a number of bytes, or to the end of the record). Numbers are big-endian unless `le`, and the value is raw × `factor` + `offset`.
- **Place:** fields follow one another. `at 2` starts one at byte 2; `at 2.3` puts its lowest bit at bit 3 of byte 2, where bit 0 is the least significant.
- **Writing:** for an identifier with one value, type `=30.5`, `=on` or `=GARAGE0002` in the write box; the value is checked against the type's range. Identifiers with several values are written as bytes.

A mistake in the file is reported with its line number. One file describes one ECU and one is loaded at a time. ODX and PDX files are not read. `samples/demo-ecu.diag` describes the demo ECU.

### UDS over DoIP

**Transport: DoIP (Ethernet)** sends the UDS requests and the flashing over Diagnostics over IP (ISO 13400) instead of ISO-TP on the bus, as most cars since about 2018 are flashed. Type the entity's address (`192.168.0.10`, or `host:port` when the port is not 13400), our tester address (0E80 by default) and the ECU's logical address, then **Connect**: the app opens TCP, activates routing and answers the entity's alive checks. **Discover** asks every network and this PC for vehicle identification and lists the entities that answer; pick one to use its address. OBD-II and J1939 stay on the bus.

**Start demo gateway** runs a DoIP gateway on this PC (127.0.0.1) with the demo ECU behind it on its own virtual CAN bus: 1000 is the gateway itself (TesterPresent, sessions and DIDs F186, F190, F197), 1001 the engine ECU and 1002 the body controller. No bus connection is needed. Scripts reach DoIP with `await OpenDoIpAsync("192.168.0.10", 0x1001)`, or `await ConnectDoIpAsync(host)` and `OpenUds(address)` for several ECUs on one connection.

**Flash (UDS download)** writes a firmware file into an ECU. It reads Intel HEX (`.hex`), Motorola S-records (`.s19`, `.s28`, `.s37`, `.srec`, `.mot`) and binaries (`.bin`, placed at the address you give). The sequence:
1. Extended session, then the programming session.
2. Unlock with the level and seed→key algorithm above.
3. For each segment: run the erase routine (FF00, with the segment's address and size), then RequestDownload, TransferData blocks as large as the ECU allows, and RequestTransferExit. A block that gets no answer is sent again with the same counter.
4. Optionally read each segment back with RequestUpload and compare.
5. Run the check routine (FF01), then reset the ECU.

Clear the erase or check routine box to skip that step. **Stop** cancels between requests. **Upload to file…** reads memory into a `.bin` file; start the session and unlock first if the ECU needs it. The demo ECU has 192 KB of flash at 0x10000–0x3FFFF and refuses what a real one would: the wrong session, locked, writing into sectors that were not erased, a wrong block counter.

Seed→key algorithms: the demo ECU's is first in the list. For a real ECU, build a .NET DLL that references `CanToolBox.Diagnostics` and has a public class implementing `ISeedKeyAlgorithm`, then put it in `Documents\CANbusToolBox\SeedKey` and restart the app:

```csharp
public sealed class MyEcuKey : CanToolBox.Diagnostics.ISeedKeyAlgorithm
{
    public string Name => "My ECU";
    public byte[] ComputeKey(byte level, ReadOnlySpan<byte> seed) => /* your algorithm */ seed.ToArray();
}
```

## Measurement and calibration (XCP and CCP)

The **XCP/CCP** tab measures and tunes an ECU by name, as CANape and INCA do, with the ECU's A2L file (ASAM MCD-2 MC). Connect to a bus, load the A2L with **A2L…**, check the protocol and CAN IDs (taken from the A2L's `XCP_ON_CAN` or `ASAP1B_CCP` part) and **Connect**: the app reads every value. Type a new value and **Write**: the limits are checked, the value is converted to the ECU's number, written, and read back. Tick **Measure** for values to watch, pick a DAQ event (or polling) and **▶ Start**: the ECU sends them by DAQ and the Value column follows.

- **XCP on CAN** (1.x): CONNECT, SET_MTA, UPLOAD and DOWNLOAD, and dynamic DAQ (FREE_DAQ, ALLOC_DAQ/ODT/ODT_ENTRY, WRITE_DAQ, SET_DAQ_LIST_MODE, START_STOP). Intel or Motorola byte order, as the ECU says on connecting; byte addressing only.
- **CCP 2.1**: CONNECT by station address, SET_MTA, UPLOAD and DNLOAD, and DAQ list 0 (GET_DAQ_SIZE, SET_DAQ_PTR, WRITE_DAQ, START_STOP).
- **A2L**: measurements (with arrays and `READ_WRITE`), characteristics of kind VALUE, VAL_BLK, ASCII, and CURVE and MAP with fixed or shared axes, conversions IDENTICAL, LINEAR, RAT_FUNC (the linear form) and TAB_VERB, byte order, events and the CAN IDs. Curves and maps whose axis points are stored with the values, and other conversions, are listed but not converted or not read.

**Virtual: demo traffic** has a demo ECU that answers XCP on 7F0/7F1 and CCP on 6E0/6E1 (station 39), and `samples/demo-xcp.a2l` describes it: engine speed, coolant temperature, gear and a counter to measure; an idle speed target, a warm-up factor, a fan curve, rev limits, a map and a name to tune.

The command line does the same with `cantoolbox xcp`, and scripts with `OpenXcpAsync`:

```csharp
var ecu = await OpenXcpAsync(@"samples\demo-xcp.a2l");      // or ccp: true
Print((await ecu.ReadAsync("CoolantTemp")).Text);
await ecu.WriteAsync("IdleSpeedTarget", [900]);
ecu.Sample += (_, s) => Print(s.Values[0].Text);
Print(await ecu.StartAsync(["EngineSpeed"], eventChannel: 0));
await Task.Delay(2000);
await ecu.StopAsync();
```

## CANopen
The **CANopen** tab is a small CANopen master. Connect to **Virtual: demo traffic** to try it: that bus has a demo node 5 (its EDS is `samples/ctb-demo-io.eds`, loaded by itself on the demo device).

- The node table fills from boot-ups and heartbeats, with each node's NMT state. Send NMT commands to one node or all (node 0), and SYNC.
- **EDS…** loads an EDS or DCF that names the objects and their types. Read or write one object by expedited or segmented SDO, or **Read all** objects the EDS lists. Aborts are shown with their meaning.
- **Read mapping from node** asks the node for its TPDO mappings; after that, received PDOs are decoded into values with names.
- Emergencies (EMCY) are logged with their error code's meaning.

On the demo node, start it with NMT, then send `205#FF` (RPDO1, all outputs on) to see an emergency.

## LIN

LIN frames are their own frame type. Use a PEAK PLIN-USB (PLIN driver and PLinApi.dll), or **Virtual: LIN demo**, which runs a schedule of three frames and answers diagnostic requests on 3C/3D. LIN devices offer the LIN baud rates and start at 19,200. As master the app sends headers and frames; with **Listen only** a PLIN joins as a slave and only listens. Error rows say what went wrong (no response, checksum, parity, …).

## Network bridges (Linux SocketCAN)

Type a URL in the **Network bridge** box on the toolbar and press **Add**; it then appears in the device list and is kept for next time. **Forget** removes the selected bridge.

- `socketcand://host[:29536]/can0` connects to a [socketcand](https://github.com/linux-can/socketcand) server in raw mode. Classic CAN only, no remote frames. Servers on the local network that send beacons are listed by themselves.
- `cannelloni://host[:20000][?local=20000]` exchanges UDP packets with [cannelloni](https://github.com/mguentner/cannelloni). Classic CAN and CAN FD.

The bitrate is set on the Linux side; the bridge cannot change it.

## Integration API, MCP and socketcand

Other programs on the same PC can use the tool box while it runs: scripts in Python or PowerShell, test benches, AI assistants and other CAN tools. In the app, open the **Integration** tab and press **Start**; it then starts with the app until you press **Stop**, and the status bar shows how many clients are connected. Without the window, `cantoolbox serve` does the same with its own channels.

- **HTTP and WebSocket** at `http://127.0.0.1:47800/api/v1`. `GET /openapi/v1.json` describes every call.
- **MCP** at `http://127.0.0.1:47800/mcp`, for AI assistants such as Claude.
- **socketcand** on a port of your choice (29536 is usual): python-can, SavvyCAN and other socketcand clients see channel 1 as `can0`, channel 2 as `can1` and so on. Classic CAN in raw mode.

Only this PC can connect: the server listens on 127.0.0.1 and [::1] only, refuses requests for other host names and from web pages on other sites, and wants a token. The token is made the first time and kept in `%APPDATA%\CANbusToolBox\api-token` (**Copy token** in the tab; **New token** replaces it). Send it as `Authorization: Bearer TOKEN`, or as `?access_token=TOKEN` on a WebSocket. socketcand has no token, so it is off unless you turn it on.

What clients may do is set in the tab (`--permission` on the command line):

| Permission | Clients may |
|---|---|
| Observe | Read: status, devices, channels, frames, per-ID traffic, signal values, databases, bus health, recordings |
| Transmit (default) | Also send frames and messages, read-only UDS requests and OBD-II, XCP reads |
| Control | Also open and close channels, load databases, record, run scripts, XCP writes, and UDS session, security access and routine requests |

Clients may open only the devices on the allowed list (`virtual:*` unless you change it; `--allow` on the command line) and those you opened yourself. Requests that reset, erase or program an ECU (UDS 11, 14, 2E, 34–38, 3D) are never sent through the API. Clients together may send up to 1000 frames and 50 requests a second. The **Integration** tab lists what clients did.

```powershell
$h = @{ Authorization = "Bearer $(Get-Content $env:APPDATA\CANbusToolBox\api-token)" }
Invoke-RestMethod http://127.0.0.1:47800/api/v1/status -Headers $h
Invoke-RestMethod "http://127.0.0.1:47800/api/v1/signals?names=EngineSpeed" -Headers $h
Invoke-RestMethod http://127.0.0.1:47800/api/v1/channels/1/frames -Method Post -Headers $h -ContentType application/json -Body '{"frame":"123#1122"}'
```

| Call | What it does |
|---|---|
| `GET status`, `devices`, `channels` | What is open and what could be |
| `POST channels` `{"device":"pcan:usb1","bitrate":500000}`, `DELETE channels/{ch}` | Opens or closes a channel |
| `POST channels/{ch}/frames` `{"frames":["123#11","18FF0001#0102"]}` | Sends frames, in send box syntax |
| `POST channels/{ch}/messages/{name}` `{"signals":{"State":"Running"}}` | Sends a message encoded from signal values |
| `GET frames?since=SEQ&filter=0C0&limit=500` | Frames from the trace; pass the last `seq` back as `since` for the next ones |
| `GET traffic`, `GET signals?names=A,B`, `POST decode` | Per-ID statistics, latest signal values, decoding a frame |
| `GET/POST/DELETE databases`, `GET databases/messages?search=` | Signal databases |
| `POST uds`, `GET uds/names`, `POST channels/{ch}/obd/{pid}` | UDS requests, with `decoded` values when a `.diag` file is loaded (in the app, or `--names`); what that file names; OBD-II PIDs |
| `GET/POST/DELETE recording`, `GET health/{ch}` | Recording to a file; bus health |
| `POST xcp`, `GET/PUT xcp/{s}/values/{name}` | XCP and CCP with an A2L file |
| `POST scripts`, `GET/DELETE scripts/{id}` | Runs a script, reads its output, stops it |
| WebSocket `stream/frames?filter=`, `stream/signals?names=` | Live frames or signal values, in batches every 50 ms |

Errors come back as [problem details](https://www.rfc-editor.org/rfc/rfc9457) with the usual status codes (400 a mistake in the request, 403 not allowed, 404 no such channel, 409 not now, 429 too fast, 504 no answer from the ECU). `samples/api-demo.py` and `samples/api-demo.ps1` try the main calls.

### MCP for AI assistants

The MCP server offers the same operations as tools: `get_status`, `get_recent_frames`, `get_message_stats`, `get_signal_values`, `decode_frame`, `describe_message`, `j1939_lookup`, `bus_health`, `summarize_log`, `send_frames`, `send_message`, `uds_request`, `list_diagnostic_names`, `obd_read`, `xcp_read`, `run_script` and more. Tools that only read are marked as such, so an assistant can ask you before any that act on the bus. To add the running app or `serve` to Claude Code (the tab's **Copy Claude Code command** copies this line with the token in it):

```powershell
claude mcp add --transport http cantoolbox http://127.0.0.1:47800/mcp --header "Authorization: Bearer TOKEN"
```

Assistants that start their MCP servers themselves run `cantoolbox mcp`, which talks MCP on stdin and stdout with its own channels and no token:

```powershell
claude mcp add cantoolbox -- cantoolbox mcp --device virtual:demo --dbc C:\path\to\demo.dbc
```

For Claude Desktop, in `claude_desktop_config.json`:

```json
{
  "mcpServers": {
    "cantoolbox": {
      "command": "C:\\path\\to\\cantoolbox.exe",
      "args": ["mcp", "--device", "virtual:demo", "--dbc", "C:\\path\\to\\demo.dbc", "--permission", "observe"]
    }
  }
}
```

### socketcand clients

```python
import can
with can.Bus(interface="socketcand", host="127.0.0.1", port=29536, channel="can0") as bus:
    print(bus.recv(timeout=2))
    bus.send(can.Message(arbitration_id=0x123, data=[1, 2], is_extended_id=False))
```

In SavvyCAN, add a connection of type socketcand to 127.0.0.1 on the same port. Frames a client sends are sent on the channel with the API's permission rules (they need Transmit) and are not sent back to that client.

## Supported hardware

| Adapter | How it is found | Notes |
|---|---|---|
| Jhoinrch RH-02 PRO / RH-02 Plus, CANable 2.x | USB ID `16D0:117E` → "CANable 2.0 FD / RH-02 PRO on COMx" | CAN FD at 2 or 5 Mbit/s data rate. The firmware never answers commands, so a wrong setting cannot be reported. No timestamps and no error frames. After bus-off, disconnect and connect again. 750 kbit/s is left out because the firmware's timing for it is wrong. |
| USBtin | USB ID `04D8:000A` | Classic CAN only |
| Other SLCAN (Lawicel) serial adapters | Listed as "SLCAN? <device name>" | Classic CAN only; pick the right port, since every serial port is listed |
| candleLight, CANable with candleLight firmware, other gs_usb devices | WinUSB interface of a gs_usb device | No extra driver (Windows binds WinUSB itself). CAN FD if the firmware supports it, hardware timestamps, bus errors, termination. One channel per device at a time. |
| PEAK PCAN-USB, PCAN-USB FD, PCAN-USB Pro (FD) | PCAN-Basic | Install PEAK's driver; PCANBasic.dll comes with it. Classic and FD. |
| Kvaser | CANlib | Install Kvaser's driver (canlib32.dll). Classic and FD. |
| PEAK PLIN-USB | PLIN-API | Install PEAK's PLIN driver; PLinApi.dll comes with it. LIN master or slave. |
| socketcand / cannelloni on Linux | URL added by hand, or socketcand beacons | See *Network bridges* |
| Vector VN16xx and others | XL Driver Library | Install Vector's driver and vxlapi64.dll. Without init access (another application owns the channel), it joins at the bus's own bitrate. |

If a vendor's library is missing, that adapter is skipped and the status bar says which ones.
The PEAK (PCAN and PLIN), Kvaser, Vector and gs_usb adapters have not yet been tested with real hardware, nor the bridges with real socketcand or cannelloni servers.

## Layout

| Project | What it holds |
|---|---|
| `src/CanToolBox.Core` | Frame model, adapter interface, dispatcher, trace buffer, filters, per-ID statistics, bit activity and log comparison, bus load, error frame decoding, bus health history, bitrate detection, replay timing, periodic transmit and sequences, hardware clock mapping, bit timing, candump text, LIN protected IDs and checksums |
| `src/CanToolBox.Adapters.Virtual` | In-process virtual buses, the demo traffic generator, the demo ECU's and CANopen node's bus node, the LIN demo, the demo DoIP gateway |
| `src/CanToolBox.Adapters.Slcan` | SLCAN / Lawicel serial adapters (CANable, USBtin, …) |
| `src/CanToolBox.Adapters.GsUsb` | candleLight / gs_usb over WinUSB |
| `src/CanToolBox.Adapters.Pcan` | PEAK PCAN-Basic |
| `src/CanToolBox.Adapters.Kvaser` | Kvaser CANlib |
| `src/CanToolBox.Adapters.Vector` | Vector XL Driver Library |
| `src/CanToolBox.Adapters.Network` | socketcand and cannelloni bridges to Linux SocketCAN |
| `src/CanToolBox.Adapters.Plin` | PEAK PLIN-USB (LIN) |
| `src/CanToolBox.Dbc` | DBC, LDF, ARXML, KCD and SYM readers, the built-in J1939 database, DBC writer and edits, signal decoding and encoding, signal history for plots |
| `src/CanToolBox.Diagnostics` | ISO-TP, DoIP (client, discovery and gateway), UDS client and flashing (HEX/S-record/binary firmware), OBD-II client, J1939 node and DM1/DM2, A2L reader, XCP and CCP masters, seed-key plug-ins, the demo ECU and the demo XCP/CCP ECU, CANopen master, EDS reader and demo node |
| `src/CanToolBox.Scripting` | C# script runner (Roslyn), script API with test blocks and checks, JUnit and HTML test reports, script library and examples |
| `src/CanToolBox.Logging` | Log readers and writers (BLF, MF4, ASC, TRC, CSV, candump), recorder with triggers and file splitting, signal export, log playback device |
| `src/CanToolBox.Integration` | The operations the integration API offers, with permissions and limits, over the app's channels or channels of its own |
| `src/CanToolBox.Integration.Server` | The HTTP, WebSocket, MCP and socketcand servers and the access token |
| `src/CanToolBox.App` | WPF user interface |
| `src/CanToolBox.Cli` | The `cantoolbox` command line: devices, record, convert, export, replay, run, test, detect-bitrate, health, doip-discover, doip, doip-gateway, xcp, serve and mcp |
| `tests/CanToolBox.Tests` | xUnit tests |
| `samples` | `demo.dbc` for the demo device (`demo.arxml`, `demo.kcd` and `demo.sym` hold the same), `demo-ecu.diag` with names for its UDS data and trouble codes, `ctb-demo-io.eds` for its CANopen node, `ctb-demo.ldf` for the LIN demo, `api-demo.py` and `api-demo.ps1` for the integration API |

## Send box syntax

The same as Linux `cansend`: `123#DEADBEEF` (11-bit ID), `1F334455#11` (8 hex digits = 29-bit ID), `123#R` (remote frame), `123##1AABB` (CAN FD; the digit after `##` is flags: 1 = bit-rate switch, 2 = ESI).

CAN XL in the can-utils form `45123#81:07:12345678#112233` (VCID 45, priority ID 123, flags, SDU type, acceptance field, data). LIN: `L12#0102` (enhanced checksum), `L12#0102_c` (classic checksum), `L20#R` (header only; a slave answers).

## License

Copyright © 2026 Fredric Feldman

CANbus Tool Box is free software: you can redistribute it and/or modify it under the terms of the GNU General Public License as published by the Free Software Foundation, either version 3 of the License, or (at your option) any later version. It is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY; see [LICENSE](LICENSE) for the full text.

The NuGet packages it uses (AvalonEdit, CommunityToolkit.Mvvm, Roslyn scripting, System.IO.Ports, System.Management) are under the MIT license. Hardware vendor drivers (PEAK, Kvaser, Vector) are not part of this project; they are installed separately and loaded at run time.
