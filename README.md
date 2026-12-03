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

## Supported hardware

| Adapter | How it is found | Notes |
|---|---|---|
| Jhoinrch RH-02 PRO / RH-02 Plus, CANable 2.x | USB ID `16D0:117E` → "CANable 2.0 FD / RH-02 PRO on COMx" | CAN FD at 2 or 5 Mbit/s data rate. The firmware never answers commands, so a wrong setting cannot be reported. No timestamps and no error frames. After bus-off, disconnect and connect again. 750 kbit/s is left out because the firmware's timing for it is wrong. |
| USBtin | USB ID `04D8:000A` | Classic CAN only |
| Other SLCAN (Lawicel) serial adapters | Listed as "SLCAN? <device name>" | Classic CAN only; pick the right port, since every serial port is listed |

## Layout

| Project | What it holds |
|---|---|
| `src/CanToolBox.Core` | Frame model, adapter interface, dispatcher, trace buffer, bit timing, candump text |
| `src/CanToolBox.Adapters.Virtual` | In-process virtual buses and the demo traffic generator |
| `src/CanToolBox.Adapters.Slcan` | SLCAN / Lawicel serial adapters (CANable, USBtin, …) |
| `src/CanToolBox.App` | WPF user interface |
| `tests/CanToolBox.Tests` | xUnit tests |

## Send box syntax

The same as Linux `cansend`: `123#DEADBEEF` (11-bit ID), `1F334455#11` (8 hex digits = 29-bit ID), `123#R` (remote frame), `123##1AABB` (CAN FD; the digit after `##` is flags: 1 = bit-rate switch, 2 = ESI).
