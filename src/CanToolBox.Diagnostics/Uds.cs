using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;

namespace CanToolBox.Diagnostics;

/// <summary>Names and constants of UDS (ISO 14229-1).</summary>
public static class Uds
{
    public const byte NegativeResponse = 0x7F;
    public const byte ResponsePending = 0x78;

    public static string ServiceName(byte service) => service switch
    {
        0x10 => "DiagnosticSessionControl",
        0x11 => "ECUReset",
        0x14 => "ClearDiagnosticInformation",
        0x19 => "ReadDTCInformation",
        0x22 => "ReadDataByIdentifier",
        0x23 => "ReadMemoryByAddress",
        0x27 => "SecurityAccess",
        0x28 => "CommunicationControl",
        0x2E => "WriteDataByIdentifier",
        0x2F => "InputOutputControlByIdentifier",
        0x31 => "RoutineControl",
        0x34 => "RequestDownload",
        0x35 => "RequestUpload",
        0x36 => "TransferData",
        0x37 => "RequestTransferExit",
        0x3D => "WriteMemoryByAddress",
        0x3E => "TesterPresent",
        0x85 => "ControlDTCSetting",
        _ => $"Service 0x{service:X2}",
    };

    public static string NegativeResponseName(byte code) => code switch
    {
        0x10 => "generalReject",
        0x11 => "serviceNotSupported",
        0x12 => "subFunctionNotSupported",
        0x13 => "incorrectMessageLengthOrInvalidFormat",
        0x14 => "responseTooLong",
        0x21 => "busyRepeatRequest",
        0x22 => "conditionsNotCorrect",
        0x24 => "requestSequenceError",
        0x25 => "noResponseFromSubnetComponent",
        0x26 => "failurePreventsExecutionOfRequestedAction",
        0x31 => "requestOutOfRange",
        0x33 => "securityAccessDenied",
        0x35 => "invalidKey",
        0x36 => "exceededNumberOfAttempts",
        0x37 => "requiredTimeDelayNotExpired",
        0x70 => "uploadDownloadNotAccepted",
        0x71 => "transferDataSuspended",
        0x72 => "generalProgrammingFailure",
        0x73 => "wrongBlockSequenceCounter",
        0x78 => "requestCorrectlyReceived-ResponsePending",
        0x7E => "subFunctionNotSupportedInActiveSession",
        0x7F => "serviceNotSupportedInActiveSession",
        0x92 => "voltageTooHigh",
        0x93 => "voltageTooLow",
        _ => $"NRC 0x{code:X2}",
    };

    public static string SessionName(byte session) => session switch
    {
        1 => "Default",
        2 => "Programming",
        3 => "Extended",
        4 => "Safety system",
        _ => $"Session 0x{session:X2}",
    };

    /// <summary>Well-known data identifiers (ISO 14229-1 annex C).</summary>
    public static string? DataIdentifierName(ushort did) => did switch
    {
        0xF186 => "Active diagnostic session",
        0xF187 => "Spare part number",
        0xF188 => "ECU software number",
        0xF189 => "ECU software version",
        0xF18A => "System supplier",
        0xF18C => "ECU serial number",
        0xF190 => "VIN",
        0xF191 => "ECU hardware number",
        0xF193 => "ECU hardware version",
        0xF195 => "Software version",
        0xF197 => "System name",
        _ => null,
    };
}

/// <summary>A negative response (0x7F) from the ECU.</summary>
public sealed class UdsNegativeResponseException(byte service, byte code)
    : Exception($"{Uds.ServiceName(service)} refused: {Uds.NegativeResponseName(code)} (0x{code:X2})")
{
    public byte Service { get; } = service;

    public byte Code { get; } = code;
}

/// <summary>One request and its outcome, for a log.</summary>
public sealed record UdsExchange(byte[] Request, byte[]? Response, string? Error, TimeSpan Duration);

