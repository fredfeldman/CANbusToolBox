# CANbus Tool Box — Plan

Status: phases 0–6 done; 0.1.0 released 2026-12-04. Phase 7 (hardening, from the code review below) mostly done 2026-12-05; phases 8–16 done 2026-12-05 to 2026-12-14; 0.2.0 released 2026-12-16; Phase 17 (F15, diagnostic names) done 2026-12-20; 0.3.0 released 2026-12-25. Next the open Phase 7 points and the rest of the feature backlog.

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

## Code review (2026-12-05)

A full read-through of every project after the 0.1.0 release, split into five areas (core and SLCAN/gs_usb/virtual adapters; vendor and network adapters; logging and DBC/LDF; diagnostics and scripting; the WPF app). The findings marked ✔ were checked against the code again; findings about vendor APIs marked "header" come from memory of the vendor headers and must be checked against the real header before changing anything. Overall the protocol and format code is careful and mostly right (CAN FD DLCs, CRC and stuff bits, bit timing, ISO-TP, UDS, SDO, J1939 transport, BLF/MF4 layouts, Intel/Motorola signals, P/Invoke struct layouts). The weak spots are lifecycle and threading at the hardware edge, robustness against bad files, crash handling in the app, and parts of the flash workflow.

**Phase 7 — Hardening** (do before more features and before the real-hardware tests)

Status 2026-12-05: items 1–30 are done except the open points below; 398 tests (91 new, in `Phase7*Tests.cs`; the test project now references the app and targets net10.0-windows). Checked in the app: flashing the demo ECU and reading it back (identical, CRC 4F1F25F1), Tester present keeping the session open, the CANopen Stop button, no crash log, settings files untouched. Still open from this list:
- ✔ Vendor values first written from memory were checked on 2026-12-24 against copies of PEAK's PLinApi.h and Vector's vxlapi.h in a public repository (ecubus/EcuBus-Pro): every constant, structure layout and function signature in `PlinNative.cs` and `VectorNative.cs` matches, including the 40-byte `TLINRcvMsg`, the 8192–524288 byte XL V4 receive queue, `XL_CAN_QUEUE_OVERFLOW = 0x100` and the byte-packed XLchannelConfig offsets. Neither adapter has run against a real driver or device yet.
- Item 25: gs_usb still reads with one outstanding 200 ms transfer (no overlapped reads); gs_usb has no device abstraction, so its channel code has no tests.
- Item 26: Kvaser Classic timing still assumes a 16 MHz clock; Vector Classic still ignores user segments (no `xlCanSetChannelParams`).
- Item 21: signal history has a 5-million-sample budget now; since Phase 8 it is also keyed by channel and signal.
- Item 22: the MF4 reader streams and has no 2 GiB limit, but sorts records only within a 65,536-frame window per data group; VLSD bytes and SD chains are still held in memory.
- Item 17: scripts run from the editor unload after the run; code typed into the console does not.
- Item 20: the history refill after a DBC or filter change runs in 4 ms slices on the UI thread, not on a worker.
- J1939 abort reasons 9 and 250 are from memory of J1939-21.

Must fix: can program an ECU wrongly, crash the app or lose data.

1. ✔ **Flasher erases per segment** (`UdsFlasher.cs` ~93-128): segment B's sector erase can wipe the tail of segment A when both share a sector, and verify has already passed for A. Erase all ranges first (rounded to sectors), then write all, then verify.
2. ✔ **TesterPresent keep-alive interrupts transfers** (`DiagnosticsViewModel.Refresh`): the 2 s `3E 80` goes out through a separate ISO-TP channel even while a flash runs, which aborts a multi-frame TransferData at the ECU. Skip it while busy, or send it through the UDS transport.
3. ✔ **Truncated firmware files are accepted** (`Firmware.cs`): Intel HEX without an `01` record and S-records without S7/S8/S9 parse fine. Require the end record; check S5/S6 counts.
4. Flash error paths: a late duplicate `76 n` aborts the next block (skip responses with the previous counter); a check routine without status counts as passed; `85 82`/`28` are not undone when ResetAfter is off; only Stop shows the "ECU may be half-programmed" warning. Block Disconnect while a flash runs.
5. ✔ **No global exception handler** (`App.xaml.cs` is empty): add `DispatcherUnhandledException`, `AppDomain.UnhandledException` and `TaskScheduler.UnobservedTaskException` handlers that log to a crash file and show the error. Widen narrow catches (script library `New`/`List`, LDF hex parsing, seed-key plug-in loading).
6. ✔ **Reader threads are not guarded** (gs_usb, SLCAN, PCAN, Kvaser, Vector, PLIN): an exception from `Publish`/`StatusChanged` on a raw thread ends the process. Wrap each loop body, count failures as AdapterErrors.
7. ✔ **Close frees native handles while still in use** (gs_usb `CloseCoreAsync`; PCAN/Kvaser/Vector ignore a failed `Join(2s)` and dispose anyway): drain in-flight sends and only free after the reader has really stopped (SafeHandle or a reader/writer gate).
8. ✔ **BLF recordings that are not closed cleanly cannot be read** (`BlfLog.cs`): the header is all zeros until Dispose and up to 128 KiB stays in memory. Write a valid provisional header, flush a container about every second, and let the reader accept an unfinished file.
9. **Shutdown order loses recordings** (`MainViewModel.DisposeAsync`, `LogPlaybackAdapter.CloseCoreAsync`): an exception closing the channel skips finishing the recorder. Dispose the recorder first and wrap each step; catch any fault of the replay task.
10. ✔ **Script output queue is unbounded** (`ScriptsViewModel.Write`): `while (true) Print(x);` fills memory. Cap the queue and count dropped lines; trim the console in one step instead of `RemoveAt(0)` per line.
11. ✔ **Bad MF4 files hang or kill the app** (`Mf4Log.cs`): DG/CG/DL chains and `cn_composition` are followed without a visited set; a self-link loops forever or overflows the stack. Track visited offsets, cap depth.
12. **BLF reader on corrupt data**: unchecked `headerSize > objSize`, int overflow on `start + objSize`, unlimited allocation from length fields and unlimited inflate; one bad container silently drops the rest of the file and makes reading quadratic. Bound-check with long arithmetic, cap sizes, resync on the next `LOBJ`.
13. Settings are not written safely (`AppSettings`, `transmit.json`): write to a temp file and replace; keep a `.bak` of an unreadable file instead of overwriting it with defaults; treat null lists as empty.

