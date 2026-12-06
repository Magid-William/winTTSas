using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace WinTtsAs.Core;

public sealed record SpeechResult(
    byte[] Audio,
    string ContentType,
    string Voice,
    double Speed,
    int Rate,
    double GainDb,
    double PitchSemitones,
    bool Normalize,
    bool CacheHit,
    long ElapsedMs);

public sealed class SpeechService : IAsyncDisposable
{
    /// <summary>
    /// The first chunk stays short so playback can start after roughly one
    /// sentence instead of after the whole text.
    /// </summary>
    private const int FirstChunkChars = 320;

    private readonly ILogger<SpeechService> _log;
    private readonly SapiWorkerPool _pool;
    private readonly AudioCache _cache;
    private readonly FfmpegTranscoder _ffmpeg;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;

    private readonly object _reloadLock = new();
    private AppConfig _config;
    private VoiceCatalog _catalog;
    private string _configStamp;

    /// <summary>Raised after the config is re-read from disk on the request path.</summary>
    public event Action<AppConfig>? ConfigReloaded;

    public SpeechService(AppConfig config, ILogger<SpeechService> log)
    {
        _config = config;
        _log = log;
        _catalog = VoiceCatalog.Load();
        _configStamp = GetConfigStamp();
        _pool = new SapiWorkerPool(config.Workers, config.QueueLimit, log);
        _cache = new AudioCache(AppPaths.CacheDir, config.CacheMaxMb, config.CacheEnabled, log);
        _ffmpeg = new FfmpegTranscoder(config.FfmpegPath, config.Mp3Bitrate, log);
        _log.LogInformation(
            "ffmpeg: {Path} ({State})",
            _ffmpeg.ResolvedPath,
            _ffmpeg.IsAvailable ? "ok" : "unavailable");
    }

    public AppConfig Config => _config;
    public IReadOnlyList<VoiceDescriptor> Voices => _catalog.Voices;
    public int NaturalVoices => _catalog.NaturalCount;
    public VoiceDescriptor? DefaultVoice => _catalog.Resolve(_config.DefaultVoice, _config);
    public bool FfmpegAvailable => _ffmpeg.IsAvailable;
    public string FfmpegPath => _ffmpeg.ResolvedPath;
    public string FfmpegVersion => _ffmpeg.IsAvailable
        ? _ffmpeg.Version ?? "available"
        : "unavailable";
    public long CacheSizeBytes => _cache.SizeBytes;
    public int CacheCount => _cache.Count;
    public int QueueCount => _pool.QueueCount;
    public int Workers => _pool.WorkerCount;

    public void Reload(AppConfig config)
    {
        lock (_reloadLock)
        {
            var catalog = VoiceCatalog.Load();
            _config = config;
            _catalog = catalog;
            _configStamp = GetConfigStamp();
            _log.LogInformation(
                "reloaded config: {Voices} voices ({Natural} natural), default={Voice}, format={Format}, speed={Speed}, gain={Gain}, pitch={Pitch}",
                catalog.Voices.Count,
                catalog.NaturalCount,
                catalog.Resolve(config.DefaultVoice, config)?.Name ?? "none",
                config.DefaultFormat,
                config.DefaultSpeed,
                config.GainDb,
                config.PitchSemitones);
        }
    }

    public async Task WarmupAsync(CancellationToken cancellationToken)
    {
        var voice = DefaultVoice;
        if (voice is null)
        {
            return;
        }

        var jobs = Enumerable.Range(0, _pool.WorkerCount)
            .Select(_ => _pool.SynthesizeAsync(
                new SynthesisRequest("Warm up.", voice.Name, 0, _config.Volume),
                cancellationToken));

        await Task.WhenAll(jobs);
    }

