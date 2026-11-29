using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Rewind
{
    /// <summary>What the player needs to know about a clip before it starts. Immutable.</summary>
    internal sealed class PlayerMedia
    {
        public readonly double DurationSeconds;
        public readonly int Width;
        public readonly int Height;
        public readonly double Fps;
        /// <summary>One name per audio track, in order ("Game", "Mic", or "Audio 3" when unnamed).</summary>
        public readonly IList<string> AudioTracks;

        public PlayerMedia(double durationSeconds, int width, int height, double fps, IList<string> audioTracks)
        {
            DurationSeconds = durationSeconds;
            Width = width;
            Height = height;
            Fps = fps;
            AudioTracks = audioTracks ?? new string[0];
        }
    }

    /// <summary>
    /// The built-in clip player's pure half: reading what a clip is from ffmpeg's log, the two
    /// ffmpeg command lines (raw BGRA frames sized to the window, and the chosen audio tracks
    /// mixed to 48 kHz stereo PCM), fitting the picture into the window, and the time labels.
    /// Everything here is tested; ClipPlayer runs it.
    /// </summary>
    internal static class PlayerPlan
    {
        public const int SampleRate = 48000;
        public const int Channels = 2;
        public const int BytesPerSample = 2; // s16le
        /// <summary>Frames are decoded no wider than this, whatever the window: past it the pipe costs more than it shows.</summary>
        public const int MaxDecodeWidth = 2560;

        private static readonly Regex VideoLine = new Regex(@"Stream #\d+:\d+[^\n]*?: Video:[^\n]*?\b(\d{2,5})x(\d{2,5})\b[^\n]*", RegexOptions.CultureInvariant);
        private static readonly Regex Tbr = new Regex(@"(\d+(?:\.\d+)?)(k?) tbr", RegexOptions.CultureInvariant);
        private static readonly Regex FpsWord = new Regex(@"(\d+(?:\.\d+)?) fps", RegexOptions.CultureInvariant);
        private static readonly Regex StreamLine = new Regex(@"^\s*Stream #\d+:\d+.*$", RegexOptions.CultureInvariant | RegexOptions.Multiline);
        private static readonly Regex HandlerLine = new Regex(@"^\s*handler_name\s*:\s*(.*?)\s*$", RegexOptions.CultureInvariant | RegexOptions.Multiline);

        /// <summary>Reads the length, picture size, frame rate and audio track names out of `ffmpeg -i` output. Null if there's no video.</summary>
        public static PlayerMedia ParseMedia(string ffmpegOutput)
        {
            if (string.IsNullOrEmpty(ffmpegOutput)) return null;
            var video = VideoLine.Match(ffmpegOutput);
            if (!video.Success) return null;
            var width = int.Parse(video.Groups[1].Value, CultureInfo.InvariantCulture);
            var height = int.Parse(video.Groups[2].Value, CultureInfo.InvariantCulture);
            var fps = ParseFps(video.Value);
            var duration = ClipProbe.ParseDuration(ffmpegOutput);

            // Each audio stream line is followed by its metadata block; the first handler_name
            // between this stream line and the next one is its name (Rewind writes Game / Mic).
            var tracks = new List<string>();
            var streams = StreamLine.Matches(ffmpegOutput);
            for (var i = 0; i < streams.Count; i++)
            {
                if (streams[i].Value.IndexOf(": Audio:", StringComparison.Ordinal) < 0) continue;
                var from = streams[i].Index + streams[i].Length;
                var to = i + 1 < streams.Count ? streams[i + 1].Index : ffmpegOutput.Length;
                var handler = HandlerLine.Match(ffmpegOutput.Substring(from, to - from));
                var name = handler.Success ? handler.Groups[1].Value : "";
                if (name.Length == 0 || name.Equals("SoundHandler", StringComparison.OrdinalIgnoreCase) || name.Length > 24)
                    name = "Audio " + (tracks.Count + 1);
                tracks.Add(name);
            }
            return new PlayerMedia(duration.HasValue ? duration.Value.TotalSeconds : 0, width, height, fps, tracks);
        }

        /// <summary>The steady frame rate from a video stream line: "60 tbr" first (what the clip was recorded at), then "59.03 fps", else 60.</summary>
        public static double ParseFps(string videoLine)
        {
            if (string.IsNullOrEmpty(videoLine)) return 60;
            var tbr = Tbr.Match(videoLine);
            double value;
            if (tbr.Success && tbr.Groups[2].Value.Length == 0 && double.TryParse(tbr.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && value >= 1 && value <= 240)
                return value;
            var fps = FpsWord.Match(videoLine);
            if (fps.Success && double.TryParse(fps.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && value >= 1 && value <= 240)
                return value;
            return 60;
        }

        /// <summary>The biggest rectangle with the video's shape that fits the box, centred (black bars on the long sides).</summary>
        public static Rectangle Fit(int videoWidth, int videoHeight, int boxWidth, int boxHeight)
        {
            if (videoWidth <= 0 || videoHeight <= 0 || boxWidth <= 0 || boxHeight <= 0) return Rectangle.Empty;
            var scale = Math.Min((double)boxWidth / videoWidth, (double)boxHeight / videoHeight);
            var w = Math.Max(1, (int)Math.Round(videoWidth * scale));
            var h = Math.Max(1, (int)Math.Round(videoHeight * scale));
            return new Rectangle((boxWidth - w) / 2, (boxHeight - h) / 2, w, h);
        }

        /// <summary>
        /// Where a frame goes in the box: at its own size, centred, when it fits and is within a few
        /// pixels of filling it (the normal case: it was decoded for this box, rounded down to even
        /// sizes), so it is drawn 1:1 with no stretching; otherwise fitted.
        /// </summary>
        public static Rectangle Place(int frameWidth, int frameHeight, int boxWidth, int boxHeight)
        {
            var fit = Fit(frameWidth, frameHeight, boxWidth, boxHeight);
            if (fit.IsEmpty) return fit;
            if (frameWidth <= boxWidth && frameHeight <= boxHeight && fit.Width - frameWidth <= 8 && fit.Height - frameHeight <= 8)
                return new Rectangle((boxWidth - frameWidth) / 2, (boxHeight - frameHeight) / 2, frameWidth, frameHeight);
            return fit;
        }

        /// <summary>
        /// The size ffmpeg should decode frames at so they paint 1:1 in the box: fitted (bigger than the
        /// clip too, so ffmpeg's bilinear scaler enlarges a small clip rather than a blocky GDI stretch),
        /// never wider than MaxDecodeWidth, both sides even (yuv420 scalers want that).
        /// </summary>
        public static Size DecodeSize(int videoWidth, int videoHeight, int boxWidth, int boxHeight)
        {
            if (videoWidth <= 0 || videoHeight <= 0) return Size.Empty;
            var fit = Fit(videoWidth, videoHeight, Math.Max(2, boxWidth), Math.Max(2, boxHeight));
            var w = Math.Min(fit.Width, MaxDecodeWidth);
            var h = (int)Math.Round(w * (double)videoHeight / videoWidth);
            if (h > fit.Height) { h = fit.Height; w = (int)Math.Round(h * (double)videoWidth / videoHeight); }
            w = Math.Max(2, w & ~1);
            h = Math.Max(2, h & ~1);
            return new Size(w, h);
        }

        /// <summary>
        /// ffmpeg from <paramref name="startSeconds"/>: the picture only, at a steady frame rate, as raw
        /// BGRA frames of exactly width × height into <paramref name="output"/> (the player's named pipe:
        /// stdout's 4 KB pipe can't carry 700 MB/s of full-size frames).
        /// </summary>
        public static string VideoArgs(string clipPath, double startSeconds, int width, int height, double fps, string output)
        {
            if (string.IsNullOrEmpty(output)) throw new ArgumentException("output");
            if (string.IsNullOrEmpty(clipPath)) throw new ArgumentException("clipPath");
            if (width < 2 || height < 2) throw new ArgumentOutOfRangeException("width");
            return string.Format(CultureInfo.InvariantCulture,
                "-hide_banner -loglevel error -nostdin -ss {0} -i {1} -map 0:v:0 -an -sn -dn -vf \"fps={2},scale={3}:{4}:flags=bilinear\" -pix_fmt bgra -f rawvideo -y {5}",
                Seconds(startSeconds), FfmpegArgs.Quote(clipPath), Seconds(fps), width, height, FfmpegArgs.Quote(output));
        }

        /// <summary>
        /// ffmpeg from <paramref name="startSeconds"/>: the audio tracks that are switched on, mixed
        /// at their own levels (no halving) to 48 kHz stereo 16-bit PCM on stdout. Null when none are on.
        /// </summary>
        public static string AudioArgs(string clipPath, double startSeconds, IList<bool> tracksOn)
        {
            if (string.IsNullOrEmpty(clipPath)) throw new ArgumentException("clipPath");
            var on = new List<int>();
            if (tracksOn != null)
                for (var i = 0; i < tracksOn.Count; i++)
                    if (tracksOn[i]) on.Add(i);
            if (on.Count == 0) return null;
            var head = string.Format(CultureInfo.InvariantCulture, "-hide_banner -loglevel error -nostdin -ss {0} -i {1} -vn -sn -dn ", Seconds(startSeconds), FfmpegArgs.Quote(clipPath));
            var tail = string.Format(CultureInfo.InvariantCulture, "-ar {0} -ac {1} -f s16le pipe:1", SampleRate, Channels);
            if (on.Count == 1) return head + "-map 0:a:" + on[0] + " " + tail;
            var graph = new StringBuilder();
            foreach (var index in on) graph.Append("[0:a:").Append(index).Append(']');
            graph.Append("amix=inputs=").Append(on.Count).Append(":duration=longest:normalize=0[mix]");
            return head + "-filter_complex \"" + graph + "\" -map \"[mix]\" " + tail;
        }

        /// <summary>A time for the player's label: "0:07", "1:00", "12:34", "1:02:03".</summary>
        public static string Clock(double seconds)
        {
            if (double.IsNaN(seconds) || seconds < 0) seconds = 0;
            var whole = (long)Math.Floor(seconds + 1e-6);
            var h = whole / 3600;
            var m = (whole / 60) % 60;
            var s = whole % 60;
            return h > 0
                ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", h, m, s)
                : string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", m, s);
        }

        /// <summary>A seek target kept inside the clip: never before 0, never past the last frame.</summary>
        public static double ClampSeek(double seconds, double durationSeconds, double fps)
        {
            if (double.IsNaN(seconds) || seconds < 0) return 0;
            if (durationSeconds <= 0) return seconds;
            var last = Math.Max(0, durationSeconds - 1.0 / Math.Max(1, fps));
            return Math.Min(seconds, last);
        }

        /// <summary>PCM samples scaled by a 0..1 volume in place (16-bit little-endian, clipped).</summary>
        public static void ApplyVolume(byte[] pcm, int count, double volume)
        {
            if (pcm == null) throw new ArgumentNullException("pcm");
            if (volume >= 0.999) return;
            if (volume <= 0) { Array.Clear(pcm, 0, count); return; }
            var factor = (int)Math.Round(volume * 65536);
            for (var i = 0; i + 1 < count; i += 2)
            {
                var sample = (short)(pcm[i] | (pcm[i + 1] << 8));
                var scaled = (sample * factor) >> 16;
                if (scaled > short.MaxValue) scaled = short.MaxValue;
                else if (scaled < short.MinValue) scaled = short.MinValue;
                pcm[i] = (byte)scaled;
                pcm[i + 1] = (byte)(scaled >> 8);
            }
        }

        private static string Seconds(double value)
        {
            return Math.Max(0, value).ToString("0.###", CultureInfo.InvariantCulture);
        }
    }
}
