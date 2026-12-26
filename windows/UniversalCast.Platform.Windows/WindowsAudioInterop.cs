using System.Runtime.InteropServices;

namespace UniversalCast.Platform.Windows;

/// <summary>
/// Zero-dependency Windows low-latency PCM16 audio playback (winmm.dll waveOut)
/// for encrypted sender-to-receiver audio streaming (FlagPcmAudio = 3, 16 kHz mono 16-bit LE).
/// </summary>
public sealed class WindowsAudioPlayer : IDisposable
{
    private const int WAVE_MAPPER = -1;
    private const int WAVE_FORMAT_PCM = 1;
    private const int SampleRateDefault = 16000;

    private IntPtr _hWaveOut;
    private int _currentSampleRate;
    private int _currentChannels;
    private readonly object _lock = new();
    private readonly Queue<(IntPtr HdrPtr, IntPtr BufPtr, int Size)> _inFlight = new();

    public bool IsMuted { get; set; }
    public bool IsOpen => _hWaveOut != IntPtr.Zero;

    public void PlayPcm16(byte[] pcmBytes, int sampleRate = SampleRateDefault, int channels = 1)
    {
        if (!OperatingSystem.IsWindows() || IsMuted || pcmBytes.Length < 2)
            return;

        sampleRate = sampleRate is >= 8000 and <= 48000 ? sampleRate : SampleRateDefault;
        channels = channels is 1 or 2 ? channels : 1;

        lock (_lock)
        {
            if (_hWaveOut == IntPtr.Zero || _currentSampleRate != sampleRate || _currentChannels != channels)
            {
                CloseInternal();
                if (!OpenInternal(sampleRate, channels))
                    return;
            }

            ReclaimFinishedHeaders();

            // Keep latency tight by dropping old queued buffers if network bursts
            if (_inFlight.Count > 12)
                return;

            var bufPtr = Marshal.AllocHGlobal(pcmBytes.Length);
            Marshal.Copy(pcmBytes, 0, bufPtr, pcmBytes.Length);

            var hdr = new WAVEHDR
            {
                lpData = bufPtr,
                dwBufferLength = (uint)pcmBytes.Length,
                dwFlags = 0
            };
            var hdrSize = Marshal.SizeOf<WAVEHDR>();
            var hdrPtr = Marshal.AllocHGlobal(hdrSize);
            Marshal.StructureToPtr(hdr, hdrPtr, false);

            var res = waveOutPrepareHeader(_hWaveOut, hdrPtr, (uint)hdrSize);
            if (res == 0)
            {
                res = waveOutWrite(_hWaveOut, hdrPtr, (uint)hdrSize);
                if (res == 0)
                {
                    _inFlight.Enqueue((hdrPtr, bufPtr, hdrSize));
                    return;
                }
                waveOutUnprepareHeader(_hWaveOut, hdrPtr, (uint)hdrSize);
            }

            Marshal.FreeHGlobal(hdrPtr);
            Marshal.FreeHGlobal(bufPtr);
        }
    }

    private bool OpenInternal(int sampleRate, int channels)
    {
        var blockAlign = (ushort)(channels * 2);
        var fmt = new WAVEFORMATEX
        {
            wFormatTag = WAVE_FORMAT_PCM,
            nChannels = (ushort)channels,
            nSamplesPerSec = (uint)sampleRate,
            nAvgBytesPerSec = (uint)(sampleRate * blockAlign),
            nBlockAlign = blockAlign,
            wBitsPerSample = 16,
            cbSize = 0
        };
        if (waveOutOpen(out var handle, WAVE_MAPPER, ref fmt, IntPtr.Zero, IntPtr.Zero, 0) != 0)
            return false;

        _hWaveOut = handle;
        _currentSampleRate = sampleRate;
        _currentChannels = channels;
        return true;
    }

    private void ReclaimFinishedHeaders()
    {
        while (_inFlight.Count > 0)
        {
            var (hdrPtr, bufPtr, hdrSize) = _inFlight.Peek();
            var hdr = Marshal.PtrToStructure<WAVEHDR>(hdrPtr);
            if ((hdr.dwFlags & 0x01) == 0) // WHDR_DONE
                break;

            _inFlight.Dequeue();
            waveOutUnprepareHeader(_hWaveOut, hdrPtr, (uint)hdrSize);
            Marshal.FreeHGlobal(hdrPtr);
            Marshal.FreeHGlobal(bufPtr);
        }
    }