    public async Task<SpeechResult> SynthesizeAsync(
        string text,
        string? voiceRequest,
        string? formatRequest,
        double? speedRequest,
        double? gainDbRequest,
        double? pitchSemitonesRequest,
        bool? normalizeRequest,
        bool? sanitizeRequest,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var plan = Prepare(
            text,
            voiceRequest,
            formatRequest,
            speedRequest,
            gainDbRequest,
            pitchSemitonesRequest,
            normalizeRequest,
            sanitizeRequest);

        var parts = new byte[plan.Chunks.Count][];
        var hits = 0;

        // The pool has several workers; a single request should use them instead
        // of rendering one chunk at a time. The gate keeps the shared queue shallow.
        using var gate = new SemaphoreSlim(
            Math.Max(1, Math.Min(_pool.WorkerCount, plan.Chunks.Count)));
        await Task.WhenAll(plan.Chunks.Select(async (chunk, index) =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var (wav, hit) = await GetChunkAsync(chunk, plan, cancellationToken)
                    .ConfigureAwait(false);
                parts[index] = wav;
                if (hit)
                {
                    Interlocked.Increment(ref hits);
                }
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);

        var wavAll = WavConcatenator.Concat(parts);
        var audio = await _ffmpeg.ToFormatAsync(
            wavAll,
            plan.Format,
            plan.GainDb,
            plan.PitchSemitones,
            plan.Normalize,
            cancellationToken).ConfigureAwait(false);
        stopwatch.Stop();

        return new SpeechResult(
            audio,
            AudioFormats.ContentType(plan.Format),
            plan.VoiceName,
            plan.Speed,
            plan.Rate,
            plan.GainDb,
            plan.PitchSemitones,
            plan.Normalize,
            hits == plan.Chunks.Count,
            stopwatch.ElapsedMilliseconds);
    }

    /// <summary>
    /// WAV chunks ready to play as they arrive, or null when the request needs
    /// stateful post-processing (gain, pitch, loudness), which requires the
    /// finished clip and goes through <see cref="SynthesizeAsync"/> instead.
    /// </summary>
    public IAsyncEnumerable<byte[]>? OpenPlaybackStream(
        string text,
        bool? sanitizeRequest,
        CancellationToken cancellationToken)
    {
        var plan = Prepare(
            text,
            voiceRequest: null,
            formatRequest: "wav",
            speedRequest: null,
            gainDbRequest: null,
            pitchSemitonesRequest: null,
            normalizeRequest: null,
            sanitizeRequest);

        if (Math.Abs(plan.GainDb) >= 0.05 ||
            Math.Abs(plan.PitchSemitones) >= 0.05 ||
            plan.Normalize)
        {
            return null;
        }

        return StreamCoreAsync(plan, cancellationToken);
    }

    private async IAsyncEnumerable<byte[]> StreamCoreAsync(
        SpeechPlan plan,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var chunk in plan.Chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (wav, _) = await GetChunkAsync(chunk, plan, cancellationToken)
                .ConfigureAwait(false);
            yield return wav;
        }
    }

    private async Task<(byte[] Wav, bool CacheHit)> GetChunkAsync(
        string chunk,
        SpeechPlan plan,
        CancellationToken cancellationToken)
    {
        // Cache per chunk, so repeated sentences are reused even when the
        // surrounding text changed.
        var key = AudioCache.Key(chunk, plan.VoiceName, plan.Rate, plan.Volume);
        var wav = _cache.TryGet(key);
        if (wav is not null)
        {
            return (wav, true);
        }

        wav = await _pool.SynthesizeAsync(
            new SynthesisRequest(chunk, plan.VoiceName, plan.Rate, plan.Volume),
            cancellationToken).ConfigureAwait(false);
        _cache.Set(key, wav);
        return (wav, false);
    }

    private SpeechPlan Prepare(
        string text,
        string? voiceRequest,
        string? formatRequest,
        double? speedRequest,
        double? gainDbRequest,
        double? pitchSemitonesRequest,
        bool? normalizeRequest,
        bool? sanitizeRequest)
    {
        ReloadIfConfigChanged();

        var config = _config;
        var catalog = _catalog;

        var sanitized = TextSanitizer.Apply(text, config, sanitizeRequest);
        var normalized = TextNormalizer.Normalize(sanitized);
        if (normalized.Length == 0)
        {
            throw new ArgumentException("input is empty", nameof(text));
        }

        if (normalized.Length > config.MaxTextLength)
        {
            throw new ArgumentException(
                $"input must be {config.MaxTextLength} characters or fewer",
                nameof(text));
        }

        var voice = catalog.Resolve(voiceRequest, config)
            ?? throw new InvalidOperationException("No SAPI voices are installed.");

        var format = AudioFormats.Normalize(formatRequest, config.DefaultFormat);
        var speed = Math.Clamp(speedRequest ?? config.DefaultSpeed, 0.25, 4.0);
        var gainDb = Math.Clamp(gainDbRequest ?? config.GainDb, -24.0, 24.0);
        var pitchSemitones = Math.Round(
            Math.Clamp(pitchSemitonesRequest ?? config.PitchSemitones, -12.0, 12.0),
            1);
        var normalize = normalizeRequest ?? config.NormalizeLoudness;
        var rate = SpeechRate.FromSpeed(speed);
        var chunks = TextChunker.Split(
            normalized,
            config.ChunkChars,
            Math.Min(config.ChunkChars, FirstChunkChars));

        return new SpeechPlan(
            voice.Name,
            rate,
            config.Volume,
            format,
            speed,
            gainDb,
            pitchSemitones,
            normalize,
            chunks);
    }