/// <summary>A diagnostic trouble code from ReadDTCInformation: 3 bytes and a status byte.</summary>
public readonly record struct UdsDtc(uint Code, byte Status)
{
    /// <summary>Like "P0123-45": the J2012 code of the upper two bytes and the failure type byte.</summary>
    public string Name => $"{Obd.FormatDtc((ushort)(Code >> 8))}-{Code & 0xFF:X2}";

    public bool TestFailed => (Status & 0x01) != 0;

    public bool Confirmed => (Status & 0x08) != 0;

    public bool WarningIndicator => (Status & 0x80) != 0;

    /// <summary>The status bits that are set, by name.</summary>
    public string StatusText
    {
        get
        {
            string[] names = ["testFailed", "testFailedThisCycle", "pending", "confirmed", "notCompletedSinceClear", "failedSinceClear", "notCompletedThisCycle", "warningIndicator"];
            var set = new List<string>();
            for (int bit = 0; bit < 8; bit++)
            {
                if ((Status & (1 << bit)) != 0) set.Add(names[bit]);
            }

            return set.Count == 0 ? "none" : string.Join(", ", set);
        }
    }

    public override string ToString() => $"{Name} (0x{Code:X6}) status 0x{Status:X2}: {StatusText}";
}

/// <summary>Turns a security-access seed into a key. Write one in a DLL and put it in the plug-in folder.</summary>
public interface ISeedKeyAlgorithm
{
    /// <summary>Shown in the list of algorithms.</summary>
    string Name { get; }

    /// <param name="level">The odd requestSeed sub-function: 1, 3, 5 ….</param>
    byte[] ComputeKey(byte level, ReadOnlySpan<byte> seed);
}

/// <summary>The built-in seed→key algorithms and the ones from plug-in DLLs.</summary>
public static class SeedKeyAlgorithms
{
    /// <summary>Documents\CANbusToolBox\SeedKey: DLLs here with public <see cref="ISeedKeyAlgorithm"/> classes are loaded.</summary>
    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "CANbusToolBox", "SeedKey");

    public static IReadOnlyList<ISeedKeyAlgorithm> BuiltIn { get; } = [new DemoSeedKey(), new SeedIsKey(), new InvertedSeed()];

    /// <summary>
    /// The built-in algorithms followed by every one found in DLLs in <paramref name="folder"/>. Each DLL is
    /// loaded in its own collectible load context, which shares this assembly with the application so the
    /// plug-in's classes implement the same <see cref="ISeedKeyAlgorithm"/>; other dependencies are looked for
    /// next to the DLL. The DLLs are read into memory, so they are not locked. Nothing a plug-in does makes this throw: a DLL or class that cannot be loaded is left
    /// out, and why goes to <paramref name="problems"/>.
    /// </summary>
    public static IReadOnlyList<ISeedKeyAlgorithm> Load(string folder, ICollection<string>? problems = null)
    {
        var all = new List<ISeedKeyAlgorithm>(BuiltIn);
        List<string> dlls;
        try
        {
            if (!Directory.Exists(folder)) return all;
            dlls = Directory.EnumerateFiles(folder, "*.dll").Order(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            problems?.Add($"{folder}: {ex.Message}");
            return all;
        }

        string contract = typeof(ISeedKeyAlgorithm).Assembly.GetName().Name!;
        foreach (string dll in dlls)
        {
            string file = Path.GetFileName(dll);
            if (string.Equals(Path.GetFileNameWithoutExtension(dll), contract, StringComparison.OrdinalIgnoreCase)) continue; // a copy of this assembly, not a plug-in
            Type?[] types;
            try
            {
                string path = Path.GetFullPath(dll);
                Assembly assembly = new PluginLoadContext(path).LoadFromFile(path);
                try
                {
                    types = assembly.GetExportedTypes();
                }
                catch (ReflectionTypeLoadException ex)
                {
                    // Some classes need what is missing; the others may still be fine.
                    types = ex.Types;
                    problems?.Add($"{file}: {ex.LoaderExceptions.FirstOrDefault(e => e is not null)?.Message ?? ex.Message}");
                }
            }
            catch (Exception ex)
            {
                problems?.Add($"{file}: {Unwrap(ex).Message}");
                continue;
            }

            foreach (Type? type in types)
            {
                try
                {
                    if (type is null || type.IsAbstract || !typeof(ISeedKeyAlgorithm).IsAssignableFrom(type) || type.GetConstructor(Type.EmptyTypes) is null) continue;
                    var algorithm = (ISeedKeyAlgorithm)Activator.CreateInstance(type)!;
                    _ = algorithm.Name ?? throw new InvalidOperationException("Its Name is null.");
                    all.Add(algorithm);
                }
                catch (Exception ex)
                {
                    problems?.Add($"{file}: {type?.FullName}: {Unwrap(ex).Message}");
                }
            }
        }

        return all;
    }

    private static Exception Unwrap(Exception ex) => ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;

    /// <summary>A plug-in's own load context: this assembly comes from the application, other missing ones from the plug-in's folder.</summary>
    private sealed class PluginLoadContext(string path) : AssemblyLoadContext(Path.GetFileName(path), isCollectible: true)
    {
        private readonly string _folder = Path.GetDirectoryName(path)!;

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            Assembly contract = typeof(ISeedKeyAlgorithm).Assembly;
            if (string.Equals(assemblyName.Name, contract.GetName().Name, StringComparison.OrdinalIgnoreCase)) return contract;

            // Null falls back to the default context: the framework and the application's own assemblies.
            if (Default.Assemblies.Any(a => string.Equals(a.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase))) return null;
            string candidate = Path.Combine(_folder, assemblyName.Name + ".dll");
            return File.Exists(candidate) ? LoadFromFile(candidate) : null;
        }

        /// <summary>Loads from a copy in memory, so the DLL stays free to be replaced or deleted.</summary>
        public Assembly LoadFromFile(string file)
        {
            using FileStream stream = File.OpenRead(file);
            return LoadFromStream(stream);
        }
    }

    /// <summary>What the demo ECU expects: each seed byte XOR 0x5A, rotated left by the level, then reversed.</summary>
    public sealed class DemoSeedKey : ISeedKeyAlgorithm
    {
        public string Name => "Demo ECU (XOR 5A, rotate, reverse)";

        public byte[] ComputeKey(byte level, ReadOnlySpan<byte> seed)
        {
            byte[] key = new byte[seed.Length];
            int rotate = level & 7;
            for (int i = 0; i < seed.Length; i++)
            {
                int x = seed[i] ^ 0x5A;
                key[seed.Length - 1 - i] = (byte)((x << rotate) | (x >> (8 - rotate)));
            }

            return key;
        }
    }

    public sealed class SeedIsKey : ISeedKeyAlgorithm
    {
        public string Name => "Key = seed";

        public byte[] ComputeKey(byte level, ReadOnlySpan<byte> seed) => seed.ToArray();
    }

    public sealed class InvertedSeed : ISeedKeyAlgorithm
    {
        public string Name => "Key = NOT seed";

        public byte[] ComputeKey(byte level, ReadOnlySpan<byte> seed)
        {
            byte[] key = seed.ToArray();
            for (int i = 0; i < key.Length; i++) key[i] = (byte)~key[i];
            return key;
        }
    }
}