Check against vendor headers before the first hardware test:

14. **PLIN** `ErrRcvQueueEmpty = 1` (`PlinNative.cs`); PLinApi.h most likely has 3 (1 is errXmtQueueFull). Also confirm the packing of `TLINRcvMsg`. (header)
15. **Vector CAN FD** opens the port with a 1 MiB receive queue (`VectorChannel.cs`); XL V4 most likely allows 8192–524288 bytes, so every FD open would fail. (header)
16. PCAN read loop `continue`s on a bus-state status and can spin at 100 % CPU; PCAN enumeration throws when a device is plugged in between the two calls.

Should fix:

17. Scripts that never reach their first `await` (`while (true) {}`, `Delay(100).Wait()`) leave Run disabled until restart and keep a thread busy. Complete the start task from `End()` and don't tie the command to the script body. Compiled scripts are never unloaded (collectible load context per run).
18. Seed-key DLLs are loaded at start from a user-writable folder with no isolation and a narrow exception filter; load each in its own collectible AssemblyLoadContext, catch everything per DLL.
19. UDS P2 covers the whole multi-frame answer instead of the time to the first frame (long uploads time out).
20. Opening a log races the UI timer, leaving wrong "Last (s)" times; `RebuildRows` and history refill after a DBC or filter change run on the UI thread; resuming after a long pause replays the whole backlog.
21. Signal history keeps 50,000 samples per signal (800 KB each): a large DBC reaches gigabytes. Use a shared budget, or full history only for plotted signals. History is also keyed without the channel.
22. MF4 writer puts everything in one DT block and the reader stops at 2 GiB and loads everything into memory: a one-hour full-load recording can't be opened. Roll DT blocks into a DL list and stream on read.
23. `HardwareClock` only ever moves the offset earlier, so a slow device crystal drifts behind host time without limit (about 180 ms/h at −50 ppm).
24. Bus status events fire once per dropped frame on the producer thread, sometimes under the virtual bus lock. Count with Interlocked and raise status changes coalesced.
25. gs_usb: enumerate/open/send block the caller's thread (run on a worker); short control replies crash enumeration of all devices; echo slots are never freed after bus-off; one outstanding 200 ms read can lose FD frame parts at high load (overlapped reads).
26. Vector: without init access the owner's FD mode and bitrate are not checked or shown; FD receive overflow is not counted; Classic ignores user segments. Kvaser timing assumes a 16 MHz clock.
27. Network bridges: cannelloni spins on a persistent socket error; socketcand has no keepalive and the user is not told the link died.
28. CANopen operations can't be stopped (add Stop); segmented SDO doesn't send an abort on errors and ignores the announced size. OBD ignores `7F xx 78`. J1939 transport has no T1–T3 timeouts or aborts, and a node that lost its claim keeps sending from FE.
29. LDF files are read as UTF-8 only (use the DBC Windows-1252 fallback). MF4 start time ignores the local-time flag. Recorder writers leave the file locked when the final flush fails.
30. Small UI items: Forget bridge stays enabled while connected; device refresh can run twice at once; closing during a connect leaves the device open; glyph buttons (↻ ✕ ↑ ↓) need automation names; ISO-TP STmin waits block a pool thread and ignore Stop; script ISO-TP flow control waits behind the script's send queue.

Tests to add: the App project has no tests at all (view models, settings, trace rows); gs_usb has no channel-level tests (needs a device abstraction); no malformed-file tests for BLF and MF4 (link cycles, huge lengths, corrupt container, unfinished BLF); MF4 reading only tested on our own files (DZ, DL/HL, multiple groups, conversions); no drift test for `HardwareClock`; no tests for close-during-send, writer failure, or playback fault on close.

## Phase 8 — several channels and signal export (2026-12-05)

- **F1, several channels.** Connect becomes Add channel while connected; each channel gets the lowest free number. All channels are shown, recorded, decoded and counted (status bar per channel: bus state, load, TEC/REC, notes). A Channel picker sets the active channel, which Send, Replay, the transmit list, scripts, Diagnostics and CANopen use; Disconnect closes it, Disconnect all closes every one. A log playback must be the only channel. The frame dispatcher can give a sink one channel's frames only (`AddSink(sink, channel)`), so ISO-TP, OBD, J1939, CANopen and script clients ignore other channels; signal history and the Signals tab are per channel and signal.
- **F2, signal export** (`SignalExporter` in CanToolBox.Logging): CSV with a column per signal (optionally filling gaps), CSV with a row per value, or MF4 with one channel group per message (float64 time master and signals, NaN where a multiplexed signal is absent). From the trace in memory or from a log file read twice; all or plotted signals only.
- Limits: one set of DBC/LDF files for all channels; scripts and the transmit list send on the active channel only; ASC and other classic formats still leave LIN frames out when recording.
- 411 tests (13 new in `Phase8Tests.cs`). Checked in the app with the CAN and LIN demo devices together: picker, Ch columns, per-channel status, closing the active channel (fixed: the picker cleared the active channel when its item was removed), Disconnect all, export of the trace to CSV and MF4 and of a recorded log to CSV; settings files untouched.

## Phase 9 — reverse engineering (2026-12-06)

