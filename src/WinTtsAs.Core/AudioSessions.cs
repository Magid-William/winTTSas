using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace WinTtsAs.Core;

internal sealed record AudioSessionInfo(string Id, ISimpleAudioVolume Control, float Level, int ProcessId);

/// <summary>Thin WASAPI wrapper that lists the sessions on the default device.</summary>
internal static class AudioSessions
{
    private const int ConsoleDevice = 0; // eRender
    private const int ConsoleRole = 0; // eConsole
    private const int ClsContextAll = 23;
    private const int SessionStateExpired = 2;

    /// <summary>Every live, non-system session on the default playback device.</summary>
    public static List<AudioSessionInfo> Enumerate(ILogger? log = null)
    {
        var found = new List<AudioSessionInfo>();

        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        enumerator.GetDefaultAudioEndpoint(ConsoleDevice, ConsoleRole, out var device);

        var managerId = typeof(IAudioSessionManager2).GUID;
        device.Activate(ref managerId, ClsContextAll, IntPtr.Zero, out var managerObject);
        var manager = (IAudioSessionManager2)managerObject;

        manager.GetSessionEnumerator(out var sessions);
        sessions.GetCount(out var count);

        for (var index = 0; index < count; index++)
        {
            try
            {
                sessions.GetSession(index, out var control);
                if (control is not IAudioSessionControl2 session)
                {
                    continue;
                }

                session.GetProcessId(out var processId);
                if (processId <= 0)
                {
                    continue;
                }

                session.GetState(out var state);
                if (state == SessionStateExpired)
                {
                    continue;
                }

                session.GetSessionInstanceIdentifier(out var id);
                if (string.IsNullOrEmpty(id))
                {
                    continue;
                }

                var volume = (ISimpleAudioVolume)control;
                volume.GetMasterVolume(out var level);
                found.Add(new AudioSessionInfo(id, volume, level, processId));
            }
            catch (Exception ex)
            {
                log?.LogDebug(ex, "could not inspect an audio session");
            }
        }

        return found;
    }

    public static void SetLevel(ISimpleAudioVolume volume, float level)
    {
        var context = Guid.Empty;
        volume.SetMasterVolume(level, ref context);
    }

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject
    {
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);

        void GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);

        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IntPtr device);

        void RegisterEndpointNotificationCallback(IntPtr client);

        void UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        void Activate(
            ref Guid interfaceId,
            int clsContext,
            IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object instance);

        void OpenPropertyStore(int access, out IntPtr store);

        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);

        void GetState(out int state);
    }

    // IAudioSessionManager2, with the IAudioSessionManager methods first so the
    // vtable lines up.
    [ComImport]
    [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        void GetAudioSessionControl(ref Guid sessionGuid, int streamFlags, out IntPtr control);

        void GetSimpleAudioVolume(ref Guid sessionGuid, int streamFlags, out IntPtr volume);

        void GetSessionEnumerator(out IAudioSessionEnumerator sessions);

        void RegisterSessionNotification(IntPtr notification);

        void UnregisterSessionNotification(IntPtr notification);

        void RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IntPtr notification);

        void UnregisterDuckNotification(IntPtr notification);
    }

    [ComImport]
    [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        void GetCount(out int count);

        void GetSession(int index, out IAudioSessionControl session);
    }

    [ComImport]
    [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        void GetState(out int state);

        void GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);

        void SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, ref Guid context);

        void GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);

        void SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid context);

        void GetGroupingParam(out Guid groupingId);

        void SetGroupingParam(ref Guid groupingId, ref Guid context);

        void RegisterAudioSessionNotification(IntPtr notification);

        void UnregisterAudioSessionNotification(IntPtr notification);
    }

    // IAudioSessionControl2, with the IAudioSessionControl methods first.
    [ComImport]
    [Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        void GetState(out int state);

        void GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);

        void SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, ref Guid context);

        void GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);

        void SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid context);

        void GetGroupingParam(out Guid groupingId);

        void SetGroupingParam(ref Guid groupingId, ref Guid context);

        void RegisterAudioSessionNotification(IntPtr notification);

        void UnregisterAudioSessionNotification(IntPtr notification);

        void GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);

        void GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);

        void GetProcessId(out int processId);

        void IsSystemSoundsSession();

        void SetDuckingPreference(bool optOut);
    }
}

