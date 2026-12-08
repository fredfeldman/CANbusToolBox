using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CanToolBox.Core;
using CanToolBox.Dbc;
using CanToolBox.Logging;
using CommunityToolkit.Mvvm.ComponentModel;

namespace CanToolBox.App.Recording;

/// <summary>
/// The Recording tab: what the ● Record button does. Off, it records every frame to one file. On, it can
/// filter, wait for a start trigger (keeping a few seconds from before it), stop on a trigger, re-arm, and split
/// a long run into numbered files.
/// </summary>
public sealed partial class RecordingViewModel : ObservableObject
{
    /// <summary>The smallest file size a recording is split at.</summary>
    public const double MinSplitMegabytes = 0.1;

    /// <summary>The shortest time a recording is split at.</summary>
    public const int MinSplitSeconds = 1;

    private readonly RecordingSettings _settings;
    private readonly DbcSet _dbc;

    public RecordingViewModel(RecordingSettings settings, DbcSet dbc)
    {
        _settings = settings;
        _dbc = dbc;
        UseOptions = settings.UseOptions;
        Filter = settings.Filter ?? string.Empty;
        StartTrigger = settings.StartTrigger ?? string.Empty;
        StopTrigger = settings.StopTrigger ?? string.Empty;
        PreTriggerSeconds = settings.PreTriggerSeconds ?? string.Empty;
        PostTriggerSeconds = settings.PostTriggerSeconds ?? string.Empty;
        Rearm = settings.Rearm;
        SplitMegabytes = settings.SplitMegabytes ?? string.Empty;
        SplitMinutes = settings.SplitMinutes ?? string.Empty;
        Check();
    }

    /// <summary>Use the settings below; off, ● Record… records every frame to one file.</summary>
    [ObservableProperty]
    public partial bool UseOptions { get; set; }

