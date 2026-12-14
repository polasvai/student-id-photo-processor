using OpenCvSharp;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Point = OpenCvSharp.Point;
using Rect = OpenCvSharp.Rect;
using Size = OpenCvSharp.Size;

namespace StudentIdPhotoApp.Services;

public class SheetSplitterService : ISheetSplitterService
{
    private readonly IFaceCropService _faceCropService;
    private readonly ILogger<SheetSplitterService> _logger;

    private sealed record CardCandidate(
        Rect BoundingBox,
        RotatedRect RotatedBox,
        double TiltDegrees,
        double UprightWidth,
        double UprightHeight,
        double ContourArea);

    private sealed record MatchedRegion(
        Rect AxisBox,
        double TiltDegrees,
        Point2f Center,
        double UprightWidth,
        double UprightHeight,
        int UprightRotationDegrees,
        bool HasFace);

    public SheetSplitterService(IFaceCropService faceCropService, ILogger<SheetSplitterService> logger)
    {
        _faceCropService = faceCropService;
        _logger = logger;
    }

    public async Task<IReadOnlyList<ExtractedSheetPhoto>> ExtractPhotosFromSheetAsync(
        byte[] sheetImageBytes,
        CancellationToken cancellationToken = default)
    {
        if (sheetImageBytes == null || sheetImageBytes.Length == 0)
        {
            throw new ArgumentException("Sheet image bytes cannot be empty.", nameof(sheetImageBytes));
        }

        using var inputStream = new MemoryStream(sheetImageBytes);
        using var sheetImage = await Image.LoadAsync<Rgba32>(inputStream, cancellationToken);
        sheetImage.Mutate(ctx => ctx.AutoOrient());

        var imgW = sheetImage.Width;
        var imgH = sheetImage.Height;

        _logger.LogInformation("Analyzing sheet image ({W}x{H}) for multiple photos...", imgW, imgH);

        // 1. Detect all human faces across 0, 180, 90, 270 degrees
        var faces = _faceCropService.DetectAllFacesMultiOrientation(sheetImage, scoreThreshold: 0.55f);
        _logger.LogInformation("Detected {Count} faces across orientations on sheet.", faces.Count);

        // 2. Convert to OpenCV BGR Mat and detect physical card contours
        using var sheetMat = ConvertImageSharpToMatBgr(sheetImage);
        var cardCandidates = DetectCardCandidates(sheetMat);
        _logger.LogInformation("Detected {Count} candidate rectangular card contours.", cardCandidates.Count);

        // 3. Hybrid match between detected faces and detected card rectangles
        var regions = MatchFacesToCards(faces, cardCandidates, imgW, imgH);

        // 4. Sort in natural reading order (row by row, left to right)
        var sortedRegions = SortInReadingOrder(regions);

        // 5. Extract, deskew, orient upright, trim uniform scanner border, and encode each photo
        var results = new List<ExtractedSheetPhoto>(sortedRegions.Count);
        for (var i = 0; i < sortedRegions.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var region = sortedRegions[i];

            using var extractedMat = ExtractDeskewedCard(sheetMat, region);
            using var orientedImage = ConvertMatBgrToImageSharp(extractedMat);

            if (region.UprightRotationDegrees != 0)
            {
                orientedImage.Mutate(ctx => ctx.Rotate(ToRotateMode(region.UprightRotationDegrees)));
            }

            // Remove remaining uniform white/scanner rim if present around edge
            using var trimmed = TrimUniformPaperRim(orientedImage);

            await using var outMs = new MemoryStream();
            await trimmed.SaveAsPngAsync(outMs, new PngEncoder(), cancellationToken);

            results.Add(new ExtractedSheetPhoto(
                Index: i + 1,
                ImageBytes: outMs.ToArray(),
                AppliedRotationDegrees: region.UprightRotationDegrees,
                SheetBounds: new Rectangle(region.AxisBox.X, region.AxisBox.Y, region.AxisBox.Width, region.AxisBox.Height),
                FaceDetected: region.HasFace));
        }

        _logger.LogInformation("Successfully separated {Count} photos from sheet.", results.Count);
        return results;
    }

