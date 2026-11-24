using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace agilicomsptoolkit
{
    public static class AudioConverter
    {
        private static readonly Regex DurationRegex = new(@"Duration:\s*(\d{2}):(\d{2}):(\d{2})\.(\d{2})", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex ProgressRegex = new(@"out_time_ms=(\d+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static async Task<(bool success, string outputPath, string message)> ConvertAsync(
            string inputPath, Action<double>? progressCallback)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(inputPath))
                    return (false, string.Empty, "No input file was supplied.");
                if (!File.Exists(inputPath))
                    return (false, string.Empty, "Input file does not exist.");

                string desktopPath = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (string.IsNullOrWhiteSpace(desktopPath)) desktopPath = Path.GetTempPath();

                string baseName = Path.GetFileNameWithoutExtension(inputPath);
                string outputPath = Path.Combine(desktopPath, $"{baseName}-AG.wav");
                string fullInputPath = Path.GetFullPath(inputPath);
                if (fullInputPath.Equals(Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase))
                    return (false, string.Empty, "Input and output paths must be different.");

                string ffmpegPath = GetFFmpegPath();
                var psi = new ProcessStartInfo
                {
                    FileName = ffmpegPath,
                    WorkingDirectory = Path.GetDirectoryName(ffmpegPath) ?? AppContext.BaseDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = false
                };
                psi.ArgumentList.Add("-hide_banner");
                psi.ArgumentList.Add("-nostdin");
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add(fullInputPath);
                psi.ArgumentList.Add("-ac");
                psi.ArgumentList.Add("1");
                psi.ArgumentList.Add("-ar");
                psi.ArgumentList.Add("8000");
                psi.ArgumentList.Add("-acodec");
                psi.ArgumentList.Add("pcm_s16le");
                psi.ArgumentList.Add("-map_metadata");
                psi.ArgumentList.Add("-1");
                psi.ArgumentList.Add("-fflags");
                psi.ArgumentList.Add("+bitexact");
                psi.ArgumentList.Add("-y");
                psi.ArgumentList.Add("-progress");
                psi.ArgumentList.Add("pipe:2");
                psi.ArgumentList.Add(outputPath);

                using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
                double totalSeconds = 0;
                var stderr = new StringBuilder();
                var errLock = new object();
                process.ErrorDataReceived += (_, e) =>
                {
                    if (string.IsNullOrEmpty(e.Data)) return;
                    var duration = DurationRegex.Match(e.Data);
                    if (duration.Success &&
                        int.TryParse(duration.Groups[1].Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int h) &&
                        int.TryParse(duration.Groups[2].Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int m) &&
                        int.TryParse(duration.Groups[3].Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int s) &&
                        int.TryParse(duration.Groups[4].Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int cs))
                    {
                        totalSeconds = h * 3600 + m * 60 + s + cs / 100.0;
                    }
                    var progress = ProgressRegex.Match(e.Data);
                    if (progress.Success && totalSeconds > 0 && long.TryParse(progress.Groups[1].Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long outTimeUs))
                    {
                        double percent = CalculateProgressPercent(outTimeUs, totalSeconds);
                        progressCallback?.Invoke(percent);
                    }
                    lock (errLock)
                    {
                        stderr.AppendLine(e.Data);
                    }
                };

                if (!process.Start()) return (false, string.Empty, "Failed to start FFmpeg.");
                process.BeginErrorReadLine();
                await process.WaitForExitAsync().ConfigureAwait(false);

                if (process.ExitCode == 0 && File.Exists(outputPath))
                {
                    progressCallback?.Invoke(100);
                    return (true, outputPath, "Conversion completed successfully.");
                }

                try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
                string errOutput;
                lock (errLock) { errOutput = stderr.ToString(); }
                string detail = errOutput.Length > 1000 ? errOutput[^1000..] : errOutput;
                return (false, string.Empty, $"Conversion failed (FFmpeg exited with code {process.ExitCode}). {detail.Trim()}");
            }
            catch (Exception ex)
            {
                return (false, string.Empty, $"Error: {ex.Message}");
            }
        }

        /// <summary>
        /// Converts FFmpeg's -progress out_time_ms value (which FFmpeg emits in microseconds) to a 0-100 percentage.
        /// </summary>
        internal static double CalculateProgressPercent(long outTimeMicroseconds, double totalSeconds)
        {
            if (totalSeconds <= 0 || outTimeMicroseconds <= 0) return 0;
            return Math.Clamp((outTimeMicroseconds / 1_000_000.0) / totalSeconds * 100.0, 0, 100);
        }

        private static string GetFFmpegPath()
        {
            string baseDir = AppContext.BaseDirectory;
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string appDataDir = Path.Combine(localAppData, "AgilicoToolkit");
            string[] candidates =
            {
                Path.Combine(baseDir, "ffmpeg.exe"),
                Path.Combine(appDataDir, "ffmpeg.exe")
            };

            foreach (string path in candidates)
            {
                if (File.Exists(path)) return path;
            }

            // Embedded FFmpeg is used only for the full build. Extract atomically so a failed
            // write can never leave a partially written executable that gets launched later.
            try
            {
                var assembly = typeof(AudioConverter).Assembly;
                string? resourceName = assembly.GetManifestResourceNames()
                    .FirstOrDefault(n => n.EndsWith("ffmpeg.exe", StringComparison.OrdinalIgnoreCase));
                using Stream? stream = resourceName == null ? null : assembly.GetManifestResourceStream(resourceName);
                if (stream != null)
                {
                    Directory.CreateDirectory(appDataDir);
                    string tempPath = Path.Combine(appDataDir, $"ffmpeg.{Guid.NewGuid():N}.tmp");
                    try
                    {
                        using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            stream.CopyTo(fs);
                        File.Move(tempPath, candidates[1], true);
                        return candidates[1];
                    }
                    finally
                    {
                        try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"FFmpeg extraction failed: {ex.Message}", "AudioConverter");
            }

            throw new FileNotFoundException("ffmpeg.exe was not found in the application installation.");
        }
    }
}
