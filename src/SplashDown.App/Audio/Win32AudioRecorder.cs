using System.IO;
using System.Runtime.InteropServices;
using SplashDown.Orchestration;

namespace SplashDown.App.Audio;

/// <summary>
/// winmm waveIn microphone capture at 16 kHz, 16-bit, mono PCM (the format
/// Gemini Live expects). Buffers are accumulated on the waveIn callback thread
/// into a capped in-memory stream. Missing devices or open failures return a
/// friendly error instead of throwing.
/// </summary>
public sealed class Win32AudioRecorder : IAudioRecorder, IDisposable
{
    private const int SampleRate = 16000;
    private const ushort BitsPerSample = 16;
    private const ushort Channels = 1;
    private const int BufferBytes = 3200; // 100 ms
    private const int MaxBytes = SampleRate * (BitsPerSample / 8) * 30; // 30 s mono
    private const uint CallbackFunction = 0x00030000;
    private const uint WimData = 0x3C0;

    private readonly object _sync = new();
    private readonly MemoryStream _pcm = new();
    private readonly List<(IntPtr Header, IntPtr Data)> _buffers = new();
    private WaveInProc? _callback;
    private IntPtr _waveIn = IntPtr.Zero;
    private bool _recording;
    private bool _disposed;

    public bool IsRecording
    {
        get
        {
            lock (_sync)
            {
                return _recording;
            }
        }
    }

    public bool TryStart(out string? error)
    {
        error = null;
        lock (_sync)
        {
            if (_disposed)
            {
                error = "No working microphone found.";
                return false;
            }

            if (_recording)
            {
                return true;
            }

            _pcm.SetLength(0);
            if (waveInGetNumDevs() == 0)
            {
                error = "No working microphone found.";
                return false;
            }

            var format = new WAVEFORMATEX
            {
                wFormatTag = 1,
                nChannels = Channels,
                nSamplesPerSec = SampleRate,
                wBitsPerSample = BitsPerSample,
                nBlockAlign = (ushort)(Channels * BitsPerSample / 8),
                nAvgBytesPerSec = SampleRate * Channels * BitsPerSample / 8,
                cbSize = 0
            };

            _callback = OnWaveIn;
            var result = waveInOpen(
                out _waveIn,
                0,
                ref format,
                _callback,
                IntPtr.Zero,
                CallbackFunction);
            if (result != 0)
            {
                _waveIn = IntPtr.Zero;
                error = "No working microphone found.";
                return false;
            }

            _recording = true;
            for (var index = 0; index < 4; index++)
            {
                if (!AddBufferCore())
                {
                    break;
                }
            }

            if (waveInStart(_waveIn) != 0)
            {
                _recording = false;
                CloseCore();
                error = "No working microphone found.";
                return false;
            }

            return true;
        }
    }

    public byte[] StopAndGetPcm16k()
    {
        lock (_sync)
        {
            if (!_recording && _waveIn == IntPtr.Zero)
            {
                return Array.Empty<byte>();
            }

            _recording = false;
        }

        // Reset outside the lock: the callback thread also takes the lock.
        if (_waveIn != IntPtr.Zero)
        {
            try
            {
                waveInStop(_waveIn);
                waveInReset(_waveIn);
            }
            catch
            {
                // Device disappeared mid-capture.
            }
        }

        lock (_sync)
        {
            CloseCore();
            return _pcm.ToArray();
        }
    }

    public void Cancel()
    {
        _ = StopAndGetPcm16k();
    }

    public void Dispose()
    {
        Cancel();
        lock (_sync)
        {
            _disposed = true;
            _pcm.Dispose();
        }
    }

    private bool AddBufferCore()
    {
        var headerSize = Marshal.SizeOf<WAVEHDR>();
        var header = Marshal.AllocHGlobal(headerSize);
        var data = Marshal.AllocHGlobal(BufferBytes);
        ZeroMemory(header, headerSize);
        ZeroMemory(data, BufferBytes);

        var waveHeader = new WAVEHDR
        {
            lpData = data,
            dwBufferLength = BufferBytes
        };
        Marshal.StructureToPtr(waveHeader, header, false);

        if (waveInPrepareHeader(_waveIn, header, headerSize) != 0 ||
            waveInAddBuffer(_waveIn, header, headerSize) != 0)
        {
            Marshal.FreeHGlobal(header);
            Marshal.FreeHGlobal(data);
            return false;
        }

        _buffers.Add((header, data));
        return true;
    }

    private void OnWaveIn(
        IntPtr hwi,
        uint message,
        IntPtr instance,
        IntPtr headerPtr,
        uint reserved)
    {
        if (message != WimData || headerPtr == IntPtr.Zero)
        {
            return;
        }

        var header = Marshal.PtrToStructure<WAVEHDR>(headerPtr);
        lock (_sync)
        {
            if (_recording && header.dwBytesRecorded > 0 && _pcm.Length < MaxBytes)
            {
                var count = (int)Math.Min(
                    header.dwBytesRecorded,
                    (uint)(MaxBytes - _pcm.Length));
                var chunk = new byte[count];
                Marshal.Copy(header.lpData, chunk, 0, count);
                _pcm.Write(chunk, 0, count);
            }

            if (_recording && _waveIn != IntPtr.Zero)
            {
                var headerSize = Marshal.SizeOf<WAVEHDR>();
                header.dwBytesRecorded = 0;
                Marshal.StructureToPtr(header, headerPtr, false);
                if (waveInAddBuffer(_waveIn, headerPtr, headerSize) != 0)
                {
                    // Device gone; stop accepting more audio.
                    _recording = false;
                }
            }
        }
    }

    private void CloseCore()
    {
        var headerSize = Marshal.SizeOf<WAVEHDR>();
        foreach (var (header, data) in _buffers)
        {
            try
            {
                waveInUnprepareHeader(_waveIn, header, headerSize);
            }
            catch
            {
                // Already returned by reset.
            }

            Marshal.FreeHGlobal(header);
            Marshal.FreeHGlobal(data);
        }

        _buffers.Clear();

        if (_waveIn != IntPtr.Zero)
        {
            try
            {
                waveInClose(_waveIn);
            }
            catch
            {
                // Device already closed.
            }

            _waveIn = IntPtr.Zero;
        }

        _callback = null;
    }

    private static void ZeroMemory(IntPtr pointer, int length)
    {
        for (var offset = 0; offset < length; offset++)
        {
            Marshal.WriteByte(pointer, offset, 0);
        }
    }

    private delegate void WaveInProc(
        IntPtr hwi,
        uint message,
        IntPtr instance,
        IntPtr param1,
        uint param2);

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

    [DllImport("winmm.dll")]
    private static extern uint waveInGetNumDevs();

    [DllImport("winmm.dll")]
    private static extern int waveInOpen(
        out IntPtr hwi,
        uint deviceId,
        ref WAVEFORMATEX format,
        WaveInProc callback,
        IntPtr instance,
        uint flags);

    [DllImport("winmm.dll")]
    private static extern int waveInPrepareHeader(IntPtr hwi, IntPtr header, int size);

    [DllImport("winmm.dll")]
    private static extern int waveInUnprepareHeader(IntPtr hwi, IntPtr header, int size);

    [DllImport("winmm.dll")]
    private static extern int waveInAddBuffer(IntPtr hwi, IntPtr header, int size);

    [DllImport("winmm.dll")]
    private static extern int waveInStart(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern int waveInStop(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern int waveInReset(IntPtr hwi);

    [DllImport("winmm.dll")]
    private static extern int waveInClose(IntPtr hwi);
}