/// <summary>A transport under UDS that did not deliver: ISO-TP on CAN (<see cref="IsoTpException"/>) or DoIP (<see cref="DoIpException"/>).</summary>
public class UdsTransportException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>What UDS needs from the layer below: ISO-TP on CAN (<see cref="IsoTpChannel"/>) or DoIP (<see cref="DoIpChannel"/>).</summary>
public interface IUdsTransport
{
    /// <summary>Sends one whole request.</summary>
    Task SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default);

    /// <summary>
    /// The next whole message, where <paramref name="timeout"/> covers the wait for it to start; a
    /// <see cref="TimeoutException"/> when nothing starts in time, a <see cref="UdsTransportException"/> when it breaks off.
    /// </summary>
    Task<byte[]> ReceiveStartedWithinAsync(TimeSpan timeout, CancellationToken cancellationToken = default);

    /// <summary>Drops messages received but not read yet, before a new request.</summary>
    void DiscardReceived();
}

/// <summary>A UDS (ISO 14229) client over one ISO-TP connection or one DoIP target.</summary>
public sealed class UdsClient(IUdsTransport transport)
{
    public IUdsTransport Transport { get; } = transport;

    /// <summary>
    /// How long to wait for a response to start (P2 client): until its single frame or first frame. A long
    /// response then takes as long as its consecutive frames keep coming (ISO-TP N_Cr).
    /// </summary>
    public TimeSpan ResponseTimeout { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How long to wait after a responsePending (P2* client).</summary>
    public TimeSpan PendingTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Every request with its response or error.</summary>
    public event EventHandler<UdsExchange>? Exchanged;

    /// <summary>
    /// Sends a request and returns the positive response. Throws <see cref="UdsNegativeResponseException"/>
    /// for a negative one and <see cref="TimeoutException"/> without one. With <paramref name="expectResponse"/>
    /// false (suppressPosRspMsgIndicationBit set) it returns an empty array after the send.
    /// </summary>
    public Task<byte[]> RequestAsync(byte[] request, bool expectResponse = true, CancellationToken cancellationToken = default) =>
        RequestCoreAsync(request, expectResponse, null, cancellationToken);

    /// <param name="skip">Positive responses to pass over and keep waiting, such as a late repeat of an earlier answer.</param>
    private async Task<byte[]> RequestCoreAsync(byte[] request, bool expectResponse, Func<byte[], bool>? skip, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfZero(request.Length);
        var clock = Stopwatch.StartNew();
        byte service = request[0];
        try
        {
            Transport.DiscardReceived();
            await Transport.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!expectResponse)
            {
                Exchanged?.Invoke(this, new(request, null, null, clock.Elapsed));
                return [];
            }

            // P2 until the answer starts, P2* after each responsePending. Answers passed over do not restart it.
            TimeSpan wait = ResponseTimeout;
            var since = Stopwatch.StartNew();
            while (true)
            {
                TimeSpan left = wait - since.Elapsed;
                byte[] response = await Transport.ReceiveStartedWithinAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
                if (response.Length >= 3 && response[0] == Uds.NegativeResponse && response[1] == service)
                {
                    if (response[2] == Uds.ResponsePending)
                    {
                        wait = PendingTimeout;
                        since.Restart();
                        continue;
                    }

                    Exchanged?.Invoke(this, new(request, response, null, clock.Elapsed));
                    throw new UdsNegativeResponseException(service, response[2]);
                }

                if (response.Length == 0 || response[0] != service + 0x40) continue; // not ours: a late answer to something else
                if (skip?.Invoke(response) == true) continue;
                Exchanged?.Invoke(this, new(request, response, null, clock.Elapsed));
                return response;
            }
        }
        catch (Exception ex) when (ex is TimeoutException or UdsTransportException)
        {
            Exchanged?.Invoke(this, new(request, null, ex.Message, clock.Elapsed));
            throw;
        }
    }

