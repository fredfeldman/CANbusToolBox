namespace CanToolBox.Diagnostics;

/// <summary>How <see cref="UdsFlasher"/> programs an ECU. The defaults follow the usual ISO 14229 sequence.</summary>
public sealed record FlashOptions
{
    /// <summary>Enter the extended session (10 03) before the programming session; most ECUs want this.</summary>
    public bool ExtendedSessionFirst { get; init; } = true;

    /// <summary>The session to program in; null stays in the current session.</summary>
    public byte? Session { get; init; } = 2;

    /// <summary>Send ControlDTCSetting off (85 02) and CommunicationControl (28 03 01) to the ECU first, without asking for answers.</summary>
    public bool QuietBus { get; init; }

    /// <summary>The security level to unlock (odd: 1, 3 …), or null for none.</summary>
    public byte? SecurityLevel { get; init; } = 1;

    public ISeedKeyAlgorithm? SeedKey { get; init; }

    /// <summary>RoutineControl to erase every segment before writing any (FF00 eraseMemory, with the ALFID, address and size), or null.</summary>
    public ushort? EraseRoutine { get; init; } = 0xFF00;

    /// <summary>RoutineControl to run after writing (FF01 checkProgrammingDependencies), or null. A first status byte other than 0 is a failure; no status record at all counts as passed.</summary>
    public ushort? CheckRoutine { get; init; } = 0xFF01;

    /// <summary>Read every segment back with RequestUpload and compare it.</summary>
    public bool VerifyByUpload { get; init; }

    /// <summary>ECUReset (hard) at the end. Without it, a quiet bus is undone at the end.</summary>
    public bool ResetAfter { get; init; } = true;

    /// <summary>The dataFormatIdentifier for RequestDownload: 0 = neither compressed nor encrypted.</summary>
    public byte DataFormat { get; init; }

    /// <summary>The addressAndLengthFormatIdentifier: 0x44 = 4-byte size and 4-byte address.</summary>
    public byte AddressAndLengthFormat { get; init; } = 0x44;

