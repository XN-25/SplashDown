using System.Runtime.InteropServices;
using SplashDown.Orchestration;

namespace SplashDown.App.Audio;

/// <summary>
/// winmm waveOut playback for Gemini Live's 24 kHz, 16-bit, mono PCM replies.
/// Multiple buffers stay in flight at once so the device never runs dry
/// between chunks; finished buffers are reaped on a background loop.
/// <see cref="Stop"/> resets the device and clears the queue immediately.
/// Missing output devices simply drop audio.
/// </summary>
public sealed class Win32AudioPlayer : IAudioPlayer, IDisposable
{
    private const int SampleRate = 24000;
    private const ushort BitsPerSample = 16;
    private const ushort Channels = 1;
    private const uint WhdrDone = 0x00000001;

    // Keep enough buffers queued in the driver to bridge chunk arrival jitter
    // while still bounding unmanaged memory for long replies.
    private const int MaxInflightBuffers = 16;

    // Idle -> playing pre-buffer: wait briefly for a second chunk so short
    // replies start with two buffers instead of one, but never delay the
    // first chunk by more than this.
    private const int PreBufferMs = 120;

    // Finished-buffer reaping cadence on the drain loop.
    private const int ReapIntervalMs = 10;

    private readonly object _sync = new();
    private readonly Queue<byte[]> _queue = new();
    private readonly List<InflightBuffer> _inflight = new();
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
            // Wakes the pre-buffer wait without blocking this writer.
            Monitor.PulseAll(_sync);
        }

        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Guarded; default max count cannot overflow.
        }
        catch (ObjectDisposedException)
        {
            // Racing Dispose; the player is already shut down.
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            _queue.Clear();
            if (_opened && _waveOut != IntPtr.Zero)
            {
                var reset = false;
                try
                {
                    // waveOutReset marks every pending buffer as done
                    // immediately, so they can be unprepared and freed here.
                    reset = waveOutReset(_waveOut) == 0;
                }
                catch
                {
                    // Device already gone.
                }

                FreeInflightBuffersLocked(force: reset);
            }

            // If the driver refused to release a header, wake the drain loop
            // so it keeps retrying the unprepare instead of waiting forever.
            if (_inflight.Count > 0)
            {
                try
                {
                    _signal.Release();
                }
                catch (SemaphoreFullException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
            }

            Monitor.PulseAll(_sync);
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

                FreeInflightBuffersLocked(force: true);
            }

            Monitor.PulseAll(_sync);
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

            // The driver is closed: release anything it refused to hand back.
            foreach (var buffer in _inflight)
            {
                Marshal.FreeHGlobal(buffer.HeaderPtr);
                Marshal.FreeHGlobal(buffer.DataPtr);
            }

            _inflight.Clear();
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
                try
                {
                    lock (_sync)
                    {
                        if (_disposed)
                        {
                            return;
                        }

                        ReapFinishedBuffersLocked();
                        if (_queue.Count == 0 && _inflight.Count == 0)
                        {
                            break;
                        }

                        // Idle -> playing: wait up to PreBufferMs for a second
                        // chunk so playback starts with two buffers queued.
                        if (_inflight.Count == 0 && _queue.Count == 1)
                        {
                            Monitor.Wait(_sync, PreBufferMs);
                            if (_disposed)
                            {
                                return;
                            }

                            ReapFinishedBuffersLocked();
                        }

                        while (_inflight.Count < MaxInflightBuffers && _queue.Count > 0)
                        {
                            SubmitBufferLocked(_queue.Dequeue());
                        }
                    }

                    // Never block EnqueuePcm24k: the loop sleeps briefly, then
                    // reaps finished buffers and submits newly arrived chunks.
                    await Task.Delay(ReapIntervalMs, _cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private void SubmitBufferLocked(byte[] pcm)
    {
        EnsureOpenLocked();
        if (!_opened || _waveOut == IntPtr.Zero)
        {
            return;
        }

        var headerSize = Marshal.SizeOf<WAVEHDR>();
        var data = Marshal.AllocHGlobal(pcm.Length);
        var headerPtr = Marshal.AllocHGlobal(headerSize);
        var prepared = false;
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

            prepared = true;
            if (waveOutWrite(_waveOut, headerPtr, headerSize) != 0)
            {
                return;
            }

            _inflight.Add(new InflightBuffer(headerPtr, data));
            headerPtr = IntPtr.Zero;
            data = IntPtr.Zero;
        }
        finally
        {
            if (prepared && headerPtr != IntPtr.Zero)
            {
                waveOutUnprepareHeader(_waveOut, headerPtr, headerSize);
            }

            if (headerPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(headerPtr);
            }

            if (data != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(data);
            }
        }
    }

    private void ReapFinishedBuffersLocked()
    {
        if (_inflight.Count == 0)
        {
            return;
        }

        var headerSize = Marshal.SizeOf<WAVEHDR>();
        for (var index = _inflight.Count - 1; index >= 0; index--)
        {
            var buffer = _inflight[index];
            var header = Marshal.PtrToStructure<WAVEHDR>(buffer.HeaderPtr);
            if ((header.dwFlags & WhdrDone) == 0)
            {
                continue;
            }

            if (_waveOut != IntPtr.Zero &&
                waveOutUnprepareHeader(_waveOut, buffer.HeaderPtr, headerSize) != 0)
            {
                // Driver needs another moment; retry on the next pass.
                continue;
            }

            Marshal.FreeHGlobal(buffer.HeaderPtr);
            Marshal.FreeHGlobal(buffer.DataPtr);
            _inflight.RemoveAt(index);
        }
    }

    private void FreeInflightBuffersLocked(bool force)
    {
        var headerSize = Marshal.SizeOf<WAVEHDR>();
        for (var index = _inflight.Count - 1; index >= 0; index--)
        {
            var buffer = _inflight[index];
            if (!force)
            {
                var header = Marshal.PtrToStructure<WAVEHDR>(buffer.HeaderPtr);
                if ((header.dwFlags & WhdrDone) == 0)
                {
                    continue;
                }
            }

            if (_waveOut != IntPtr.Zero &&
                waveOutUnprepareHeader(_waveOut, buffer.HeaderPtr, headerSize) != 0)
            {
                // Keep it; the drain loop retries until the driver releases it.
                continue;
            }

            Marshal.FreeHGlobal(buffer.HeaderPtr);
            Marshal.FreeHGlobal(buffer.DataPtr);
            _inflight.RemoveAt(index);
        }
    }

    private void EnsureOpenLocked()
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

    private sealed record InflightBuffer(IntPtr HeaderPtr, IntPtr DataPtr);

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
