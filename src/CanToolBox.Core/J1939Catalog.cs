using System.Globalization;

namespace CanToolBox.Core;

/// <summary>
/// A suspect parameter of a parameter group: where it sits (J1939 numbering, little endian) and how it scales.
/// </summary>
/// <param name="StartBit">The lowest bit, counted from bit 0 of byte 0 (J1939's byte 1, bit 1).</param>
public sealed record J1939Spn(uint Spn, string Name, int StartBit, int Length, double Resolution, double Offset, string Unit)
{
    /// <summary>Two-bit states (switches, "active" flags): off, on, error, not available.</summary>
    public bool IsState => Length == 2 && Resolution == 1 && Offset == 0 && Unit.Length == 0;
}

/// <summary>A parameter group: its number, acronym, name and the parameters this tool knows in it.</summary>
public sealed record J1939Pgn(uint Pgn, string Acronym, string Name, int Length, IReadOnlyList<J1939Spn> Spns)
{
    public override string ToString() => Acronym.Length > 0 ? $"{Acronym} ({Name})" : Name;
}

/// <summary>
/// Names of common SAE J1939 parameter groups (PGNs) and suspect parameters (SPNs), the layout and scaling of the
/// usual engine, transmission, brake and vehicle groups, and the failure mode identifier (FMI) texts. A short
/// built-in list, so DM1 codes and broadcast data read as names without a DBC; a J1939 DBC still wins when loaded.
/// </summary>
public static class J1939Catalog
{
    private static readonly Dictionary<uint, J1939Pgn> PgnTable = BuildPgns();
    private static readonly Dictionary<uint, string> SpnNames = BuildSpnNames();

    /// <summary>Every parameter group in the list, by PGN.</summary>
    public static IReadOnlyCollection<J1939Pgn> Pgns => PgnTable.Values;

    public static J1939Pgn? FindPgn(uint pgn)
    {
        if (PgnTable.TryGetValue(pgn, out J1939Pgn? known)) return known;
        if (pgn is >= 0xFF00 and <= 0xFFFF) return new J1939Pgn(pgn, "PropB", "Proprietary B", 8, []);
        return null;
    }

    /// <summary>"EEC1 (Electronic Engine Controller 1)", "Proprietary B", or "PGN 12345".</summary>
    public static string PgnText(uint pgn) => FindPgn(pgn)?.ToString() ?? string.Create(CultureInfo.InvariantCulture, $"PGN {pgn}");

    public static string? SpnName(uint spn) => SpnNames.GetValueOrDefault(spn);

    /// <summary>"SPN 110 Engine Coolant Temperature", or "SPN 9999" when the name is not in the list.</summary>
    public static string SpnText(uint spn) => SpnName(spn) is { } name
        ? string.Create(CultureInfo.InvariantCulture, $"SPN {spn} {name}")
        : string.Create(CultureInfo.InvariantCulture, $"SPN {spn}");

    /// <summary>The failure mode identifier's meaning (SAE J1939-73).</summary>
    public static string FmiName(byte fmi) => fmi switch
    {
        0 => "above normal, most severe",
        1 => "below normal, most severe",
        2 => "erratic",
        3 => "voltage above normal",
        4 => "voltage below normal",
        5 => "current below normal",
        6 => "current above normal",
        7 => "mechanical system not responding",
        8 => "abnormal frequency",
        9 => "abnormal update rate",
        10 => "abnormal rate of change",
        11 => "root cause not known",
        12 => "bad device",
        13 => "out of calibration",
        14 => "special instructions",
        15 => "above normal, least severe",
        16 => "above normal, moderately severe",
        17 => "below normal, least severe",
        18 => "below normal, moderately severe",
        19 => "received network data in error",
        20 => "data drifted high",
        21 => "data drifted low",
        31 => "condition exists",
        _ => "reserved",
    };

    /// <summary>Texts of a two-bit state parameter.</summary>
    public static IReadOnlyDictionary<long, string> StateTexts { get; } = new Dictionary<long, string>
    {
        [0] = "Off",
        [1] = "On",
        [2] = "Error",
        [3] = "Not available",
    };