    /// <summary>DiagnosticSessionControl (0x10). Returns the P2 and P2* the ECU announced, if it did.</summary>
    public async Task<(TimeSpan P2, TimeSpan P2Star)?> StartSessionAsync(byte session, CancellationToken cancellationToken = default)
    {
        byte[] r = await RequestAsync([0x10, session], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (r.Length < 6) return null;
        var p2 = TimeSpan.FromMilliseconds((r[2] << 8) | r[3]);
        var p2Star = TimeSpan.FromMilliseconds(((r[4] << 8) | r[5]) * 10);
        return (p2, p2Star);
    }

    /// <summary>ECUReset (0x11): 1 hard, 2 key off/on, 3 soft.</summary>
    public Task<byte[]> ResetAsync(byte type = 1, CancellationToken cancellationToken = default) =>
        RequestAsync([0x11, type], cancellationToken: cancellationToken);

    /// <summary>TesterPresent (0x3E), by default without a response.</summary>
    public Task<byte[]> TesterPresentAsync(bool suppressResponse = true, CancellationToken cancellationToken = default) =>
        RequestAsync([0x3E, suppressResponse ? (byte)0x80 : (byte)0x00], !suppressResponse, cancellationToken);

    /// <summary>Asks for a seed (0x27, odd <paramref name="level"/>). An all-zero seed means the level is already unlocked.</summary>
    public async Task<byte[]> RequestSeedAsync(byte level, CancellationToken cancellationToken = default)
    {
        if (level % 2 == 0) throw new ArgumentException("requestSeed levels are odd: 1, 3, 5 ….", nameof(level));
        byte[] r = await RequestAsync([0x27, level], cancellationToken: cancellationToken).ConfigureAwait(false);
        return r[2..];
    }

    public Task<byte[]> SendKeyAsync(byte level, byte[] key, CancellationToken cancellationToken = default) =>
        RequestAsync([0x27, (byte)(level + 1), .. key], cancellationToken: cancellationToken);

    /// <summary>Unlocks a security level: requests the seed, computes the key, sends it. Returns false when it was already unlocked.</summary>
    public async Task<bool> UnlockAsync(byte level, ISeedKeyAlgorithm algorithm, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(algorithm);
        byte[] seed = await RequestSeedAsync(level, cancellationToken).ConfigureAwait(false);
        if (seed.All(b => b == 0)) return false;
        await SendKeyAsync(level, algorithm.ComputeKey(level, seed), cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>ReadDataByIdentifier (0x22) for one DID; returns the data without the echoed DID.</summary>
    public async Task<byte[]> ReadDataAsync(ushort did, CancellationToken cancellationToken = default)
    {
        byte[] r = await RequestAsync([0x22, (byte)(did >> 8), (byte)did], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (r.Length < 3 || ((r[1] << 8) | r[2]) != did) throw new InvalidDataException($"The response is for DID 0x{(r.Length >= 3 ? (r[1] << 8) | r[2] : 0):X4}, not 0x{did:X4}.");
        return r[3..];
    }

    /// <summary>WriteDataByIdentifier (0x2E).</summary>
    public Task<byte[]> WriteDataAsync(ushort did, byte[] data, CancellationToken cancellationToken = default) =>
        RequestAsync([0x2E, (byte)(did >> 8), (byte)did, .. data], cancellationToken: cancellationToken);

    /// <summary>ReadDTCInformation, reportDTCByStatusMask (0x19 0x02).</summary>
    public async Task<(byte AvailabilityMask, IReadOnlyList<UdsDtc> Dtcs)> ReadDtcsAsync(byte statusMask = 0xFF, CancellationToken cancellationToken = default)
    {
        byte[] r = await RequestAsync([0x19, 0x02, statusMask], cancellationToken: cancellationToken).ConfigureAwait(false);
        if (r.Length < 3) throw new InvalidDataException("The DTC response is too short.");
        var dtcs = new List<UdsDtc>();
        for (int i = 3; i + 3 < r.Length; i += 4)
        {
            dtcs.Add(new UdsDtc((uint)((r[i] << 16) | (r[i + 1] << 8) | r[i + 2]), r[i + 3]));
        }

        return (r[2], dtcs);
    }

    /// <summary>ClearDiagnosticInformation (0x14); 0xFFFFFF clears every group.</summary>
    public Task<byte[]> ClearDtcsAsync(uint group = 0xFFFFFF, CancellationToken cancellationToken = default) =>
        RequestAsync([0x14, (byte)(group >> 16), (byte)(group >> 8), (byte)group], cancellationToken: cancellationToken);

    /// <summary>RoutineControl (0x31): type 1 start, 2 stop, 3 request results. Returns the status record.</summary>
    public async Task<byte[]> RoutineAsync(byte type, ushort routine, byte[]? options = null, CancellationToken cancellationToken = default)
    {
        byte[] r = await RequestAsync([0x31, type, (byte)(routine >> 8), (byte)routine, .. options ?? []], cancellationToken: cancellationToken).ConfigureAwait(false);
        return r.Length > 4 ? r[4..] : [];
    }

    /// <summary>
    /// Bytes per TransferData we send at most, whatever the ECU allows: keeps each request within
    /// a Classic ISO-TP message (4095 bytes) unless raised.
    /// </summary>
    public int MaxTransferBlock { get; set; } = 4093;

    /// <summary>TransferData requests sent again after a timeout before giving up.</summary>
    public int TransferRetries { get; set; } = 2;

    /// <summary>
    /// RequestDownload (0x34). <paramref name="addressAndLengthFormat"/> is the ALFID: high nibble the bytes of the
    /// size, low nibble the bytes of the address (0x44 = 4 and 4). Returns maxNumberOfBlockLength, the most bytes
    /// one TransferData request may hold, its service ID and counter included.
    /// </summary>
    public Task<int> RequestDownloadAsync(uint address, uint size, byte dataFormat = 0, byte addressAndLengthFormat = 0x44, CancellationToken cancellationToken = default) =>
        RequestTransferAsync(0x34, address, size, dataFormat, addressAndLengthFormat, cancellationToken);

    /// <summary>RequestUpload (0x35); the same as <see cref="RequestDownloadAsync"/>, the other way.</summary>
    public Task<int> RequestUploadAsync(uint address, uint size, byte dataFormat = 0, byte addressAndLengthFormat = 0x44, CancellationToken cancellationToken = default) =>
        RequestTransferAsync(0x35, address, size, dataFormat, addressAndLengthFormat, cancellationToken);

    /// <summary>TransferData (0x36) with block sequence counter <paramref name="counter"/>; returns what follows the echoed counter.</summary>
    public async Task<byte[]> TransferDataAsync(byte counter, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        byte[] request = new byte[data.Length + 2];
        request[0] = 0x36;
        request[1] = counter;
        data.Span.CopyTo(request.AsSpan(2));
        // A late repeat of the previous block's answer (after a retry, say) is passed over, not taken for an error.
        byte previous = (byte)(counter - 1);
        byte[] r = await RequestCoreAsync(request, true, a => a.Length >= 2 && a[1] == previous, cancellationToken).ConfigureAwait(false);
        if (r.Length < 2 || r[1] != counter) throw new InvalidDataException($"TransferData answered with block {(r.Length >= 2 ? r[1] : 0):X2}, not {counter:X2}.");
        return r[2..];
    }

    /// <summary>RequestTransferExit (0x37); returns the ECU's transferResponseParameterRecord.</summary>
    public async Task<byte[]> RequestTransferExitAsync(byte[]? parameters = null, CancellationToken cancellationToken = default)
    {
        byte[] r = await RequestAsync([0x37, .. parameters ?? []], cancellationToken: cancellationToken).ConfigureAwait(false);
        return r[1..];
    }

    /// <summary>ReadMemoryByAddress (0x23).</summary>
    public async Task<byte[]> ReadMemoryAsync(uint address, uint size, byte addressAndLengthFormat = 0x44, CancellationToken cancellationToken = default)
    {
        byte[] r = await RequestAsync([0x23, addressAndLengthFormat, .. AddressAndSize(address, size, addressAndLengthFormat)], cancellationToken: cancellationToken).ConfigureAwait(false);
        return r[1..];
    }

    /// <summary>
    /// Writes <paramref name="data"/> at <paramref name="address"/>: RequestDownload, as many TransferData
    /// requests as needed (the counter runs 1, 2 … FF, 00, 01 …), then RequestTransferExit.
    /// <paramref name="progress"/> gets the bytes sent so far.
    /// </summary>
    public async Task DownloadAsync(uint address, ReadOnlyMemory<byte> data, IProgress<long>? progress = null, byte dataFormat = 0, byte addressAndLengthFormat = 0x44, CancellationToken cancellationToken = default)
    {
        int maxBlock = await RequestDownloadAsync(address, (uint)data.Length, dataFormat, addressAndLengthFormat, cancellationToken).ConfigureAwait(false);
        int chunk = BlockPayload(maxBlock);
        byte counter = 1;
        for (int sent = 0; sent < data.Length;)
        {
            int take = Math.Min(chunk, data.Length - sent);
            await TransferWithRetryAsync(counter, data.Slice(sent, take), cancellationToken).ConfigureAwait(false);
            sent += take;
            counter++;
            progress?.Report(sent);
        }

        await RequestTransferExitAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads <paramref name="size"/> bytes from <paramref name="address"/>: RequestUpload, TransferData until done, RequestTransferExit.</summary>
    public async Task<byte[]> UploadAsync(uint address, uint size, IProgress<long>? progress = null, byte dataFormat = 0, byte addressAndLengthFormat = 0x44, CancellationToken cancellationToken = default)
    {
        await RequestUploadAsync(address, size, dataFormat, addressAndLengthFormat, cancellationToken).ConfigureAwait(false);
        byte[] result = new byte[size];
        int received = 0;
        byte counter = 1;
        while (received < size)
        {
            byte[] block = await TransferWithRetryAsync(counter, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
            if (block.Length == 0) throw new InvalidDataException($"The ECU sent an empty block after {received:N0} of {size:N0} bytes.");
            if (block.Length > size - received) throw new InvalidDataException($"The ECU sent {block.Length} bytes where {size - received} were left.");
            block.CopyTo(result, received);
            received += block.Length;
            counter++;
            progress?.Report(received);
        }

        await RequestTransferExitAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>The address and size bytes an ALFID asks for, big-endian.</summary>
    public static byte[] AddressAndSize(uint address, uint size, byte addressAndLengthFormat)
    {
        int addressBytes = addressAndLengthFormat & 0x0F;
        int sizeBytes = addressAndLengthFormat >> 4;
        if (addressBytes is < 1 or > 4 || sizeBytes is < 1 or > 4) throw new ArgumentException($"ALFID 0x{addressAndLengthFormat:X2}: each nibble must be 1 to 4 bytes.", nameof(addressAndLengthFormat));
        if (addressBytes < 4 && address >> (addressBytes * 8) != 0) throw new ArgumentException($"Address 0x{address:X} does not fit in {addressBytes} bytes.", nameof(address));
        if (sizeBytes < 4 && size >> (sizeBytes * 8) != 0) throw new ArgumentException($"Size {size} does not fit in {sizeBytes} bytes.", nameof(size));
        byte[] bytes = new byte[addressBytes + sizeBytes];
        for (int i = 0; i < addressBytes; i++) bytes[i] = (byte)(address >> ((addressBytes - 1 - i) * 8));
        for (int i = 0; i < sizeBytes; i++) bytes[addressBytes + i] = (byte)(size >> ((sizeBytes - 1 - i) * 8));
        return bytes;
    }

    private async Task<int> RequestTransferAsync(byte service, uint address, uint size, byte dataFormat, byte addressAndLengthFormat, CancellationToken ct)
    {
        byte[] r = await RequestAsync([service, dataFormat, addressAndLengthFormat, .. AddressAndSize(address, size, addressAndLengthFormat)], cancellationToken: ct).ConfigureAwait(false);
        int lengthBytes = r.Length >= 2 ? r[1] >> 4 : 0;
        if (lengthBytes is < 1 or > 4 || r.Length < 2 + lengthBytes) throw new InvalidDataException($"{Uds.ServiceName(service)}: the response has no valid maxNumberOfBlockLength.");
        long max = 0;
        for (int i = 0; i < lengthBytes; i++) max = (max << 8) | r[2 + i];
        if (max < 3) throw new InvalidDataException($"{Uds.ServiceName(service)}: maxNumberOfBlockLength {max} leaves no room for data.");
        return (int)Math.Min(max, int.MaxValue);
    }

    private int BlockPayload(int maxBlock) => Math.Max(1, Math.Min(maxBlock - 2, MaxTransferBlock));

    /// <summary>A TransferData that timed out is sent again with the same counter; an ECU that already took it answers again.</summary>
    private async Task<byte[]> TransferWithRetryAsync(byte counter, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await TransferDataAsync(counter, data, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or UdsTransportException && attempt < TransferRetries)
            {
            }
        }
    }

    /// <summary>Hex bytes as "22 F1 90".</summary>
    public static string Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexString(bytes) switch
    {
        "" => string.Empty,
        string s => string.Join(' ', Enumerable.Range(0, s.Length / 2).Select(i => s.Substring(i * 2, 2))),
    };

    /// <summary>Parses "22 F1 90", "22F190" or "0x22,0xF1,0x90".</summary>
    public static byte[] ParseHex(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string clean = text.Replace("0x", string.Empty, StringComparison.OrdinalIgnoreCase);
        clean = new string(clean.Where(c => !char.IsWhiteSpace(c) && c is not (',' or '-' or ':')).ToArray());
        if (clean.Length % 2 != 0) throw new FormatException("An odd number of hex digits.");
        try
        {
            return Convert.FromHexString(clean);
        }
        catch (FormatException)
        {
            throw new FormatException($"'{text}' is not hex bytes.");
        }
    }

    /// <summary>Bytes as text when they are printable, otherwise null.</summary>
    public static string? AsText(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) return null;
        foreach (byte b in bytes)
        {
            if (b is (< 0x20 or > 0x7E) and not 0) return null;
        }

        return System.Text.Encoding.ASCII.GetString(bytes).TrimEnd('\0', ' ').ToString(CultureInfo.InvariantCulture);
    }
}