    private static List<CardCandidate> DetectCardCandidates(Mat sheetMat)
    {
        var imgW = sheetMat.Width;
        var imgH = sheetMat.Height;
        var totalArea = (double)imgW * imgH;
        var minArea = totalArea * 0.012; // >= 1.2% of page
        var maxArea = totalArea * 0.55;  // <= 55% of page (avoid whole page contour)

        using var blurred = new Mat();
        Cv2.GaussianBlur(sheetMat, blurred, new Size(5, 5), 0);

        // Multi-channel edge map so colored borders on gray/white beds are captured strongly
        var channels = Cv2.Split(blurred);
        using var combinedEdges = new Mat(imgH, imgW, MatType.CV_8UC1, Scalar.Black);

        try
        {
            foreach (var ch in channels)
            {
                using var chEdges = new Mat();
                Cv2.Canny(ch, chEdges, 28, 95);
                Cv2.BitwiseOr(combinedEdges, chEdges, combinedEdges);
            }
        }
        finally
        {
            foreach (var ch in channels) ch.Dispose();
        }

        // Also compute morphological gradient on grayscale to catch faint white-paper edges
        using var gray = new Mat();
        Cv2.CvtColor(blurred, gray, ColorConversionCodes.BGR2GRAY);
        using var gradKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        using var morphGrad = new Mat();
        Cv2.MorphologyEx(gray, morphGrad, MorphTypes.Gradient, gradKernel);
        using var gradThresh = new Mat();
        Cv2.Threshold(morphGrad, gradThresh, 18, 255, ThresholdTypes.Binary);
        Cv2.BitwiseOr(combinedEdges, gradThresh, combinedEdges);

        // Close small gaps in card edges while keeping adjacent cards separated
        using var closeKernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
        using var closed = new Mat();
        Cv2.MorphologyEx(combinedEdges, closed, MorphTypes.Close, closeKernel);

        Cv2.FindContours(closed, out var contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);

        var candidates = new List<CardCandidate>();
        foreach (var contour in contours)
        {
            var area = Cv2.ContourArea(contour);
            if (area < minArea || area > maxArea) continue;

            var minRect = Cv2.MinAreaRect(contour);
            var (uprightW, uprightH, tiltDeg) = NormalizeRotatedRect(minRect);

            if (uprightW < imgW * 0.07 || uprightH < imgH * 0.07) continue;

            var rectArea = uprightW * uprightH;
            if (rectArea <= 0) continue;

            // Check rectangularity & aspect ratio
            var rectangularity = area / rectArea;
            if (rectangularity < 0.65) continue;

            var ratio = Math.Min(uprightW, uprightH) / Math.Max(uprightW, uprightH);
            if (ratio < 0.45) continue;

            var bbox = Cv2.BoundingRect(contour);
            // Ignore contours hugging the entire outer frame of the scan
            if (bbox.Width > imgW * 0.92 && bbox.Height > imgH * 0.92) continue;

            candidates.Add(new CardCandidate(bbox, minRect, tiltDeg, uprightW, uprightH, area));
        }

        return candidates;
    }