    /// <summary>A parameter at J1939 position "byte" or "byte.bit" (both from 1).</summary>
    private static J1939Spn S(uint spn, string name, string position, int length, double resolution = 1, double offset = 0, string unit = "")
    {
        string[] parts = position.Split('.');
        int bytePos = int.Parse(parts[0], CultureInfo.InvariantCulture);
        int bitPos = parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 1;
        return new J1939Spn(spn, name, ((bytePos - 1) * 8) + bitPos - 1, length, resolution, offset, unit);
    }

    private static J1939Spn Temp8(uint spn, string name, string position) => S(spn, name, position, 8, 1, -40, "°C");

    private static J1939Spn Temp16(uint spn, string name, string position) => S(spn, name, position, 16, 0.03125, -273, "°C");

    private static J1939Spn Percent(uint spn, string name, string position) => S(spn, name, position, 8, 0.4, 0, "%");

    private static J1939Spn Torque(uint spn, string name, string position) => S(spn, name, position, 8, 1, -125, "%");

    private static J1939Spn Rpm(uint spn, string name, string position) => S(spn, name, position, 16, 0.125, 0, "rpm");

    private static J1939Spn Speed16(uint spn, string name, string position) => S(spn, name, position, 16, 1.0 / 256, 0, "km/h");

    private static J1939Spn State(uint spn, string name, string position) => S(spn, name, position, 2);

