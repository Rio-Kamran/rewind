using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;

namespace Rewind
{
    /// <summary>
    /// Plays 16-bit PCM through Windows' oldest, always-there audio API (winmm waveOut) on the
    /// default output device. A small ring of buffers is fed by one thread through Write(); the
    /// device position (PlayedSeconds) is the player's clock, so the picture follows what is
    /// actually coming out of the speakers. Pause / Resume stop and restart the device itself.
    /// </summary>
    internal sealed class WaveOut : IDisposable
    {
        private const int WaveMapper = -1;
        private const int CallbackEvent = 0x50000;
        private const int WhdrDone = 0x1;
        private const int TimeBytes = 0x4;

        [StructLayout(LayoutKind.Sequential)]
        private struct WaveFormatEx
        {
            public short FormatTag;
            public short Channels;
            public int SamplesPerSec;
            public int AvgBytesPerSec;
            public short BlockAlign;
            public short BitsPerSample;
            public short Size;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WaveHdr
        {
            public IntPtr Data;
            public int BufferLength;
            public int BytesRecorded;
            public IntPtr User;
            public int Flags;
            public int Loops;
            public IntPtr Next;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MmTime
        {
            public int Type;
            public int Value;
            public int Pad;
        }

        [DllImport("winmm.dll")] private static extern int waveOutOpen(out IntPtr handle, int device, ref WaveFormatEx format, IntPtr callback, IntPtr instance, int flags);
        [DllImport("winmm.dll")] private static extern int waveOutPrepareHeader(IntPtr handle, IntPtr header, int size);
        [DllImport("winmm.dll")] private static extern int waveOutUnprepareHeader(IntPtr handle, IntPtr header, int size);
        [DllImport("winmm.dll")] private static extern int waveOutWrite(IntPtr handle, IntPtr header, int size);
        [DllImport("winmm.dll")] private static extern int waveOutReset(IntPtr handle);
        [DllImport("winmm.dll")] private static extern int waveOutClose(IntPtr handle);
        [DllImport("winmm.dll")] private static extern int waveOutPause(IntPtr handle);
        [DllImport("winmm.dll")] private static extern int waveOutRestart(IntPtr handle);
        [DllImport("winmm.dll")] private static extern int waveOutGetPosition(IntPtr handle, ref MmTime time, int size);

        private static readonly int HeaderSize = Marshal.SizeOf(typeof(WaveHdr));
        private readonly AutoResetEvent _done = new AutoResetEvent(false);
        private readonly IntPtr[] _headers;
        private readonly IntPtr[] _data;
        private readonly bool[] _queued;
        private readonly int _bufferBytes;
        private readonly int _bytesPerSecond;
        private readonly object _gate = new object();
        private IntPtr _handle;
        private long _written;
        private bool _disposed;

        /// <summary>Opens the default output for <paramref name="sampleRate"/> Hz, <paramref name="channels"/> channels, 16-bit.</summary>
        public WaveOut(int sampleRate, int channels, int buffers, int bufferMs)
        {
            if (sampleRate <= 0 || channels <= 0 || buffers < 2 || bufferMs <= 0) throw new ArgumentOutOfRangeException("sampleRate");
            var format = new WaveFormatEx
            {
                FormatTag = 1, // PCM
                Channels = (short)channels,
                SamplesPerSec = sampleRate,
                BitsPerSample = 16,
                BlockAlign = (short)(channels * 2),
                AvgBytesPerSec = sampleRate * channels * 2,
                Size = 0
            };
            _bytesPerSecond = format.AvgBytesPerSec;
            _bufferBytes = Math.Max(format.BlockAlign, format.AvgBytesPerSec * bufferMs / 1000 / format.BlockAlign * format.BlockAlign);
            var result = waveOutOpen(out _handle, WaveMapper, ref format, _done.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CallbackEvent);
            if (result != 0) throw new Win32Exception("waveOutOpen failed (MMRESULT " + result + "): no sound device?");
            _headers = new IntPtr[buffers];
            _data = new IntPtr[buffers];
            _queued = new bool[buffers];
            for (var i = 0; i < buffers; i++)
            {
                _data[i] = Marshal.AllocHGlobal(_bufferBytes);
                _headers[i] = Marshal.AllocHGlobal(HeaderSize);
                var header = new WaveHdr { Data = _data[i], BufferLength = _bufferBytes };
                Marshal.StructureToPtr(header, _headers[i], false);
                waveOutPrepareHeader(_handle, _headers[i], HeaderSize);
            }
        }

        /// <summary>The size each Write() call should hand over (one buffer's worth).</summary>
        public int BufferBytes
        {
            get { return _bufferBytes; }
        }

        /// <summary>Seconds of sound the device has played since it opened (stops moving while paused).</summary>
        public double PlayedSeconds
        {
            get
            {
                lock (_gate)
                {
                    if (_disposed) return 0;
                    var time = new MmTime { Type = TimeBytes };
                    if (waveOutGetPosition(_handle, ref time, Marshal.SizeOf(typeof(MmTime))) != 0 || time.Type != TimeBytes) return 0;
                    // The counter is 32-bit bytes (6 h at 48 kHz stereo); clips are far shorter.
                    return (uint)time.Value / (double)_bytesPerSecond;
                }
            }
        }

        /// <summary>Seconds handed to the device so far.</summary>
        public double WrittenSeconds
        {
            get { return Interlocked.Read(ref _written) / (double)_bytesPerSecond; }
        }

        /// <summary>
        /// Queues <paramref name="count"/> bytes (at most BufferBytes), waiting for a free buffer.
        /// Returns false if <paramref name="keepGoing"/> turned false while waiting.
        /// </summary>
        public bool Write(byte[] pcm, int count, Func<bool> keepGoing)
        {
            if (pcm == null) throw new ArgumentNullException("pcm");
            if (count <= 0) return true;
            if (count > _bufferBytes) throw new ArgumentOutOfRangeException("count");
            while (true)
            {
                if (keepGoing != null && !keepGoing()) return false;
                lock (_gate)
                {
                    if (_disposed) return false;
                    for (var i = 0; i < _headers.Length; i++)
                    {
                        if (_queued[i] && (ReadFlags(i) & WhdrDone) == 0) continue;
                        Marshal.Copy(pcm, 0, _data[i], count);
                        Marshal.WriteInt32(_headers[i], LengthOffset, count);
                        Marshal.WriteInt32(_headers[i], FlagsOffset, ReadFlags(i) & ~WhdrDone);
                        _queued[i] = true;
                        var result = waveOutWrite(_handle, _headers[i], HeaderSize);
                        if (result != 0) throw new Win32Exception("waveOutWrite failed (MMRESULT " + result + ")");
                        Interlocked.Add(ref _written, count);
                        return true;
                    }
                }
                _done.WaitOne(50);
            }
        }

        /// <summary>True once every queued buffer has been played out.</summary>
        public bool Drained
        {
            get
            {
                lock (_gate)
                {
                    if (_disposed) return true;
                    for (var i = 0; i < _headers.Length; i++)
                        if (_queued[i] && (ReadFlags(i) & WhdrDone) == 0) return false;
                    return true;
                }
            }
        }

        public void Pause()
        {
            lock (_gate) if (!_disposed) waveOutPause(_handle);
        }

        public void Resume()
        {
            lock (_gate) if (!_disposed) waveOutRestart(_handle);
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                waveOutReset(_handle); // hands every queued buffer back at once
                for (var i = 0; i < _headers.Length; i++)
                {
                    waveOutUnprepareHeader(_handle, _headers[i], HeaderSize);
                    Marshal.FreeHGlobal(_headers[i]);
                    Marshal.FreeHGlobal(_data[i]);
                }
                waveOutClose(_handle);
                _handle = IntPtr.Zero;
            }
            _done.Dispose();
        }

        private int ReadFlags(int i)
        {
            return Marshal.ReadInt32(_headers[i], FlagsOffset);
        }

        private static readonly int FlagsOffset = (int)Marshal.OffsetOf(typeof(WaveHdr), "Flags");
        private static readonly int LengthOffset = (int)Marshal.OffsetOf(typeof(WaveHdr), "BufferLength");
    }
}
