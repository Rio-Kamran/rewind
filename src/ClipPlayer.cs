using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Rewind
{
    /// <summary>Shows one decoded frame: BGRA, top row first, exactly width × height. Called on the player's video thread.</summary>
    internal delegate void FramePresenter(byte[] bgra, int width, int height);

    /// <summary>
    /// The built-in player's engine. Every start / seek / resize / track change is a fresh "run":
    /// one ffmpeg decodes the picture to raw frames sized to the window, a second mixes the
    /// switched-on audio tracks to PCM for WaveOut. The speakers are the clock (what has actually
    /// been played), and each frame is shown when that clock reaches it, late frames dropped.
    /// With no audio, or once the audio runs out, a stopwatch carries on from where it got to.
    /// The old run's ffmpegs are killed the moment a new one starts.
    /// </summary>
    internal sealed class ClipPlayer : IDisposable
    {
        [DllImport("winmm.dll")] private static extern int timeBeginPeriod(int ms);
        [DllImport("winmm.dll")] private static extern int timeEndPeriod(int ms);

        private sealed class Run
        {
            public int Id;
            public double Start;
            public bool Playing;
            public bool HasAudio;
            public volatile bool AudioDone;
            public volatile bool Stopped;
            public volatile bool Finished;
            public WaveOut Out;
            public double SwBase;
            public readonly Stopwatch Sw = new Stopwatch();
            public readonly List<Process> Processes = new List<Process>();
            public NamedPipeServerStream Pipe;
        }

        private readonly string _ffmpeg;
        private readonly string _clip;
        private readonly PlayerMedia _media;
        private readonly FramePresenter _present;
        private readonly KillOnCloseJob _job;
        private readonly object _gate = new object();
        private readonly bool[] _tracks;
        private Run _run;
        private int _nextId;
        private Size _size;
        private double _volume = 1;
        private bool _disposed;

        /// <summary>Raised on the video thread when playback reaches the end of the clip (and pauses there).</summary>
        public event Action Ended;

        public ClipPlayer(string ffmpegPath, string clipPath, PlayerMedia media, FramePresenter present)
        {
            if (string.IsNullOrEmpty(ffmpegPath)) throw new ArgumentException("ffmpegPath");
            if (string.IsNullOrEmpty(clipPath)) throw new ArgumentException("clipPath");
            if (media == null) throw new ArgumentNullException("media");
            if (present == null) throw new ArgumentNullException("present");
            _ffmpeg = ffmpegPath;
            _clip = clipPath;
            _media = media;
            _present = present;
            _tracks = new bool[media.AudioTracks.Count];
            for (var i = 0; i < _tracks.Length; i++) _tracks[i] = true;
            try { _job = new KillOnCloseJob(); }
            catch (Exception error) { Log.Warn("player: no kill-on-close job (" + error.Message + ")"); }
            timeBeginPeriod(1); // 1 ms sleeps, so frames land on time
        }

        public PlayerMedia Media
        {
            get { return _media; }
        }

        public bool Playing
        {
            get { lock (_gate) return _run != null && _run.Playing; }
        }

        /// <summary>Where playback is, in seconds from the start of the clip.</summary>
        public double Position
        {
            get
            {
                Run run;
                lock (_gate) run = _run;
                if (run == null) return 0;
                var at = Clock(run);
                return _media.DurationSeconds > 0 ? Math.Min(at, _media.DurationSeconds) : at;
            }
        }

        /// <summary>0..1, applied to the PCM as it goes out, so it changes at once without a restart.</summary>
        public double Volume
        {
            get { lock (_gate) return _volume; }
            set { lock (_gate) _volume = Math.Max(0, Math.Min(1, value)); }
        }

        public bool TrackOn(int index)
        {
            lock (_gate) return index >= 0 && index < _tracks.Length && _tracks[index];
        }

        /// <summary>Starts (or restarts) at <paramref name="seconds"/>, decoding at <paramref name="size"/>.</summary>
        public void Start(Size size, double seconds, bool play)
        {
            lock (_gate)
            {
                if (_disposed) return;
                _size = size;
            }
            Begin(seconds, play);
        }

        public void Play()
        {
            Run run;
            lock (_gate) run = _run;
            if (run == null) return;
            if (run.Finished || (_media.DurationSeconds > 0 && Clock(run) >= _media.DurationSeconds - 0.05))
            {
                Begin(0, true); // at the end: Play means again from the top
                return;
            }
            lock (run)
            {
                if (run.Playing) return;
                run.Playing = true;
                run.Sw.Start();
                if (run.Out != null) run.Out.Resume();
            }
        }

        public void Pause()
        {
            Run run;
            lock (_gate) run = _run;
            if (run == null) return;
            Halt(run);
        }

        public void TogglePlay()
        {
            if (Playing) Pause(); else Play();
        }

        public void Seek(double seconds)
        {
            Begin(seconds, Playing);
        }

        /// <summary>The window changed size: decode at the new size from where it is now (no-op when unchanged).</summary>
        public void Resize(Size size)
        {
            lock (_gate)
            {
                if (_disposed || size == _size || size.IsEmpty) return;
                _size = size;
            }
            Begin(Position, Playing);
        }

        public void SetTrack(int index, bool on)
        {
            lock (_gate)
            {
                if (index < 0 || index >= _tracks.Length || _tracks[index] == on) return;
                _tracks[index] = on;
            }
            Begin(Position, Playing);
        }

        public void Dispose()
        {
            Run run;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                run = _run;
                _run = null;
            }
            if (run != null) Stop(run);
            if (_job != null) _job.Dispose();
            timeEndPeriod(1);
        }

        // ---- runs ----

        private void Begin(double seconds, bool play)
        {
            Run old, run;
            Size size;
            bool[] tracks;
            lock (_gate)
            {
                if (_disposed || _size.IsEmpty) return;
                old = _run;
                size = _size;
                tracks = (bool[])_tracks.Clone();
                run = new Run { Id = ++_nextId, Start = PlayerPlan.ClampSeek(seconds, _media.DurationSeconds, _media.Fps), Playing = play };
                run.SwBase = run.Start;
                _run = run;
            }
            if (old != null) Stop(old);

            var audioArgs = PlayerPlan.AudioArgs(_clip, run.Start, tracks);
            run.HasAudio = audioArgs != null;
            if (play) run.Sw.Start();
            try
            {
                // Frames come through a named pipe buffering two frames: stdout's 4 KB pipe dropped
                // two frames in three at full screen (measured 2026-11-28).
                var pipeName = "rewind_player_" + Process.GetCurrentProcess().Id + "_" + run.Id;
                var frameBytes = size.Width * size.Height * 4;
                run.Pipe = new NamedPipeServerStream(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, Math.Min(frameBytes * 2, 32 << 20), 0);
                var connected = run.Pipe.BeginWaitForConnection(null, null);
                Launch(run, PlayerPlan.VideoArgs(_clip, run.Start, size.Width, size.Height, _media.Fps, @"\\.\pipe\" + pipeName), "video");
                new Thread(() => VideoLoop(run, connected, size)) { IsBackground = true, Name = "rewind-player-video" }.Start();
                if (run.HasAudio)
                {
                    var audio = Launch(run, audioArgs, "audio");
                    new Thread(() => AudioLoop(run, audio)) { IsBackground = true, Name = "rewind-player-audio" }.Start();
                }
            }
            catch (Exception error)
            {
                Log.Error("player: couldn't start ffmpeg: " + error.Message);
                Stop(run);
            }
        }

        private Process Launch(Run run, string args, string what)
        {
            var info = new ProcessStartInfo(_ffmpeg, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            var process = Process.Start(info);
            if (process == null) throw new InvalidOperationException("ffmpeg didn't start");
            if (_job != null)
            {
                try { _job.Add(process); } catch (Exception) { /* it still gets killed on Stop */ }
            }
            var errors = new StringBuilder();
            process.ErrorDataReceived += (s, e) =>
            {
                if (string.IsNullOrEmpty(e.Data)) return;
                lock (errors) if (errors.Length < 2000) errors.AppendLine(e.Data);
            };
            process.EnableRaisingEvents = true;
            process.Exited += (s, e) =>
            {
                string text;
                lock (errors) text = errors.ToString().Trim();
                if (!run.Stopped && text.Length > 0) Log.Warn("player " + what + " ffmpeg: " + ClipSaver.Tail(text));
            };
            process.BeginErrorReadLine();
            lock (run.Processes) run.Processes.Add(process);
            return process;
        }

        private static void Stop(Run run)
        {
            run.Stopped = true;
            Process[] processes;
            lock (run.Processes) processes = run.Processes.ToArray();
            foreach (var process in processes)
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
            var pipe = run.Pipe;
            if (pipe != null) pipe.Dispose(); // unblocks a read or a wait for ffmpeg to connect
        }

        private static void Halt(Run run)
        {
            lock (run)
            {
                if (!run.Playing) return;
                run.Playing = false;
                run.Sw.Stop();
                if (run.Out != null) run.Out.Pause();
            }
        }

        /// <summary>The run's clock: the speakers while its audio plays, else the stopwatch.</summary>
        private static double Clock(Run run)
        {
            lock (run)
            {
                if (run.HasAudio && !run.AudioDone)
                    return run.Start + (run.Out == null ? 0 : run.Out.PlayedSeconds);
                return run.SwBase + run.Sw.Elapsed.TotalSeconds;
            }
        }

        private void VideoLoop(Run run, IAsyncResult connected, Size size)
        {
            var frameBytes = size.Width * size.Height * 4;
            var buffers = new[] { new byte[frameBytes], new byte[frameBytes] };
            var which = 0;
            var frames = 0;
            var lastShown = Stopwatch.StartNew();
            var fps = Math.Max(1, _media.Fps);
            var dropped = 0;
            try
            {
                // ffmpeg opens the pipe ~0.1 s after it starts; give up after 10 s (it failed and logged why).
                if (!connected.AsyncWaitHandle.WaitOne(10000)) { if (!run.Stopped) Log.Warn("player: ffmpeg never opened the video pipe"); return; }
                var stream = run.Pipe;
                stream.EndWaitForConnection(connected);
                while (!run.Stopped)
                {
                    var buffer = buffers[which];
                    if (!ReadFull(stream, buffer)) break;
                    var due = run.Start + frames / fps;
                    frames++;
                    if (frames > 1)
                    {
                        if (!WaitFor(run, due)) return;
                        // Behind by more than two frames: skip this one, but never go 100 ms without a picture.
                        if (Clock(run) - due > 2 / fps && lastShown.ElapsedMilliseconds < 100) { dropped++; continue; }
                    }
                    if (run.Stopped) return;
                    _present(buffer, size.Width, size.Height);
                    lastShown.Restart();
                    which ^= 1;
                }
                if (run.Stopped) return;
                // Out of frames: wait for the clock to reach the end of the last one, then stop there.
                if (!WaitFor(run, run.Start + frames / fps)) return;
                run.Finished = true;
                Halt(run);
                Log.Info(string.Format("player: reached the end ({0} frames from {1:0.0} s, {2} dropped)", frames, run.Start, dropped));
                lock (_gate) if (_run != run) return;
                var ended = Ended;
                if (ended != null) ended();
            }
            catch (IOException) { /* the run was replaced and its ffmpeg killed */ }
            catch (ObjectDisposedException) { }
            catch (Exception error)
            {
                if (!run.Stopped) Log.Error("player video: " + error.Message);
            }
        }

        private void AudioLoop(Run run, Process audio)
        {
            WaveOut output = null;
            try
            {
                output = new WaveOut(PlayerPlan.SampleRate, PlayerPlan.Channels, 6, 40);
                lock (run)
                {
                    run.Out = output;
                    if (!run.Playing) output.Pause();
                }
                var stream = audio.StandardOutput.BaseStream;
                var chunk = new byte[output.BufferBytes];
                while (!run.Stopped)
                {
                    var got = ReadUpTo(stream, chunk);
                    if (got <= 0) break;
                    got -= got % (PlayerPlan.Channels * PlayerPlan.BytesPerSample);
                    PlayerPlan.ApplyVolume(chunk, got, Volume);
                    if (!output.Write(chunk, got, () => !run.Stopped)) break;
                }
                while (!run.Stopped && !output.Drained) Thread.Sleep(10);
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (Exception error)
            {
                if (!run.Stopped) Log.Warn("player audio: " + error.Message + " (carrying on without sound)");
            }
            finally
            {
                // From here the stopwatch carries the clock on from where the speakers got to.
                lock (run)
                {
                    run.SwBase = run.Start + (output == null ? 0 : output.PlayedSeconds);
                    run.AudioDone = true;
                    run.Out = null;
                    if (run.Playing) run.Sw.Restart(); else run.Sw.Reset();
                }
                if (output != null) output.Dispose();
            }
        }

        private static bool WaitFor(Run run, double due)
        {
            while (!run.Stopped)
            {
                var left = due - Clock(run);
                if (left <= 0.001) return true;
                Thread.Sleep(left > 0.03 ? 10 : 1);
            }
            return false;
        }

        private static bool ReadFull(Stream stream, byte[] buffer)
        {
            var at = 0;
            while (at < buffer.Length)
            {
                var got = stream.Read(buffer, at, buffer.Length - at);
                if (got <= 0) return false;
                at += got;
            }
            return true;
        }

        /// <summary>Fills as much of the buffer as one or more reads give, stopping early only at the end of the stream.</summary>
        private static int ReadUpTo(Stream stream, byte[] buffer)
        {
            var at = 0;
            while (at < buffer.Length)
            {
                var got = stream.Read(buffer, at, buffer.Length - at);
                if (got <= 0) break;
                at += got;
            }
            return at;
        }
    }
}