    private static List<MatchedRegion> MatchFacesToCards(
        IReadOnlyList<OrientedFaceDetection> faces,
        List<CardCandidate> candidates,
        int imgW,
        int imgH)
    {
        var results = new List<MatchedRegion>();

        if (faces.Count == 0)
        {
            // Fallback when no faces detected: deduplicate outer rectangular contours
            foreach (var card in DeduplicateContours(candidates))
            {
                results.Add(new MatchedRegion(
                    card.BoundingBox,
                    card.TiltDegrees,
                    card.RotatedBox.Center,
                    card.UprightWidth,
                    card.UprightHeight,
                    0,
                    HasFace: false));
            }
            return results;
        }

        var faceCenters = faces
            .Select(f => (Face: f, Cx: f.X + f.Width * 0.5f, Cy: f.Y + f.Height * 0.5f, Area: (double)f.Width * f.Height))
            .ToList();

        var assignedFaces = new HashSet<int>();
        var singleMatchSizes = new List<(double W, double H)>();

        // Pass 1: Match each face to its best 1-face card contour
        for (var fi = 0; fi < faceCenters.Count; fi++)
        {
            var fc = faceCenters[fi];

            var matchingSingles = candidates
                .Where(c =>
                {
                    if (!ContainsPoint(c.BoundingBox, fc.Cx, fc.Cy)) return false;

                    // Must contain ONLY this face
                    var insideCount = faceCenters.Count(other => ContainsPoint(c.BoundingBox, other.Cx, other.Cy));
                    if (insideCount != 1) return false;

                    // Card must be reasonably larger than the face itself (not just face/hair outline)
                    var areaRatio = (c.UprightWidth * c.UprightHeight) / Math.Max(1.0, fc.Area);
                    return areaRatio >= 3.2 && areaRatio <= 28.0
                           && c.UprightWidth >= fc.Face.Width * 1.4
                           && c.UprightHeight >= fc.Face.Height * 1.6;
                })
                .ToList();

            if (matchingSingles.Count > 0)
            {
                // Prefer contour with full card area (outer clean card without wrapping neighbors)
                var best = matchingSingles
                    .OrderByDescending(c => c.UprightWidth * c.UprightHeight)
                    .First();

                results.Add(new MatchedRegion(
                    best.BoundingBox,
                    best.TiltDegrees,
                    best.RotatedBox.Center,
                    best.UprightWidth,
                    best.UprightHeight,
                    fc.Face.UprightRotationDegrees,
                    HasFace: true));

                singleMatchSizes.Add((best.UprightWidth, best.UprightHeight));
                assignedFaces.Add(fi);
            }
        }

        // Compute median card size from clean 1-face matches (great prior for borderless/merged cards!)
        double? medianW = null;
        double? medianH = null;
        if (singleMatchSizes.Count > 0)
        {
            medianW = singleMatchSizes.Select(s => s.W).OrderBy(v => v).ElementAt(singleMatchSizes.Count / 2);
            medianH = singleMatchSizes.Select(s => s.H).OrderBy(v => v).ElementAt(singleMatchSizes.Count / 2);
        }

        // Pass 2: Handle any remaining faces (e.g., merged multi-face contours or faint white-on-white borders)
        for (var fi = 0; fi < faceCenters.Count; fi++)
        {
            if (assignedFaces.Contains(fi)) continue;

            var fc = faceCenters[fi];
            var face = fc.Face;

            // Check if this face is inside a merged multi-face contour
            var enclosingMulti = candidates
                .Where(c => ContainsPoint(c.BoundingBox, fc.Cx, fc.Cy))
                .OrderBy(c => c.BoundingBox.Width * c.BoundingBox.Height)
                .FirstOrDefault();

            var estW = medianW ?? (face.UprightRotationDegrees is 90 or 270 ? face.Height * 2.55 : face.Width * 2.35);
            var estH = medianH ?? (face.UprightRotationDegrees is 90 or 270 ? face.Width * 2.35 : face.Height * 2.55);

            var box = EstimateCardBoxAroundFace(face, estW, estH, imgW, imgH);

            // Clamp to enclosing multi-face contour + midpoints to adjacent faces if available
            if (enclosingMulti != null)
            {
                var leftBound = enclosingMulti.BoundingBox.Left;
                var rightBound = enclosingMulti.BoundingBox.Right;
                var topBound = enclosingMulti.BoundingBox.Top;
                var bottomBound = enclosingMulti.BoundingBox.Bottom;

                foreach (var other in faceCenters)
                {
                    if (other.Face == face) continue;
                    if (!ContainsPoint(enclosingMulti.BoundingBox, other.Cx, other.Cy)) continue;

                    var dx = other.Cx - fc.Cx;
                    var dy = other.Cy - fc.Cy;
                    if (Math.Abs(dx) > Math.Abs(dy))
                    {
                        var midX = (int)Math.Round((fc.Cx + other.Cx) * 0.5f);
                        if (dx > 0) rightBound = Math.Min(rightBound, midX);
                        else leftBound = Math.Max(leftBound, midX);
                    }
                    else
                    {
                        var midY = (int)Math.Round((fc.Cy + other.Cy) * 0.5f);
                        if (dy > 0) bottomBound = Math.Min(bottomBound, midY);
                        else topBound = Math.Max(topBound, midY);
                    }
                }

                // Intersect estimated card box with Voronoi cell bounds inside contour
                var x1 = Math.Max(box.Left, leftBound);
                var y1 = Math.Max(box.Top, topBound);
                var x2 = Math.Min(box.Right, rightBound);
                var y2 = Math.Min(box.Bottom, bottomBound);
                if (x2 > x1 + 20 && y2 > y1 + 20)
                {
                    box = new Rect(x1, y1, x2 - x1, y2 - y1);
                }
            }

            results.Add(new MatchedRegion(
                box,
                0.0,
                new Point2f(box.X + box.Width * 0.5f, box.Y + box.Height * 0.5f),
                box.Width,
                box.Height,
                face.UprightRotationDegrees,
                HasFace: true));
        }

        return results;
    }

