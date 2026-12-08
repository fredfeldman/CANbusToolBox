using System.Globalization;

namespace CanToolBox.Cli;

/// <summary>A command line mistake: the message is shown with the command's usage, and the exit code is 2.</summary>
internal sealed class UsageException(string message) : Exception(message);

/// <summary>One option a command takes: <c>--name VALUE</c>, or <c>--name</c> alone when <see cref="Value"/> is null.</summary>
internal sealed record CliOption(string Name, string? Value, string Description, bool Repeatable = false);

/// <summary>
/// The arguments of one command: values in order, and options as <c>--name value</c>, <c>--name=value</c> or
/// <c>-o value</c>. Options the command does not take are refused, so a typo is not silently ignored.
/// </summary>
internal sealed class CliArgs
{
    private readonly Dictionary<string, List<string>> _options = new(StringComparer.Ordinal);

    private CliArgs()
    {
    }

    public List<string> Values { get; } = [];

    public static CliArgs Parse(IReadOnlyList<string> args, IReadOnlyList<CliOption> known)
    {
        var parsed = new CliArgs();
        var byName = known.ToDictionary(o => o.Name, StringComparer.Ordinal);
        bool onlyValues = false;
        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            if (onlyValues || !arg.StartsWith('-') || arg == "-" || IsNumber(arg))
            {
                parsed.Values.Add(arg);
                continue;
            }

            if (arg == "--")
            {
                onlyValues = true;
                continue;
            }

            string name = arg.TrimStart('-');
            string? inline = null;
            int eq = name.IndexOf('=', StringComparison.Ordinal);
            if (eq >= 0)
            {
                inline = name[(eq + 1)..];
                name = name[..eq];
            }

            if (name == "o") name = "output";
            if (!byName.TryGetValue(name, out CliOption? option))
            {
                throw new UsageException($"Unknown option {arg}.");
            }

            string value;
            if (option.Value is null)
            {
                if (inline is not null) throw new UsageException($"--{name} takes no value.");
                value = "true";
            }
            else if (inline is not null)
            {
                value = inline;
            }
            else if (i + 1 < args.Count)
            {
                value = args[++i];
            }
            else
            {
                throw new UsageException($"--{name} needs a value ({option.Value}).");
            }

            if (!parsed._options.TryGetValue(name, out List<string>? list)) parsed._options[name] = list = [];
            if (list.Count > 0 && !option.Repeatable) throw new UsageException($"--{name} is given twice.");
            list.Add(value);
        }

        return parsed;
    }

    public bool Has(string name) => _options.ContainsKey(name);

    public string? Get(string name) => _options.TryGetValue(name, out List<string>? list) ? list[^1] : null;

    public IReadOnlyList<string> All(string name) => _options.TryGetValue(name, out List<string>? list) ? list : [];

    /// <summary>The value at <paramref name="index"/>, or a usage error naming what is missing.</summary>
    public string Value(int index, string what) =>
        index < Values.Count ? Values[index] : throw new UsageException($"Give the {what}.");

    public void NoMoreValuesThan(int count)
    {
        if (Values.Count > count) throw new UsageException($"Unexpected '{Values[count]}'.");
    }

    public string Required(string name) => Get(name) ?? throw new UsageException($"--{name} is required.");

    public double? Number(string name, double min, double max)
    {
        if (Get(name) is not { } text) return null;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || double.IsNaN(v) || v < min || v > max)
        {
            throw new UsageException(string.Create(CultureInfo.InvariantCulture, $"--{name}: '{text}' is not a number from {min} to {max}."));
        }

        return v;
    }

    public TimeSpan? Duration(string name)
    {
        if (Get(name) is not { } text) return null;
        return CliValues.TryParseDuration(text, out TimeSpan t) && t > TimeSpan.Zero
            ? t
            : throw new UsageException($"--{name}: '{text}' is not a time; write 30s, 500ms, 10m or 2h.");
    }

    public int? Bitrate(string name)
    {
        if (Get(name) is not { } text) return null;
        return CliValues.TryParseBitrate(text, out int bps)
            ? bps
            : throw new UsageException($"--{name}: '{text}' is not a bitrate; write 500k, 1M or 250000.");
    }

    private static bool IsNumber(string arg) => double.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
}

/// <summary>Times and bitrates as people type them.</summary>
internal static class CliValues
{
    /// <summary>"30s", "500ms", "10m", "2h", or a bare number of seconds.</summary>
    public static bool TryParseDuration(string text, out TimeSpan value)
    {
        value = TimeSpan.Zero;
        text = text.Trim().ToLowerInvariant();
        (string number, double scale) = text switch
        {
            _ when text.EndsWith("ms", StringComparison.Ordinal) => (text[..^2], 0.001),
            _ when text.EndsWith('s') => (text[..^1], 1.0),
            _ when text.EndsWith("min", StringComparison.Ordinal) => (text[..^3], 60.0),
            _ when text.EndsWith('m') => (text[..^1], 60.0),
            _ when text.EndsWith('h') => (text[..^1], 3600.0),
            _ => (text, 1.0),
        };
        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) || !double.IsFinite(n) || n < 0) return false;
        double seconds = n * scale;
        if (seconds > TimeSpan.MaxValue.TotalSeconds / 2) return false;
        value = TimeSpan.FromSeconds(seconds);
        return true;
    }

    /// <summary>"500k", "1M", "19.2k" or "250000" bit/s.</summary>
    public static bool TryParseBitrate(string text, out int value)
    {
        value = 0;
        text = text.Trim();
        double scale = 1;
        if (text.EndsWith('k') || text.EndsWith('K'))
        {
            scale = 1_000;
            text = text[..^1];
        }
        else if (text.EndsWith('M') || text.EndsWith('m'))
        {
            scale = 1_000_000;
            text = text[..^1];
        }

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) || !double.IsFinite(n)) return false;
        double bps = Math.Round(n * scale);
        if (bps < 1_000 || bps > 20_000_000) return false;
        value = (int)bps;
        return true;
    }
}
