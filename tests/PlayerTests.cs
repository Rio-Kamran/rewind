using System;
using System.Drawing;
using Rewind;

namespace Rewind.Tests
{
    /// <summary>The built-in player's pure half: reading a clip, the two ffmpeg command lines, fitting, labels, volume.</summary>
    internal static partial class Tests
    {
        // What `ffmpeg -i` prints for one of Rewind's own clips (copied from a real 2026-11-28 Fortnite clip).
        private const string RewindClipLog =
            "Input #0, mov,mp4,m4a,3gp,3g2,mj2, from 'Rewind Fortnite 2026-11-28 13-12-55.mp4':\n" +
            "  Metadata:\n" +
            "    major_brand     : isom\n" +
            "  Duration: 00:01:00.70, start: 0.000000, bitrate: 19974 kb/s\n" +
            "  Stream #0:0[0x1](und): Video: h264 (High) (avc1 / 0x31637661), yuv420p(tv, bt470bg/bt709/iec61966-2-1, progressive), 2560x1440 [SAR 1:1 DAR 16:9], 19596 kb/s, 59.03 fps, 60 tbr, 90k tbn, start 0.065333 (default)\n" +
            "      Metadata:\n" +
            "        handler_name    : VideoHandler\n" +
            "  Stream #0:1[0x2](und): Audio: aac (LC) (mp4a / 0x6134706D), 48000 Hz, stereo, fltp, 191 kb/s (default)\n" +
            "      Metadata:\n" +
            "        handler_name    : Game\n" +
            "  Stream #0:2[0x3](und): Audio: aac (LC) (mp4a / 0x6134706D), 48000 Hz, stereo, fltp, 191 kb/s\n" +
            "      Metadata:\n" +
            "        handler_name    : Mic\n";

