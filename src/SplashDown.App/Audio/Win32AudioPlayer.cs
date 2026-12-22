using System.Runtime.InteropServices;
using SplashDown.Orchestration;

namespace SplashDown.App.Audio;

/// <summary>
/// winmm waveOut playback for Gemini Live's 24 kHz, 16-bit, mono PCM replies.
/// Buffers drain on a background loop; <see cref="Stop"/> resets the device and
/// clears the queue immediately. Missing output devices simply drop audio.
/// </summary>
public sealed class Win32AudioPlayer : IAudioPlayer, IDisposable
{
    private const int SampleRate = 24000;
    private const ushort BitsPerSample = 16;
    private const ushort Channels = 1;
    private const uint WhdrDone = 0x00000001;

    private readonly object _sync = new();
    private readonly Queue<byte[]> _queue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _drain;
    private IntPtr _waveOut = IntPtr.Zero;
    private bool _opened;
    private bool _disposed;

    public Win32AudioPlayer()
    {
        _drain = Task.Run(DrainLoopAsync);
    }

    public void EnqueuePcm24k(byte[] pcmBytes)
    {
        if (pcmBytes is null || pcmBytes.Length == 0)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _queue.Enqueue((byte[])pcmBytes.Clone());
        }

        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Guarded; default max count cannot overflow.
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            _queue.Clear();
            if (_opened && _waveOut != IntPtr.Zero)
            {
                try
                {
                    waveOutReset(_waveOut);
                }
                catch
                {
                    // Device already gone.
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _queue.Clear();
            if (_opened && _waveOut != IntPtr.Zero)
            {
                try
                {
                    waveOutReset(_waveOut);
                }
                catch
                {
                    // Best effort.
                }
            }
        }

        _cts.Cancel();
        try
        {
            _drain.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Drain is best effort.
        }

        lock (_sync)
        {
            if (_opened && _waveOut != IntPtr.Zero)
            {
                try
                {
                    waveOutClose(_waveOut);
                }
                catch
                {
                    // Already closed.
                }
            }

            _waveOut = IntPtr.Zero;
            _opened = false;
        }

        _cts.Dispose();
        _signal.Dispose();
    }

    private async Task DrainLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            while (true)
            {
                byte[]? pcm;
                lock (_sync)
                {
                    if (_queue.Count == 0 || _disposed)
                    {
                        break;
                    }

                    pcm = _queue.Dequeue();
                }

                try
                {
                    Play(pcm);
                }
                catch
                {
                    // Playback must never crash the app.
                }
            }
        }
    }

    private void Play(byte[] pcm)
    {
        EnsureOpen();
        if (!_opened || _waveOut == IntPtr.Zero)
        {
            return;
        }

        var headerSize = Marshal.SizeOf<WAVEHDR>();
        var data = Marshal.AllocHGlobal(pcm.Length);
        var headerPtr = Marshal.AllocHGlobal(headerSize);
        try
        {
            Marshal.Copy(pcm, 0, data, pcm.Length);
            var header = new WAVEHDR
            {
                lpData = data,
                dwBufferLength = (uint)pcm.Length
            };
            Marshal.StructureToPtr(header, headerPtr, false);

            if (waveOutPrepareHeader(_waveOut, headerPtr, headerSize) != 0)
            {
                return;
            }

            try
            {
                if (waveOutWrite(_waveOut, headerPtr, headerSize) != 0)
                {
                    return;
                }

                while (true)
                {
                    var current = Marshal.PtrToStructure<WAVEHDR>(headerPtr);
                    if ((current.dwFlags & WhdrDone) != 0)
                    {
                        break;
                    }

                    lock (_sync)
                    {
                        if (_disposed)
                        {
                            break;
                        }
                    }

                    Thread.Sleep(15);
                }
            }
            finally
            {
                waveOutUnprepareHeader(_waveOut, headerPtr, headerSize);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(headerPtr);
            Marshal.FreeHGlobal(data);
        }
    }

    private void EnsureOpen()
    {
        lock (_sync)
        {
            if (_opened || _disposed)
            {
                return;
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

            if (waveOutOpen(
                    out _waveOut,
                    0,
                    ref format,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    0) != 0)
            {
                _waveOut = IntPtr.Zero;
                _opened = false;
                return;
            }

            _opened = true;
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

    [DllImport("winmm.dll")]
    private static extern int waveOutOpen(
        out IntPtr hwo,
        uint deviceId,
        ref WAVEFORMATEX format,
        IntPtr callback,
        IntPtr instance,
        uint flags);

    [DllImport("winmm.dll")]
    private static extern int waveOutPrepareHeader(IntPtr hwo, IntPtr header, int size);

    [DllImport("winmm.dll")]
    private static extern int waveOutUnprepareHeader(IntPtr hwo, IntPtr header, int size);

    [DllImport("winmm.dll")]
    private static extern int waveOutWrite(IntPtr hwo, IntPtr header, int size);

    [DllImport("winmm.dll")]
    private static extern int waveOutReset(IntPtr hwo);

    [DllImport("winmm.dll")]
    private static extern int waveOutClose(IntPtr hwo);
}