    private static Dictionary<uint, J1939Pgn> BuildPgns()
    {
        J1939Pgn[] list =
        [
            // Requests, transport, network management.
            new(0xEA00, "RQST", "Request", 3, []),
            new(0xEE00, "AC", "Address Claimed", 8, []),
            new(0xFED8, "CA", "Commanded Address", 9, []),
            new(0xE800, "ACKM", "Acknowledgment", 8, []),
            new(0xEC00, "TP.CM", "Transport Protocol – Connection Management", 8, []),
            new(0xEB00, "TP.DT", "Transport Protocol – Data Transfer", 8, []),
            new(0xEF00, "PropA", "Proprietary A", 8, []),
            new(0x1EF00, "PropA2", "Proprietary A2", 8, []),

            // Diagnostics (J1939-73).
            new(0xFECA, "DM1", "Active Diagnostic Trouble Codes", 8, []),
            new(0xFECB, "DM2", "Previously Active Diagnostic Trouble Codes", 8, []),
            new(0xFECC, "DM3", "Diagnostic Data Clear/Reset of Previously Active DTCs", 0, []),
            new(0xFECD, "DM4", "Freeze Frame Parameters", 8, []),
            new(0xFECE, "DM5", "Diagnostic Readiness 1", 8, []),
            new(0xFECF, "DM6", "Emission Related Pending DTCs", 8, []),
            new(0xE300, "DM7", "Command Non-Continuously Monitored Test", 8, []),
            new(0xFED0, "DM8", "Test Results for Non-Continuously Monitored Systems", 8, []),
            new(0xFED2, "DM10", "Non-Continuously Monitored Systems Test Identifiers Support", 8, []),
            new(0xFED3, "DM11", "Diagnostic Data Clear/Reset for Active DTCs", 0, []),
            new(0xFED4, "DM12", "Emissions-Related Active DTCs", 8, []),
            new(0xDF00, "DM13", "Stop Start Broadcast", 8, []),
            new(0xD300, "DM19", "Calibration Information", 20, []),
            new(0xC200, "DM20", "Monitor Performance Ratio", 9, []),
            new(0xC100, "DM21", "Diagnostic Readiness 2", 8, []),

            // Identification.
            new(0xFEDA, "SOFT", "Software Identification", 8, []),
            new(0xFEEB, "CI", "Component Identification", 8, []),
            new(0xFEEC, "VI", "Vehicle Identification", 8, []),
            new(0xFDC5, "ECUID", "ECU Identification Information", 8, []),

            // Engine.
            new(0x0000, "TSC1", "Torque/Speed Control 1", 8,
            [
                S(695, "Engine Override Control Mode", "1.1", 2),
                S(696, "Engine Requested Speed Control Conditions", "1.3", 2),
                S(897, "Override Control Mode Priority", "1.5", 2),
                Rpm(898, "Engine Requested Speed/Speed Limit", "2"),
                Torque(518, "Engine Requested Torque/Torque Limit", "4"),
            ]),
            new(0xF004, "EEC1", "Electronic Engine Controller 1", 8,
            [
                S(899, "Engine Torque Mode", "1.1", 4),
                S(4154, "Actual Engine - Percent Torque High Resolution", "1.5", 4, 0.125, 0, "%"),
                Torque(512, "Driver's Demand Engine - Percent Torque", "2"),
                Torque(513, "Actual Engine - Percent Torque", "3"),
                Rpm(190, "Engine Speed", "4"),
                S(1483, "Source Address of Controlling Device for Engine Control", "6", 8),
                S(1675, "Engine Starter Mode", "7.1", 4),
                Torque(2432, "Engine Demand - Percent Torque", "8"),
            ]),
            new(0xF003, "EEC2", "Electronic Engine Controller 2", 8,
            [
                State(558, "Accelerator Pedal 1 Low Idle Switch", "1.1"),
                State(559, "Accelerator Pedal Kickdown Switch", "1.3"),
                State(1437, "Road Speed Limit Status", "1.5"),
                Percent(91, "Accelerator Pedal Position 1", "2"),
                S(92, "Engine Percent Load At Current Speed", "3", 8, 1, 0, "%"),
                Percent(974, "Remote Accelerator Pedal Position", "4"),
                Percent(29, "Accelerator Pedal Position 2", "5"),
            ]),
            new(0xFEDF, "EEC3", "Electronic Engine Controller 3", 8,
            [
                Torque(514, "Nominal Friction - Percent Torque", "1"),
                Rpm(515, "Engine's Desired Operating Speed", "2"),
            ]),
            new(0xFEEE, "ET1", "Engine Temperature 1", 8,
            [
                Temp8(110, "Engine Coolant Temperature", "1"),
                Temp8(174, "Engine Fuel Temperature 1", "2"),
                Temp16(175, "Engine Oil Temperature 1", "3"),
                Temp16(176, "Engine Turbocharger Oil Temperature", "5"),
                Temp8(52, "Engine Intercooler Temperature", "7"),
                Percent(1134, "Engine Intercooler Thermostat Opening", "8"),
            ]),
            new(0xFEEF, "EFL/P1", "Engine Fluid Level/Pressure 1", 8,
            [
                S(94, "Engine Fuel Delivery Pressure", "1", 8, 4, 0, "kPa"),
                S(22, "Engine Extended Crankcase Blow-by Pressure", "2", 8, 0.05, 0, "kPa"),
                Percent(98, "Engine Oil Level", "3"),
                S(100, "Engine Oil Pressure", "4", 8, 4, 0, "kPa"),
                S(101, "Engine Crankcase Pressure", "5", 16, 1.0 / 128, -250, "kPa"),
                S(109, "Engine Coolant Pressure", "7", 8, 2, 0, "kPa"),
                Percent(111, "Engine Coolant Level", "8"),
            ]),
            new(0xFEF2, "LFE", "Fuel Economy (Liquid)", 8,
            [
                S(183, "Engine Fuel Rate", "1", 16, 0.05, 0, "L/h"),
                S(184, "Engine Instantaneous Fuel Economy", "3", 16, 1.0 / 512, 0, "km/L"),
                S(185, "Engine Average Fuel Economy", "5", 16, 1.0 / 512, 0, "km/L"),
                Percent(51, "Engine Throttle Valve 1 Position", "7"),
                Percent(3673, "Engine Throttle Valve 2 Position", "8"),
            ]),
            new(0xFEF6, "IC1", "Inlet/Exhaust Conditions 1", 8,
            [
                S(81, "Engine Diesel Particulate Filter Inlet Pressure", "1", 8, 0.5, 0, "kPa"),
                S(102, "Engine Intake Manifold #1 Pressure", "2", 8, 2, 0, "kPa"),
                Temp8(105, "Engine Intake Manifold 1 Temperature", "3"),
                S(106, "Engine Air Inlet Pressure", "4", 8, 2, 0, "kPa"),
                S(107, "Engine Air Filter 1 Differential Pressure", "5", 8, 0.05, 0, "kPa"),
                Temp16(173, "Engine Exhaust Gas Temperature", "6"),
                S(112, "Engine Coolant Filter Differential Pressure", "8", 8, 0.5, 0, "kPa"),
            ]),
            new(0xFEE5, "HOURS", "Engine Hours, Revolutions", 8,
            [
                S(247, "Engine Total Hours of Operation", "1", 32, 0.05, 0, "h"),
                S(249, "Engine Total Revolutions", "5", 32, 1000, 0, "r"),
            ]),
            new(0xFEE9, "LFC", "Fuel Consumption (Liquid)", 8,
            [
                S(182, "Engine Trip Fuel", "1", 32, 0.5, 0, "L"),
                S(250, "Engine Total Fuel Used", "5", 32, 0.5, 0, "L"),
            ]),
            new(0xFEBD, "FD", "Fan Drive", 8,
            [
                Percent(975, "Engine Fan 1 Estimated Percent Speed", "1"),
                S(977, "Fan Drive State", "2.1", 4),
                Rpm(1639, "Fan Speed", "3"),
            ]),
            new(0xFEE3, "EC1", "Engine Configuration 1", 39, []),
            new(0xFEE4, "SHUTDN", "Shutdown", 8, []),
            new(0xFEDC, "IO", "Idle Operation", 8, []),
            new(0xFEDD, "TC", "Turbocharger", 8, []),
            new(0xFEDB, "EFL/P2", "Engine Fluid Level/Pressure 2", 8, []),

            // Electrical, ambient, vehicle.
            new(0xFEF7, "VEP1", "Vehicle Electrical Power 1", 8,
            [
                S(114, "Net Battery Current", "1", 8, 1, -125, "A"),
                S(115, "Alternator Current", "2", 8, 1, 0, "A"),
                S(167, "Charging System Potential (Voltage)", "3", 16, 0.05, 0, "V"),
                S(168, "Battery Potential / Power Input 1", "5", 16, 0.05, 0, "V"),
                S(158, "Keyswitch Battery Potential", "7", 16, 0.05, 0, "V"),
            ]),
            new(0xFEF5, "AMB", "Ambient Conditions", 8,
            [
                S(108, "Barometric Pressure", "1", 8, 0.5, 0, "kPa"),
                Temp16(170, "Cab Interior Temperature", "2"),
                Temp16(171, "Ambient Air Temperature", "4"),
                Temp8(172, "Engine Air Inlet Temperature", "6"),
                Temp16(79, "Road Surface Temperature", "7"),
            ]),
            new(0xFEF1, "CCVS", "Cruise Control/Vehicle Speed", 8,
            [
                State(69, "Two Speed Axle Switch", "1.1"),
                State(70, "Parking Brake Switch", "1.3"),
                State(1633, "Cruise Control Pause Switch", "1.5"),
                Speed16(84, "Wheel-Based Vehicle Speed", "2"),
                State(595, "Cruise Control Active", "4.1"),
                State(596, "Cruise Control Enable Switch", "4.3"),
                State(597, "Brake Switch", "4.5"),
                State(598, "Clutch Switch", "4.7"),
                State(599, "Cruise Control Set Switch", "5.1"),
                State(600, "Cruise Control Coast (Decelerate) Switch", "5.3"),
                State(601, "Cruise Control Resume Switch", "5.5"),
                State(602, "Cruise Control Accelerate Switch", "5.7"),
                S(86, "Cruise Control Set Speed", "6", 8, 1, 0, "km/h"),
                S(976, "PTO Governor State", "7.1", 5),
                S(527, "Cruise Control States", "7.6", 3),
                State(968, "Engine Idle Increment Switch", "8.1"),
                State(967, "Engine Idle Decrement Switch", "8.3"),
                State(966, "Engine Test Mode Switch", "8.5"),
                State(1237, "Engine Shutdown Override Switch", "8.7"),
            ]),
            new(0xFEE0, "VD", "Vehicle Distance", 8,
            [
                S(244, "Trip Distance", "1", 32, 0.125, 0, "km"),
                S(245, "Total Vehicle Distance", "5", 32, 0.125, 0, "km"),
            ]),
            new(0xFEC1, "VDHR", "High Resolution Vehicle Distance", 8,
            [
                S(917, "High Resolution Total Vehicle Distance", "1", 32, 0.005, 0, "km"),
                S(918, "High Resolution Trip Distance", "5", 32, 0.005, 0, "km"),
            ]),
            new(0xFEFC, "DD", "Dash Display", 8,
            [
                Percent(80, "Washer Fluid Level", "1"),
                Percent(96, "Fuel Level 1", "2"),
                S(95, "Engine Fuel Filter Differential Pressure", "3", 8, 2, 0, "kPa"),
                S(99, "Engine Oil Filter Differential Pressure", "4", 8, 0.5, 0, "kPa"),
                Temp16(169, "Cargo Ambient Temperature", "5"),
                Percent(38, "Fuel Level 2", "7"),
            ]),
            new(0xFEF3, "VP", "Vehicle Position", 8,
            [
                S(584, "Latitude", "1", 32, 1e-7, -210, "deg"),
                S(585, "Longitude", "5", 32, 1e-7, -210, "deg"),
            ]),
            new(0xFEE8, "VDS", "Vehicle Direction/Speed", 8,
            [
                S(165, "Compass Bearing", "1", 16, 1.0 / 128, 0, "deg"),
                Speed16(517, "Navigation-Based Vehicle Speed", "3"),
                S(583, "Pitch", "5", 16, 1.0 / 128, -200, "deg"),
                S(580, "Altitude", "7", 16, 0.125, -2500, "m"),
            ]),
            new(0xFEE6, "TD", "Time/Date", 8,
            [
                S(959, "Seconds", "1", 8, 0.25, 0, "s"),
                S(960, "Minutes", "2", 8, 1, 0, "min"),
                S(961, "Hours", "3", 8, 1, 0, "h"),
                S(963, "Month", "4", 8, 1, 0, "months"),
                S(962, "Day", "5", 8, 0.25, 0, "days"),
                S(964, "Year", "6", 8, 1, 1985, "years"),
            ]),
            new(0xFE6C, "TCO1", "Tachograph", 8,
            [
                Speed16(1624, "Tachograph Vehicle Speed", "7"),
            ]),
            new(0xFEE7, "VH", "Vehicle Hours", 8, []),
            new(0xFEEA, "VW", "Vehicle Weight", 8, []),
            new(0xFEED, "CCSS", "Cruise Control/Vehicle Speed Setup", 8, []),
            new(0xFEF0, "PTO", "Power Takeoff Information", 8, []),
            new(0xFEF4, "TIRE", "Tire Condition", 8, []),
            new(0xFEF8, "TRF1", "Transmission Fluids 1", 8, []),
            new(0xFEF9, "AI", "Axle Information", 8, []),
            new(0xFEFA, "B", "Brakes", 8, []),
            new(0xFEFB, "RF", "Retarder Fluids", 8, []),
            new(0xFEFF, "WFI", "Water in Fuel Indicator", 8, []),
            new(0xFEAE, "AIR1", "Air Supply Pressure", 8, []),

            // Transmission, brakes, retarder.
            new(0xF002, "ETC1", "Electronic Transmission Controller 1", 8,
            [
                State(560, "Transmission Driveline Engaged", "1.1"),
                State(573, "Transmission Torque Converter Lockup Engaged", "1.3"),
                State(574, "Transmission Shift In Process", "1.5"),
                Rpm(191, "Transmission Output Shaft Speed", "2"),
                Percent(522, "Percent Clutch Slip", "4"),
                State(606, "Engine Momentary Overspeed Enable", "5.1"),
                State(607, "Progressive Shift Disable", "5.3"),
                Rpm(161, "Transmission Input Shaft Speed", "6"),
                S(1482, "Source Address of Controlling Device for Transmission Control", "8", 8),
            ]),
            new(0xF005, "ETC2", "Electronic Transmission Controller 2", 8,
            [
                S(524, "Transmission Selected Gear", "1", 8, 1, -125),
                S(526, "Transmission Actual Gear Ratio", "2", 16, 0.001),
                S(523, "Transmission Current Gear", "4", 8, 1, -125),
            ]),
            new(0xF001, "EBC1", "Electronic Brake Controller 1", 8,
            [
                State(561, "ASR Engine Control Active", "1.1"),
                State(562, "ASR Brake Control Active", "1.3"),
                State(563, "Anti-Lock Braking (ABS) Active", "1.5"),
                State(1121, "EBS Brake Switch", "1.7"),
                Percent(521, "Brake Pedal Position", "2"),
            ]),
            new(0xFEBF, "EBC2", "Wheel Speed Information", 8,
            [
                Speed16(904, "Front Axle Speed", "1"),
            ]),
            new(0xF000, "ERC1", "Electronic Retarder Controller 1", 8,
            [
                S(900, "Retarder Torque Mode", "1.1", 4),
                Torque(520, "Actual Retarder - Percent Torque", "2"),
            ]),
            new(0x0100, "TC1", "Transmission Control 1", 8, []),

            // Aftertreatment.
            new(0xFE56, "AT1T1I", "Aftertreatment 1 Diesel Exhaust Fluid Tank 1 Information", 8,
            [
                Percent(1761, "Aftertreatment 1 Diesel Exhaust Fluid Tank Volume", "1"),
                Temp8(3031, "Aftertreatment 1 Diesel Exhaust Fluid Tank Temperature", "2"),
            ]),
        ];
        return list.ToDictionary(p => p.Pgn);
    }

