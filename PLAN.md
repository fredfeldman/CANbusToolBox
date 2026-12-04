# CANbus Tool Box — Plan

Status: draft, 2026-12-03. Nothing is built yet.

## Decisions so far

| Topic | Decision |
|---|---|
| Stack | C# / .NET 10 (LTS), WPF desktop app on Windows |
| Adapters | SLCAN/USB-serial, PEAK PCAN-USB, Kvaser, Vector, candleLight (gs_usb), SocketCAN |
| First-version features | Live monitor + logging, DBC decoding, transmit/scripting, diagnostics (UDS/OBD-II) |
| Bus types | Eventually every CAN version: Classic CAN 2.0A/B, CAN FD and CAN XL, plus the protocols that run on CAN (J1939, CANopen, ISO-TP) |

Why WPF over WinUI: it is mature, has fast virtualized grids, and works well with high-rate plotting libraries such as ScottPlot. Its main gap compared with WinUI is styling, which matters little for a tool like this.

## Architecture

The design rule: **the core knows nothing about the UI or any vendor**. Every adapter plugs in behind one interface, and the app talks only to that interface.

```
CanToolBox.sln
├─ src/
│  ├─ CanToolBox.Core            Frame model, IBusAdapter, channels, timestamps, filters, bus statistics
│  ├─ CanToolBox.Adapters.Virtual   Loopback and simulated bus (for tests and demos without hardware)
│  ├─ CanToolBox.Adapters.Slcan     Lawicel/SLCAN over a serial port (CANable, USBtin, …)
│  ├─ CanToolBox.Adapters.Pcan      PCAN-Basic API (P/Invoke)
│  ├─ CanToolBox.Adapters.Kvaser    CANlib (P/Invoke)
│  ├─ CanToolBox.Adapters.Vector    XL Driver Library (P/Invoke)
│  ├─ CanToolBox.Adapters.GsUsb     candleLight/gs_usb firmware through WinUSB
│  ├─ CanToolBox.Adapters.Network   socketcand / cannelloni bridges to Linux SocketCAN
│  ├─ CanToolBox.Adapters.Plin      PEAK PLIN-USB LIN interfaces (PLIN-API, P/Invoke)
│  ├─ CanToolBox.Logging         Read/write ASC, BLF, TRC, CSV, candump .log and ASAM MF4
│  ├─ CanToolBox.Database        DBC parser and signal codec (ARXML/KCD/SYM later)
│  ├─ CanToolBox.Diagnostics     ISO-TP (ISO 15765-2, including FD), UDS (ISO 14229), OBD-II (SAE J1979), J1939 (address claim, TP, DMs), CANopen master and EDS
│  ├─ CanToolBox.Scripting       C# scripting through Roslyn, against a small scripting API
│  └─ CanToolBox.App             WPF UI (MVVM, CommunityToolkit.Mvvm)
└─ tests/                        xUnit; most tests run against the Virtual adapter
```

### Frame model (decide this once, before writing any adapter)

Design the frame model for CAN XL now, even though XL arrives last, so that adding it later does not mean refactoring every adapter and log format.

- `CanFrame`: channel, direction (Rx/Tx/TxEcho), hardware timestamp (ns) plus host timestamp, `FrameFormat` (Classic / FD / XL), ID (11-bit, 29-bit, or 11-bit priority for XL), flags (RTR, BRS, ESI, error frame), DLC with the real data length, and the payload as `ReadOnlyMemory<byte>`: 8 bytes for Classic, 64 for FD, up to 2048 for XL.
- XL-only fields: SDT, VCID, acceptance field (AF), SEC.
- Pool payload buffers. At 8 Mbit/s FD, a busy channel carries tens of thousands of frames a second.

### Adapter interface

- `IBusAdapter`: enumerate devices → open a channel with a `BusConfig` (nominal and data bit timing, sample points, listen-only, termination where supported) → `IAsyncEnumerable<CanFrame>` for receive, `TrySend` for transmit, error/state events (error-active, error-passive, bus-off, TEC/REC).
- A capabilities object (FD? XL? hardware timestamps? listen-only? how many channels?) so the UI greys out what a device cannot do.
- Bit timing: accept either a bitrate plus sample point or the raw segment values, and compute the segments per adapter clock.

### Data flow and performance

- Each adapter has a receive thread → a `System.Threading.Channels` queue → a dispatcher that fans out to the logger, the trace store, the DBC decoder and scripts.
- The UI never sees individual frames. It takes snapshots at about 30 Hz. The trace is a ring buffer with a virtualized grid; the per-ID view is a dictionary of last frame, count and cycle time.
- The logger writes on its own thread so a slow disk never drops frames.