[ComImport]
[Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ISimpleAudioVolume
{
    void SetMasterVolume(float level, ref Guid context);

    void GetMasterVolume(out float level);

    void SetMute(bool mute, ref Guid context);

    void GetMute(out bool mute);
}

/// <summary>
/// Lowers the volume of every other app's audio session while the voice plays,
/// then puts the exact values back. Sessions that appear mid-speech are picked
/// up by a small watcher, so a video started halfway through is ducked too.
/// </summary>
internal sealed class AudioSessionDucker : IDisposable
{
    private const int PollMilliseconds = 500;

    private readonly object _gate = new();
    private readonly Dictionary<string, DuckedSession> _ducked = new(StringComparer.Ordinal);
    private readonly int _ownPid = Environment.ProcessId;
    private readonly float _factor;
    private readonly ILogger? _log;
    private readonly ManualResetEventSlim _firstPass = new(false);
    private readonly ManualResetEventSlim _stop = new(false);
    private Thread? _thread;
    private bool _restored;

    public AudioSessionDucker(double factor, ILogger? log)
    {
        _factor = (float)Math.Clamp(factor, 0.0, 1.0);
        _log = log;
    }

    /// <summary>Ducks everything straight away, then keeps watching for new sessions.</summary>
    public void Start()
    {
        // One dedicated MTA thread owns the WASAPI objects. WASAPI is
        // apartment-agile, but a single owner avoids marshalling surprises
        // when the scan loop touches pointers parked by the first pass.
        _thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = "winTTSas-duck"
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        _firstPass.Wait(TimeSpan.FromSeconds(2));
    }

    private void Loop()
    {
        try
        {
            DuckNewSessions();
        }
        catch (Exception ex)
        {
            _log?.LogDebug(ex, "audio ducking is unavailable");
        }
        finally
        {
            _firstPass.Set();
        }

        while (!_stop.Wait(PollMilliseconds))
        {
            try
            {
                DuckNewSessions();
            }
            catch (Exception ex)
            {
                _log?.LogDebug(ex, "could not scan the audio sessions");
            }
        }

        RestoreAll();
    }

    private void DuckNewSessions()
    {
        foreach (var session in AudioSessions.Enumerate(_log))
        {
            if (session.ProcessId == _ownPid)
            {
                continue;
            }

            lock (_gate)
            {
                if (_restored || _ducked.ContainsKey(session.Id))
                {
                    continue;
                }
            }

            try
            {
                var level = session.Level * _factor;
                AudioSessions.SetLevel(session.Control, level);

                lock (_gate)
                {
                    if (_restored)
                    {
                        // Restored while we were still going; put it back.
                        AudioSessions.SetLevel(session.Control, session.Level);
                        continue;
                    }

                    _ducked[session.Id] = new DuckedSession(session.Control, session.Level);
                    PersistLocked();
                }
            }
            catch (Exception ex)
            {
                _log?.LogDebug(ex, "could not duck an audio session");
            }
        }
    }

    private void RestoreAll()
    {
        DuckedSession[] snapshot;

        lock (_gate)
        {
            _restored = true;
            snapshot = _ducked.Values.ToArray();
            _ducked.Clear();
            WhilePlayingStateStore.Clear();
        }

        foreach (var item in snapshot)
        {
            try
            {
                AudioSessions.SetLevel(item.Control, item.OriginalLevel);
            }
            catch (Exception ex)
            {
                _log?.LogDebug(ex, "could not restore an audio session");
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
            Mode = WhilePlayingModes.Volume,
            Ducked = _ducked
                .Select(pair => new DuckedSessionState
                {
                    Session = pair.Key,
                    Volume = pair.Value.OriginalLevel
                })
                .ToList()
        });
    }

    public void Dispose()
    {
        _stop.Set();
        _thread?.Join(TimeSpan.FromSeconds(2));
        RestoreAll();
    }

    private sealed record DuckedSession(ISimpleAudioVolume Control, float OriginalLevel);
}
