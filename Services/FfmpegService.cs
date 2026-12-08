using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using CropResize.Models;

namespace CropResize.Services;

public class FfmpegService
{
    public string FfmpegPath { get; private set; } = "ffmpeg";
    public string FfprobePath { get; private set; } = "ffprobe";
    public bool IsAvailable { get; private set; }
    public string VersionInfo { get; private set; } = "未检测到 FFmpeg";

    public async Task<bool> DetectAsync()
    {
        FfmpegPath = ResolveExecutable("ffmpeg.exe", "ffmpeg");
        FfprobePath = ResolveExecutable("ffprobe.exe", "ffprobe");

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = FfmpegPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("-version");

            using var proc = Process.Start(psi);
            if (proc == null) return false;

            string firstLine = await proc.StandardOutput.ReadLineAsync() ?? string.Empty;
            await proc.WaitForExitAsync();

            if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(firstLine))
            {
                IsAvailable = true;
                VersionInfo = firstLine.Trim();
                return true;
            }
        }
        catch
        {
            // Ignore and return false
        }

        IsAvailable = false;
        VersionInfo = "未检测到 FFmpeg，请确认 ffmpeg/ffprobe 已加入系统 PATH";
        return false;
    }

    private static string ResolveExecutable(string exeName, string fallback)
    {
        // 1. Same directory as app
        string local = Path.Combine(AppContext.BaseDirectory, exeName);
        if (File.Exists(local)) return local;

        // 2. PATH lookup
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string candidate = Path.Combine(dir.Trim(), exeName);
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        }

        return fallback;
    }

    public async Task<VideoInfo> ProbeVideoAsync(string filePath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = FfprobePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("quiet");
        psi.ArgumentList.Add("-print_format");
        psi.ArgumentList.Add("json");
        psi.ArgumentList.Add("-show_format");
        psi.ArgumentList.Add("-show_streams");
        psi.ArgumentList.Add(filePath);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 ffprobe");
        string json = await proc.StandardOutput.ReadToEndAsync();
        string err = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();

        if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException($"ffprobe 解析视频失败：{err}");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var info = new VideoInfo
        {
            FilePath = filePath,
            FileSizeBytes = File.Exists(filePath) ? new FileInfo(filePath).Length : 0
        };

        if (root.TryGetProperty("format", out var fmt))
        {
            if (fmt.TryGetProperty("duration", out var durProp) &&
                double.TryParse(durProp.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            {
                info.DurationSeconds = d;
            }
        }

        if (root.TryGetProperty("streams", out var streams))
        {
            bool foundVideo = false;
            foreach (var s in streams.EnumerateArray())
            {
                string codecType = s.TryGetProperty("codec_type", out var ct) ? ct.GetString() ?? "" : "";
                if (codecType == "video" && !foundVideo)
                {
                    foundVideo = true;
                    info.Width = s.TryGetProperty("width", out var w) ? w.GetInt32() : 0;
                    info.Height = s.TryGetProperty("height", out var h) ? h.GetInt32() : 0;
                    info.VideoCodec = s.TryGetProperty("codec_name", out var cn) ? cn.GetString() ?? "unknown" : "unknown";

                    if (s.TryGetProperty("avg_frame_rate", out var fpsProp))
                    {
                        info.Fps = ParseFraction(fpsProp.GetString());
                    }
                    if (info.Fps <= 0 && s.TryGetProperty("r_frame_rate", out var rfpsProp))
                    {
                        info.Fps = ParseFraction(rfpsProp.GetString());
                    }

                    if (info.DurationSeconds <= 0 && s.TryGetProperty("duration", out var sdProp) &&
                        double.TryParse(sdProp.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sd))
                    {
                        info.DurationSeconds = sd;
                    }

                    // Detect rotation metadata
                    int rotation = 0;
                    if (s.TryGetProperty("tags", out var tags) && tags.TryGetProperty("rotate", out var rotTag) &&
                        int.TryParse(rotTag.GetString(), out int r1))
                    {
                        rotation = r1;
                    }
                    else if (s.TryGetProperty("side_data_list", out var sideList))
                    {
                        foreach (var sdItem in sideList.EnumerateArray())
                        {
                            if (sdItem.TryGetProperty("rotation", out var rotProp))
                            {
                                if (rotProp.ValueKind == JsonValueKind.Number)
                                    rotation = (int)Math.Round(rotProp.GetDouble());
                                break;
                            }
                        }
                    }

                    info.Rotation = rotation;
                    if (Math.Abs(rotation) == 90 || Math.Abs(rotation) == 270)
                    {
                        (info.Width, info.Height) = (info.Height, info.Width);
                    }
                }
                else if (codecType == "audio" && !info.HasAudio)
                {
                    info.HasAudio = true;
                    info.AudioCodec = s.TryGetProperty("codec_name", out var acn) ? acn.GetString() ?? "audio" : "audio";
                }
            }
        }

        if (info.Width <= 0 || info.Height <= 0)
            throw new InvalidOperationException("未在文件中找到有效的视频流。");

        return info;
    }

    private static double ParseFraction(string? frac)
    {
        if (string.IsNullOrWhiteSpace(frac)) return 0;
        var parts = frac.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double den) &&
            den > 0)
        {
            return num / den;
        }
        return double.TryParse(frac, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;
    }

    public async Task<BitmapImage?> ExtractPreviewFrameAsync(string filePath, double timestampSeconds, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = FfmpegPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        // Fast seek before -i
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-ss");
        psi.ArgumentList.Add(Math.Max(0, timestampSeconds).ToString("0.###", CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(filePath);
        psi.ArgumentList.Add("-frames:v");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-q:v");
        psi.ArgumentList.Add("3");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("image2pipe");
        psi.ArgumentList.Add("-vcodec");
        psi.ArgumentList.Add("mjpeg");
        psi.ArgumentList.Add("pipe:1");

        using var proc = Process.Start(psi);
        if (proc == null) return null;

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
        });

        using var ms = new MemoryStream();
        var errTask = proc.StandardError.ReadToEndAsync();
        await proc.StandardOutput.BaseStream.CopyToAsync(ms, ct);
        await proc.WaitForExitAsync(ct);
        _ = await errTask;

        if (ct.IsCancellationRequested || ms.Length == 0) return null;

        ms.Position = 0;
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    public static int EnsureEven(int value, int min = 2)
    {
        int even = value - (value % 2);
        return Math.Max(min, even);
    }

    public List<string> BuildExportArguments(ExportSettings s, bool includeProgress)
    {
        var args = new List<string>
        {
            "-hide_banner",
            "-y"
        };

        if (includeProgress)
        {
            args.Add("-progress");
            args.Add("pipe:1");
            args.Add("-nostats");
        }

        args.Add("-i");
        args.Add(s.InputPath);

        // Build video filter chain: crop -> scale
        var filters = new List<string>();
        bool isCropped = s.CropX > 0 || s.CropY > 0 || s.CropW < s.SourceWidth || s.CropH < s.SourceHeight;

        int cropW = EnsureEven(Math.Clamp(s.CropW, 2, s.SourceWidth));
        int cropH = EnsureEven(Math.Clamp(s.CropH, 2, s.SourceHeight));
        int cropX = Math.Clamp(s.CropX, 0, Math.Max(0, s.SourceWidth - cropW));
        int cropY = Math.Clamp(s.CropY, 0, Math.Max(0, s.SourceHeight - cropH));

        if (isCropped)
        {
            filters.Add($"crop={cropW}:{cropH}:{cropX}:{cropY}");
        }

        int targetW = EnsureEven(Math.Max(2, s.OutputWidth));
        int targetH = EnsureEven(Math.Max(2, s.OutputHeight));

        int currentW = isCropped ? cropW : s.SourceWidth;
        int currentH = isCropped ? cropH : s.SourceHeight;

        if (targetW != currentW || targetH != currentH)
        {
            filters.Add($"scale={targetW}:{targetH}:flags=lanczos");
        }
        else if (!isCropped && (currentW % 2 != 0 || currentH % 2 != 0))
        {
            filters.Add($"scale={EnsureEven(currentW)}:{EnsureEven(currentH)}");
        }

        if (filters.Count > 0)
        {
            args.Add("-vf");
            args.Add(string.Join(",", filters));
        }

        // Video encoder settings
        switch (s.Encoder)
        {
            case EncoderOption.Libx264:
                args.Add("-c:v");
                args.Add("libx264");
                args.Add("-crf");
                args.Add(s.Crf.ToString(CultureInfo.InvariantCulture));
                args.Add("-preset");
                args.Add(s.Preset);
                args.Add("-pix_fmt");
                args.Add("yuv420p");
                break;

            case EncoderOption.Libx265:
                args.Add("-c:v");
                args.Add("libx265");
                args.Add("-crf");
                args.Add(s.Crf.ToString(CultureInfo.InvariantCulture));
                args.Add("-preset");
                args.Add(s.Preset);
                args.Add("-pix_fmt");
                args.Add("yuv420p");
                args.Add("-tag:v");
                args.Add("hvc1");
                break;

            case EncoderOption.H264Qsv:
                args.Add("-c:v");
                args.Add("h264_qsv");
                args.Add("-global_quality");
                args.Add(s.Crf.ToString(CultureInfo.InvariantCulture));
                args.Add("-preset");
                args.Add(s.Preset);
                args.Add("-pix_fmt");
                args.Add("nv12");
                break;

            case EncoderOption.HevcQsv:
                args.Add("-c:v");
                args.Add("hevc_qsv");
                args.Add("-global_quality");
                args.Add(s.Crf.ToString(CultureInfo.InvariantCulture));
                args.Add("-preset");
                args.Add(s.Preset);
                args.Add("-pix_fmt");
                args.Add("nv12");
                args.Add("-tag:v");
                args.Add("hvc1");
                break;
        }

        // Audio settings
        if (!s.HasAudio || s.AudioMode == AudioModeOption.Mute)
        {
            args.Add("-an");
        }
        else if (s.AudioMode == AudioModeOption.Copy)
        {
            args.Add("-c:a");
            args.Add("copy");
        }
        else
        {
            args.Add("-c:a");
            args.Add("aac");
            args.Add("-b:a");
            args.Add("192k");
        }

        // MP4 faststart optimization
        string ext = Path.GetExtension(s.OutputPath).ToLowerInvariant();
        if (ext == ".mp4" || ext == ".mov" || ext == ".m4v")
        {
            args.Add("-movflags");
            args.Add("+faststart");
        }

        args.Add(s.OutputPath);
        return args;
    }

    public string FormatCommandForDisplay(ExportSettings s)
    {
        var args = BuildExportArguments(s, includeProgress: false);
        var sb = new StringBuilder("ffmpeg");
        foreach (string a in args)
        {
            sb.Append(' ');
            if (a.Contains(' ') || a.Contains('&') || a.Contains('(') || a.Contains(')') || a.Any(c => c > 127))
                sb.Append('"').Append(a).Append('"');
            else
                sb.Append(a);
        }
        return sb.ToString();
    }

    public async Task ExportAsync(
        ExportSettings settings,
        double totalDurationSeconds,
        IProgress<ExportProgress> progress,
        CancellationToken ct)
    {
        var args = BuildExportArguments(settings, includeProgress: true);
        var psi = new ProcessStartInfo
        {
            FileName = FfmpegPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 ffmpeg 进程");

        using var reg = ct.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
        });

        var stderrLines = new Queue<string>();
        var errTask = Task.Run(async () =>
        {
            while (await proc.StandardError.ReadLineAsync() is string line)
            {
                lock (stderrLines)
                {
                    stderrLines.Enqueue(line);
                    if (stderrLines.Count > 20) stderrLines.Dequeue();
                }
            }
        }, CancellationToken.None);

        double currentOutSec = 0;
        double currentSpeed = 0;

        while (await proc.StandardOutput.ReadLineAsync() is string line)
        {
            if (ct.IsCancellationRequested) break;

            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line[..eq].Trim();
            string val = line[(eq + 1)..].Trim();

            if (key == "out_time_us" && long.TryParse(val, out long us))
            {
                currentOutSec = us / 1_000_000.0;
            }
            else if (key == "out_time_ms" && long.TryParse(val, out long ms) && currentOutSec <= 0)
            {
                currentOutSec = ms / 1_000_000.0;
            }
            else if (key == "speed")
            {
                string clean = val.TrimEnd('x', ' ');
                if (double.TryParse(clean, NumberStyles.Float, CultureInfo.InvariantCulture, out double sp))
                    currentSpeed = sp;
            }
            else if (key == "progress")
            {
                double pct = totalDurationSeconds > 0
                    ? Math.Clamp(currentOutSec / totalDurationSeconds * 100.0, 0, 100)
                    : 0;

                if (val == "end") pct = 100;

                TimeSpan? eta = null;
                if (currentSpeed > 0.01 && totalDurationSeconds > currentOutSec)
                {
                    double rem = (totalDurationSeconds - currentOutSec) / currentSpeed;
                    eta = TimeSpan.FromSeconds(rem);
                }

                progress.Report(new ExportProgress
                {
                    Percent = pct,
                    Speed = currentSpeed,
                    OutTime = TimeSpan.FromSeconds(Math.Max(0, currentOutSec)),
                    Eta = eta,
                    RawStatus = val
                });
            }
        }

        await proc.WaitForExitAsync(CancellationToken.None);
        await errTask;

        if (ct.IsCancellationRequested)
        {
            // Clean up partial file
            try
            {
                if (File.Exists(settings.OutputPath))
                    File.Delete(settings.OutputPath);
            }
            catch { }
            throw new OperationCanceledException("已取消导出");
        }

        if (proc.ExitCode != 0)
        {
            string errMsg;
            lock (stderrLines)
            {
                errMsg = string.Join(Environment.NewLine, stderrLines);
            }
            throw new InvalidOperationException($"FFmpeg 编码失败 (退出码 {proc.ExitCode})：\n{errMsg}");
        }
    }
}
