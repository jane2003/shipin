namespace CropResize.Models;

public class VideoInfo
{
    public string FilePath { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public double DurationSeconds { get; set; }
    public double Fps { get; set; }
    public string VideoCodec { get; set; } = "unknown";
    public string AudioCodec { get; set; } = "none";
    public bool HasAudio { get; set; }
    public long FileSizeBytes { get; set; }
    public int Rotation { get; set; }
}

public enum ResizeModeOption
{
    None,
    FitHeight,
    FitWidth,
    Percentage,
    Custom
}

public enum EncoderOption
{
    Libx264,
    Libx265,
    H264Qsv,
    HevcQsv
}

public enum AudioModeOption
{
    Copy,
    Aac192k,
    Mute
}

public class ExportSettings
{
    public string InputPath { get; set; } = string.Empty;
    public string OutputPath { get; set; } = string.Empty;

    public int SourceWidth { get; set; }
    public int SourceHeight { get; set; }

    public int CropX { get; set; }
    public int CropY { get; set; }
    public int CropW { get; set; }
    public int CropH { get; set; }

    public int OutputWidth { get; set; }
    public int OutputHeight { get; set; }

    public EncoderOption Encoder { get; set; } = EncoderOption.Libx264;
    public int Crf { get; set; } = 20;
    public string Preset { get; set; } = "medium";
    public AudioModeOption AudioMode { get; set; } = AudioModeOption.Copy;
    public bool HasAudio { get; set; } = true;
}

public class ExportProgress
{
    public double Percent { get; set; }
    public double Speed { get; set; }
    public TimeSpan OutTime { get; set; }
    public TimeSpan? Eta { get; set; }
    public string RawStatus { get; set; } = string.Empty;
}
