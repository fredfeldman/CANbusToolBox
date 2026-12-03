namespace CanToolBox.Adapters.Slcan;

/// <summary>
/// The differences between SLCAN firmwares. They share the frame syntax but not the
/// bitrate codes, the listen-only command, or whether commands are answered at all.
/// </summary>
public sealed record SlcanDialect
{
    /// <summary>Stable name, used in <c>AdapterOptions["dialect"]</c>.</summary>
    public required string Name { get; init; }

    public required string DisplayName { get; init; }

    /// <summary>Nominal bitrates and their <c>Sn</c> digit.</summary>
    public required IReadOnlyDictionary<int, char> NominalBitrateCodes { get; init; }

    /// <summary>CAN FD data bitrates and their <c>Yn</c> digit; empty when the firmware has no CAN FD.</summary>
    public required IReadOnlyDictionary<int, char> DataBitrateCodes { get; init; }

    /// <summary>
    /// True when the firmware answers every command with CR (OK) or BEL (error).
    /// When false, commands go unanswered and only <c>V</c> proves the device is alive.
    /// </summary>
    public required bool AnswersCommands { get; init; }

    /// <summary>How listen-only mode is entered.</summary>
    public required ListenOnlyStyle ListenOnly { get; init; }

    public bool SupportsFd => DataBitrateCodes.Count > 0;

    /// <summary>
    /// The original Lawicel CAN232/CANUSB command set, also used by USBtin and most
    /// generic SLCAN firmwares. Classic CAN only. Every command is answered.
    /// </summary>
    public static SlcanDialect Lawicel { get; } = new()
    {
        Name = "lawicel",
        DisplayName = "SLCAN (Lawicel)",
        NominalBitrateCodes = new Dictionary<int, char>
        {
            [10_000] = '0', [20_000] = '1', [50_000] = '2', [100_000] = '3', [125_000] = '4',
            [250_000] = '5', [500_000] = '6', [800_000] = '7', [1_000_000] = '8',
        },
        DataBitrateCodes = new Dictionary<int, char>(),
        AnswersCommands = true,
        ListenOnly = ListenOnlyStyle.OpenWithL,
    };

    /// <summary>
    /// The CANable 2.0 firmware (github.com/normaldotcom/canable2-fw), STM32G431 FDCAN.
    /// Used by CANable 2.x and clones such as the Jhoinrch RH-02 PRO / RH-02 Plus.
    /// </summary>
    /// <remarks>
    /// Read from the firmware source: commands get no reply (only <c>V</c> answers), listen-only is
    /// <c>M1</c>, only <c>Y2</c> and <c>Y5</c> exist, no timestamps, no echo of sent frames, no error
    /// frames, and no automatic bus-off recovery (reopen the channel to recover).
    /// <c>S7</c> (750 kbit/s) is left out on purpose: its prescaler in the firmware does not give
    /// 750 kbit/s (the source marks it "VERY INACCURATE").
    /// </remarks>
    public static SlcanDialect CanableFd { get; } = new()
    {
        Name = "canable2",
        DisplayName = "CANable 2.0 FD",
        NominalBitrateCodes = new Dictionary<int, char>
        {
            [10_000] = '0', [20_000] = '1', [50_000] = '2', [83_333] = '9', [100_000] = '3',
            [125_000] = '4', [250_000] = '5', [500_000] = '6', [1_000_000] = '8',
        },
        DataBitrateCodes = new Dictionary<int, char>
        {
            [2_000_000] = '2',
            [5_000_000] = '5',
        },
        AnswersCommands = false,
        ListenOnly = ListenOnlyStyle.ModeM1,
    };

    public static IReadOnlyList<SlcanDialect> All { get; } = [Lawicel, CanableFd];

    public static SlcanDialect? FromName(string? name) =>
        All.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));

    public string SetNominalBitrateCommand(int bitrate)
    {
        return NominalBitrateCodes.TryGetValue(bitrate, out char code)
            ? $"S{code}"
            : throw new ArgumentException($"{DisplayName} firmware has no code for {bitrate} bit/s. Supported: {string.Join(", ", NominalBitrateCodes.Keys.Order())}.", nameof(bitrate));
    }

    public string SetDataBitrateCommand(int bitrate)
    {
        if (!SupportsFd)
        {
            throw new ArgumentException($"{DisplayName} firmware has no CAN FD.", nameof(bitrate));
        }

        return DataBitrateCodes.TryGetValue(bitrate, out char code)
            ? $"Y{code}"
            : throw new ArgumentException($"{DisplayName} firmware has no CAN FD data-bitrate code for {bitrate} bit/s. Supported: {string.Join(", ", DataBitrateCodes.Keys.Order())}.", nameof(bitrate));
    }
}

public enum ListenOnlyStyle
{
    /// <summary>Open the channel with <c>L</c> instead of <c>O</c>.</summary>
    OpenWithL,

    /// <summary>Send <c>M1</c> (silent) before <c>O</c>; <c>M0</c> is normal mode.</summary>
    ModeM1,
}
