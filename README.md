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
- **Record…** writes everything received and sent to a log until you press it again. The file extension picks the format.
- **Open log…** shows a log in the Trace and Per ID tabs, with times from the start of the log. Disconnect first.
- **Replay to bus…** sends a log onto the connected bus with its original spacing, at the speed in the Speed box, once or looping. Frames the bus cannot carry (error frames, or FD/XL when not enabled) are left out.
- The **Log file playback…** device plays a log as if it were a live bus, so filters, Per ID, bus load and recording all work on it.

| Format | Extension | Read | Write | Notes |
|---|---|---|---|---|
| Vector BLF | `.blf` | ✓ | ✓ | CAN, CAN FD and error frames; compressed |
| Vector ASC | `.asc` | ✓ | ✓ | Reads hex and decimal, absolute and relative timestamps, symbolic names |
| PEAK TRC | `.trc` | ✓ (1.x, 2.x) | ✓ (2.1) | |
| CSV | `.csv` | ✓ | ✓ | One row per frame; the only format that keeps CAN XL frames |
| candump | `.log` | ✓ | ✓ | `candump -L` format; channel 1 is `can0` |

## Filter syntax

Type into the Filter box; it applies to Trace and Per ID (the recording always gets every frame).

| Term | Meaning |
|---|---|
| `123`, `7DF` | 11-bit ID (up to 3 digits, or up to `7FF`) |
| `18FEF100` | 29-bit ID (8 digits) |
| `100-1FF` | ID range |
| `!7DF`, `!100-1FF` | Hide these IDs |
| `classic`, `fd`, `xl`, `rtr`, `err` | Frame kinds |
| `std`, `ext` | 11-bit or 29-bit IDs |
| `rx`, `tx` | Direction |
| `ch2` | Channel |
| `data=11..33` | Payload starts with these bytes; `..` matches any byte |

Terms of the same kind are alternatives; different kinds must all match. `fd classic 100-1FF !123 rx` shows received Classic and FD frames with IDs 100–1FF except 123.

## DBC files

**DBC…** loads a DBC file; load several and a frame is looked up in each in turn. The files are reloaded at the next start, and loading the same file again picks up your edits. **✕** unloads them all. `samples/demo.dbc` (also copied next to the app) describes the demo device's traffic.

- **Trace** and **Per ID** show the message name and the decoded signals.
- **Signals** lists every signal seen, with its value, raw value, value-table text and when it last changed. Tick **Plot** to draw it.
- **Plot** draws the ticked signals one lane each, over the last 5 s to 5 min or everything kept (50,000 values per signal). Hover for the values at a moment; Pause freezes the view.
- In the transmit list, pick a message and press **Add from DBC**, then type physical values (or value-table texts such as `Drive`) in the signal editor beside the list. The frame is encoded for you, and a cyclic row picks up the change on its next send.

Supported: Intel and Motorola signals, signed and float signals, value tables, comments and attributes, simple and extended multiplexing, CAN FD messages, and J1939 messages, which are matched by PGN whatever the priority and source address.

## Transmit list

The panel under the trace keeps a list of frames to send, written in the send box syntax below. The list is saved between sessions.

- **Send selected** sends the selected row once (Burst copies back to back).
- **▶ Start cyclic** sends every ticked row on its own cycle, in ms. Editing a row's frame while it runs changes what goes out on the next cycle.
- **▶ Run sequence** sends the ticked rows in list order. Each row's time is the pause after it. **Repeat** sets how many times the sequence runs; 0 means until stopped.

## Scripts

The **Scripts** tab runs C# scripts against the connected bus. Scripts are `.csx` files in `Documents\CANbusToolBox\Scripts`; six examples are added the first time. Pick one and press **▶ Run** (F5); several can run at once. **■ Stop** (Shift+F5) stops the selected one. The console below shows what scripts print and their errors; double-click an error to jump to its line. The **C# >** line runs code right away and keeps variables between lines, for example `Send("123#11")` or `Signal("Speed")`.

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

A script ends when its code has run and it has no handlers or timers left, when it calls `Stop()`, when you stop it, or when it throws. A loop with no `await` in it cannot be stopped until the app closes.

## Supported hardware

| Adapter | How it is found | Notes |
|---|---|---|
| Jhoinrch RH-02 PRO / RH-02 Plus, CANable 2.x | USB ID `16D0:117E` → "CANable 2.0 FD / RH-02 PRO on COMx" | CAN FD at 2 or 5 Mbit/s data rate. The firmware never answers commands, so a wrong setting cannot be reported. No timestamps and no error frames. After bus-off, disconnect and connect again. 750 kbit/s is left out because the firmware's timing for it is wrong. |
| USBtin | USB ID `04D8:000A` | Classic CAN only |
| Other SLCAN (Lawicel) serial adapters | Listed as "SLCAN? <device name>" | Classic CAN only; pick the right port, since every serial port is listed |
| candleLight, CANable with candleLight firmware, other gs_usb devices | WinUSB interface of a gs_usb device | No extra driver (Windows binds WinUSB itself). CAN FD if the firmware supports it, hardware timestamps, bus errors, termination. One channel per device at a time. |
| PEAK PCAN-USB, PCAN-USB FD, PCAN-USB Pro (FD) | PCAN-Basic | Install PEAK's driver; PCANBasic.dll comes with it. Classic and FD. |
| Kvaser | CANlib | Install Kvaser's driver (canlib32.dll). Classic and FD. |
| Vector VN16xx and others | XL Driver Library | Install Vector's driver and vxlapi64.dll. Without init access (another application owns the channel), it joins at the bus's own bitrate. |

If a vendor's library is missing, that adapter is skipped and the status bar says which ones.
The PEAK, Kvaser, Vector and gs_usb adapters have not yet been tested with real hardware.

## Layout

| Project | What it holds |
|---|---|
| `src/CanToolBox.Core` | Frame model, adapter interface, dispatcher, trace buffer, filters, per-ID statistics, bus load, replay timing, periodic transmit and sequences, hardware clock mapping, bit timing, candump text |
| `src/CanToolBox.Adapters.Virtual` | In-process virtual buses and the demo traffic generator |
| `src/CanToolBox.Adapters.Slcan` | SLCAN / Lawicel serial adapters (CANable, USBtin, …) |
| `src/CanToolBox.Adapters.GsUsb` | candleLight / gs_usb over WinUSB |
| `src/CanToolBox.Adapters.Pcan` | PEAK PCAN-Basic |
| `src/CanToolBox.Adapters.Kvaser` | Kvaser CANlib |
| `src/CanToolBox.Adapters.Vector` | Vector XL Driver Library |
| `src/CanToolBox.Dbc` | DBC parser, signal decoding and encoding, signal history for plots |
| `src/CanToolBox.Scripting` | C# script runner (Roslyn), script API, script library and examples |
| `src/CanToolBox.Logging` | Log readers and writers (BLF, ASC, TRC, CSV, candump), recorder, log playback device |
| `src/CanToolBox.App` | WPF user interface |
| `tests/CanToolBox.Tests` | xUnit tests |
| `samples` | `demo.dbc` for the demo device |

## Send box syntax

The same as Linux `cansend`: `123#DEADBEEF` (11-bit ID), `1F334455#11` (8 hex digits = 29-bit ID), `123#R` (remote frame), `123##1AABB` (CAN FD; the digit after `##` is flags: 1 = bit-rate switch, 2 = ESI).