    private static Dictionary<uint, string> BuildSpnNames()
    {
        var names = new Dictionary<uint, string>
        {
            // Parameters that often appear in DM1 but are not in a group above.
            [27] = "Engine EGR 1 Valve Position",
            [97] = "Water In Fuel Indicator",
            [157] = "Engine Fuel 1 Injector Metering Rail 1 Pressure",
            [164] = "Engine Injection Control Pressure",
            [237] = "Vehicle Identification Number",
            [412] = "Engine EGR 1 Temperature",
            [629] = "Controller #1",
            [639] = "J1939 Network #1, Primary Vehicle Network",
            [651] = "Engine Injector Cylinder #01",
            [652] = "Engine Injector Cylinder #02",
            [653] = "Engine Injector Cylinder #03",
            [654] = "Engine Injector Cylinder #04",
            [655] = "Engine Injector Cylinder #05",
            [656] = "Engine Injector Cylinder #06",
            [723] = "Engine Speed Sensor #2",
            [1127] = "Engine Turbocharger 1 Boost Pressure",
            [1209] = "Engine Exhaust Pressure 1",
            [1569] = "Engine Protection Torque Derate",
            [3216] = "Aftertreatment 1 Intake NOx 1",
            [3226] = "Aftertreatment 1 Outlet NOx 1",
            [3242] = "Aftertreatment 1 Diesel Particulate Filter Intake Gas Temperature",
            [3246] = "Aftertreatment 1 Diesel Particulate Filter Outlet Gas Temperature",
            [3251] = "Aftertreatment 1 Diesel Particulate Filter Differential Pressure",
            [3361] = "Aftertreatment 1 Diesel Exhaust Fluid Dosing Unit",
            [3364] = "Aftertreatment 1 Diesel Exhaust Fluid Tank Quality",
            [3719] = "Aftertreatment 1 Diesel Particulate Filter Soot Load Percent",
            [3720] = "Aftertreatment 1 Diesel Particulate Filter Ash Load Percent",
            [4364] = "Aftertreatment 1 SCR Conversion Efficiency",
            [5246] = "Aftertreatment SCR Operator Inducement Severity",
        };
        foreach (J1939Spn s in PgnTable.Values.SelectMany(p => p.Spns)) names.TryAdd(s.Spn, s.Name);
        return names;
    }
}