    private static Rect EstimateCardBoxAroundFace(
        OrientedFaceDetection face,
        double cardW,
        double cardH,
        int imgW,
        int imgH)
    {
        var cx = face.X + face.Width * 0.5;
        var cy = face.Y + face.Height * 0.5;

        // Place face slightly above center in the card's upright direction
        double x, y;
        switch (face.UprightRotationDegrees)
        {
            case 180:
                // Person's head points downward in sheet -> extra shoulder space goes UP in sheet coords
                x = cx - cardW * 0.5;
                y = cy - cardH * 0.62;
                break;
            case 90:
                // 90° CW makes person upright -> top of head points LEFT in sheet coords
                x = cx - cardW * 0.38;
                y = cy - cardH * 0.5;
                break;
            case 270:
                // 270° CW makes person upright -> top of head points RIGHT in sheet coords
                x = cx - cardW * 0.62;
                y = cy - cardH * 0.5;
                break;
            default:
                // Upright 0° -> extra shoulder space goes DOWN in sheet coords
                x = cx - cardW * 0.5;
                y = cy - cardH * 0.38;
                break;
        }

        var rx = Math.Clamp((int)Math.Round(x), 0, Math.Max(0, imgW - 1));
        var ry = Math.Clamp((int)Math.Round(y), 0, Math.Max(0, imgH - 1));
        var rw = Math.Min((int)Math.Round(cardW), imgW - rx);
        var rh = Math.Min((int)Math.Round(cardH), imgH - ry);

        return new Rect(rx, ry, Math.Max(1, rw), Math.Max(1, rh));
    }

    private static List<MatchedRegion> SortInReadingOrder(List<MatchedRegion> regions)
    {
        if (regions.Count <= 1) return regions;

        var avgH = regions.Average(r => r.AxisBox.Height);
        var rowThreshold = avgH * 0.45;

        var remaining = regions.OrderBy(r => r.Center.Y).ToList();
        var sorted = new List<MatchedRegion>(regions.Count);

        while (remaining.Count > 0)
        {
            var anchorY = remaining[0].Center.Y;
            var row = remaining
                .Where(r => Math.Abs(r.Center.Y - anchorY) <= rowThreshold)
                .OrderBy(r => r.Center.X)
                .ToList();

            sorted.AddRange(row);
            foreach (var item in row)
            {
                remaining.Remove(item);
            }
        }

        return sorted;
    }