## Phases

Each phase ends with something usable.

**Phase 0 — Foundation** ✅ done 2026-12-03
Solution skeleton, frame model, `IBusAdapter`, Virtual adapter, SLCAN adapter (the cheapest hardware, and easy to debug), a bare trace window. CI build and tests.

What exists: `CanToolBox.Core` (CanFrame for Classic/FD/XL, DLC maths, candump text syntax, bit-timing calculator, BusConfig, IBusAdapter/IBusChannel, BusChannelBase, FrameDispatcher, TraceBuffer), `Adapters.Virtual` (shared in-process bus plus a demo ECU generating Classic, J1939, FD and XL traffic), `Adapters.Slcan` (Lawicel protocol with the CANable 2.0 FD extension), a WPF trace window with connect/send/pause/clear, and 77 xUnit tests including a fake SLCAN device. CI workflow in `.github/workflows/build.yml`.

Still to check against hardware: SLCAN on a real CANable/USBtin (only tested against the fake device), and the FD `Yn` data-bitrate codes, which follow the CANable 2.0 firmware and may differ on other SLCAN FD firmwares.

**Phase 1 — Monitor and logging** ✅ done 2026-12-03
Trace view and per-ID view, ID/data filters, bus load and error counters, record and replay for ASC, BLF, TRC, CSV and candump. Replay into the Virtual adapter or out onto a real bus.

