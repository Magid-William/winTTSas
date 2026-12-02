using Microsoft.Extensions.Logging;

namespace WinTtsAs.Core;

/// <summary>Plays one clip at a time on a background thread and can stop it.</summary>
public sealed class SpeechPlayer : IDisposable
{
    private readonly ILogger<SpeechPlayer>? _log;
    private readonly Func<WhilePlayingSettings?>? _whilePlaying;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private WhilePlayingGuard? _guard;
    private int _generation;
    private volatile bool _playing;

    public SpeechPlayer(
        ILogger<SpeechPlayer>? log = null,
        Func<WhilePlayingSettings?>? whilePlaying = null)
    {
        _log = log;
        _whilePlaying = whilePlaying;
    }

    /// <summary>Raised on the playback thread when the current clip finishes.</summary>
    public event Action? PlaybackCompleted;

    public bool IsPlaying => _playing;

    private const int LeadInMilliseconds = 300;

    public void Play(byte[] wav, int? deviceIndex = null)
    {
        Stop();

        // Bluetooth headsets and idle endpoints can swallow the first ~100 ms
        // of a stream, which cuts the first phoneme of a short clip.
        var clip = WavConcatenator.PrependSilence(wav, LeadInMilliseconds);

        // Duck or pause everything else before the first word; the lead-in
        // silence hides most of the couple of milliseconds this takes.
        var guard = WhilePlayingGuard.Start(_whilePlaying?.Invoke(), _log);

        var cts = new CancellationTokenSource();
        int generation;
        lock (_gate)
        {
            _guard = guard;
            _cts = cts;
            generation = ++_generation;
            _playing = true;
        }

        var thread = new Thread(() => Run(clip, deviceIndex, cts, generation))
        {
            IsBackground = true,
            Name = "winTTSas-speech"
        };

        thread.Start();
    }

    public void Stop()
    {
        lock (_gate)
        {
            _generation++;
            var cts = _cts;
            _cts = null;
            _playing = false;
            cts?.Cancel();
        }

        RestoreWhilePlaying();
    }

    private void RestoreWhilePlaying()
    {
        var guard = Interlocked.Exchange(ref _guard, null);
        guard?.Dispose();
    }

    private void Run(byte[] wav, int? deviceIndex, CancellationTokenSource cts, int generation)
    {
        var current = false;
        try
        {
            WaveOutPlayer.Play(wav, deviceIndex, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // stopped by the user
        }
        catch (Exception ex)
        {
            _log?.LogError(ex, "audio playback failed");
        }
        finally
        {
            lock (_gate)
            {
                if (generation == _generation)
                {
                    _playing = false;
                    _cts = null;
                    current = true;
                    cts.Dispose();
                }
            }

            if (!current)
            {
                cts.Dispose();
            }
            else
            {
                RestoreWhilePlaying();
            }
        }

        if (current)
        {
            PlaybackCompleted?.Invoke();
        }
    }

    public void Dispose() => Stop();
}