- **F5, Bits tab.** `BitActivity` (Core, a frame sink) keeps per ID and channel the latest payload (up to 64 bytes) and per bit a change count and the time of the last change; Notch marks every bit changed so far as noise, Reset counts starts the counts again. The tab lists IDs with changing bytes highlighted for 1 s (the "now" is the newest frame, so an opened log behaves like a live bus), and the selected ID as a bit grid: value, heat map (log scale against the busiest bit), recent-change frame, notched bits greyed, DBC signals in the tooltip. Bits selected in the grid show their raw value and can become a signal. Per ID has Show bits and Define signal… (buttons and context menu).
- **F6, DBC editing.** `DbcWriter` writes a database back as a DBC file, keeping everything the parser reads; a file read, written and read again is the same (tested on demo.dbc and a file with extended multiplexing, floats, enum/hex/string attributes, multi-line comments, quotes and backslashes). `DbcEdit` adds, replaces and removes messages and signals, checking them first (names, unique IDs, fit in the payload, float lengths, multiplexor rules) and returning a new database, which the app puts in the DBC set in place of the old one, so decoding threads never see a half-edited database. Replacing a signal keeps its place, receivers, attributes and extended multiplexing; renaming a multiplexor takes its signals along. The DBC tab: file picker, Save, New DBC…, message list and form, signal list and form, and a layout grid coloured by signal over the latest payload. Closing with unsaved changes asks Yes/No/Cancel.
- **F17, Compare tab.** `LogComparison` (Core) reads two frame sequences once each, keeping per ID the AND and OR of all payloads, frame counts, lengths and times, and classifies each bit (constant same, constant different, changes only in A, only in B, in both, absent) and each ID (only in A/B, bits differ, timing or length, same). Results by ID with a readable summary ("changes only in B: 1.5 · differs: 2.4 (A 0, B 1)") and a coloured bit grid.
- A shared `BitGrid` control (a ListBox in a byte × bit grid, extended selection) shows the bits in all three tabs; Define signal from any of them opens the DBC tab with the message added and the form filled.
- Limits: LDF files are not editable; the DBC writer drops environment variables, signal groups and signal types (the parser skips them); a DBC edit replaces the database, so plots restart like after loading a file; the compare tab holds no frames, so it shows no values over time.
- 442 tests (31 new in `Phase9Tests.cs`). Checked in the app with the demo device: Per ID → Show bits, the sniffer and heat map, Notch and Changing only, Shift-selecting the CoolantTemp byte (raw 0x82), New DBC…, Define signal (message MSG_0C0 added, form filled), Apply, a refused signal that does not fit, a message added by hand, Save (file checked), Compare of two recorded logs (the sent ID 7AB only in B), the close prompt (Cancel stays, No closes without saving); settings files untouched. Fixed while checking: the bit layout had no room in the DBC tab, and group box titles dropped underscores (WPF access keys).

## Phase 10 — logging triggers (2026-12-07)

- **F3.** `LogRecorder` takes `RecordingOptions`: a record filter, start and stop triggers, pre- and post-trigger time, re-arm, and splitting by size or time. All trigger logic runs on the recorder's writer task, in frame order, so the dispatcher only filters and queues; with triggers every frame is queued, flagged whether it goes into the file. Waiting, it keeps a pre-trigger ring (by frame time, at most 2 million frames); on the start trigger the ring goes into a new file, timed from its first frame. Files open lazily, so a time split on a quiet bus leaves no empty files; a 250 ms tick ends the post-trigger time and closes a file at its split time when no frames arrive. Size comes from the file stream's position, so it lags by the writer's buffer.
- `FrameTrigger`: frame-filter syntax, or `[Message.]Signal op value` with a number (hex allowed) or a value-description name. A signal trigger keeps the DBC databases it was made with, so DBC edits or unloading during a recording change nothing.
- The Recording tab (settings in settings.json under `Recording`) checks what is typed as you type, says what ● Record… will do, shows the state and the files. The status bar shows "armed, waiting for trigger", the current file, or "stopped by trigger".
- Limits: triggers fire on a level, not an edge; no trigger combinations (AND/OR of triggers, counts, "N times within"); no ring-buffer-only mode that keeps the last N minutes without a trigger; time splits follow frame times.
- 462 tests (20 new in `Phase10Tests.cs`). Checked in the app with the demo device: start 7AB with 1 s before, stop 7AC with 0.5 s after, re-arm: two files, each starting 1 s before 7AB and ending 0.5 s after 7AC; a 3 s split with Record only 0C0: three files of 3 s, 0C0 only; a signal trigger (`Speed > 3`) accepted with demo.dbc; settings files restored.

## Phase 11 — command line and test sequences (2026-12-08)