    private sealed record SpeechPlan(
        string VoiceName,
        int Rate,
        int Volume,
        string Format,
        double Speed,
        double GainDb,
        double PitchSemitones,
        bool Normalize,
        IReadOnlyList<string> Chunks);

    public StatusInfo GetStatus()
    {
        ReloadIfConfigChanged();

        var config = _config;
        var catalog = _catalog;
        var voice = catalog.Resolve(config.DefaultVoice, config);
        var adapter = AdapterProbe.Get();

        return new StatusInfo
        {
            Ok = true,
            Pid = Environment.ProcessId,
            Port = config.Port,
            BaseUrl = AppPaths.OpenAiBaseUrl(config.Port, config.Bind),
            Voice = voice?.Name ?? "",
            Format = config.DefaultFormat,
            GainDb = config.GainDb,
            PitchSemitones = config.PitchSemitones,
            Normalize = config.NormalizeLoudness,
            WhilePlaying = config.WhilePlaying.Mode,
            WhilePlayingVolume = config.WhilePlaying.Volume,
            Speed = config.DefaultSpeed,
            Rate = SpeechRate.FromSpeed(config.DefaultSpeed),
            Voices = catalog.Voices.Count,
            NaturalVoices = catalog.NaturalCount,
            Queue = _pool.QueueCount,
            QueueLimit = config.QueueLimit,
            Workers = _pool.WorkerCount,
            UptimeSeconds = (DateTimeOffset.UtcNow - _startedAt).TotalSeconds,
            Version = BuildInfo.Version,
            Ffmpeg = FfmpegVersion,
            FfmpegPath = _ffmpeg.ResolvedPath,
            Sanitize = config.Sanitize,
            Markdown = config.Markdown,
            Adapter = adapter.Detail,
            LogDir = AppPaths.LogDir,
            ConfigFile = AppPaths.ConfigFile
        };
    }

    private void ReloadIfConfigChanged()
    {
        var stamp = GetConfigStamp();
        if (stamp.Length == 0 ||
            string.Equals(stamp, _configStamp, StringComparison.Ordinal))
        {
            return;
        }

        lock (_reloadLock)
        {
            if (string.Equals(stamp, _configStamp, StringComparison.Ordinal))
            {
                return;
            }

            try
            {
                var config = ConfigStore.Load();
                var catalog = VoiceCatalog.Load();
                _config = config;
                _catalog = catalog;
                _configStamp = stamp;
                _log.LogInformation(
                    "hot-reloaded config: default={Voice}, format={Format}, speed={Speed}, gain={Gain}, pitch={Pitch}",
                    catalog.Resolve(config.DefaultVoice, config)?.Name ?? "none",
                    config.DefaultFormat,
                    config.DefaultSpeed,
                    config.GainDb,
                    config.PitchSemitones);

                ConfigReloaded?.Invoke(config);
            }
            catch (Exception ex)
            {
                _configStamp = stamp;
                _log.LogWarning(ex, "could not hot-reload config");
            }
        }
    }

    private static string GetConfigStamp()
    {
        try
        {
            var file = new FileInfo(AppPaths.ConfigFile);
            return file.Exists
                ? $"{file.LastWriteTimeUtc.Ticks}:{file.Length}"
                : "";
        }
        catch
        {
            return "";
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _pool.DisposeAsync();
    }
}
