using SixLabors.ImageSharp;

namespace StudentIdPhotoApp.Services;

public record ExtractedSheetPhoto(
    int Index,
    byte[] ImageBytes,
    int AppliedRotationDegrees,
    Rectangle SheetBounds,
    bool FaceDetected);

public interface ISheetSplitterService
{
    Task<IReadOnlyList<ExtractedSheetPhoto>> ExtractPhotosFromSheetAsync(
        byte[] sheetImageBytes,
        CancellationToken cancellationToken = default);
}
