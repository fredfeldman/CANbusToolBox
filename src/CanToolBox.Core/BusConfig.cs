namespace CanToolBox.Core;

/// <summary>How to set up a channel when it is opened.</summary>
public sealed record BusConfig
{
    /// <summary>Logical channel number stamped on every frame from this channel (1-based, as in "CAN1").</summary>
    public int Channel { get; init; } = 1;

    public int NominalBitrate { get; init; } = 500_000;
    public double NominalSamplePoint { get; init; } = 0.875;

    /// <summary>Raw nominal segments; when set, they win over <see cref="NominalBitrate"/> and <see cref="NominalSamplePoint"/>.</summary>
    public BitTimingSegments? NominalSegments { get; init; }

    /// <summary>Accept and send CAN FD frames.</summary>
    public bool FdEnabled { get; init; }

    /// <summary>CAN FD data-phase bitrate, used by frames with BRS set.</summary>
    public int DataBitrate { get; init; } = 2_000_000;
    public double DataSamplePoint { get; init; } = 0.75;
    public BitTimingSegments? DataSegments { get; init; }

    /// <summary>Accept and send CAN XL frames.</summary>
    public bool XlEnabled { get; init; }
    public int XlDataBitrate { get; init; } = 10_000_000;

    /// <summary>Never send anything, not even acknowledge bits.</summary>
    public bool ListenOnly { get; init; }

    /// <summary>Report this channel's own transmitted frames as <see cref="FrameDirection.TxEcho"/>.</summary>
    public bool ReceiveOwnMessages { get; init; } = true;

    /// <summary>Switch the adapter's 120 Ω termination on or off; null leaves it as it is.</summary>
    public bool? Termination { get; init; }

    /// <summary>Settings only one adapter understands, such as the serial baud rate for SLCAN.</summary>
    public IReadOnlyDictionary<string, string> AdapterOptions { get; init; } = new Dictionary<string, string>();
}