    /// <summary>How long to wait for the erase routine (it usually answers responsePending meanwhile).</summary>
    public TimeSpan EraseTimeout { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>Where a flash job is.</summary>
public sealed record FlashProgress(string Step, long Done, long Total)
{
    public double Fraction => Total <= 0 ? 0 : Math.Clamp((double)Done / Total, 0, 1);
}

/// <summary>Programs a <see cref="FirmwareImage"/> into an ECU over UDS.</summary>
public sealed class UdsFlasher(UdsClient uds)
{
    public UdsClient Uds { get; } = uds;

    /// <summary>
    /// True once the first erase (or, without an erase routine, the first download) went out: from then on
    /// a failure may leave the ECU holding only part of an image.
    /// </summary>
    public bool MemoryChanged { get; private set; }

    /// <summary>
    /// Runs the whole sequence: sessions, unlock, then erase every segment, download every segment and
    /// (optionally) read every segment back; then the check routine and a reset. Erasing all first matters
    /// when two segments share a sector: erasing the second must not wipe the first after it was written.
    /// Stops at the first failure with its exception. Without a reset at the end (or after a failure), a quiet
    /// bus is undone: DTC setting on (85 01) and communication on (28 00 01).
    /// </summary>
    public async Task FlashAsync(FirmwareImage image, FlashOptions options, IProgress<FlashProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(options);
        CancellationToken ct = cancellationToken;
        long total = image.TotalBytes;
        long before = 0;
        void Step(string text, long done = -1) => progress?.Report(new FlashProgress(text, done < 0 ? before : done, total));

        MemoryChanged = false;
        bool dtcSettingOff = false;
        bool communicationOff = false;
        bool reset = false;
        try
        {
            if (options.ExtendedSessionFirst)
            {
                Step("Extended session");
                await Uds.StartSessionAsync(3, ct).ConfigureAwait(false);
            }

            if (options.QuietBus)
            {
                Step("DTC setting off, communication off");
                dtcSettingOff = true;
                await Uds.RequestAsync([0x85, 0x82], expectResponse: false, cancellationToken: ct).ConfigureAwait(false);
                communicationOff = true;
                await Uds.RequestAsync([0x28, 0x83, 0x01], expectResponse: false, cancellationToken: ct).ConfigureAwait(false);
            }

            if (options.Session is byte session)
            {
                Step(global::CanToolBox.Diagnostics.Uds.SessionName(session) + " session");
                await Uds.StartSessionAsync(session, ct).ConfigureAwait(false);
            }

            if (options.SecurityLevel is byte level)
            {
                ISeedKeyAlgorithm algorithm = options.SeedKey ?? throw new InvalidOperationException("Unlocking needs a seed→key algorithm.");
                Step($"Unlock level {level}");
                await Uds.UnlockAsync(level, algorithm, ct).ConfigureAwait(false);
            }

            if (options.EraseRoutine is ushort erase)
            {
                TimeSpan normalPending = Uds.PendingTimeout;
                foreach (FirmwareSegment segment in image.Segments)
                {
                    byte[] range = [options.AddressAndLengthFormat, .. UdsClient.AddressAndSize(segment.Address, (uint)segment.Data.Length, options.AddressAndLengthFormat)];
                    Step($"Erase {segment}");
                    MemoryChanged = true;
                    Uds.PendingTimeout = options.EraseTimeout > normalPending ? options.EraseTimeout : normalPending;
                    try
                    {
                        byte[] status = await Uds.RoutineAsync(1, erase, range, ct).ConfigureAwait(false);
                        if (status.Length > 0 && status[0] != 0) throw new InvalidOperationException($"Erasing {segment} failed: routine status {UdsClient.Hex(status)}.");
                    }
                    finally
                    {
                        Uds.PendingTimeout = normalPending;
                    }
                }
            }

            foreach (FirmwareSegment segment in image.Segments)
            {
                long start = before;
                Step($"Write {segment}");
                MemoryChanged = true;
                await Uds.DownloadAsync(
                    segment.Address,
                    segment.Data,
                    new InlineProgress<long>(sent => Step($"Write {segment}", start + sent)),
                    options.DataFormat,
                    options.AddressAndLengthFormat,
                    ct).ConfigureAwait(false);
                before += segment.Data.Length;
            }

            if (options.VerifyByUpload)
            {
                foreach (FirmwareSegment segment in image.Segments)
                {
                    Step($"Read back {segment}");
                    byte[] back = await Uds.UploadAsync(segment.Address, (uint)segment.Data.Length, null, 0, options.AddressAndLengthFormat, ct).ConfigureAwait(false);
                    int bad = FirstDifference(segment.Data, back);
                    if (bad >= 0) throw new InvalidDataException($"Read back differs at {segment.Address + (uint)bad:X8}: wrote {segment.Data[bad]:X2}, read {back[bad]:X2}.");
                }
            }

            if (options.CheckRoutine is ushort check)
            {
                Step("Check programming dependencies");

                // Only a positive response gets here. Its first status byte, when there is one, must be 0. Some ECUs
                // send no status record at all; that counts as passed, since the routine was accepted and ran,
                // but the step says so rather than claiming a checked result.
                byte[] status = await Uds.RoutineAsync(1, check, null, ct).ConfigureAwait(false);
                if (status.Length > 0 && status[0] != 0) throw new InvalidOperationException($"The check routine {check:X4} failed: status {UdsClient.Hex(status)}.");
                Step(status.Length == 0 ? "Check programming dependencies: passed (no status record)" : "Check programming dependencies: passed");
            }

            if (options.ResetAfter)
            {
                Step("ECU reset");
                await Uds.ResetAsync(1, ct).ConfigureAwait(false);
                reset = true;
            }
        }
        finally
        {
            if (!reset && (dtcSettingOff || communicationOff)) await RestoreBusAsync(dtcSettingOff, communicationOff, Step).ConfigureAwait(false);
        }

        Step("Done", total);
    }

    /// <summary>
    /// Undoes a quiet bus when no reset did: DTC setting on (85 81) and communication on, receive and transmit
    /// (28 80 01), without asking for answers. Runs even after a cancel; a failure here is not reported over
    /// the one that brought us here.
    /// </summary>
    private async Task RestoreBusAsync(bool dtcSetting, bool communication, Action<string, long> step)
    {
        step("DTC setting on, communication on", -1);
        try
        {
            if (communication) await Uds.RequestAsync([0x28, 0x80, 0x01], expectResponse: false, cancellationToken: CancellationToken.None).ConfigureAwait(false);
            if (dtcSetting) await Uds.RequestAsync([0x85, 0x81], expectResponse: false, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or UdsTransportException or IOException or InvalidOperationException or ObjectDisposedException)
        {
            step("Could not undo the quiet bus: " + ex.Message, -1);
        }
    }

    private static int FirstDifference(byte[] a, byte[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        int at = a.AsSpan(0, n).CommonPrefixLength(b.AsSpan(0, n));
        return at < n ? at : a.Length == b.Length ? -1 : n;
    }

    /// <summary>Reports at once on the calling thread, unlike <see cref="Progress{T}"/>.</summary>
    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