    [ObservableProperty]
    public partial string Filter { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StartTrigger { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StopTrigger { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PreTriggerSeconds { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PostTriggerSeconds { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool Rearm { get; set; }

    [ObservableProperty]
    public partial string SplitMegabytes { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SplitMinutes { get; set; } = string.Empty;

    /// <summary>What is wrong with the settings, or an empty string.</summary>
    [ObservableProperty]
    public partial string ErrorText { get; set; } = string.Empty;

    /// <summary>What ● Record… will do with these settings.</summary>
    [ObservableProperty]
    public partial string SummaryText { get; set; } = string.Empty;

    /// <summary>The state of the running recording.</summary>
    [ObservableProperty]
    public partial string StateText { get; set; } = "Not recording.";

    /// <summary>The files of the running (or last) recording.</summary>
    public ObservableCollection<string> Files { get; } = [];

    /// <summary>The options for a new recording, or an error. Off, a plain recording.</summary>
    public bool TryBuild(out RecordingOptions options, out string? error)
    {
        options = RecordingOptions.Plain;
        error = null;
        if (!UseOptions) return true;

        FrameFilter filter = FrameFilter.All;
        if (!string.IsNullOrWhiteSpace(Filter) && !FrameFilter.TryParse(Filter, out filter!, out string? fe))
        {
            error = $"Filter: {fe}";
            return false;
        }

        FrameTrigger? start = null, stop = null;
        if (!string.IsNullOrWhiteSpace(StartTrigger) && !FrameTrigger.TryParse(StartTrigger, _dbc, out start, out string? se))
        {
            error = $"Start trigger: {se}";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(StopTrigger) && !FrameTrigger.TryParse(StopTrigger, _dbc, out stop, out string? te))
        {
            error = $"Stop trigger: {te}";
            return false;
        }

        if (!TryNumber(PreTriggerSeconds, "Keep before", 3600, out double pre, out error)
            || !TryNumber(PostTriggerSeconds, "Go on after", 3600, out double post, out error)
            || !TryNumber(SplitMegabytes, "New file every … MB", 1_000_000, out double mb, out error)
            || !TryNumber(SplitMinutes, "New file every … min", 7 * 24 * 60, out double minutes, out error))
        {
            return false;
        }

        // Smaller splits would start a new file every few frames.
        if (mb > 0 && mb < MinSplitMegabytes)
        {
            error = string.Create(CultureInfo.InvariantCulture, $"New file every … MB: use at least {MinSplitMegabytes} MB, or leave it empty.");
            return false;
        }

        if (minutes > 0 && minutes * 60 < MinSplitSeconds)
        {
            error = string.Create(CultureInfo.InvariantCulture, $"New file every … min: use at least {MinSplitSeconds} s ({MinSplitSeconds / 60.0:0.###} min), or leave it empty.");
            return false;
        }

        if (pre > 0 && start is null)
        {
            error = "Keep before needs a start trigger.";
            return false;
        }

        if (post > 0 && stop is null)
        {
            error = "Go on after needs a stop trigger.";
            return false;
        }

        if (Rearm && (start is null || stop is null))
        {
            error = "Re-arm needs a start and a stop trigger.";
            return false;
        }

        options = new RecordingOptions
        {
            Filter = filter,
            Start = start,
            Stop = stop,
            PreTrigger = TimeSpan.FromSeconds(pre),
            PostTrigger = TimeSpan.FromSeconds(post),
            Rearm = Rearm,
            SplitBytes = mb > 0 ? (long)(mb * 1_048_576) : null,
            SplitAfter = minutes > 0 ? TimeSpan.FromMinutes(minutes) : null,
        };
        return true;
    }

    /// <summary>Shows the state of <paramref name="recorder"/>, or that nothing is recording.</summary>
    public void Show(LogRecorder? recorder)
    {
        if (recorder is null)
        {
            StateText = "Not recording.";
            return;
        }

        StateText = recorder.State switch
        {
            RecorderState.Waiting => $"Waiting for the start trigger ({recorder.Options.Start?.Text}).",
            RecorderState.PostTrigger => $"Stop trigger seen; recording on for {recorder.Options.PostTrigger.TotalSeconds:0.###} s into {Name(recorder.CurrentFile)}.",
            RecorderState.Stopped => $"Stopped by the trigger. {recorder.Written:N0} frames written. Press ■ Stop recording to finish.",
            _ => recorder.CurrentFile is { } file ? $"Recording to {Name(file)}." : "Recording; the next frame starts a new file.",
        } + (recorder.Triggers > 0 ? $"  Triggers: {recorder.Triggers}." : string.Empty);

        IReadOnlyList<string> files = recorder.Files;
        if (files.Count < Files.Count || (Files.Count > 0 && files.Count > 0 && Files[0] != files[0])) Files.Clear();
        for (int i = Files.Count; i < files.Count; i++) Files.Add(files[i]);
    }

    /// <summary>Clears the file list when a new recording starts.</summary>
    public void Reset() => Files.Clear();

    /// <summary>Keeps what was typed for the next session.</summary>
    public void Remember()
    {
        _settings.UseOptions = UseOptions;
        _settings.Filter = Filter;
        _settings.StartTrigger = StartTrigger;
        _settings.StopTrigger = StopTrigger;
        _settings.PreTriggerSeconds = PreTriggerSeconds;
        _settings.PostTriggerSeconds = PostTriggerSeconds;
        _settings.Rearm = Rearm;
        _settings.SplitMegabytes = SplitMegabytes;
        _settings.SplitMinutes = SplitMinutes;
    }

    /// <summary>Checks the settings again, for example after the DBC files changed.</summary>
    public void Check()
    {
        if (TryBuild(out RecordingOptions options, out string? error))
        {
            ErrorText = string.Empty;
            string what = options.Describe();
            SummaryText = !UseOptions ? "● Record… records every frame to one file."
                : what.Length == 0 ? "● Record… records every frame to one file (nothing set)."
                : "● Record… will " + what + ".";
        }
        else
        {
            ErrorText = error ?? string.Empty;
            SummaryText = string.Empty;
        }
    }

    partial void OnUseOptionsChanged(bool value) => Check();

    partial void OnFilterChanged(string value) => Check();

    partial void OnStartTriggerChanged(string value) => Check();

    partial void OnStopTriggerChanged(string value) => Check();

    partial void OnPreTriggerSecondsChanged(string value) => Check();

    partial void OnPostTriggerSecondsChanged(string value) => Check();

    partial void OnRearmChanged(bool value) => Check();

    partial void OnSplitMegabytesChanged(string value) => Check();

    partial void OnSplitMinutesChanged(string value) => Check();

    private static string Name(string? path) => path is null ? "the next file" : Path.GetFileName(path);

    private static bool TryNumber(string text, string what, double max, out double value, out string? error)
    {
        error = null;
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return true;
        if (!double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) || value < 0 || value > max || double.IsNaN(value))
        {
            error = $"{what}: '{text.Trim()}' is not a number from 0 to {max.ToString(CultureInfo.InvariantCulture)}.";
            value = 0;
            return false;
        }

        return true;
    }
}