    private static Mat ExtractDeskewedCard(Mat sheetMat, MatchedRegion region)
    {
        // Fast exact crop if tilt is under 0.8 degrees
        if (Math.Abs(region.TiltDegrees) < 0.8)
        {
            var safeRect = ClampRect(region.AxisBox, sheetMat.Width, sheetMat.Height);
            return new Mat(sheetMat, safeRect).Clone();
        }

        // Deskew by small tilt angle around card center
        var margin = 20;
        var roiRect = ClampRect(new Rect(
            region.AxisBox.X - margin,
            region.AxisBox.Y - margin,
            region.AxisBox.Width + margin * 2,
            region.AxisBox.Height + margin * 2), sheetMat.Width, sheetMat.Height);

        using var subMat = new Mat(sheetMat, roiRect);
        var localCenter = new Point2f(region.Center.X - roiRect.X, region.Center.Y - roiRect.Y);

        using var rotMatrix = Cv2.GetRotationMatrix2D(localCenter, region.TiltDegrees, 1.0);
        using var rotatedSub = new Mat();
        Cv2.WarpAffine(subMat, rotatedSub, rotMatrix, subMat.Size(), InterpolationFlags.Cubic, BorderTypes.Replicate);

        var cropW = (int)Math.Round(region.UprightWidth);
        var cropH = (int)Math.Round(region.UprightHeight);
        var cropX = (int)Math.Round(localCenter.X - cropW * 0.5);
        var cropY = (int)Math.Round(localCenter.Y - cropH * 0.5);

        var finalRect = ClampRect(new Rect(cropX, cropY, cropW, cropH), rotatedSub.Width, rotatedSub.Height);
        return new Mat(rotatedSub, finalRect).Clone();
    }

    private static Image<Rgba32> TrimUniformPaperRim(Image<Rgba32> img)
    {
        // Inspect top background corners (~12% inward) to see if portrait has a colored studio bg
        var sx1 = Math.Clamp((int)(img.Width * 0.12), 0, img.Width - 1);
        var sx2 = Math.Clamp((int)(img.Width * 0.88), 0, img.Width - 1);
        var sy = Math.Clamp((int)(img.Height * 0.15), 0, img.Height - 1);
        var p1 = img[sx1, sy];
        var p2 = img[sx2, sy];
        var isColoredPortraitBg = (Math.Max(p1.R, Math.Max(p1.G, p1.B)) - Math.Min(p1.R, Math.Min(p1.G, p1.B))) > 25
                               || (Math.Max(p2.R, Math.Max(p2.G, p2.B)) - Math.Min(p2.R, Math.Min(p2.G, p2.B))) > 25;

        // If portrait background is colored (blue/cyan/red), we can safely trim up to 7% neutral white/gray paper rim.
        // If portrait background is white/neutral, trim only scanner gray/paper edge (up to 3.5%) so headroom stays intact.
        var maxPct = isColoredPortraitBg ? 0.07 : 0.035;
        var maxTrimX = Math.Max(1, (int)(img.Width * maxPct));
        var maxTrimY = Math.Max(1, (int)(img.Height * maxPct));

        var left = 0;
        var right = img.Width - 1;
        var top = 0;
        var bottom = img.Height - 1;

        bool IsBorderPixel(Rgba32 p)
        {
            var maxC = Math.Max(p.R, Math.Max(p.G, p.B));
            var minC = Math.Min(p.R, Math.Min(p.G, p.B));
            // Exclude dark clothing (e.g. black blazer/hijab where minC < 90)
            if (minC < 90) return false;
            if ((maxC - minC) > 25) return false;
            return isColoredPortraitBg || maxC <= 225;
        }

        bool IsUniformBorderRow(int y)
        {
            int rimCount = 0;
            int total = 0;
            for (var x = 0; x < img.Width; x += 2)
            {
                if (IsBorderPixel(img[x, y])) rimCount++;
                total++;
            }
            return total > 0 && (double)rimCount / total >= 0.85;
        }

        bool IsUniformBorderCol(int x)
        {
            int rimCount = 0;
            int total = 0;
            for (var y = 0; y < img.Height; y += 2)
            {
                if (IsBorderPixel(img[x, y])) rimCount++;
                total++;
            }
            return total > 0 && (double)rimCount / total >= 0.85;
        }

        while (top < maxTrimY && IsUniformBorderRow(top)) top++;
        while (bottom > img.Height - 1 - maxTrimY && IsUniformBorderRow(bottom)) bottom--;
        while (left < maxTrimX && IsUniformBorderCol(left)) left++;
        while (right > img.Width - 1 - maxTrimX && IsUniformBorderCol(right)) right--;

        var w = right - left + 1;
        var h = bottom - top + 1;
        if (w < img.Width * 0.78 || h < img.Height * 0.78)
        {
            return img.Clone();
        }

        return img.Clone(ctx => ctx.Crop(new Rectangle(left, top, w, h)));
    }

