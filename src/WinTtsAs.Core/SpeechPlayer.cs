using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace WinTtsAs.Core;

/// <summary>Plays one clip at a time on a background task and can stop it.</summary>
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

    /// <summary>Raised after the current clip finishes or fails.</summary>
    public event Action? PlaybackCompleted;

    public bool IsPlaying => _playing;

    private const int LeadInMilliseconds = 300;

    public void Play(byte[] wav, int? deviceIndex = null)
    {
        Start(Single(wav), deviceIndex);
    }

    /// <summary>
    /// Plays chunks as they are synthesized: the first chunk starts immediately
    /// and the rest queue behind it while playback continues.
    /// </summary>
    public void PlayStream(IAsyncEnumerable<byte[]> chunks, int? deviceIndex = null)
    {
        Start(chunks, deviceIndex);
    }

    private void Start(IAsyncEnumerable<byte[]> chunks, int? deviceIndex)
    {
        Stop();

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

        _ = Task.Run(() => RunAsync(chunks, deviceIndex, cts, generation));
    }

    private static async IAsyncEnumerable<byte[]> Single(byte[] wav)
    {
        await Task.CompletedTask;
        yield return wav;
    }

    /// <summary>
    /// Adds lead-in silence to the first chunk only, so a Bluetooth headset has
    /// time to wake without padding every chunk.
    /// </summary>
    private static async IAsyncEnumerable<byte[]> WithLeadIn(
        IAsyncEnumerable<byte[]> chunks,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var first = true;
        await foreach (var chunk in chunks.WithCancellation(cancellationToken))
        {
            yield return first
                ? WavConcatenator.PrependSilence(chunk, LeadInMilliseconds)
                : chunk;
            first = false;
        }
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

    private async Task RunAsync(
        IAsyncEnumerable<byte[]> chunks,
        int? deviceIndex,
        CancellationTokenSource cts,
        int generation)
    {
        var current = false;
        try
        {
            await WaveOutPlayer.PlayStreamAsync(
                    WithLeadIn(chunks, cts.Token),
                    deviceIndex,
                    cts.Token)
                .ConfigureAwait(false);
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
