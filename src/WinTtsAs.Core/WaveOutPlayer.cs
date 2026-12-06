using System.Runtime.InteropServices;

namespace WinTtsAs.Core;

public sealed record WaveOutDevice(int Index, string Name);

public static class WaveOutPlayer
{
    private const uint WhdrDone = 0x00000001;
    private const uint CallbackNull = 0;
    private const int PlaybackTimeoutMs = 60_000;

    public static IReadOnlyList<WaveOutDevice> GetDevices()
    {
        var devices = new List<WaveOutDevice>();
        var count = waveOutGetNumDevs();

        for (uint index = 0; index < count; index++)
        {
            var result = waveOutGetDevCaps(
                new UIntPtr(index),
                out var caps,
                (uint)Marshal.SizeOf<WaveOutCaps>());

            if (result == 0)
            {
                devices.Add(new WaveOutDevice((int)index, caps.szPname));
            }
        }

        return devices;
    }

    private const int PollMilliseconds = 20;

    public static void Play(
        byte[] wav,
        int? deviceIndex = null,
        CancellationToken cancellationToken = default)
    {
        PlayStreamAsync(Single(wav), deviceIndex, cancellationToken)
            .GetAwaiter()
            .GetResult();
    }

    private static async IAsyncEnumerable<byte[]> Single(byte[] wav)
    {
        await Task.CompletedTask;
        yield return wav;
    }