    private static (double UprightW, double UprightH, double TiltDegrees) NormalizeRotatedRect(RotatedRect minRect)
    {
        // Angle returned by OpenCV MinAreaRect can align width/height in rotated coordinates.
        // Normalize so tiltDegrees is small in [-45, +45] relative to horizontal/vertical axes.
        double w = minRect.Size.Width;
        double h = minRect.Size.Height;
        double angle = minRect.Angle;

        if (angle > 45.0)
        {
            (w, h) = (h, w);
            angle -= 90.0;
        }
        else if (angle < -45.0)
        {
            (w, h) = (h, w);
            angle += 90.0;
        }

        return (w, h, angle);
    }

    private static List<CardCandidate> DeduplicateContours(List<CardCandidate> candidates)
    {
        var sorted = candidates.OrderByDescending(c => c.ContourArea).ToList();
        var kept = new List<CardCandidate>();

        foreach (var cand in sorted)
        {
            var overlaps = kept.Any(k => ComputeRectIoU(k.BoundingBox, cand.BoundingBox) > 0.45);
            if (!overlaps)
            {
                kept.Add(cand);
            }
        }

        return kept;
    }

    private static double ComputeRectIoU(Rect a, Rect b)
    {
        var x1 = Math.Max(a.Left, b.Left);
        var y1 = Math.Max(a.Top, b.Top);
        var x2 = Math.Min(a.Right, b.Right);
        var y2 = Math.Min(a.Bottom, b.Bottom);
        if (x2 <= x1 || y2 <= y1) return 0.0;

        var inter = (double)(x2 - x1) * (y2 - y1);
        var union = (double)a.Width * a.Height + (double)b.Width * b.Height - inter;
        return union > 0 ? inter / union : 0.0;
    }

    private static bool ContainsPoint(Rect rect, float x, float y) =>
        x >= rect.Left && x <= rect.Right && y >= rect.Top && y <= rect.Bottom;

    private static Rect ClampRect(Rect r, int maxW, int maxH)
    {
        var x = Math.Clamp(r.X, 0, Math.Max(0, maxW - 1));
        var y = Math.Clamp(r.Y, 0, Math.Max(0, maxH - 1));
        var w = Math.Clamp(r.Width, 1, maxW - x);
        var h = Math.Clamp(r.Height, 1, maxH - y);
        return new Rect(x, y, w, h);
    }

    private static RotateMode ToRotateMode(int degrees) => degrees switch
    {
        90 => RotateMode.Rotate90,
        180 => RotateMode.Rotate180,
        270 => RotateMode.Rotate270,
        _ => RotateMode.None
    };

    private static Mat ConvertImageSharpToMatBgr(Image<Rgba32> image)
    {
        var pixelBytes = new byte[image.Width * image.Height * 4];
        image.CopyPixelDataTo(pixelBytes);
        using var matRgba = Mat.FromPixelData(image.Height, image.Width, MatType.CV_8UC4, pixelBytes);
        var matBgr = new Mat();
        Cv2.CvtColor(matRgba, matBgr, ColorConversionCodes.RGBA2BGR);
        return matBgr;
    }

    private static Image<Rgba32> ConvertMatBgrToImageSharp(Mat matBgr)
    {
        using var matRgba = new Mat();
        Cv2.CvtColor(matBgr, matRgba, ColorConversionCodes.BGR2RGBA);
        var buffer = new byte[matRgba.Width * matRgba.Height * 4];
        System.Runtime.InteropServices.Marshal.Copy(matRgba.Data, buffer, 0, buffer.Length);
        return Image.LoadPixelData<Rgba32>(buffer, matRgba.Width, matRgba.Height);
    }
}