        private static void PlayerTests()
        {
            Run("player: a Rewind clip reads as 2560x1440, 60 fps, 60.7 s, Game + Mic", () =>
            {
                var m = PlayerPlan.ParseMedia(RewindClipLog);
                True(m != null, "media");
                Equal(2560, m.Width); Equal(1440, m.Height); Equal(60.0, m.Fps);
                True(Math.Abs(m.DurationSeconds - 60.7) < 0.001, "duration");
                Equal(2, m.AudioTracks.Count); Equal("Game", m.AudioTracks[0]); Equal("Mic", m.AudioTracks[1]);
            });
            Run("player: unnamed audio tracks get numbers, no audio is fine, no video is null", () =>
            {
                var other = "  Duration: 00:00:05.00, start: 0\n  Stream #0:0: Video: h264, yuv420p, 1920x1080, 30 fps, 30 tbr\n" +
                            "  Stream #0:1(eng): Audio: aac, 44100 Hz, stereo\n    Metadata:\n      handler_name    : SoundHandler\n";
                var m = PlayerPlan.ParseMedia(other);
                Equal(1, m.AudioTracks.Count); Equal("Audio 1", m.AudioTracks[0]); Equal(30.0, m.Fps);
                Equal(0, PlayerPlan.ParseMedia("  Duration: 00:00:05.00\n  Stream #0:0: Video: h264, yuv420p, 1280x720, 60 fps\n").AudioTracks.Count);
                True(PlayerPlan.ParseMedia("  Stream #0:0: Audio: mp3, 44100 Hz") == null, "audio only");
                True(PlayerPlan.ParseMedia("") == null, "empty");
            });
            Run("player: frame rate comes from tbr, then fps, else 60", () =>
            {
                Equal(60.0, PlayerPlan.ParseFps("59.03 fps, 60 tbr, 90k tbn"));
                Equal(29.97, PlayerPlan.ParseFps("29.97 fps, 1k tbr"));
                Equal(60.0, PlayerPlan.ParseFps("nothing here"));
            });
            Run("player: fit keeps the shape and centres it", () =>
            {
                Equal(new Rectangle(0, 60, 1280, 720), PlayerPlan.Fit(2560, 1440, 1280, 840));
                Equal(new Rectangle(160, 0, 960, 540), PlayerPlan.Fit(1920, 1080, 1280, 540));
                Equal(Rectangle.Empty, PlayerPlan.Fit(0, 0, 100, 100));
            });
            Run("player: a frame decoded for the window is drawn 1:1, never stretched by a pixel", () =>
            {
                Equal(new Rectangle(1, 0, 2382, 1340), PlayerPlan.Place(2382, 1340, 2384, 1341));
                var decoded = PlayerPlan.DecodeSize(2560, 1440, 1001, 999);
                var placed = PlayerPlan.Place(decoded.Width, decoded.Height, 1001, 999);
                Equal(decoded, placed.Size);
                Equal(new Rectangle(0, 60, 1280, 720), PlayerPlan.Place(2560, 1440, 1280, 840)); // too big: fitted
                Equal(new Rectangle(0, 0, 1920, 1080), PlayerPlan.Place(1280, 720, 1920, 1080)); // far too small: fitted
            });
            Run("player: decode size is fitted, even, enlarges small clips, capped at 2560 wide", () =>
            {
                Equal(new Size(1280, 720), PlayerPlan.DecodeSize(2560, 1440, 1280, 840));
                Equal(new Size(2560, 1440), PlayerPlan.DecodeSize(1920, 1080, 3840, 2160));
                Equal(new Size(1746, 982), PlayerPlan.DecodeSize(1280, 720, 1746, 982)); // a small Discord copy fills the window
                var odd = PlayerPlan.DecodeSize(2560, 1440, 1001, 999);
                Equal(0, odd.Width % 2); Equal(0, odd.Height % 2); True(odd.Width <= 1001, "fits");
                Equal(new Size(2560, 1440), PlayerPlan.DecodeSize(3840, 2160, 5000, 5000));
            });
            Run("player: video command is raw BGRA at the window size from the seek point", () =>
            {
                var a = PlayerPlan.VideoArgs(@"C:\clips\a b.mp4", 12.3456, 1280, 720, 60, @"\\.\pipe\rewind_player_1");
                Contains(a, "-ss 12.346 -i \"C:\\clips\\a b.mp4\"");
                Contains(a, "-map 0:v:0 -an");
                Contains(a, "-vf \"fps=60,scale=1280:720:flags=bilinear\" -pix_fmt bgra -f rawvideo -y \"\\\\.\\pipe\\rewind_player_1\"");
                True(a.IndexOf("-ss", StringComparison.Ordinal) < a.IndexOf("-i ", StringComparison.Ordinal), "fast input seek");
            });
            Run("player: audio command mixes the switched-on tracks at full level", () =>
            {
                var both = PlayerPlan.AudioArgs("c.mp4", 0, new[] { true, true });
                Contains(both, "-filter_complex \"[0:a:0][0:a:1]amix=inputs=2:duration=longest:normalize=0[mix]\" -map \"[mix]\"");
                Contains(both, "-ar 48000 -ac 2 -f s16le pipe:1");
                var mic = PlayerPlan.AudioArgs("c.mp4", 3, new[] { false, true });
                Contains(mic, "-ss 3 -i \"c.mp4\" -vn -sn -dn -map 0:a:1 -ar 48000");
                True(!mic.Contains("amix"), "one track needs no mix");
                True(PlayerPlan.AudioArgs("c.mp4", 0, new[] { false, false }) == null, "all off");
                True(PlayerPlan.AudioArgs("c.mp4", 0, new bool[0]) == null, "no tracks");
            });
            Run("player: clock labels and seek limits", () =>
            {
                Equal("0:00", PlayerPlan.Clock(0)); Equal("0:07", PlayerPlan.Clock(7.9)); Equal("1:00", PlayerPlan.Clock(60.7));
                Equal("12:34", PlayerPlan.Clock(754)); Equal("1:02:03", PlayerPlan.Clock(3723)); Equal("0:00", PlayerPlan.Clock(-3));
                Equal(0.0, PlayerPlan.ClampSeek(-5, 60, 60));
                True(PlayerPlan.ClampSeek(99, 60, 60) < 60, "past the end lands on the last frame");
                Equal(30.0, PlayerPlan.ClampSeek(30, 60, 60));
            });
            Run("player: volume scales 16-bit samples and clips nothing at full", () =>
            {
                var pcm = new byte[] { 0x00, 0x40, 0x00, 0xC0 }; // +16384, -16384
                PlayerPlan.ApplyVolume(pcm, pcm.Length, 0.5);
                Equal((short)8192, (short)(pcm[0] | (pcm[1] << 8)));
                Equal((short)-8192, (short)(pcm[2] | (pcm[3] << 8)));
                var full = new byte[] { 0xFF, 0x7F };
                PlayerPlan.ApplyVolume(full, 2, 1.0);
                Equal((short)32767, (short)(full[0] | (full[1] << 8)));
                PlayerPlan.ApplyVolume(full, 2, 0);
                Equal((short)0, (short)(full[0] | (full[1] << 8)));
            });
        }
    }
}