What exists: in Core, `FrameFilter` (filter text syntax), `MessageStatistics` (per-ID count, cycle times, data changes), `BusLoadMeter` with exact bit counts (stuff bits and CRC for Classic, FD's fixed stuff bits), and `FrameReplayer` (original spacing at any speed, loop, filter; 1 ms timer resolution plus a short spin). A new `CanToolBox.Logging` project reads and writes BLF (zlib containers), ASC, TRC 2.1 (reads 1.x and 2.x), CSV and candump; `LogRecorder` writes on a background queue, and `LogPlaybackAdapter` plays a log as a live bus. The app has Trace and Per ID tabs, a filter box, Record, Open log, Replay to bus with speed and loop, the "Log file playback…" device, and Rx/Tx/error counts, rate and bus load in the status bar. 135 tests; checked end to end in the app through UI Automation (record BLF, open it, play it as a device, replay onto a virtual bus).

Known limits: only CSV keeps CAN XL frames; BLF, ASC, TRC and candump leave them out, and the app says how many. Error frames are left out of TRC and candump. Bus load counts only channel 1 for now. Still untested with real hardware.

**Phase 2 — Transmit and the vendor adapters** ✅ done 2026-12-03 (code complete; no vendor hardware tested)
PCAN, Kvaser, Vector and gs_usb adapters. Transmit list, periodic messages, burst/sequence send. CAN FD through the whole path: UI, logs and adapters.

What exists: four new adapter projects. `Adapters.Pcan` uses PCANBasic.dll for classic and FD (80 MHz FD timing string, BTR0/BTR1 for classic) and gets error frames and echo. `Adapters.Kvaser` uses canlib32.dll and turns TXACK into Tx echo. `Adapters.Vector` uses vxlapi64.dll (XL API v3 for classic, v4 for FD) and checks for init access: without it, it joins at the bus's own bitrate. `Adapters.GsUsb` drives candleLight and other gs_usb devices directly over WinUSB with no extra driver, including FD, hardware timestamps, termination and bus errors. Each vendor DLL loads lazily, so a missing driver only hides that adapter, and the status bar names what is missing. Core gained `HardwareClock`, which maps device timestamps onto the host clock (unwraps 32-bit counters, never stamps a frame later than it arrived), `PeriodicTransmitter` (one timing thread, bursts, trigger counts, frames that change while running), `TransmitSequence`, and bit timing with a bitrate tolerance for rates such as 83.333k. The app has a transmit list: send once, cyclic per row, or run the rows as a sequence with repeat. The list is saved in `%APPDATA%\CANbusToolBox\transmit.json`. 176 tests. Checked in the app through UI Automation on a virtual bus: cyclic 100 ms rows measured 100.0 ms on average, a sequence ran, and the list was saved on close.

Known limits: PEAK, Kvaser, Vector and gs_usb have only been tested against their struct layouts and conversions, never against a real device or driver. Some Kvaser canlib constants (status and capability bits, `canReadErrorCounters`) are from memory and need checking against canlib.h. gs_usb opens one channel per device at a time. Rows sent by a sequence do not add to that row's Sent count; the status bar Tx count is right.

**Phase 3 — DBC** ✅ done 2026-12-03
DBC parser: multiplexed signals, value tables, FD frames, extended multiplexing, J1939 PGNs. Decoded-signal view, signal plots, signal-based transmit (edit physical values; the tool encodes the frame).

What exists: a new `CanToolBox.Dbc` project. `DbcParser` reads nodes, messages, signals (Intel and Motorola, signed, IEEE float via `SIG_VALTYPE_`), value tables, comments, attributes with their defaults (ENUM values become their names), simple and extended multiplexing (`SG_MUL_VAL_` with ranges and nested switches), CAN FD messages (`VFrameFormat`, `CANFD_BRS`), J1939 messages (`ProtocolType` or `J1939PG`; matched by PGN whatever the priority and source address), `GenMsgCycleTime` and `GenSigStartValue`. Files are read as UTF-8 when they are valid UTF-8, otherwise Windows-1252. Lines it cannot use become warnings and the rest is still read. `DbcMessage.Decode` and `Encode` honour multiplexing; `DbcSet` holds several files; `SignalHistory` keeps up to 50,000 samples per signal for plotting. `J1939Id` (in Core) splits and builds 29-bit IDs. In the app: DBC… loads files (remembered between sessions; loading the same file again reloads it); the Trace and Per ID views have Name and Signals columns; a Signals tab lists every decoded signal with value, raw value, value-table text and time; a Plot tab draws ticked signals in stacked lanes with a time window, hover readout and pause; the transmit list has Add from DBC and a signal editor that accepts numbers or value-table texts and re-encodes the frame (multiplexed pages switch as the multiplexor changes). `samples/demo.dbc` describes the demo device's traffic, which gained a multiplexed message. 195 tests. Checked end to end in the app through UI Automation: decoding, the J1939 match, plotting, editing a multiplexed message and sending it.

Known limits: no DBC writer yet. Signals with the same message seen from several J1939 source addresses share one history. Environment variables, signal groups and signal types are skipped. Checksums and alive counters are not filled in automatically (that waits for scripting in Phase 4).

**Phase 4 — Scripting** ✅ done 2026-12-03
Roslyn C# scripts with `OnFrame`, timers, send, and DBC-aware signal access. A script console and a script library.

What exists: a new `CanToolBox.Scripting` project on Roslyn scripting (Microsoft.CodeAnalysis.CSharp.Scripting 5.12). Each script runs on its own thread with its own synchronization context, so its code, frame handlers, timers and `await` continuations run one at a time and need no locks. The script API: `Print`, `Send` (frame, cansend text, DBC message, or message name plus values), `SendAsync`, `Message` (a DBC message to fill in, with `Data` for checksums), `OnFrame` (all or one ID; received frames only, so a script cannot loop on its own frames), `OnMessage` (decoded), `Signal("Message.Signal")`, `Every`, `After`, `await Delay`, `Now`, `Stopping`, `Stop`, `Dbc`, `IsConnected`. A script ends when it calls Stop, is stopped, throws (the console names the line), or when its code is done and it has no handlers or timers left. Frames it queued still go out when it finishes or stops itself; frames for handlers beyond 10,000 waiting are dropped and counted. `ScriptLibrary` keeps scripts as .csx files in Documents\CANbusToolBox\Scripts and adds six examples once. In the app, a Scripts tab has the library, an AvalonEdit editor with C# highlighting (Ctrl+S, F5, Shift+F5), Check/Run/Stop, several scripts running at once, and a console that shows output and errors (double-click an error to go to its line) and runs C# typed into it, keeping variables between lines. Core's precise wait now uses a high-resolution waitable timer, which also tightens cyclic transmit and replay on a busy machine. 206 tests. Checked in the app through UI Automation: examples, the console line, a compile error, and a runtime error with its line.

Known limits: a script stuck in a loop with no `await` cannot be stopped; it keeps its thread until the app closes, and the console says so. Each run loads a new compiled assembly that stays in memory until the app closes (Roslyn scripting cannot unload). The editor has no IntelliSense.

**Phase 5 — Diagnostics** ✅ done 2026-12-03
ISO-TP (flow control, FD frames, configurable STmin/BS), a UDS client (sessions, security access with plug-in seed→key, read/write DID, read DTCs, routine control, flashing later), OBD-II (PIDs, DTCs, freeze frame, VIN), J1939 (address claim, TP/BAM, DM1/DM2).

What exists: a new `CanToolBox.Diagnostics` project (ISO-TP and J1939 transport live here too, not in a separate Transport project). `IsoTpChannel` does ISO 15765-2 normal addressing on 11- or 29-bit IDs: single, first, consecutive and flow-control frames; block size and STmin in both directions (sub-millisecond STmin values included); WAIT and overflow; padding; timeouts; and CAN FD with up to 64-byte frames, the single-frame length escape and the 32-bit first-frame length for messages over 4095 bytes. `UdsClient` sends a request and waits for its response, following responsePending (0x78) and turning 0x7F answers into exceptions with the NRC's name: sessions (with the P2/P2* the ECU announces), ECU reset, tester present, security access, read and write DIDs, DTCs by status mask, clear DTCs, routine control, and raw requests. Seed→key algorithms implement `ISeedKeyAlgorithm`; three are built in, and DLLs in Documents\CANbusToolBox\SeedKey are loaded as plug-ins. `ObdClient` asks 7DF and gathers answers from every ECU on 7E8–7EF, with flow control for long answers: supported PIDs, 19 decoded PIDs, freeze frame, stored/pending/permanent DTCs, clear, VIN. `J1939Node` claims an address (lower NAME wins), answers address-claim requests, keeps a table of claimed addresses, sends and receives up to 1785 bytes by BAM or RTS/CTS, and requests DM1/DM2/DM3; `J1939Dm` parses and builds DM1/DM2 with lamps and SPN/FMI/OC. The "Virtual: demo traffic" device now also has a `DemoEcu` on its bus: UDS on 7E0/7E8 (session timeout after 5 s, security level 1, a writable DID, a 300-byte DID, three DTCs, a routine that answers "pending" first), OBD-II for an engine and a transmission ECU, and J1939 at address 0 (DM1 every second by BAM, DM2/DM3, the VIN by RTS/CTS). The app's new Diagnostics tab has UDS, OBD-II and J1939 sections, a results table, a J1939 node table with live DM1s, and a log of every request and response. 224 tests, many against the demo ECU on a virtual bus. Checked in the app through UI Automation, Classic and FD.

Added after Phase 6 (2026-12-03): **flashing and diagnostics in scripts.** `UdsClient` has RequestDownload, RequestUpload, TransferData (with retries after a timeout), RequestTransferExit and ReadMemoryByAddress, and `DownloadAsync`/`UploadAsync` for a whole transfer. `FirmwareImage` reads Intel HEX, S-records and binaries, and `UdsFlasher` runs the usual sequence: sessions, unlock, erase routine, download, read back, check routine, reset. The demo ECU has 192 KB of flash in 4 KB sectors for it. The Diagnostics tab has a Flash section with progress and an Upload to file. Scripts get `OpenUds`, `OpenIsoTp`, `OpenObd`, `SeedKey` and `LoadFirmware`, and two new example scripts. 293 tests. Checked in the app: a 20 KB HEX file flashed and read back into the demo ECU, then uploaded to a file that matches the original.

Also added (2026-12-03): **extended and mixed ISO-TP addressing** (an address byte first in every frame, single frames of 6 bytes, FD escapes one byte shorter, frames for other addresses ignored), chosen in the Diagnostics tab and usable from scripts through `IsoTpOptions`. The demo device has a body controller on 6F1/640 with extended addressing (ECU 40, tester F1). 307 tests, several against it.

Known limits: flashing has no compressed or encrypted transfers (the data format is sent as given, but the data is not packed), no ECU-specific steps beyond the two routines, and no resuming after a break. ISO-TP has no 29-bit normal-fixed addressing helper (the IDs are typed by hand). OBD requests go out as Classic frames. The J1939 node does not pick a new address after losing a claim, does not send the acknowledgement PGN, and handles one transfer at a time per peer.

**Phase 6 — The rest of "all CAN"** ✅ done 2026-12-03
CAN XL (once there is an adapter to test against, since few support it so far), CANopen (NMT, SDO, PDO, EDS import), LIN on adapters that carry it, MF4 logging, network bridges to Linux SocketCAN.

What exists: **LIN** is a frame format of its own (`FrameFormat.Lin`): data frames with classic or enhanced checksum, headers (a master request with no response yet) and LIN error frames (no response, checksum, parity, sync, bit, incomplete). `LinBus` has protected IDs and both checksums; 3C/3D always use classic. Channels refuse LIN frames on a CAN device and CAN frames on a LIN device. The new `Adapters.Plin` project drives PEAK PLIN-USB through PLinApi.dll (master mode, or slave mode when listen-only; every ID set to subscriber with automatic length), and the virtual adapter has a "Virtual: LIN demo" device: a 30 ms schedule (light command, a 4-byte sensor, a switch with classic checksum), headers answered by the demo slaves, a no-response error for unknown IDs, and a node at NAD 0A that answers ReadByIdentifier on 3C/3D. The send box takes `L12#0102`, `L12#0102_c` (classic checksum) and `L20#R` (header only). **CAN XL** gained the can-utils text form (`45123#81:07:12345678#112233`) in the send box and candump logs. **MF4**: `Mf4LogWriter` writes ASAM MDF 4.1 bus logging (CAN_DataFrame, CAN_RemoteFrame, CAN_ErrorFrame and the LIN groups, one unsorted data block, the file marked unfinished until it closes), and `Mf4LogReader` reads that and also sorted files, DZ (zipped), DL/HL lists and VLSD data bytes; MF4 is now the second format in the save dialog. **Network bridges**: the new `Adapters.Network` project connects to socketcand (`socketcand://host[:29536]/can0`, raw mode over TCP, beacons on UDP 42000 add servers by themselves) and cannelloni (`cannelloni://host[:20000][?local=port]`, UDP, Classic and FD). Bridges are added from the toolbar and kept in settings. **CANopen**: `CanOpenMaster` sends NMT and SYNC, keeps a node table from boot-ups and heartbeats, decodes EMCY, reads and writes objects by expedited or segmented SDO (with toggle checks and abort codes), reads TPDO mappings and decodes PDOs. `ObjectDictionary` reads EDS files (CiA 306, `$NODEID`, octal and hex numbers). The "Virtual: demo traffic" device now also has a CANopen node 5 (`DemoCanOpenNode`, its EDS in `samples/ctb-demo-io.eds`) with boot-up, heartbeats, NMT, an SDO server, TPDO1 on a timer or SYNC, and RPDO1 driving its outputs (all outputs on raises an EMCY). The app has a CANopen tab. CSV keeps LIN frames; ASC, BLF and TRC leave them out. 280 tests. Checked in the app through UI Automation: CANopen SDO read/write, read all (33 objects), NMT, live PDOs, EMCY, the LIN demo at 19,200 baud, adding a cannelloni bridge, and recording the demo to MF4 (866 frames) and opening the file again.

Known limits: CAN XL still has no hardware adapter; only the virtual bus, text form, CSV and candump carry it, and MF4 leaves it out. socketcand bridges are Classic CAN only and cannot send remote frames; no bridge can set the remote bus's bitrate. PLIN has not been tested with hardware. LIN is not written to ASC, BLF or TRC.

Also added after Phase 6 (2026-12-03): **LDF import.** `LdfParser` reads LIN 1.3–2.2A description files into the DBC model: frames and diagnostic frames become `DbcMessage`s marked `IsLin` (matched only by LIN frames), signals become little-endian signals with the scale, offset, unit and value names of their encoding types, and the checksum model follows the cluster's and each publisher's `LIN_protocol`. Schedule tables become `LinScheduleTable`s whose slots are ready frames: whole frames the master publishes, headers for slave frames, and master requests for AssignNAD, SaveConfiguration, AssignFrameIdRange, ConditionalChangeNAD, DataDump and FreeFormat. The app loads `.ldf` through DBC…, decodes LIN in Trace, Signals and Plot, and adds a schedule to the transmit list to run as LIN master; rows that do not suit the bus are left out of a sequence. `samples/ctb-demo.ldf` describes the virtual LIN demo. Checked in the app: the demo's signals decode live, and the ReadSensorId schedule got the sensor's answer. Not read: signal groups, dynamic frames, event-triggered frame payloads, LIN 2.0 AssignFrameId. MF4 files have not yet been checked with asammdf or Vector tools. CANopen has no SDO block transfer, LSS or node guarding, and the master does not write PDO mappings.

## Notes on adapters

- **SocketCAN** is Linux-only and WPF is Windows-only, so the Windows app reaches it over the network (socketcand or cannelloni). A headless Linux build of the core could come later.
- **candleLight** is reached on Windows directly through gs_usb over WinUSB, without SocketCAN.
- **PEAK, Kvaser and Vector** each need that vendor's driver installed, and in some cases their redistributable DLL. Load each vendor library lazily, so a missing driver hides that adapter instead of crashing the app.
- **BLF** is a proprietary Vector format. python-can's reader/writer is a good reference.

## Open questions

1. Project name and namespace: keep "CANbus Tool Box"?
2. License: decided, GPL-3.0-or-later (see LICENSE).
3. Which hardware is on your bench right now? That decides the test order after SLCAN.
4. Plotting library: ScottPlot (recommended, fast, MIT) or LiveCharts2?
5. Single-window MDI or dockable panes (AvalonDock)? I recommend dockable panes.
6. Should the UI eventually run cross-platform (Avalonia instead of WPF)? This is cheap to decide now and expensive later.
