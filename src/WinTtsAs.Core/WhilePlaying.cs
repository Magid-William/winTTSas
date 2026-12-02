using Microsoft.Extensions.Logging;

namespace WinTtsAs.Core;

/// <summary>The accepted values of <see cref="WhilePlayingSettings.Mode"/>.</summary>
public static class WhilePlayingModes
{
    public const string Off = "off";
    public const string Volume = "volume";
    public const string Pause = "pause";

    /// <summary>Used when a config predates the setting or leaves it empty.</summary>
    public const string Default = Volume;

    /// <summary>
    /// Maps user input onto a mode. Missing input becomes the default (duck to
    /// the configured percentage); input that is not a mode at all falls back
    /// to off so a typo can never start changing other apps' volume.
    /// </summary>
    public static bool TryNormalize(string? mode, out string normalized)
    {
        normalized = (mode ?? "").Trim().ToLowerInvariant();

        switch (normalized)
        {
            case "":
                normalized = Default;
                return true;

            case Off or "none" or "never":
                normalized = Off;
                return true;

            case Volume or "duck" or "lower":
                normalized = Volume;
                return true;

            case Pause:
                normalized = Pause;
                return true;

            default:
                normalized = Off;
                return false;
        }
    }

    /// <summary>Short human form used by the CLI and status output.</summary>
    public static string Describe(string? mode, int volumePercent)
    {
        if (!TryNormalize(mode, out var normalized) || normalized == Off)
        {
            return Off;
        }

        return normalized == Pause ? Pause : $"volume {Math.Clamp(volumePercent, 0, 100)}%";
    }
}

/// <summary>
/// Undoes a run that never got the chance to clean up: the server was killed
/// mid-sentence, or the CLI died while speaking.
/// </summary>
public static class WhilePlayingRecovery
{
    public static bool HasPending => WhilePlayingStateStore.HasPending;

    /// <summary>
    /// Restores the volumes recorded by a killed run and resumes the media it
    /// paused. Returns false when there was nothing left over.
    /// </summary>
    public static bool RestoreFromFile(ILogger? log = null)
    {
        var state = WhilePlayingStateStore.Load();
        if (state is null)
        {
            return false;
        }

        try
        {
            if (state.Ducked.Count > 0)
            {
                var wanted = new Dictionary<string, float>(StringComparer.Ordinal);
                foreach (var entry in state.Ducked)
                {
                    if (!string.IsNullOrEmpty(entry.Session))
                    {
                        wanted[entry.Session] = entry.Volume;
                    }
                }

                foreach (var session in AudioSessions.Enumerate(log))
                {
                    if (!wanted.TryGetValue(session.Id, out var level))
                    {
                        continue;
                    }

                    try
                    {
                        AudioSessions.SetLevel(session.Control, level);
                    }
                    catch (Exception ex)
                    {
                        log?.LogDebug(ex, "could not restore an audio session");
                    }
                }
            }

            if (state.Paused.Count > 0)
            {
                try
                {
                    MediaSessions.ResumeAsync(state.Paused).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    log?.LogDebug(ex, "could not resume the media sessions from the previous run");
                }
            }
        }
        finally
        {
            WhilePlayingStateStore.Clear();
        }

        return true;
    }
}

/// <summary>
/// Holds whatever is ducking or pausing other audio for the duration of one
/// spoken clip, and puts everything back when disposed. Only one guard is ever
/// active; starting a new one restores the previous one first.
/// </summary>
public sealed class WhilePlayingGuard : IDisposable
{
    private static readonly object Gate = new();
    private static WhilePlayingGuard? _current;
    private static int _exitHookRegistered;

    private readonly AudioSessionDucker? _ducker;
    private readonly MediaPauseController? _media;

    private WhilePlayingGuard(AudioSessionDucker? ducker, MediaPauseController? media)
    {
        _ducker = ducker;
        _media = media;
    }

    /// <summary>
    /// Applies the configured mode for one clip. Returns null when nothing
    /// needs doing, and never throws: audio must keep playing even when the
    /// ducking layer cannot start.
    /// </summary>
    public static WhilePlayingGuard? Start(WhilePlayingSettings? settings, ILogger? log = null)
    {
        RestoreCurrent();

        settings ??= new WhilePlayingSettings();
        if (!WhilePlayingModes.TryNormalize(settings.Mode, out var mode) ||
            mode == WhilePlayingModes.Off)
        {
            return null;
        }

        RegisterExitHook();

        var guard = mode == WhilePlayingModes.Volume
            ? new WhilePlayingGuard(new AudioSessionDucker(settings.Volume / 100.0, log), null)
            : new WhilePlayingGuard(null, new MediaPauseController(log));

        try
        {
            guard._ducker?.Start();
            guard._media?.Start();
        }
        catch (Exception ex)
        {
            log?.LogDebug(ex, "could not apply the while-playing setting");
            guard.Dispose();
            return null;
        }

        lock (Gate)
        {
            _current = guard;
        }

        return guard;
    }

    /// <summary>Unducks and unpauses right now, if anything is held.</summary>
    public static void RestoreCurrent()
    {
        WhilePlayingGuard? guard;

        lock (Gate)
        {
            guard = _current;
            _current = null;
        }

        guard?.Dispose();
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (ReferenceEquals(_current, this))
            {
                _current = null;
            }
        }

        _ducker?.Dispose();
        _media?.Dispose();
    }

    private static void RegisterExitHook()
    {
        if (Interlocked.Exchange(ref _exitHookRegistered, 1) != 0)
        {
            return;
        }

        // A killed server must not leave other apps quietly ducked or paused.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => RestoreCurrent();
    }
}
