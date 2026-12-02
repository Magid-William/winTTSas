using Microsoft.Extensions.Logging;
using Windows.Media.Control;

namespace WinTtsAs.Core;

/// <summary>Helpers over the Windows global media transport controls.</summary>
internal static class MediaSessions
{
    /// <summary>Resumes the named apps if they are not already playing.</summary>
    public static async Task<int> ResumeAsync(IEnumerable<string> appIds)
    {
        var wanted = new HashSet<string>(appIds, StringComparer.Ordinal);
        if (wanted.Count == 0)
        {
            return 0;
        }

        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        var resumed = 0;

        foreach (var session in manager.GetSessions())
        {
            try
            {
                if (!wanted.Contains(session.SourceAppUserModelId ?? ""))
                {
                    continue;
                }

                if (session.GetPlaybackInfo().PlaybackStatus ==
                    GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                {
                    continue;
                }

                if (await session.TryPlayAsync())
                {
                    resumed++;
                }
            }
            catch
            {
                // Unknown session state; leave it alone.
            }
        }

        return resumed;
    }
}

/// <summary>
/// Pauses the media that other apps are playing while the voice speaks, then
/// resumes only the sessions it paused. Uses the Windows global media transport
/// controls, so it reaches anything that publishes a media session and quietly
/// does nothing for apps that do not.
/// </summary>
internal sealed class MediaPauseController : IDisposable
{
    private const int PollMilliseconds = 500;

    private readonly object _gate = new();
    private readonly Dictionary<string, GlobalSystemMediaTransportControlsSession> _paused =
        new(StringComparer.Ordinal);
    private readonly HashSet<string> _handled = new(StringComparer.Ordinal);
    private readonly ILogger? _log;
    private readonly ManualResetEventSlim _firstPass = new(false);
    private readonly ManualResetEventSlim _stop = new(false);
    private Thread? _thread;
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private bool _restored;

    public MediaPauseController(ILogger? log)
    {
        _log = log;
    }

    /// <summary>Pauses whatever is playing, then keeps watching while the voice runs.</summary>
    public void Start()
    {
        lock (_gate)
        {
            PersistLocked();
        }

        _thread = new Thread(() => LoopAsync().GetAwaiter().GetResult())
        {
            IsBackground = true,
            Name = "winTTSas-media"
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        _firstPass.Wait(TimeSpan.FromSeconds(3));
    }

    private async Task LoopAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            await PausePlayingSessionsAsync();
        }
        catch (Exception ex)
        {
            _log?.LogDebug(ex, "media session control is unavailable");
        }
        finally
        {
            _firstPass.Set();
        }

        while (!_stop.Wait(PollMilliseconds))
        {
            try
            {
                await PausePlayingSessionsAsync();
            }
            catch (Exception ex)
            {
                _log?.LogDebug(ex, "could not scan the media sessions");
            }
        }

        await ResumePausedSessionsAsync();
    }

    private async Task PausePlayingSessionsAsync()
    {
        var manager = _manager;
        if (manager is null)
        {
            return;
        }

        foreach (var session in manager.GetSessions())
        {
            string id;
            try
            {
                id = session.SourceAppUserModelId ?? "";
            }
            catch
            {
                continue;
            }

            if (id.Length == 0)
            {
                continue;
            }

            lock (_gate)
            {
                if (_restored || _handled.Contains(id))
                {
                    continue;
                }
            }

            try
            {
                if (session.GetPlaybackInfo().PlaybackStatus !=
                    GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                {
                    // Not playing now. Leave it alone; the next poll catches it
                    // if the user starts it while the voice is still going.
                    continue;
                }

                lock (_gate)
                {
                    if (_restored)
                    {
                        return;
                    }

                    _handled.Add(id);
                }

                if (await session.TryPauseAsync())
                {
                    lock (_gate)
                    {
                        if (!_restored)
                        {
                            _paused[id] = session;
                            PersistLocked();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _log?.LogDebug(ex, "could not pause media session {Id}", id);
            }
        }
    }

    private async Task ResumePausedSessionsAsync()
    {
        KeyValuePair<string, GlobalSystemMediaTransportControlsSession>[] snapshot;

        lock (_gate)
        {
            _restored = true;
            snapshot = _paused.ToArray();
            _paused.Clear();
            WhilePlayingStateStore.Clear();
        }

        foreach (var (id, session) in snapshot)
        {
            try
            {
                if (session.GetPlaybackInfo().PlaybackStatus ==
                    GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                {
                    // The user resumed it themselves; do not fight them.
                    continue;
                }

                await session.TryPlayAsync();
            }
            catch (Exception ex)
            {
                _log?.LogDebug(ex, "could not resume media session {Id}", id);
            }
        }
    }

    /// <summary>
    /// Leaves enough behind that a killed server can still be undone with
    /// <c>winTTSas whilePlaying restore</c>. Must be called under <see cref="_gate"/>.
    /// </summary>
    private void PersistLocked()
    {
        WhilePlayingStateStore.Save(new WhilePlayingState
        {
            Mode = WhilePlayingModes.Pause,
            Paused = _paused.Keys.ToList()
        });
    }

    public void Dispose()
    {
        _stop.Set();
        _thread?.Join(TimeSpan.FromSeconds(2));
        ResumePausedSessionsAsync().GetAwaiter().GetResult();
    }
}
