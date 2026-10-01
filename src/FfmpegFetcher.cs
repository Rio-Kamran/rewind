using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Rewind
{
    /// <summary>
    /// Gets ffmpeg when there is none: downloads the yt-dlp FFmpeg-Builds zip (the build known to
    /// have ddagrab + NVENC) and pulls ffmpeg.exe out of it. About 110 MB, once, into the user's
    /// local app data. The helpers are pure and tested; the download runs on a worker thread.
    /// Pinned to ONE dated build, checked by SHA-256: "latest" is rebuilt from ffmpeg's master every
    /// day, and the 2026-09-30 one (N-127043) refused -thread_queue_size on the audio pipe inputs,
    /// so every fresh install recorded nothing. yt-dlp keeps the month-end builds for years.
    /// </summary>
    internal static class FfmpegFetcher
    {
        /// <summary>The build Rewind is tested against (the same one on Rio's PC).</summary>
        public const string Build = "N-125875-g5d4d3bdc61";
        public const string ZipUrl = "https://github.com/yt-dlp/FFmpeg-Builds/releases/download/autobuild-2026-07-31-16-16/ffmpeg-" + Build + "-win64-gpl.zip";
        /// <summary>From that release's checksums.sha256.</summary>
        public const string ZipSha256 = "47f131b7a83c9ddc5f25d50e890f2a40201a5402b8fdb8cb31f5dd6bd8e51e45";
        /// <summary>Written next to the fetched ffmpeg.exe; says which build it is.</summary>
        public const string MarkerName = "ffmpeg-build.txt";
        private const int BufferSize = 256 * 1024;
        private const long ReportEvery = 2 * 1048576;

        /// <summary>%LOCALAPPDATA%\Rewind\ffmpeg — survives moving or updating Rewind.exe.</summary>
        public static string DefaultFolder
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rewind", "ffmpeg"); }
        }

        /// <summary>The one entry worth extracting: bin/ffmpeg.exe, whatever the top folder is called.</summary>
        public static bool IsFfmpegEntry(string entryName)
        {
            if (string.IsNullOrEmpty(entryName)) return false;
            var name = entryName.Replace('\\', '/');
            return name.EndsWith("/bin/ffmpeg.exe", StringComparison.OrdinalIgnoreCase)
                || name.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>"43 MB of 110 MB", or "43 MB" when the total isn't known.</summary>
        public static string Progress(long done, long total)
        {
            var doneMb = (done / 1048576.0).ToString("0", CultureInfo.InvariantCulture);
            if (total <= 0) return doneMb + " MB";
            return doneMb + " MB of " + (total / 1048576.0).ToString("0", CultureInfo.InvariantCulture) + " MB";
        }

        /// <summary>Lower-case hex SHA-256 of everything left in the stream.</summary>
        public static string Sha256Hex(Stream stream)
        {
            if (stream == null) throw new ArgumentNullException("stream");
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(stream);
                var text = new StringBuilder(hash.Length * 2);
                foreach (var b in hash) text.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return text.ToString();
            }
        }

        /// <summary>
        /// True when the ffmpeg that was found is the copy Rewind fetched itself, and it isn't the pinned
        /// build (no marker = fetched by v2.2.4 or older, from the moving "latest"). An ffmpeg from PATH,
        /// next to the exe or from config is the user's own and is never replaced.
        /// </summary>
        public static bool NeedsRefetch(string found, string fetchedFolder, string markerText)
        {
            if (string.IsNullOrEmpty(found) || string.IsNullOrEmpty(fetchedFolder)) return false;
            var ours = Path.Combine(fetchedFolder, "ffmpeg.exe");
            if (!string.Equals(Path.GetFullPath(found), Path.GetFullPath(ours), StringComparison.OrdinalIgnoreCase)) return false;
            return !string.Equals((markerText ?? "").Trim(), Build, StringComparison.Ordinal);
        }

        /// <summary>The marker's text, or null when there is none (or it can't be read).</summary>
        public static string ReadMarker(string folder)
        {
            try
            {
                var path = Path.Combine(folder, MarkerName);
                return File.Exists(path) ? File.ReadAllText(path) : null;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        /// <summary>Downloads, checks the SHA-256, unpacks; returns the ffmpeg.exe path. Throws InvalidOperationException with a plain message.</summary>
        public static string Fetch(string folder, Action<string> progress)
        {
            if (string.IsNullOrEmpty(folder)) throw new ArgumentException("folder");
            Directory.CreateDirectory(folder);
            var zip = Path.Combine(folder, "ffmpeg.zip.part");
            var exe = Path.Combine(folder, "ffmpeg.exe");
            var fresh = exe + ".new";
            try
            {
                Download(zip, progress);
                Report(progress, "Checking ffmpeg");
                string got;
                using (var stream = File.OpenRead(zip)) got = Sha256Hex(stream);
                if (got != ZipSha256)
                    throw new InvalidOperationException("The ffmpeg download didn't match its SHA-256 (got " + got + "); start Rewind again to retry.");
                Report(progress, "Unpacking ffmpeg");
                Extract(zip, fresh);
                // Only now replace the old copy, so a failed download never leaves a half-written ffmpeg.exe.
                if (File.Exists(exe)) File.Delete(exe);
                File.Move(fresh, exe);
                File.WriteAllText(Path.Combine(folder, MarkerName), Build);
            }
            catch (IOException error)
            {
                throw new InvalidOperationException("Couldn't put ffmpeg in place: " + error.Message, error);
            }
            catch (UnauthorizedAccessException error)
            {
                throw new InvalidOperationException("Couldn't put ffmpeg in place: " + error.Message, error);
            }
            finally
            {
                try { if (File.Exists(zip)) File.Delete(zip); }
                catch (IOException) { /* a leftover .part is harmless */ }
                try { if (File.Exists(fresh)) File.Delete(fresh); }
                catch (IOException) { /* so is a leftover .new */ }
            }
            if (!File.Exists(exe)) throw new InvalidOperationException("The ffmpeg download didn't contain ffmpeg.exe.");
            return exe;
        }

        private static void Download(string target, Action<string> progress)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var request = (HttpWebRequest)WebRequest.Create(ZipUrl);
            request.UserAgent = "Rewind (+https://github.com/Rio-Kamran/rewind)";
            request.Timeout = 30000;
            request.ReadWriteTimeout = 30000;
            try
            {
                using (var response = (HttpWebResponse)request.GetResponse())
                using (var input = response.GetResponseStream())
                using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize))
                {
                    var total = response.ContentLength;
                    var buffer = new byte[BufferSize];
                    long done = 0;
                    long reported = 0;
                    int read;
                    Report(progress, "Downloading ffmpeg: " + Progress(0, total));
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        output.Write(buffer, 0, read);
                        done += read;
                        if (done - reported >= ReportEvery)
                        {
                            reported = done;
                            Report(progress, "Downloading ffmpeg: " + Progress(done, total));
                        }
                    }
                }
            }
            catch (WebException error)
            {
                throw new InvalidOperationException("Couldn't download ffmpeg (" + error.Message
                    + "). Check the internet connection, or install ffmpeg yourself and set ffmpeg= in config.txt.", error);
            }
            catch (IOException error)
            {
                throw new InvalidOperationException("Couldn't save the ffmpeg download: " + error.Message, error);
            }
        }

        private static void Extract(string zip, string exe)
        {
            try
            {
                using (var archive = ZipFile.OpenRead(zip))
                {
                    foreach (var entry in archive.Entries)
                    {
                        if (!IsFfmpegEntry(entry.FullName)) continue;
                        using (var input = entry.Open())
                        using (var output = new FileStream(exe, FileMode.Create, FileAccess.Write))
                            input.CopyTo(output);
                        return;
                    }
                }
            }
            catch (InvalidDataException error)
            {
                throw new InvalidOperationException("The ffmpeg download was damaged; start Rewind again to retry.", error);
            }
            throw new InvalidOperationException("The ffmpeg download didn't contain bin/ffmpeg.exe.");
        }

        private static void Report(Action<string> progress, string text)
        {
            if (progress != null) progress(text);
        }
    }
}
