using OpenCvSharp;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using StudentIdPhotoApp.Models;
using Point = SixLabors.ImageSharp.Point;
using Size = OpenCvSharp.Size;

namespace StudentIdPhotoApp.Services;

public class FaceCropService : IFaceCropService, IDisposable
{
    private readonly IOnnxModelBootstrapper _bootstrapper;
    private readonly ILogger<FaceCropService> _logger;
    private readonly object _lock = new();
    private FaceDetectorYN? _detector;
    private string? _loadedModelPath;
    private int _lastWidth;
    private int _lastHeight;

    public FaceCropService(IOnnxModelBootstrapper bootstrapper, ILogger<FaceCropService> logger)
    {
        _bootstrapper = bootstrapper;
        _logger = logger;
    }

    private FaceDetectorYN? GetDetector(int width, int height)
    {
        lock (_lock)
        {
            var modelPath = _bootstrapper.FaceModelPath;
            if (!File.Exists(modelPath))
            {
                _logger.LogWarning("YuNet model file not found at {Path}. Face detection will use fallback.", modelPath);
                return null;
            }

            try
            {
                if (_detector == null || _loadedModelPath != modelPath || _lastWidth != width || _lastHeight != height)
                {
                    _detector?.Dispose();
                    // Score threshold: 0.6, NMS threshold: 0.3, topK: 5000
                    _detector = FaceDetectorYN.Create(modelPath, "", new Size(width, height), 0.6f, 0.3f, 5000);
                    _loadedModelPath = modelPath;
                    _lastWidth = width;
                    _lastHeight = height;
                }

                return _detector;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to initialize FaceDetectorYN. Will use fallback.");
                return null;
            }
        }
    }

    public FaceBoundingBox? DetectPrimaryFace(Image<Rgba32> image)
    {
        var faces = DetectAllFaces(image, scoreThreshold: 0.5f);
        if (faces.Count == 0)
        {
            return null;
        }

        var bestFace = faces.OrderByDescending(f => f.Width * f.Height).First();
        _logger.LogInformation("Detected primary face at ({X:F0},{Y:F0}) size {W:F0}x{H:F0} (score: {Score:F2})",
            bestFace.X, bestFace.Y, bestFace.Width, bestFace.Height, bestFace.Score);
        return bestFace;
    }

    public IReadOnlyList<FaceBoundingBox> DetectAllFaces(Image<Rgba32> image, float scoreThreshold = 0.55f)
    {
        return DetectFacesWithLandmarks(image, scoreThreshold, requireUprightLandmarks: false)
            .Select(r => r.Box)
            .ToList();
    }

    public IReadOnlyList<OrientedFaceDetection> DetectAllFacesMultiOrientation(Image<Rgba32> image, float scoreThreshold = 0.55f)
    {
        var candidates = new List<OrientedFaceDetection>();
        var rotations = new[] { 0, 180, 90, 270 };

        foreach (var rot in rotations)
        {
            using var rotated = rot == 0
                ? image.Clone()
                : image.Clone(ctx => ctx.Rotate(ToRotateMode(rot)));

            var detected = DetectFacesWithLandmarks(rotated, scoreThreshold, requireUprightLandmarks: true);
            foreach (var item in detected)
            {
                var mapped = MapBoxBackToOriginal(item.Box, image.Width, image.Height, rot);
                // Small bonus for upright (0 deg) when scores tie closely
                candidates.Add(new OrientedFaceDetection(
                    mapped.X,
                    mapped.Y,
                    mapped.Width,
                    mapped.Height,
                    mapped.Score,
                    rot));
            }
        }

        // Non-maximum suppression across orientations: keep strongest detection per physical face
        var sorted = candidates
            .OrderByDescending(c => c.Score + (c.UprightRotationDegrees == 0 ? 0.05f : 0f))
            .ToList();

        var final = new List<OrientedFaceDetection>();
        foreach (var cand in sorted)
        {
            var overlaps = final.Any(existing => ComputeIoU(existing, cand) > 0.30f);
            if (!overlaps)
            {
                final.Add(cand);
            }
        }

        return final;
    }

    public Image<Rgba32> AutoOrientByFace(Image<Rgba32> image, out int appliedRotationDegrees)
    {
        // Fast path: check 0 degrees first; if strong upright face is present, no need to test other rotations
        var uprightFaces = DetectFacesWithLandmarks(image, 0.55f, requireUprightLandmarks: true);
        if (uprightFaces.Count > 0 && uprightFaces.Max(f => f.Box.Score) >= 0.70f)
        {
            appliedRotationDegrees = 0;
            return image.Clone();
        }

        int bestRot = 0;
        float bestScore = uprightFaces.Count > 0 ? uprightFaces.Max(f => f.Box.Score) : 0f;

        foreach (var rot in new[] { 180, 90, 270 })
        {
            using var rotated = image.Clone(ctx => ctx.Rotate(ToRotateMode(rot)));
            var detected = DetectFacesWithLandmarks(rotated, 0.55f, requireUprightLandmarks: true);
            if (detected.Count > 0)
            {
                var topScore = detected.Max(f => f.Box.Score);
                if (topScore > bestScore + 0.05f)
                {
                    bestScore = topScore;
                    bestRot = rot;
                }
            }
        }

        appliedRotationDegrees = bestRot;
        return bestRot == 0
            ? image.Clone()
            : image.Clone(ctx => ctx.Rotate(ToRotateMode(bestRot)));
    }

