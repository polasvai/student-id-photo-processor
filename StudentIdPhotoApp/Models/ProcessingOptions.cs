namespace StudentIdPhotoApp.Models;

public class ProcessingOptions
{
    public int TargetWidth { get; set; } = 300;
    public int TargetHeight { get; set; } = 300;
    public string BgColorHex { get; set; } = "#F4F4F4";
    public double HeadroomRatio { get; set; } = 0.45;
    public double FaceHeightMultiplier { get; set; } = 2.35;
    public bool OutputJpeg { get; set; } = true;
    public int JpegQuality { get; set; } = 95;
    public int TargetDpi { get; set; } = 300;

    // Size Preset & Physical Unit Metadata
    public string SizePreset { get; set; } = "300x300";
    public string DimensionUnit { get; set; } = "px"; // "px", "in", "mm"
    public double PhysicalWidth { get; set; } = 300;
    public double PhysicalHeight { get; set; } = 300;

    // Pipeline Behavior Flags
    public bool ApplyAiBackgroundRemoval { get; set; } = true;
    public bool AutoFixRotation { get; set; } = true;

    public double AspectRatio => TargetHeight > 0 ? (double)TargetWidth / TargetHeight : 1.0;

    public void ApplyPreset(string presetKey)
    {
        SizePreset = presetKey;
        switch (presetKey)
        {
            case "300x300":
                DimensionUnit = "px";
                PhysicalWidth = 300;
                PhysicalHeight = 300;
                break;
            case "passport":
                DimensionUnit = "mm";
                PhysicalWidth = 35;
                PhysicalHeight = 45;
                break;
            case "passport_bd":
                DimensionUnit = "mm";
                PhysicalWidth = 40;
                PhysicalHeight = 50;
                break;
            case "stamp":
                DimensionUnit = "mm";
                PhysicalWidth = 20;
                PhysicalHeight = 25;
                break;
            case "2x2in":
                DimensionUnit = "in";
                PhysicalWidth = 2.0;
                PhysicalHeight = 2.0;
                break;
        }

        RecalculatePixelDimensions();
    }

    public void RecalculatePixelDimensions()
    {
        var dpi = TargetDpi > 0 ? TargetDpi : 300;
        var rawWidth = DimensionUnit switch
        {
            "in" => PhysicalWidth * dpi,
            "mm" => (PhysicalWidth / 25.4) * dpi,
            _ => PhysicalWidth
        };
        var rawHeight = DimensionUnit switch
        {
            "in" => PhysicalHeight * dpi,
            "mm" => (PhysicalHeight / 25.4) * dpi,
            _ => PhysicalHeight
        };

        TargetWidth = Math.Clamp((int)Math.Round(rawWidth), 50, 4000);
        TargetHeight = Math.Clamp((int)Math.Round(rawHeight), 50, 4000);
    }
}