- **F7, `cantoolbox`** (new project `CanToolBox.Cli`, a console app on the same libraries): `devices`, `record`, `convert`, `export`, `replay`, `run` and `test`. `--device` takes `adapter:id` as `devices` lists it, part of a device name, a socketcand/cannelloni URL, or a log file played as the bus. `record` takes the Recording tab's options (filter, start/stop trigger, pre/post time, re-arm, splits, with the same minimum split sizes, now in `RecordingOptions`) and stops at Ctrl+C, `--duration` or the stop trigger. `convert` keeps frame times and the log's start time. `export` uses `SignalExporter`. `replay` uses `FrameReplayer` and `FrameReplayer.CanSendOn` (moved from the app). Options are checked strictly (unknown or repeated options are refused). Exit codes: 0 done, 1 a test or script failed, 2 usage, 3 could not be done.
- **F8, test sequences.** Scripts get `Test("name", body)`, `Check`, `CheckRange`, `CheckEqual`, `WaitForFrame` and `WaitForSignal`. A failed check or a wait that times out throws `TestFailedException`, which fails that test only; other exceptions count as errors. `ScriptRunner.TestResults` collects them; `TestReport` writes JUnit XML (failures and errors apart, a "(script)" case when the script itself broke off) and a stand-alone HTML page. `cantoolbox test` runs a sequence with a time limit (10 min by default) and can record the bus with `--log`. Waits use handlers that remove themselves, so a script still ends on its own when its tests are done. `samples/demo-tests.csx` tests the demo bus; CI runs it.
- Limits: no test sequences in a declarative (non-C#) format, and no test runner tab in the app (tests run in the Scripts tab and print PASS/FAIL); no test setup/teardown or retries; the CLI opens one bus; a frame that arrives before `WaitForFrame` is called is not seen, so start waiting before sending.
- 495 tests (31 new in `Phase11Tests.cs`). Checked from the command line with the demo device: `devices` (lists without opening any port), a 3 s recording, `convert` BLF → ASC with a filter, `export` to CSV, `replay` onto Virtual 1, the sample sequence (5 passed, reports written), a sequence with a failed range check, a timed-out wait and an exception (exit code 1, JUnit counts right), a script that does not compile, and usage mistakes (exit code 2). Not checked: test blocks in the app's Scripts tab.

## Phase 12 — bus diagnostics (2026-12-10)

- **F4, error analysis and bus statistics.** `CanErrorInfo` is one form for an error frame: type (bit, bit 0/1, stuff, form, CRC, ACK, overload, other), position (the SJA1000 capture codes that SocketCAN and PCAN also use, grouped into frame fields), direction and TEC/REC. It travels as an 8-byte payload with a marker byte (0xEC), so it survives every log format; payloads without the marker decode as "unknown". gs_usb and cannelloni (SocketCAN class bits and data), PCAN (type in the ID, direction, position and counters in the data) and Vector (`XL_CAN_ERRC_*`) now send it; Kvaser and the vendor "error frame" flags have no details. `BusHealthMonitor` (an `IFrameSink`) counts error frames by type, field and direction, follows the status (state changes, bus-off and error-passive counts, highest TEC/REC) and keeps a one-second history (load, frames, errors, TEC, REC, worst state) placed by the frames' own timestamps, so it works live (with `Tick`) and on files (with `Finish`). `HealthReport` writes a text summary and the history as CSV. The app's new **Bus health** tab shows the figures, breakdown tables, three charts (`HealthChart`: load, errors/s, TEC/REC with the 96 and 128 lines) and the last 200 errors; the trace shows decoded errors.
- **F9, bitrate auto-detect.** `BitrateDetector` opens the device listen-only at each rate (standard list, or the device's fixed rates), counts clean frames and errors (error frames, or a rising REC when the adapter reports no error frames), stops at the first rate with 20 clean frames or tries them all, and picks the rate with the most frames, errors counting ten times. Devices without listen-only, LIN devices, log playback and network bridges are refused. In the Bus health tab, and as `cantoolbox detect-bitrate`.
- **Virtual bus.** A CAN member opened at another nominal bitrate than the sender gets a stuff or form error frame instead of the frame, and virtual channels keep a receive error counter by ISO 11898-1 (+1 per error, −1 per good frame, back to 120 from passive; warning at 96, passive at 128; still when listen-only). The demo bus runs at 500 kbit/s, so detection can be tested on it.
- **CLI.** `detect-bitrate` and `health` (a log, or `--device` live; `--errors`, `--csv`, `--fail-on-errors`).
- Limits: the data-phase bitrate of CAN FD is not detected, nor are unusual sample points; the virtual bus does not model TEC or bus-off; error positions come only from adapters that report them (gs_usb, cannelloni, PCAN); BLF error objects are written with the payload only (no ECC fields for Vector tools); health load for a log assumes the bitrate given.
- 524 tests (29 new in `Phase12Tests.cs`). Checked from the command line on the demo bus (detect finds 500k; at 250k and 125k only errors; health live at 250k shows stuff/form errors and REC to 255) and in the app: Detect on the demo device found 500 kbit/s, and connecting at 250k filled the tab (1,893 error frames, 99.4 % stuff errors in the arbitration field, REC chart past the passive line, error-passive 1×). Settings files untouched. Not checked: real adapters' error reports.

## Phase 13 — DoIP (2026-12-11)

- **F14, Diagnostics over IP (ISO 13400-2).** `UdsClient` now takes an `IUdsTransport` (`IsoTpChannel` or `DoIpChannel`), and `IsoTpException` and the new `DoIpException` share `UdsTransportException`, so UDS, flashing, scripts and the app work the same over either. `DoIpMessage` reads and writes the generic header (pattern check, payload length limit with the payload skipped) and names every payload type and code. `DoIpConnection` connects over TCP, activates routing, answers alive checks, waits for each diagnostic message's acknowledge (a negative one is an error with its reason) and hands answers to the `DoIpChannel` of their source address. `DoIpDiscovery` sends vehicle identification requests (plain, by VIN, by EID) to every IPv4 network's broadcast address and this PC, and asks entity status and power mode. `DoIpGateway` is a DoIP entity in front of a CAN channel: vehicle identification, entity status and power mode over UDP; routing activation over TCP by the standard's rules (tester addresses only, activation types 00/01, one connection per tester, alive checks when the address is taken or the connections are full, 2 s initial and 5 min general inactivity); diagnostic messages acknowledged and passed over ISO-TP to the route of their target address, answers sent back; its own address answers TesterPresent, sessions and a few DIDs. `DemoDoIpGateway` puts the demo ECU behind it (1000 gateway, 1001 engine, 1002 body with extended addressing).
- **App.** The Diagnostics tab's UDS group chooses ISO-TP on the bus or DoIP: entity, tester and target addresses, activation type, Discover (with a list of entities), Connect/Disconnect, Start demo gateway. UDS and flashing need only the chosen transport; Tester present works over DoIP; DoIP messages other than requests and answers show in the log.
- **CLI.** `doip-discover`, `doip HOST [REQUEST …]` and `doip-gateway` (the demo, or a real bus with `--device` and `--route`).
- **Scripts.** `OpenDoIpAsync(host, target)` and `ConnectDoIpAsync(host)`; they need no bus, so `cantoolbox test` runs DoIP sequences without `--device`.
- Limits: no TLS (port 3496) and no authentication (activation type E0, routing activation code 0x11 confirmation); no functional addressing (0xE400); the gateway sends no vehicle announcements on start and routes with ISO-TP normal addressing only from the CLI; discovery is IPv4 only.
- 552 tests (28 new in `Phase13Tests.cs`: framing, records, the demo gateway with UDS, flashing, refusals, alive checks and a closing gateway, raw-socket protocol refusals, the CLI commands, a DoIP test sequence without a bus, and the Diagnostics view model over the demo gateway). Not checked: the app by hand (screen control was not granted) and a real vehicle or DoIP gateway.

## Phase 14 — ARXML, KCD and SYM import (2026-12-11)

- **F12, more signal database formats.** `DatabaseFile.Load` opens DBC, LDF, ARXML, KCD and SYM by extension, or by content for `.xml` and unknown extensions, and every one becomes a `DbcDatabase` with its `Format`. `ImportBuilder` gives imported messages and signals the DBC attributes a DBC file would carry (`VFrameFormat`, `CANFD_BRS`, `GenMsgCycleTime`, `GenSigStartValue`), so they decode the same and convert to DBC without losing them. Repeated multiplexed signals become one signal with value ranges, and duplicate names get the ID or the multiplexor value appended.
- **ArxmlParser** (AUTOSAR 4): indexes every element by its short-name path. It reads each CAN cluster's frame triggerings (ID, addressing mode, CAN FD behaviour, frame ports giving the sending and receiving ECUs), the frames' PDU mappings, and the PDUs: I-signal, NM, multiplexed (a selector signal, static and dynamic parts) and secured (through the payload's PDU triggering). From each I-signal it takes the length, initial value, base type (2C signed, IEEE754 float) and compu method (identical, linear, text table and mixes, with the widest linear range), the unit and the system signal's description. AUTOSAR start positions are the least significant bit; big-endian ones are walked to the most significant bit. References outside the file are reported. AUTOSAR 3 is refused, and container PDUs are reported and skipped.
- **KcdParser**: nodes, documents, every bus, messages (`auto` length), signals with values, label sets and groups, multiplexing, producers and consumers, intervals. **SymParser**: enums (also over several lines), shared signals, variables, `Sig=` references, multiplexed symbols across sections, ID ranges, the FD types, `BRS=`, `/d:` start values, comments. Big-endian positions follow cantools.
- **App.** The open dialog lists all formats. Imported files decode in the trace, signals, plots and transmit list but stay out of the DBC tab, so saving can never write DBC text over them; the status bar says how to convert one. **CLI.** `convert` also writes an ARXML, KCD or SYM file as a DBC file, with the warnings; `--dbc` takes every format.
- Samples: `demo.arxml`, `demo.kcd` and `demo.sym` describe demo.dbc's messages, including big-endian, multiplexed, extended and CAN FD ones.
- 566 tests (14 new in `Phase14Tests.cs`). Each sample decodes 100 random payloads per message exactly like demo.dbc, and so does its DBC conversion. The other tests cover detection by extension and content, refused DTDs, warnings for what cannot be read, SYM ranges and repeated multiplexed signals, an ARXML secured PDU with a float, a big-endian signed signal with mixed scaling and text, and the CLI conversion. The CLI conversion was also run by hand. Not checked: the app by hand, and real OEM ARXML, KCD or SYM files.

## Phase 15 — J1939 names, graphics panels, XCP and CCP (2026-12-13)

- **F10, J1939 names without a DBC.** `J1939Catalog` (Core) names about 70 parameter groups (requests, transport, address claim, DM1–DM21, identification, engine, transmission, brakes, vehicle, aftertreatment; Proprietary B for FF00–FFFF) and the SPNs in them, with the J1939 layout and scaling of the common broadcast groups (EEC1–3, ET1, EFL/P1, LFE, IC1, HOURS, LFC, FD, VEP1, AMB, CCVS, VD, VDHR, DD, VP, VDS, TD, TCO1, ETC1–2, EBC1–2, ERC1, TSC1, AT1T1I), plus names of SPNs often seen in DM1. FMI texts moved there. `J1939Dtc.ToString` names the SPN. `J1939Database` turns the catalog into a `DbcDatabase` (format `BuiltInJ1939`, `ProtocolType` J1939, matched by PGN, two-bit states with Off/On/Error/Not available texts, `Not available`/`Error` values, an `SPN` signal attribute) that `DatabaseFile.Load("j1939")` returns. **App:** a **J1939** button beside **DBC…** adds it after the loaded files, and it is reloaded at the next start. **CLI:** `--dbc j1939`. Opt-in, so it never matches frames on a non-J1939 bus by accident.
- **F11, graphics panels.** A **Panels** tab of gauges (270° dial), numeric displays, bars and XY plots fed by the signal history. XY points pair each signal's newest value at every sample of either, over a chosen number of seconds (at most 4000 points). Ranges default to the DBC's, or to what the raw bits hold. The layout is saved to `panels.json` (set aside as `.bad` when it cannot be read).
- **F13, XCP and CCP with A2L.** `A2l` reads ASAP2 files: a tokenizer (comments, quoted strings) and `/begin`/`/end` blocks, then MOD_COMMON byte order, COMPU_METHOD (IDENTICAL, LINEAR, RAT_FUNC, TAB_VERB with COMPU_VTAB), RECORD_LAYOUT FNC_VALUES, MEASUREMENT (ECU_ADDRESS, extension, ARRAY_SIZE/MATRIX_DIM, READ_WRITE, BYTE_ORDER), CHARACTERISTIC (VALUE, VAL_BLK, ASCII, CURVE/MAP with fixed or shared axes; others listed as unsupported), IF_DATA XCP (XCP_ON_CAN IDs and bitrate, EVENTs) and ASAP1B_CCP (TP_BLOB IDs and station, RASTERs). `XcpClient` and `CcpClient` share `CalibrationClientBase` (one command at a time, stale answers dropped, timeout, DAQ cycles assembled from ODTs). XCP: CONNECT (byte order and MAX_CTO/DTO from the ECU), SET_MTA + UPLOAD/DOWNLOAD, dynamic DAQ with absolute ODT numbers. CCP: CONNECT by station, SET_MTA + UPLOAD/DNLOAD, DAQ list 0. `CalibrationSession` reads and writes by name with conversions and limits (writes are read back) and measures by DAQ, falling back to polling when the ECU's DAQ cannot be used. `DemoXcpEcu` on the virtual demo bus answers both protocols over 256 bytes of simulated RAM, with a 10 ms and a 100 ms event; `samples/demo-xcp.a2l` describes it. **App:** an **XCP/CCP** tab (A2L, protocol, IDs, connect, read all, write per row, measure on an event or by polling, find). **CLI:** `cantoolbox xcp` (`--list`, `--read`, `--write`, `--measure`, `--event`, `--poll`, `--duration`, `--csv`, `--ccp`, `--cro`/`--dto`/`--station`). **Scripts:** `OpenXcpAsync(a2l, ccp)`.
- 593 tests (27 new in `Phase15Tests.cs`): the J1939 catalog's names and layouts (no overlapping SPNs), DM1 text, decoding EEC1/TSC1/CCVS by PGN from any address, DBC precedence and conversion to DBC; panels (gauge values, ranges, XY pairing and window, the saved layout, a broken file); the demo A2L, a big-endian A2L with comments and an unsupported curve, DAQ packing, reading and writing every kind and DAQ over XCP and CCP, polling, timeouts and error codes, the CLI and a script against `virtual:demo`, and the XCP/CCP tab's view model over both protocols. The CLI was also run by hand. Not checked: the app's new tabs by hand, a real ECU or a real A2L (seed and key for XCP, block modes, static DAQ lists, word addressing, CAN FD XCP and timestamps are not done).
## Phase 16 plan — Integration API and MCP server (planned 2026-12-13; steps 1–6 done 2026-12-14)

**Goal.** Let other programs drive the tool box: test benches and CI (Python, LabVIEW, PowerShell, Jenkins), other CAN tools (python-can, SavvyCAN), and AI assistants (Claude Code, Claude Desktop) over the Model Context Protocol. One set of operations, three ways in:

1. **HTTP + WebSocket API** (`/api/v1`): JSON requests for control, WebSocket streams for frames and signal values. Any language can use it, and OpenAPI describes it.
2. **MCP server** (`/mcp` on the same server, plus `cantoolbox mcp` over stdio): the same operations as MCP tools and resources, worded for a language model, with small, readable results.
3. **socketcand server**: exposes the app's open channels as socketcand buses, so python-can (`interface="socketcand"`), SavvyCAN and Kayak can use any adapter the app supports. The text protocol is already implemented on the client side in `SocketcandChannel`.

### Architecture

- **New project `CanToolBox.Integration`** (net10.0, no WPF): the `IToolBoxHost` interface, its DTOs, and everything that is not UI. Operations:
  - status;
  - devices: list, open (with a `BusConfig`) and close channels;
  - frames: send, the trace since a sequence number with a filter, per-ID statistics, and a frame subscription;
  - databases: load and unload (`j1939` too), decode a frame, list messages and signals, signal values and a subscription, encode and send a message from signal values;
  - recording: start and stop, with the Recording tab's triggers and splitting;
  - transmit list: rows on and off, and cyclic messages;
  - scripts: run a saved script or code, its output, stop;
  - diagnostics: UDS request/response, OBD-II PIDs, VIN and DTCs, J1939 nodes and DM1;
  - XCP/CCP: connect with an A2L, read, write, measure;
  - bus health.

  Every operation is async and takes a `CancellationToken`. Results are records that serialize to JSON with System.Text.Json (source-generated).
- **Two hosts.**
  - `HeadlessHost` (in Integration) owns adapters, channels, the `FrameDispatcher`, a `DbcSet`, a trace ring and the recorder. It's built from what the CLI already does in `Devices`, `BusCommands` and `ScriptCommands`, which then move into it so the CLI and the server share one code path.
  - `AppHost` (in App) implements the same interface over `MainViewModel` and its tab view models. It runs each call on the UI dispatcher, so the API and the window always show the same state: a channel the API opens shows up in the app, and a DBC the user loads decodes for the API.
- **The server** is ASP.NET Core minimal APIs on Kestrel (`FrameworkReference Microsoft.AspNetCore.App`), in a `CanToolBox.Integration.Server` library that both the app and `cantoolbox serve` start:
  - the MCP endpoint comes from `ModelContextProtocol.AspNetCore` (2.4.1 on NuGet today; check the version when starting);
  - stdio MCP uses `ModelContextProtocol`;
  - OpenAPI comes from `Microsoft.AspNetCore.OpenApi`.
  - Size cost: the release zip is self-contained, and ASP.NET Core adds about 20 MB to it.
- **Streams.** A dispatcher sink per subscriber with a bounded channel (drop the oldest, count what was dropped, send the count in the stream). The filter syntax is the app's own (`7DF`, `100-1FF`, `!123`, `fd`, `err`, `ch1`, `data=11..33`). Signal streams send changes only, or every value with `all=true`, throttled to a given rate.
- **Frame JSON:** `{ "seq": 123, "t": 12.345678, "tNs": …, "ch": 1, "dir": "rx", "id": "18FEF100", "ext": true, "fmt": "fd", "brs": true, "dlc": 8, "data": "11 22 33" }`. Sending takes the same object, or the send box text (`18FEF100#1122`), which the app already parses.

### HTTP API, version 1 (sketch)

| Method and path | What it does |
|---|---|
| `GET /api/v1/status` | Version, open channels (device, bitrate, FD, load, state), loaded databases, recording, permission level |
| `GET /api/v1/devices` | What `cantoolbox devices` lists |
| `POST /api/v1/channels`, `DELETE /api/v1/channels/{ch}` | Open (device, bitrate, fd, dataBitrate, listenOnly) and close |
| `POST /api/v1/channels/{ch}/frames` | Send one frame or a list; `count` and `periodMs` for a burst |
| `GET /api/v1/frames?since=&filter=&limit=` | The trace since a sequence number |
| `WS /api/v1/stream/frames?filter=` | Live frames |
| `GET /api/v1/messages` | Per-ID view: count, cycle time, last payload, decoded name |
| `POST /api/v1/databases`, `DELETE /api/v1/databases` | Load a file path (DBC, LDF, ARXML, KCD, SYM) or `j1939`; unload all |
| `GET /api/v1/signals`, `GET /api/v1/signals/{message}.{signal}` | Latest values; `WS /api/v1/stream/signals?names=` live |
| `POST /api/v1/channels/{ch}/messages/{name}` | Encode from signal values and send, once or cyclic |
| `POST /api/v1/decode` | Decode a frame given in the body with the loaded databases |
| `POST /api/v1/recording`, `DELETE /api/v1/recording` | Start (path, filter, triggers, split) and stop |
| `POST /api/v1/scripts/run`, `GET /api/v1/scripts/{id}`, `DELETE /api/v1/scripts/{id}` | Run, read output and result, stop |
| `POST /api/v1/uds`, `POST /api/v1/obd/{pid}`, `GET /api/v1/j1939/nodes` | Diagnostics on a channel |
| `POST /api/v1/xcp/sessions`, `GET`/`PUT /api/v1/xcp/sessions/{id}/values/{name}`, `WS …/measure?names=` | Measurement and calibration |
| `GET /api/v1/health/{ch}` | Errors by type, TEC/REC, load history |

Errors use RFC 9457 problem details: `400` for a mistake in the request, `403` when the permission level is too low, `404` for no such channel or signal, `409` when the bus is not open or a recording is already running, and `504` when an ECU does not answer.

### MCP server

- **Read-only tools:** `get_status`, `list_devices`, `list_channels`, `get_recent_frames` (filter, at most 500), `get_message_stats`, `list_messages`, `describe_message`, `get_signal_values`, `decode_frame`, `j1939_lookup` (PGN/SPN/FMI names from `J1939Catalog`), `bus_health`, `summarize_log` (a log file's IDs, rates, errors and decoded signals; reads only).
- **Tools that act:** `open_channel`, `close_channel`, `send_frame`, `send_message` (from signal values), `uds_request`, `obd_read`, `start_recording`, `stop_recording`, `run_script`, `xcp_read`, `xcp_write`.
- **Annotations:** tools carry `readOnlyHint`, `destructiveHint` and `openWorldHint`, so clients ask the user before anything that acts.
- **Results are text first:** a short table, plus `structuredContent` with the same data as JSON. Long answers are cut down and say how much was left out.
- **Resources:** `canbus://databases/{file}/messages/{name}` (a message and its signals), `canbus://trace/recent`, and `canbus://a2l/{file}`. There are no prompts in version 1.
- **Two transports:**
  - Streamable HTTP at `/mcp` on the running app's server, using the same token.
  - `cantoolbox mcp` over stdio for Claude Code or Claude Desktop config. It either runs the headless host itself (`--device virtual:demo --dbc …`) or attaches to the running app (`--attach`, which uses the token from `%APPDATA%`).
- The README gets the `claude mcp add` line and the Claude Desktop JSON.

### Safety

- **Off by default.** Turn it on with **Settings → Integration**: port (default 47800), MCP on or off, socketcand on or off, and the permission level.
- **This PC only.** Kestrel binds to 127.0.0.1 and [::1] only. Every request needs `Authorization: Bearer <token>`. The token is random, kept in `%APPDATA%\CANbusToolBox\api-token`, and can be regenerated in the settings. `Origin` and `Host` are checked against loopback, against DNS rebinding, as the MCP spec asks for HTTP servers. CORS is off.
- **Permission levels:**
  - **Observe**: read-only.
  - **Transmit**: send frames and diagnostic requests on channels that are already open.
  - **Control**: open and close channels, record, run scripts, write calibration.

  Each level is checked inside the host, so every interface gets the same check.
- **Out of the API in version 1:** flashing, DTC clearing, ECU reset and writing a DID. They can be added later behind their own setting.
- **Only devices the user allows.** The API only opens devices the user has already opened in the app or added to an allow list. Probing an unknown serial port with SLCAN can upset a device that isn't a CAN adapter, such as a radio's CP210x port. A listen-only channel refuses to send.
- **Limits:** frames per second (default 1,000) and diagnostic requests per second.
- **Visible:** the status bar shows "API: n clients", and an **Integration** log tab lists every call that acted (time, client, operation, result). The headless server writes the same lines to stdout.

### Steps

1. **Service layer.** `CanToolBox.Integration` with `IToolBoxHost`, the DTOs and `HeadlessHost`. Move the CLI's device, record and script code into it. Tests against `virtual:demo`. ✓ (2026-12-13):
   - `IToolBoxHost` has 33 operations. The DTOs are in `Contracts.cs`, and `ToolBoxException` carries a `ToolBoxErrorKind` (BadRequest, Forbidden, NotFound, Conflict, TooManyRequests, Timeout, Failed).
   - `DeviceCatalog` now holds the adapter list, device-text lookup and bus settings; the CLI's `Devices` calls it.
   - `HeadlessHost` covers channels, the trace with sequence numbers, frame and signal subscriptions (drop-oldest, counted), the per-ID view, databases, send by signal values, recording, health, UDS, OBD, XCP/CCP and scripts.
     - Permissions are checked in every call.
     - Only allowed devices open (`virtual:*` by default).
     - Sends are rate-limited: 1,000 frames/s and 50 requests/s by default.
     - UDS 11, 14, 2E, 34–38 and 3D are refused. Services that change an ECU's state (10, 27, 28, 2F, 31, 85 …) need Control.
     - Every call that acts raises `Activity`.
   - The CLI's record and script commands still have their own code. They move onto the host with `cantoolbox serve` in step 2.
   - 13 tests in `Phase16Tests.cs`; 606/606 pass.
2. **HTTP API.** Endpoints, WebSocket streams, token and origin checks, problem details, OpenAPI; `cantoolbox serve`. Tests with `Microsoft.AspNetCore.TestHost` and a real loopback socket for WebSockets.
3. **In the app.** `AppHost` over the view models (UI-thread marshalling), the Integration settings, the status indicator and the activity log. Tests on `AppHost` with the demo device, and the app checked by hand.
4. **MCP server.** Tools and resources over `IToolBoxHost`, `/mcp` and `cantoolbox mcp`. Tests drive both transports with the SDK's MCP client, then a hand check from Claude Code against `virtual:demo`.
5. **socketcand server.** `< open >`, `< rawmode >`, `< send >`, frames, `< echo >`. Tests with our own `SocketcandChannel` as the client, then python-can by hand.
6. **Docs and samples.** README section, `samples/api-demo.py` (requests + websockets), `samples/api-demo.ps1`, the MCP config lines, and PLAN results.

**Results of steps 2–6 (2026-12-14):**

- **Backend split.** `HeadlessHost` now runs over a `ToolBoxBackend`: `HeadlessBackend` owns its own adapters, dispatcher, trace, statistics, health and load; the app's backend wraps the window's. The host keeps the permissions, limits, subscriptions, UDS, XCP, scripts and the activity events.
- **Step 2, HTTP API** (`CanToolBox.Integration.Server`): Kestrel on 127.0.0.1 and [::1], with a guard in front of everything:
  - a loopback Host name, a loopback Origin when there is one, and the bearer token (or `access_token` on WebSockets);
  - `GET /api/v1` alone answers without a token.

  Errors are problem details, including malformed JSON. WebSocket streams send batches of up to 500 items every 50 ms, an empty one each quiet second, with the drop count. OpenAPI is at `/openapi/v1.json`, and `cantoolbox serve` runs it all.
  - Tests use a real loopback socket rather than TestHost, since the guard checks real Host headers and WebSockets need one anyway.
  - **Not done as planned:** the CLI's `record`, `run` and `test` commands keep their own code. They already share `DeviceCatalog`, `LogRecorder` and `ScriptRunner` with the host, and their triggers, splitting, test reports and exit codes go beyond what the host offers. Moving them would risk changing CLI output for no gain.
- **Step 3, in the app:**
  - The **Integration** tab has Start/Stop, port, permission, MCP and socketcand switches, the allowed devices, Copy token, New token and Copy Claude Code command, and the activity list. The status bar shows "API: n clients".
  - The server starts with the app once started, until stopped. Settings live in `settings.json` under `Integration`. There is no separate Settings dialog, since the app keeps its settings in tabs.
  - A channel a client opens appears in the Channel picker. A DBC a client loads decodes in the window but is not remembered in the settings.
  - `MainViewModel` takes an optional folder for its settings, transmit list, panels and token, so tests never touch `%APPDATA%`.
- **Step 4, MCP:**
  - 24 tools with read-only, destructive and idempotent hints, plus resources `canbus://status` and `canbus://messages/{name}`. Results are text.
  - Transports: streamable HTTP at `/mcp` (stateless, same token) and `cantoolbox mcp` on stdio.
  - `--attach` was dropped: an assistant that wants the running app connects to its `/mcp` over HTTP instead.
- **Step 5, socketcand:** `< hi >`, `< open canN >` (channel N+1), `< rawmode >`, frames, `< send >` and `< echo >`. Other modes are refused. A client's own sends are not echoed back to it. Tested with our `SocketcandChannel` through a second host.
- **Step 6:** README section *Integration API, MCP and socketcand*, plus `samples/api-demo.py` (standard library, and python-can for the socketcand part) and `samples/api-demo.ps1` (works in Windows PowerShell 5.1). Both were run against `cantoolbox serve`.
- 617/617 tests pass, 11 of them new. The Release build has no warnings.
- **Still to check by hand:**
  - the Integration tab in the running app;
  - Claude Code against `/mcp`;
  - python-can and SavvyCAN against the socketcand server.

Effort: L for steps 1–3, M for step 4, S–M for step 5.

### Open questions

- Should the app's API be allowed to open devices at all, or only use channels the user opened? Done with an allow list (`virtual:*` by default) plus devices the user opened in this session.
- Port 47800 is the default; once started, the server starts with the app until stopped.
- Is version 1 local only? Serving the LAN would need TLS and a real login, and is left out of version 1.
- Should the headless `cantoolbox serve` and `cantoolbox mcp` share the app's settings and token, or have their own? For now `serve` uses the same token file by default (`--token-file` to change it) and takes its other settings from the command line; `cantoolbox mcp` needs no token.
## Phase 17 — diagnostic names (2026-12-20)

- **F15, a DID/DTC text database.** `DiagnosticDatabase` (Diagnostics) reads `.diag` files: `did` lines with a type (u1–u64, s1–s64, f32, f64, ascii, bcd, hex), place, byte order, factor, offset, unit and value names, or `field` lines for several values; `dtc` lines with or without the failure type; `routine` lines. Chosen over ODX first because it can be written by hand from a service manual and diffed; an ODX importer can fill the same model later. It is immutable, and errors name the line.
- **Where it is used.** The Diagnostics tab (names in the results, a list of the file's DIDs, Read all DIDs, writing `=VALUE` with a range check, the file kept in settings.json as `DiagnosticFile`), OBD-II codes, a new `cantoolbox uds` command and the same options on `doip`, `LoadDiagnostics` in scripts, `decoded` in the API's UDS answers, `GET uds/names`, and the MCP tool `list_diagnostic_names`.
- Limits: one ECU per file and one file at a time; DIDs with several values are written as bytes; an answer to a request for several DIDs at once is not split; API clients cannot load a `.diag` file, only use the one loaded; no ODX/PDX; no freeze-frame or extended DTC data.
- Found while checking the tab in the running window (2026-12-25): the Trace tab uses about one full CPU core at only 160-180 frames/s, against 6 % on the Diagnostics tab, and accessibility tools then time out on the window. It is older than this phase; not fixed yet.
- Tests are in `Phase17Tests.cs`: every type both ways, range checks, 20 kinds of mistake in a file, and the tab, the command line and the API against the demo ECU.

## Feature backlog (2026-12-05)

Compared with CANalyzer/CANoe, PCAN-View/Explorer, CanKing, BUSMASTER, SavvyCAN, Vehicle Spy and can-utils; each was checked as missing in the code. Effort: S small, M medium, L large, XL very large.

High value, moderate effort:

| # | Feature | Why | Effort |
|---|---|---|---|
| F1 | ✓ Several channels open at once (Phase 8) | Log powertrain and body together, gateways; the core already routes by channel | S–M |
| F2 | ✓ Export decoded signals to CSV/MF4 (Phase 8) | The usual hand-off to Excel, MATLAB, asammdf | S |
| F3 | ✓ (Phase 10) Logging triggers, pre-trigger ring buffer, file splitting by size/time | Long unattended runs, catching rare faults | M |
| F4 | ✓ (Phase 12) Error frame analysis and bus statistics: error type and position, TEC/REC chart, peak/average load history | Wiring and termination debugging | M |
| F5 | ✓ (Phase 9) Reverse-engineering views: changed-bit highlighting, sniffer, per-ID bit heat-map | The main reason hobbyists with CANable/RH-02 use SavvyCAN | M |
| F6 | ✓ (Phase 9) Save and edit DBC files; define a signal from the Per ID view | Reverse engineering, fixing vendor DBCs | M |
| F7 | ✓ (Phase 11) Headless command line: record, convert (asc→blf, mf4→csv), replay, run script | Bench PCs and CI; core, logging and scripting are already UI-free | M |
| F8 | ✓ (Phase 11) Test sequences with pass/fail and JUnit/HTML reports | Turns the tool into a test bench | M |
| F9 | ✓ (Phase 12) Bitrate auto-detect (listen-only at each standard rate) | Plugging into an unknown bus | S–M |
| F10 | ✓ (Phase 15) J1939 PGN/SPN names and FMI text without a DBC | DM1 rows today show bare numbers | M |
| F11 | ✓ (Phase 15) Graphics panels: gauges, numeric displays, XY plot | Live demos, vehicle tests | M |

High value, large effort:

| # | Feature | Why | Effort |
|---|---|---|---|
| F12 | ✓ (Phase 14) ARXML, KCD and SYM import | Many OEM projects ship ARXML only; PCAN users have SYM | L |
| F13 | ✓ (Phase 15) XCP on CAN (and CCP) with A2L: DAQ measurement and calibration | The core of CANape, same users as flashing | XL |
| F14 | ✓ (Phase 13) DoIP (ISO 13400): discovery, routing activation, UDS over TCP | Most cars since about 2018 flash over DoIP | M–L |
| F15 | ✓ (Phase 17) A DID/DTC text database; ODX/PDX import still open | DIDs and DTCs by name instead of raw bytes | L |
| F16 | More adapters: Intrepid (icsneo), Ixxat (VCI), ZLG | Broader hardware | M each |
| F17 | ✓ (Phase 9) Compare two logs: IDs and bits that differ | Key reverse-engineering workflow | M |

Nice to have: NMEA 2000 and ISOBUS fast-packet with PGN names (M–L); fuzzing of frames and UDS requests (S–M); Python scripting or a python-can-compatible socket (L; the socket is planned in Phase 16); installer and auto-update from GitHub releases (S–M); crash reports, covered by item 5 above (S); dark theme and dockable panes (M); CANopen SDO block transfer, LSS, node guarding, PDO mapping writes, CANopen FD (M); localisation and a cross-platform or headless Linux build (XL).

Suggested order after Phase 17: F16 adapters as hardware turns up; ODX/PDX import into the Phase 17 model if real files turn up. XCP follow-ups if real ECUs need them: seed and key, static DAQ lists, block transfer, CAN FD.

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