    private sealed record LandmarkFace(FaceBoundingBox Box, bool IsUpright);

    private List<LandmarkFace> DetectFacesWithLandmarks(Image<Rgba32> image, float scoreThreshold, bool requireUprightLandmarks)
    {
        var results = new List<LandmarkFace>();

        // Scale down very large images so YuNet stays fast and stable
        var maxDim = Math.Max(image.Width, image.Height);
        var scale = 1.0;
        var detectWidth = image.Width;
        var detectHeight = image.Height;

        if (maxDim > 1600)
        {
            scale = 1600.0 / maxDim;
            detectWidth = (int)Math.Round(image.Width * scale);
            detectHeight = (int)Math.Round(image.Height * scale);
        }

        var detector = GetDetector(detectWidth, detectHeight);
        if (detector == null)
        {
            return results;
        }

        try
        {
            using var matBgr = ConvertImageSharpToMatBgr(image, detectWidth, detectHeight);
            using var facesMat = new Mat();

            lock (_lock)
            {
                detector.Detect(matBgr, facesMat);
            }

            if (facesMat.Rows == 0)
            {
                return results;
            }

            for (var i = 0; i < facesMat.Rows; i++)
            {
                var x = facesMat.At<float>(i, 0);
                var y = facesMat.At<float>(i, 1);
                var w = facesMat.At<float>(i, 2);
                var h = facesMat.At<float>(i, 3);
                var rightEyeX = facesMat.At<float>(i, 4);
                var rightEyeY = facesMat.At<float>(i, 5);
                var leftEyeX = facesMat.At<float>(i, 6);
                var leftEyeY = facesMat.At<float>(i, 7);
                var rightMouthY = facesMat.At<float>(i, 11);
                var leftMouthY = facesMat.At<float>(i, 13);
                var score = facesMat.At<float>(i, 14);

                if (score < scoreThreshold || w <= 0 || h <= 0) continue;

                var eyeMidY = (rightEyeY + leftEyeY) * 0.5f;
                var mouthMidY = (rightMouthY + leftMouthY) * 0.5f;
                var eyeDx = Math.Abs(leftEyeX - rightEyeX);
                var eyeDy = Math.Abs(leftEyeY - rightEyeY);
                var isUpright = (eyeMidY < mouthMidY) && (eyeDx >= eyeDy * 0.8f);

                if (requireUprightLandmarks && !isUpright)
                {
                    continue;
                }

                if (scale < 1.0)
                {
                    x = (float)(x / scale);
                    y = (float)(y / scale);
                    w = (float)(w / scale);
                    h = (float)(h / scale);
                }

                results.Add(new LandmarkFace(new FaceBoundingBox(x, y, w, h, score), isUpright));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during face detection inference.");
        }

        return results;
    }

    private static RotateMode ToRotateMode(int degrees) => degrees switch
    {
        90 => RotateMode.Rotate90,
        180 => RotateMode.Rotate180,
        270 => RotateMode.Rotate270,
        _ => RotateMode.None
    };

    private static FaceBoundingBox MapBoxBackToOriginal(FaceBoundingBox box, int origW, int origH, int rotationDegrees)
    {
        return rotationDegrees switch
        {
            180 => new FaceBoundingBox(origW - (box.X + box.Width), origH - (box.Y + box.Height), box.Width, box.Height, box.Score),
            90 => new FaceBoundingBox(box.Y, origH - (box.X + box.Width), box.Height, box.Width, box.Score),
            270 => new FaceBoundingBox(origW - (box.Y + box.Height), box.X, box.Height, box.Width, box.Score),
            _ => box
        };
    }

    private static float ComputeIoU(OrientedFaceDetection a, OrientedFaceDetection b)
    {
        var x1 = Math.Max(a.X, b.X);
        var y1 = Math.Max(a.Y, b.Y);
        var x2 = Math.Min(a.X + a.Width, b.X + b.Width);
        var y2 = Math.Min(a.Y + a.Height, b.Y + b.Height);

        if (x2 <= x1 || y2 <= y1) return 0f;

        var inter = (x2 - x1) * (y2 - y1);
        var areaA = a.Width * a.Height;
        var areaB = b.Width * b.Height;
        var union = areaA + areaB - inter;
        return union > 0 ? inter / union : 0f;
    }

    public Rectangle CalculateCropBox(int imgWidth, int imgHeight, FaceBoundingBox? face, ProcessingOptions options)
    {
        var targetRatio = options.AspectRatio;

        if (face == null)
        {
            // Fallback: top-weighted center crop
            return CalculateTopWeightedFallback(imgWidth, imgHeight, targetRatio);
        }

        // Spec math:
        // Center_X = x + w/2, Center_Y = y + h/2
        var centerX = face.X + face.Width / 2.0f;
        var centerY = face.Y + face.Height / 2.0f;

        // Height_crop = h * 2.35
        var hCrop = (float)(face.Height * options.FaceHeightMultiplier);
        // Width_crop = H_crop * R
        var wCrop = (float)(hCrop * targetRatio);

        // Top position guaranteeing headroom above hair: Y1 = y - (h * 0.45)
        var y1 = (float)(face.Y - (face.Height * options.HeadroomRatio));
        var x1 = centerX - (wCrop / 2.0f);

        return new Rectangle((int)Math.Round(x1), (int)Math.Round(y1), (int)Math.Round(wCrop), (int)Math.Round(hCrop));
    }

    private static Rectangle CalculateTopWeightedFallback(int imgWidth, int imgHeight, double targetRatio)
    {
        var imgRatio = (double)imgWidth / imgHeight;
        int cropWidth, cropHeight, x, y;

        if (imgRatio > targetRatio)
        {
            // Image is wider than target aspect ratio
            cropHeight = imgHeight;
            cropWidth = (int)Math.Round(cropHeight * targetRatio);
            x = (imgWidth - cropWidth) / 2;
            y = 0;
        }
        else
        {
            // Image is taller than target aspect ratio
            cropWidth = imgWidth;
            cropHeight = (int)Math.Round(cropWidth / targetRatio);
            x = 0;
            // Place towards the top (10% down or at 0) to preserve head & shoulders
            var remaining = imgHeight - cropHeight;
            y = (int)Math.Round(remaining * 0.15);
            if (y + cropHeight > imgHeight) y = imgHeight - cropHeight;
            if (y < 0) y = 0;
        }

        return new Rectangle(x, y, cropWidth, cropHeight);
    }

    public Image<Rgba32> CropToStudentIdFrame(Image<Rgba32> sourceImage, ProcessingOptions options)
    {
        var face = DetectPrimaryFace(sourceImage);
        var cropRect = CalculateCropBox(sourceImage.Width, sourceImage.Height, face, options);

        // Safe framing: if crop box is completely within the source image bounds
        if (cropRect.X >= 0 && cropRect.Y >= 0 &&
            cropRect.Right <= sourceImage.Width && cropRect.Bottom <= sourceImage.Height)
        {
            return sourceImage.Clone(ctx => ctx.Crop(cropRect));
        }

        // If the box fits within the dimensions but just needs shifting
        if (cropRect.Width <= sourceImage.Width && cropRect.Height <= sourceImage.Height)
        {
            var shiftedX = Math.Clamp(cropRect.X, 0, sourceImage.Width - cropRect.Width);
            var shiftedY = Math.Clamp(cropRect.Y, 0, sourceImage.Height - cropRect.Height);
            return sourceImage.Clone(ctx => ctx.Crop(new Rectangle(shiftedX, shiftedY, cropRect.Width, cropRect.Height)));
        }

        // If the subject is close to the edge or the target crop box exceeds source bounds:
        // Pad safely with the configured background color
        var bgColor = ParseRgbaColor(options.BgColorHex);
        var paddedCanvas = new Image<Rgba32>(cropRect.Width, cropRect.Height, bgColor);

        // Determine intersection between source image and target crop rectangle
        var srcX = Math.Max(0, cropRect.X);
        var srcY = Math.Max(0, cropRect.Y);
        var srcRight = Math.Min(sourceImage.Width, cropRect.Right);
        var srcBottom = Math.Min(sourceImage.Height, cropRect.Bottom);

        var copyWidth = srcRight - srcX;
        var copyHeight = srcBottom - srcY;

        if (copyWidth > 0 && copyHeight > 0)
        {
            using var subCrop = sourceImage.Clone(ctx => ctx.Crop(new Rectangle(srcX, srcY, copyWidth, copyHeight)));
            var destX = srcX - cropRect.X;
            var destY = srcY - cropRect.Y;
            paddedCanvas.Mutate(ctx => ctx.DrawImage(subCrop, new Point(destX, destY), 1.0f));
        }

        return paddedCanvas;
    }

    private static Mat ConvertImageSharpToMatBgr(Image<Rgba32> image, int targetWidth, int targetHeight)
    {
        using var clone = image.Clone(ctx =>
        {
            if (image.Width != targetWidth || image.Height != targetHeight)
            {
                ctx.Resize(targetWidth, targetHeight);
            }
        });

        var pixelBytes = new byte[targetWidth * targetHeight * 4];
        clone.CopyPixelDataTo(pixelBytes);

        using var matRgba = Mat.FromPixelData(targetHeight, targetWidth, MatType.CV_8UC4, pixelBytes);
        var matBgr = new Mat();
        Cv2.CvtColor(matRgba, matBgr, ColorConversionCodes.RGBA2BGR);
        return matBgr;
    }

    private static Rgba32 ParseRgbaColor(string hex)
    {
        try
        {
            return Color.ParseHex(hex).ToPixel<Rgba32>();
        }
        catch
        {
            return new Rgba32(244, 244, 244, 255);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _detector?.Dispose();
            _detector = null;
        }
    }
}
