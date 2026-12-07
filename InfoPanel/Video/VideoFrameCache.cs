using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace InfoPanel.Video
{
    /// <summary>
    /// A whole video pre-decoded once into JPEG frames at the size and frame rate the panels
    /// actually display. Playback then needs no video decoder at all (no ffmpeg process, no GPU):
    /// it just picks the frame for the current time and decodes one small JPEG.
    ///
    /// Frames are kept in memory and persisted to %LOCALAPPDATA%\InfoPanel\cache\video so the
    /// conversion only happens once per (file, size, fps).
    /// </summary>
    public sealed class VideoFrameCache
    {
        /// <summary>Videos whose JPEG frames would exceed this stay on live decoding.</summary>
        public const long MaxMemoryBytes = 384L * 1024 * 1024;

        /// <summary>Total size of the on-disk cache folder; oldest files are removed beyond this.</summary>
        public const long MaxDiskBytes = 2L * 1024 * 1024 * 1024;

        private const int JpegQuality = 3; // ffmpeg -q:v, 2 (best) .. 31
        private const string FormatVersion = "v1";

        private static int _nextId;

        public int Width { get; }
        public int Height { get; }
        public double Fps { get; }
        public IReadOnlyList<byte[]> Frames { get; }
        public long TotalBytes { get; }

        /// <summary>Unique per instance, so frame keys from different caches never collide.</summary>
        public int Id { get; } = Interlocked.Increment(ref _nextId);

        private VideoFrameCache(int width, int height, double fps, List<byte[]> frames)
        {
            Width = width;
            Height = height;
            Fps = fps;
            Frames = frames;
            TotalBytes = frames.Sum(f => (long)f.Length);
        }

        public override string ToString() =>
            $"{Frames.Count} frames {Width}x{Height}@{Fps:0.###} ({TotalBytes / 1024.0 / 1024.0:0.0} MB)";

        // =========================================================================================
        // Disk cache
        // =========================================================================================

        public static string CacheDirectory =>
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InfoPanel", "cache", "video");

        /// <summary>Cache file name depends on the video's path, size and modification time, and on the output format.</summary>
        public static string GetCacheFilePath(string videoPath, int width, int height, double fps)
        {
            var file = new FileInfo(videoPath);
            var key = string.Join("|",
                file.FullName.ToUpperInvariant(),
                file.Exists ? file.Length : 0,
                file.Exists ? file.LastWriteTimeUtc.Ticks : 0,
                width, height,
                fps.ToString("0.###", CultureInfo.InvariantCulture),
                JpegQuality, FormatVersion);

            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24].ToLowerInvariant();
            return System.IO.Path.Combine(CacheDirectory, $"{hash}_{width}x{height}.mjpg");
        }

        public static VideoFrameCache? TryLoad(string cacheFile, int width, int height, double fps)
        {
            try
            {
                if (!File.Exists(cacheFile))
                    return null;

                var data = File.ReadAllBytes(cacheFile);
                var frames = SplitJpegStream(data);
                if (frames.Count == 0)
                    return null;

                // Mark as recently used for the size-based cleanup.
                try { File.SetLastWriteTimeUtc(cacheFile, DateTime.UtcNow); } catch { }

                return new VideoFrameCache(width, height, fps, frames);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                FFmpegVideoSource.LogWarning?.Invoke($"Could not read video cache '{cacheFile}': {e.Message}");
                return null;
            }
        }

        public void Save(string cacheFile)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(cacheFile)!);

                var temp = cacheFile + ".tmp";
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                {
                    foreach (var frame in Frames)
                        stream.Write(frame, 0, frame.Length);
                }

                File.Move(temp, cacheFile, overwrite: true);
                TrimDiskCache(keep: cacheFile);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                FFmpegVideoSource.LogWarning?.Invoke($"Could not write video cache '{cacheFile}': {e.Message}");
            }
        }

        private static void TrimDiskCache(string keep)
        {
            var directory = new DirectoryInfo(CacheDirectory);
            if (!directory.Exists)
                return;

            var files = directory.GetFiles("*.mjpg").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            long total = 0;
            foreach (var file in files)
            {
                total += file.Length;
                if (total > MaxDiskBytes && !string.Equals(file.FullName, keep, StringComparison.OrdinalIgnoreCase))
                {
                    try { file.Delete(); } catch { }
                }
            }

            foreach (var stale in directory.GetFiles("*.tmp"))
            {
                if (stale.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-1))
                {
                    try { stale.Delete(); } catch { }
                }
            }
        }

        // =========================================================================================
        // Building
        // =========================================================================================

        /// <summary>
        /// Decodes the whole file once (as fast as possible, low priority) into JPEG frames.
        /// Returns null if ffmpeg fails, the result would exceed <see cref="MaxMemoryBytes"/>, or it is cancelled.
        /// </summary>
        public static VideoFrameCache? Build(string ffmpegPath, string videoPath, int width, int height, double fps,
            bool hardwareDecode, CancellationToken cancellationToken, out string? error)
        {
            error = null;
            var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error" };
            if (hardwareDecode)
                args.AddRange(new[] { "-hwaccel", "d3d11va" });

            args.AddRange(new[]
            {
                "-threads", "2",
                "-i", videoPath,
                "-an", "-sn", "-dn",
                "-vf", $"fps={fps.ToString("0.###", CultureInfo.InvariantCulture)},scale={width}:{height}:flags=bicubic",
                "-c:v", "mjpeg",
                "-q:v", JpegQuality.ToString(CultureInfo.InvariantCulture),
                "-threads", "2",
                "-f", "image2pipe",
                "pipe:1",
            });

            var psi = new ProcessStartInfo(ffmpegPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);

            Process process;
            try
            {
                process = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start returned null");
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
            {
                error = e.Message;
                return null;
            }

            using (process)
            using (cancellationToken.Register(() => FFmpegVideoSource.TryKill(process)))
            {
                FFmpegVideoSource.AssignToChildJob(process);
                try { process.PriorityClass = ProcessPriorityClass.Idle; } catch { }

                var stderr = new StringBuilder();
                process.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data != null && stderr.Length < 4000)
                        stderr.AppendLine(e.Data);
                };
                process.BeginErrorReadLine();

                using var output = new MemoryStream(4 << 20);
                var buffer = new byte[1 << 16];
                bool tooLarge = false;

                try
                {
                    var stream = process.StandardOutput.BaseStream;
                    int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        output.Write(buffer, 0, read);
                        if (output.Length > MaxMemoryBytes)
                        {
                            tooLarge = true;
                            FFmpegVideoSource.TryKill(process);
                            break;
                        }
                    }
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException)
                {
                }

                try { process.WaitForExit(5000); } catch { }

                if (cancellationToken.IsCancellationRequested)
                {
                    error = "cancelled";
                    return null;
                }

                if (tooLarge)
                {
                    error = $"frames exceed {MaxMemoryBytes / 1024 / 1024} MB";
                    return null;
                }

                if (!process.HasExited || process.ExitCode != 0)
                {
                    error = $"ffmpeg exit code {(process.HasExited ? process.ExitCode : -1)}: {stderr.ToString().Trim()}";
                    return null;
                }

                var frames = SplitJpegStream(output.GetBuffer().AsSpan(0, (int)output.Length));
                if (frames.Count == 0)
                {
                    error = "no frames produced";
                    return null;
                }

                return new VideoFrameCache(width, height, fps, frames);
            }
        }

        // =========================================================================================
        // JPEG stream splitting
        // =========================================================================================

        /// <summary>
        /// Splits concatenated JPEG images by walking the marker structure (segment lengths, then
        /// entropy-coded data) rather than searching for FF D9, which may legitimately occur inside
        /// table segments. Public for testing.
        /// </summary>
        public static List<byte[]> SplitJpegStream(ReadOnlySpan<byte> data)
        {
            var frames = new List<byte[]>();
            int pos = 0;

            while (pos + 4 <= data.Length)
            {
                // Find SOI.
                int soi = -1;
                for (int i = pos; i + 1 < data.Length; i++)
                {
                    if (data[i] == 0xFF && data[i + 1] == 0xD8)
                    {
                        soi = i;
                        break;
                    }
                }
                if (soi < 0)
                    break;

                int end = FindJpegEnd(data, soi);
                if (end < 0)
                    break; // truncated tail

                frames.Add(data[soi..end].ToArray());
                pos = end;
            }

            return frames;
        }

        /// <summary>Returns the index just past the EOI marker of the JPEG starting at <paramref name="soi"/>, or -1.</summary>
        private static int FindJpegEnd(ReadOnlySpan<byte> data, int soi)
        {
            int p = soi + 2;
            while (p + 1 < data.Length)
            {
                if (data[p] != 0xFF)
                    return -1; // corrupt

                byte marker = data[p + 1];

                if (marker == 0xFF)
                {
                    p++; // fill byte
                    continue;
                }

                if (marker == 0xD9)
                    return p + 2; // EOI

                if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                {
                    p += 2; // markers without a length
                    continue;
                }

                if (p + 3 >= data.Length)
                    return -1;

                int length = (data[p + 2] << 8) | data[p + 3];
                p += 2 + length;

                if (marker == 0xDA)
                {
                    // Start of scan: skip entropy-coded data up to the next real marker.
                    while (p + 1 < data.Length)
                    {
                        if (data[p] == 0xFF)
                        {
                            byte next = data[p + 1];
                            if (next != 0x00 && !(next >= 0xD0 && next <= 0xD7))
                                break;
                        }
                        p++;
                    }
                }
            }

            return -1;
        }
    }
}
