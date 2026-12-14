using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using StudentIdPhotoApp.Models;

namespace StudentIdPhotoApp.Services;

public record FaceBoundingBox(float X, float Y, float Width, float Height, float Score);

public record OrientedFaceDetection(
    float X,
    float Y,
    float Width,
    float Height,
    float Score,
    int UprightRotationDegrees);

public interface IFaceCropService
{
    FaceBoundingBox? DetectPrimaryFace(Image<Rgba32> image);
    IReadOnlyList<FaceBoundingBox> DetectAllFaces(Image<Rgba32> image, float scoreThreshold = 0.55f);
    IReadOnlyList<OrientedFaceDetection> DetectAllFacesMultiOrientation(Image<Rgba32> image, float scoreThreshold = 0.55f);
    Image<Rgba32> AutoOrientByFace(Image<Rgba32> image, out int appliedRotationDegrees);
    Rectangle CalculateCropBox(int imgWidth, int imgHeight, FaceBoundingBox? face, ProcessingOptions options);
    Image<Rgba32> CropToStudentIdFrame(Image<Rgba32> sourceImage, ProcessingOptions options);
}
