using CanToolBox.Core;

namespace CanToolBox.Dbc;

/// <summary>
/// The built-in J1939 parameter groups of <see cref="J1939Catalog"/> as a database: each group a message matched by
/// PGN whatever the priority and addresses, each known parameter a signal with its scale, unit and state texts. Load
/// it after a J1939 DBC so the DBC's definitions win.
/// </summary>
public static class J1939Database
{
    /// <summary>What <see cref="DatabaseFile.Load"/>, the settings and <c>--dbc</c> call it.</summary>
    public const string Name = "J1939 (built-in)";

    /// <summary>Whether <paramref name="path"/> names the built-in database rather than a file: "j1939" or its <see cref="Name"/>.</summary>
    public static bool IsName(string? path) =>
        path is not null && (path.Equals(Name, StringComparison.OrdinalIgnoreCase) || path.Equals("j1939", StringComparison.OrdinalIgnoreCase));

    public static DbcDatabase Create()
    {
        var b = new ImportBuilder(DatabaseFormat.BuiltInJ1939, Name);
        b.Database.Version = "built-in";
        b.Database.Comment = "Common SAE J1939 parameter groups and parameters, built into CANbus Tool Box.";
        b.SetText(b.Database, "ProtocolType", DbcObjectType.Network, "J1939");
        foreach (J1939Pgn pgn in J1939Catalog.Pgns.OrderBy(p => p.Pgn))
        {
            // Priority 6, from the null address; a PDU1 group to everyone. Matching is by PGN only.
            uint id = J1939Id.Build(pgn.Pgn, 0xFE, priority: 6, destination: 0xFF);
            var message = new DbcMessage
            {
                Id = id,
                IsExtended = true,
                Name = KcdParser.Identifier(pgn.Acronym.Length > 0 ? pgn.Acronym : "PGN" + pgn.Pgn),
                Size = Math.Clamp(pgn.Length, 0, 8),
            };
            message.IsJ1939 = true;
            message.Comment = $"{pgn.Name} (PGN {pgn.Pgn})";
            foreach (J1939Spn spn in pgn.Spns)
            {
                double maxRaw = Math.Pow(2, spn.Length) - 1;
                var signal = new DbcSignal
                {
                    Name = KcdParser.Identifier(spn.Name) + "_" + spn.Spn,
                    StartBit = spn.StartBit,
                    Length = spn.Length,
                    ByteOrder = SignalByteOrder.LittleEndian,
                    Factor = spn.Resolution,
                    Offset = spn.Offset,
                    Minimum = spn.Offset,
                    Maximum = spn.Offset + (ValidMax(spn.Length) * spn.Resolution),
                    Unit = spn.Unit,
                };
                signal.Comment = $"SPN {spn.Spn} {spn.Name}";
                signal.MutableAttributes["SPN"] = (double)spn.Spn;
                if (spn.IsState)
                {
                    signal.ValueDescriptions = new Dictionary<long, string>(J1939Catalog.StateTexts);
                }
                else if (spn.Length is 8 or 16 or 32)
                {
                    // The top of the range says the value is missing; just below it, that the sender has an error.
                    signal.ValueDescriptions = new Dictionary<long, string>
                    {
                        [(long)maxRaw] = "Not available",
                        [0xFEL << (spn.Length - 8)] = "Error",
                    };
                }

                message.AddSignal(signal);
            }

            b.SetFrameFormat(message, fd: false);
            b.TryAdd(message);
        }

        DbcDatabase db = b.Build();
        db.AttributeDefinitions = [.. db.AttributeDefinitions, new DbcAttributeDefinition { Name = "SPN", ObjectType = DbcObjectType.Signal, Type = DbcAttributeType.Integer, Maximum = 524287, Default = 0.0 }];
        return db;
    }

    /// <summary>The highest valid raw value: J1939 keeps the top 1/16 of the range (or of each byte) for errors and "not available".</summary>
    private static double ValidMax(int length) => length switch
    {
        <= 2 => 1,
        < 8 => Math.Pow(2, length) - 1,
        8 => 250,
        16 => 64255,
        32 => 4211081215,
        _ => Math.Pow(2, length) - 1,
    };
}
