using System;
using System.Collections.Generic;

namespace Rewind
{
    /// <summary>One read from ffmpeg's output: when it arrived and the bytes. Never modified.</summary>
    internal sealed class Chunk
    {
        public readonly DateTime AtUtc;
        public readonly byte[] Data;

        public Chunk(DateTime atUtc, byte[] data)
        {
            AtUtc = atUtc;
            Data = data;
        }
    }

    /// <summary>
    /// The replay buffer. Holds the last N seconds of the encoded MPEG-TS stream in memory as a
    /// queue of timestamped chunks; anything older than the retain window is dropped as new data
    /// arrives, so memory stays flat at roughly bitrate x seconds.
    ///
    /// Every chunk lives exactly one window, which is long enough for the garbage collector to move
    /// it to its old generation first, and that generation is only swept once it has roughly
    /// doubled. Left alone the heap sat at ~2x the buffer (300 MB for a 150 MB buffer), so after
    /// every CleanupEveryBytes of dropped chunks the ring asks for a background gen-2 collection.
    /// Measured in a simulation of this ring: ~306 MB -> ~200 MB, no extra time.
    /// </summary>
    internal sealed class ChunkRing
    {
        /// <summary>16 MB: smaller thresholds measured worse (background collections overlap).</summary>
        public const long CleanupEveryBytes = 16L * 1024 * 1024;

        private readonly object _gate = new object();
        private readonly Queue<Chunk> _chunks = new Queue<Chunk>();
        private readonly TimeSpan _retain;
        private readonly long _cleanupEveryBytes;
        private readonly Action _cleanup;
        private long _bytes;
        private long _droppedSinceCleanup;
        private DateTime _newestUtc = DateTime.MinValue;

        /// <summary>Every chunk as it lands, on the recorder's thread (a long recording writes it to disk).</summary>
        public event Action<Chunk> Added;
        /// <summary>The capture restarted: the next chunk begins a fresh stream with its own tables and timestamps.</summary>
        public event Action Cleared;

        public ChunkRing(TimeSpan retain)
            : this(retain, CleanupEveryBytes, CollectOldGeneration)
        {
        }

        /// <summary>cleanup runs outside the lock, on the adding thread, once per cleanupEveryBytes dropped.</summary>
        public ChunkRing(TimeSpan retain, long cleanupEveryBytes, Action cleanup)
        {
            if (retain <= TimeSpan.Zero) throw new ArgumentOutOfRangeException("retain");
            if (cleanupEveryBytes <= 0) throw new ArgumentOutOfRangeException("cleanupEveryBytes");
            if (cleanup == null) throw new ArgumentNullException("cleanup");
            _retain = retain;
            _cleanupEveryBytes = cleanupEveryBytes;
            _cleanup = cleanup;
        }

        /// <summary>A background (non-blocking) gen-2 collection, so dropped chunks are actually freed.</summary>
        private static void CollectOldGeneration()
        {
            GC.Collect(2, GCCollectionMode.Forced, false);
        }

        public long Bytes { get { lock (_gate) return _bytes; } }

        /// <summary>How much time the buffer currently covers, oldest chunk to newest.</summary>
        public TimeSpan Span
        {
            get
            {
                lock (_gate)
                {
                    if (_chunks.Count == 0) return TimeSpan.Zero;
                    return _newestUtc - _chunks.Peek().AtUtc;
                }
            }
        }

        /// <summary>Copies count bytes from data into the ring and drops chunks that fell out of the window.</summary>
        public void Add(byte[] data, int count, DateTime atUtc)
        {
            if (data == null) throw new ArgumentNullException("data");
            if (count < 0 || count > data.Length) throw new ArgumentOutOfRangeException("count");
            if (count == 0) return;

            var copy = new byte[count];
            Buffer.BlockCopy(data, 0, copy, 0, count);
            var chunk = new Chunk(atUtc, copy);

            var cleanupDue = false;
            lock (_gate)
            {
                _chunks.Enqueue(chunk);
                _bytes += count;
                if (atUtc > _newestUtc) _newestUtc = atUtc;
                var cutoff = atUtc - _retain;
                while (_chunks.Count > 0 && _chunks.Peek().AtUtc < cutoff)
                {
                    var dropped = _chunks.Dequeue().Data.Length;
                    _bytes -= dropped;
                    _droppedSinceCleanup += dropped;
                }
                if (_droppedSinceCleanup >= _cleanupEveryBytes)
                {
                    _droppedSinceCleanup = 0;
                    cleanupDue = true;
                }
            }
            if (cleanupDue) _cleanup();
            var handler = Added;
            if (handler != null) handler(chunk);
        }

        /// <summary>
        /// The chunks received in the last span, oldest first. Chunks are immutable, so this hands
        /// out references: nothing is copied, and the list stays valid however the ring moves on.
        /// </summary>
        public IList<Chunk> Chunks(TimeSpan span, DateTime nowUtc)
        {
            var cutoff = nowUtc - span;
            lock (_gate)
            {
                var result = new List<Chunk>(_chunks.Count);
                foreach (var chunk in _chunks) if (chunk.AtUtc >= cutoff) result.Add(chunk);
                return result.AsReadOnly();
            }
        }

        /// <summary>A fresh byte array holding everything received in the last span. Empty if nothing.</summary>
        public byte[] Snapshot(TimeSpan span, DateTime nowUtc)
        {
            var chunks = Chunks(span, nowUtc);
            long total = 0;
            foreach (var chunk in chunks) total += chunk.Data.Length;

            var result = new byte[total];
            var offset = 0;
            foreach (var chunk in chunks)
            {
                Buffer.BlockCopy(chunk.Data, 0, result, offset, chunk.Data.Length);
                offset += chunk.Data.Length;
            }
            return result;
        }

        public void Clear()
        {
            lock (_gate)
            {
                _chunks.Clear();
                _bytes = 0;
                _droppedSinceCleanup = 0;
                _newestUtc = DateTime.MinValue;
            }
            var handler = Cleared;
            if (handler != null) handler();
        }
    }
}