    private void CloseInternal()
    {
        if (_hWaveOut != IntPtr.Zero)
        {
            waveOutReset(_hWaveOut);
            while (_inFlight.Count > 0)
            {
                var (hdrPtr, bufPtr, hdrSize) = _inFlight.Dequeue();
                waveOutUnprepareHeader(_hWaveOut, hdrPtr, (uint)hdrSize);
                Marshal.FreeHGlobal(hdrPtr);
                Marshal.FreeHGlobal(bufPtr);
            }
            waveOutClose(_hWaveOut);
            _hWaveOut = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        lock (_lock) CloseInternal();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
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
    private struct WAVEHDR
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

    [DllImport("winmm.dll")] private static extern int waveOutOpen(out IntPtr hWaveOut, int uDeviceID, ref WAVEFORMATEX lpFormat, IntPtr dwCallback, IntPtr dwInstance, int dwFlags);
    [DllImport("winmm.dll")] private static extern int waveOutPrepareHeader(IntPtr hWaveOut, IntPtr lpWaveOutHdr, uint uSize);
    [DllImport("winmm.dll")] private static extern int waveOutWrite(IntPtr hWaveOut, IntPtr lpWaveOutHdr, uint uSize);
    [DllImport("winmm.dll")] private static extern int waveOutUnprepareHeader(IntPtr hWaveOut, IntPtr lpWaveOutHdr, uint uSize);
    [DllImport("winmm.dll")] private static extern int waveOutReset(IntPtr hWaveOut);
    [DllImport("winmm.dll")] private static extern int waveOutClose(IntPtr hWaveOut);
}

/// <summary>
/// Zero-dependency Windows PCM16 audio capture (winmm.dll waveIn) for sender audio streaming.
/// Streams 16 kHz mono 16-bit LE chunks (~100 ms each) when the sender opts into AudioEnabled.
/// </summary>
public sealed class WindowsAudioCapture : IDisposable
{
    private const int WAVE_MAPPER = -1;
    private const int WAVE_FORMAT_PCM = 1;
    public const int SampleRate = 16000;
    public const int Channels = 1;
    private const int ChunkBytes = 3200; // 100 ms @ 16 kHz * 2 bytes

    private IntPtr _hWaveIn;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public event Action<byte[]>? AudioChunkCaptured;

    public bool Start()
    {
        if (!OperatingSystem.IsWindows() || _hWaveIn != IntPtr.Zero)
            return false;

        var fmt = new WAVEFORMATEX
        {
            wFormatTag = WAVE_FORMAT_PCM,
            nChannels = Channels,
            nSamplesPerSec = SampleRate,
            nAvgBytesPerSec = SampleRate * 2,
            nBlockAlign = 2,
            wBitsPerSample = 16,
            cbSize = 0
        };

        if (waveInOpen(out var handle, WAVE_MAPPER, ref fmt, IntPtr.Zero, IntPtr.Zero, 0) != 0)
            return false;

        _hWaveIn = handle;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loopTask = Task.Run(() => CaptureLoop(handle, token), token);
        return true;
    }

    private void CaptureLoop(IntPtr handle, CancellationToken token)
    {
        var hdrSize = Marshal.SizeOf<WAVEHDR>();
        var bufCount = 4;
        var buffers = new (IntPtr HdrPtr, IntPtr BufPtr)[bufCount];

        for (var i = 0; i < bufCount; i++)
        {
            var bufPtr = Marshal.AllocHGlobal(ChunkBytes);
            var hdrPtr = Marshal.AllocHGlobal(hdrSize);
            var hdr = new WAVEHDR { lpData = bufPtr, dwBufferLength = ChunkBytes };
            Marshal.StructureToPtr(hdr, hdrPtr, false);
            waveInPrepareHeader(handle, hdrPtr, (uint)hdrSize);
            waveInAddBuffer(handle, hdrPtr, (uint)hdrSize);
            buffers[i] = (hdrPtr, bufPtr);
        }

        waveInStart(handle);
        var idx = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var (hdrPtr, bufPtr) = buffers[idx];
                var hdr = Marshal.PtrToStructure<WAVEHDR>(hdrPtr);
                if ((hdr.dwFlags & 0x01) != 0) // WHDR_DONE
                {
                    if (hdr.dwBytesRecorded > 0)
                    {
                        var pcm = new byte[hdr.dwBytesRecorded];
                        Marshal.Copy(bufPtr, pcm, 0, pcm.Length);
                        AudioChunkCaptured?.Invoke(pcm);
                    }
                    hdr.dwBytesRecorded = 0;
                    hdr.dwFlags &= ~0x01u;
                    Marshal.StructureToPtr(hdr, hdrPtr, false);
                    waveInAddBuffer(handle, hdrPtr, (uint)hdrSize);
                    idx = (idx + 1) % bufCount;
                }
                else
                {
                    Thread.Sleep(15);
                }
            }
        }
        catch { }
        finally
        {
            waveInReset(handle);
            foreach (var (hdrPtr, bufPtr) in buffers)
            {
                waveInUnprepareHeader(handle, hdrPtr, (uint)hdrSize);
                Marshal.FreeHGlobal(hdrPtr);
                Marshal.FreeHGlobal(bufPtr);
            }
        }
    }

    public void Dispose()
    {
        if (_cts is not null)
        {
            _cts.Cancel();
            try { _loopTask?.Wait(1000); } catch { }
            _cts.Dispose();
            _cts = null;
        }
        if (_hWaveIn != IntPtr.Zero)
        {
            waveInClose(_hWaveIn);
            _hWaveIn = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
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
    private struct WAVEHDR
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

    [DllImport("winmm.dll")] private static extern int waveInOpen(out IntPtr hWaveIn, int uDeviceID, ref WAVEFORMATEX lpFormat, IntPtr dwCallback, IntPtr dwInstance, int dwFlags);
    [DllImport("winmm.dll")] private static extern int waveInPrepareHeader(IntPtr hWaveIn, IntPtr lpWaveInHdr, uint uSize);
    [DllImport("winmm.dll")] private static extern int waveInAddBuffer(IntPtr hWaveIn, IntPtr lpWaveInHdr, uint uSize);
    [DllImport("winmm.dll")] private static extern int waveInStart(IntPtr hWaveIn);
    [DllImport("winmm.dll")] private static extern int waveInReset(IntPtr hWaveIn);
    [DllImport("winmm.dll")] private static extern int waveInUnprepareHeader(IntPtr hWaveIn, IntPtr lpWaveInHdr, uint uSize);
    [DllImport("winmm.dll")] private static extern int waveInClose(IntPtr hWaveIn);
}
