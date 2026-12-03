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

## Supported hardware

| Adapter | How it is found | Notes |
|---|---|---|
| Jhoinrch RH-02 PRO / RH-02 Plus, CANable 2.x | USB ID `16D0:117E` → "CANable 2.0 FD / RH-02 PRO on COMx" | CAN FD at 2 or 5 Mbit/s data rate. The firmware never answers commands, so a wrong setting cannot be reported. No timestamps and no error frames. After bus-off, disconnect and connect again. 750 kbit/s is left out because the firmware's timing for it is wrong. |
| USBtin | USB ID `04D8:000A` | Classic CAN only |
| Other SLCAN (Lawicel) serial adapters | Listed as "SLCAN? <device name>" | Classic CAN only; pick the right port, since every serial port is listed |

## Layout

| Project | What it holds |
|---|---|
| `src/CanToolBox.Core` | Frame model, adapter interface, dispatcher, trace buffer, filters, per-ID statistics, bus load, replay timing, bit timing, candump text |
| `src/CanToolBox.Adapters.Virtual` | In-process virtual buses and the demo traffic generator |
| `src/CanToolBox.Adapters.Slcan` | SLCAN / Lawicel serial adapters (CANable, USBtin, …) |
| `src/CanToolBox.Logging` | Log readers and writers (BLF, ASC, TRC, CSV, candump), recorder, log playback device |
| `src/CanToolBox.App` | WPF user interface |
| `tests/CanToolBox.Tests` | xUnit tests |

## Send box syntax

The same as Linux `cansend`: `123#DEADBEEF` (11-bit ID), `1F334455#11` (8 hex digits = 29-bit ID), `123#R` (remote frame), `123##1AABB` (CAN FD; the digit after `##` is flags: 1 = bit-rate switch, 2 = ESI).