    /// <summary>
    /// Plays WAV chunks back to back on one device. Audio starts as soon as the
    /// first chunk arrives; later chunks are queued while earlier ones play, so
    /// there is no gap between chunks as long as they arrive in time.
    /// </summary>
    public static async Task PlayStreamAsync(
        IAsyncEnumerable<byte[]> wavChunks,
        int? deviceIndex = null,
        CancellationToken cancellationToken = default)
    {
        var handle = IntPtr.Zero;
        var buffers = new List<Buffer>();
        WaveFormatEx? format = null;
        long queuedBytes = 0;

        try
        {
            await foreach (var wav in wavChunks.WithCancellation(cancellationToken))
            {
                var (chunkFormat, data) = ParseWav(wav);
                if (chunkFormat.wFormatTag != 1)
                {
                    throw new InvalidOperationException(
                        "Only PCM WAV playback is supported by the sampler.");
                }

                if (data.Length == 0)
                {
                    continue;
                }

                if (format is null)
                {
                    var device = deviceIndex is null
                        ? new UIntPtr(nuint.MaxValue)
                        : new UIntPtr((uint)deviceIndex.Value);

                    var result = waveOutOpen(
                        out handle,
                        device,
                        ref chunkFormat,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        CallbackNull);

                    if (result != 0)
                    {
                        throw new InvalidOperationException($"waveOutOpen failed ({result}).");
                    }

                    format = chunkFormat;
                }
                else if (!SameFormat(format.Value, chunkFormat))
                {
                    throw new InvalidDataException(
                        "Cannot stream WAV chunks with different formats.");
                }

                buffers.Add(new Buffer(handle, data));
                queuedBytes += data.Length;
                Reclaim(buffers);
            }

            await DrainAsync(buffers, queuedBytes, format, cancellationToken);
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                waveOutReset(handle);
            }

            foreach (var buffer in buffers)
            {
                buffer.Dispose();
            }

            if (handle != IntPtr.Zero)
            {
                waveOutClose(handle);
            }
        }
    }

    private static async Task DrainAsync(
        List<Buffer> buffers,
        long queuedBytes,
        WaveFormatEx? format,
        CancellationToken cancellationToken)
    {
        if (format is null)
        {
            return;
        }

        // Long selections can be minutes of audio; scale the guard with the clip.
        var durationMs = format.Value.nAvgBytesPerSec == 0
            ? 0
            : (long)Math.Ceiling(queuedBytes * 1000.0 / format.Value.nAvgBytesPerSec);
        var deadline = Environment.TickCount64 +
            Math.Max(PlaybackTimeoutMs, (durationMs * 2) + 30_000);

        while (true)
        {
            Reclaim(buffers);
            if (buffers.Count == 0)
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("Timed out while playing the sample.");
            }

            await Task.Delay(PollMilliseconds, cancellationToken);
        }
    }

    private static void Reclaim(List<Buffer> buffers)
    {
        for (var i = buffers.Count - 1; i >= 0; i--)
        {
            if (!buffers[i].IsDone)
            {
                continue;
            }

            buffers[i].Dispose();
            buffers.RemoveAt(i);
        }
    }

    private static bool SameFormat(WaveFormatEx left, WaveFormatEx right) =>
        left.wFormatTag == right.wFormatTag &&
        left.nChannels == right.nChannels &&
        left.nSamplesPerSec == right.nSamplesPerSec &&
        left.nAvgBytesPerSec == right.nAvgBytesPerSec &&
        left.nBlockAlign == right.nBlockAlign &&
        left.wBitsPerSample == right.wBitsPerSample;

    private static (WaveFormatEx Format, byte[] Data) ParseWav(byte[] wav)
    {
        if (wav.Length < 12 ||
            wav[0] != 'R' || wav[1] != 'I' || wav[2] != 'F' || wav[3] != 'F' ||
            wav[8] != 'W' || wav[9] != 'A' || wav[10] != 'V' || wav[11] != 'E')
        {
            throw new InvalidDataException("Not a RIFF/WAVE file.");
        }

        byte[]? formatBytes = null;
        byte[]? data = null;
        var offset = 12;

        while (offset + 8 <= wav.Length)
        {
            var id = "" +
                     (char)wav[offset] +
                     (char)wav[offset + 1] +
                     (char)wav[offset + 2] +
                     (char)wav[offset + 3];
            var size = BitConverter.ToInt32(wav, offset + 4);
            if (size < 0)
            {
                throw new InvalidDataException("Invalid WAV chunk size.");
            }

            var start = offset + 8;
            if (start + size > wav.Length)
            {
                throw new InvalidDataException("Truncated WAV chunk.");
            }

            if (id == "fmt ")
            {
                formatBytes = wav.AsSpan(start, size).ToArray();
            }
            else if (id == "data")
            {
                data = wav.AsSpan(start, size).ToArray();
            }

            offset = start + size + (size & 1);
        }

        if (formatBytes is null || formatBytes.Length < 16 || data is null)
        {
            throw new InvalidDataException("WAV file is missing fmt or data.");
        }

        var format = new WaveFormatEx
        {
            wFormatTag = BitConverter.ToUInt16(formatBytes, 0),
            nChannels = BitConverter.ToUInt16(formatBytes, 2),
            nSamplesPerSec = BitConverter.ToUInt32(formatBytes, 4),
            nAvgBytesPerSec = BitConverter.ToUInt32(formatBytes, 8),
            nBlockAlign = BitConverter.ToUInt16(formatBytes, 12),
            wBitsPerSample = BitConverter.ToUInt16(formatBytes, 14),
            cbSize = formatBytes.Length >= 18
                ? BitConverter.ToUInt16(formatBytes, 16)
                : (ushort)0
        };

        return (format, data);
    }

    /// <summary>One queued waveOut buffer; freed once the device is done with it.</summary>
    private sealed class Buffer : IDisposable
    {
        private IntPtr _handle;
        private IntPtr _data;
        private IntPtr _header;
        private uint _headerSize;
        private bool _prepared;

        public Buffer(IntPtr handle, byte[] data)
        {
            try
            {
                _handle = handle;
                _data = Marshal.AllocHGlobal(data.Length);
                Marshal.Copy(data, 0, _data, data.Length);

                _headerSize = (uint)Marshal.SizeOf<WaveHdr>();
                _header = Marshal.AllocHGlobal((int)_headerSize);
                Marshal.StructureToPtr(
                    new WaveHdr
                    {
                        lpData = _data,
                        dwBufferLength = (uint)data.Length
                    },
                    _header,
                    fDeleteOld: false);

                var result = waveOutPrepareHeader(handle, _header, _headerSize);
                if (result != 0)
                {
                    throw new InvalidOperationException(
                        $"waveOutPrepareHeader failed ({result}).");
                }

                _prepared = true;

                result = waveOutWrite(handle, _header, _headerSize);
                if (result != 0)
                {
                    throw new InvalidOperationException($"waveOutWrite failed ({result}).");
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public bool IsDone =>
            (Marshal.PtrToStructure<WaveHdr>(_header).dwFlags & WhdrDone) != 0;

        public void Dispose()
        {
            if (_prepared)
            {
                waveOutUnprepareHeader(_handle, _header, _headerSize);
                _prepared = false;
            }

            if (_header != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_header);
                _header = IntPtr.Zero;
            }

            if (_data != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_data);
                _data = IntPtr.Zero;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WaveOutCaps
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;

        public uint dwFormats;
        public ushort wChannels;
        public ushort wReserved1;
        public uint dwSupport;
    }

    [DllImport("winmm.dll")]
    private static extern uint waveOutGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern uint waveOutGetDevCaps(
        UIntPtr uDeviceID,
        out WaveOutCaps pwoc,
        uint cbwoc);

    [DllImport("winmm.dll")]
    private static extern uint waveOutOpen(
        out IntPtr hWaveOut,
        UIntPtr uDeviceID,
        ref WaveFormatEx lpFormat,
        IntPtr dwCallback,
        IntPtr dwInstance,
        uint dwFlags);

    [DllImport("winmm.dll")]
    private static extern uint waveOutPrepareHeader(
        IntPtr hwo,
        IntPtr pwh,
        uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveOutWrite(
        IntPtr hwo,
        IntPtr pwh,
        uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveOutUnprepareHeader(
        IntPtr hwo,
        IntPtr pwh,
        uint cbwh);

    [DllImport("winmm.dll")]
    private static extern uint waveOutReset(IntPtr hwo);

    [DllImport("winmm.dll")]
    private static extern uint waveOutClose(IntPtr hwo);
}
