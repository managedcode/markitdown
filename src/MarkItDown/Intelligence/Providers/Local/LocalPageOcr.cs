using ManagedCode.MimeTypes;
using PDFtoImage;
using PDFtoImage.Exceptions;
using RapidOcrNet;
using SkiaSharp;
using UglyToad.PdfPig;
using PdfRasterizer = PDFtoImage.Conversion;

namespace MarkItDown.Intelligence.Providers.Local;

/// <summary>Recognizes one upright raster image or one exact PDF page on the local CPU.</summary>
/// <remarks>Use one instance per recognition scope. Reads preserve the caller-owned seekable stream and its position.</remarks>
public sealed class LocalPageOcr : IDisposable
{
    private const int PdfRasterLongSide = 1800;
    private const int MaximumImageSide = 4096;
    private const int MaximumImagePixels = 8 * 1024 * 1024;
    private const int MaximumPdfPageImagePixels = 16 * 1024 * 1024;
    private const long MaximumInputBytes = 32 * 1024 * 1024;
    private const int MaximumTextCharacters = 32_000;
    private const int InferenceThreads = 1;
    private const string CyrillicRecognizer = "cyrillic_PP-OCRv5_rec_mobile.onnx";
    private const string CyrillicDictionary = "ppocrv5_cyrillic_dict.txt";

    private static readonly string? JpegMediaType = MimeHelper.GetMimeType(".jpg");
    private static readonly TimeSpan RecognitionDeadline = TimeSpan.FromSeconds(15);
    private static readonly RapidOcrOptions RecognitionOptions = RapidOcrOptions.Default with
    {
        DoAngle = false,
        RecMaxDegreeOfParallelism = InferenceThreads
    };

    private readonly Lazy<RapidOcr> recognizer;

    /// <summary>Creates a recognizer using the explicitly selected, packaged OCR profile.</summary>
    public LocalPageOcr(LocalPageOcrProfile profile = LocalPageOcrProfile.Latin)
    {
        if (profile is not (LocalPageOcrProfile.Latin or LocalPageOcrProfile.Cyrillic))
        {
            throw new ArgumentOutOfRangeException(nameof(profile));
        }

        recognizer = new Lazy<RapidOcr>(() => CreateRecognizer(profile));
    }

    /// <summary>Checks whether the given media type is supported for standalone raster input.</summary>
    public static bool SupportsRaster(string mediaType) =>
        string.Equals(mediaType, MimeHelper.PNG, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(mediaType, JpegMediaType, StringComparison.OrdinalIgnoreCase);

    /// <summary>Recognizes the requested one-based PDF page without rendering other pages.</summary>
    public async Task<string> ReadPdfPageAsync(Stream source, int pageNumber, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageNumber);
        ValidateInput(source);
        var position = source.Position;
        try
        {
            source.Position = 0;
            ValidatePdfImageBounds(source, pageNumber, cancellationToken);
            source.Position = 0;
            Index page = pageNumber - 1;
            // PDFtoImage targets the supported Windows, Linux and macOS desktop/server runtimes.
#pragma warning disable CA1416
            var size = PdfRasterizer.GetPageSize(source, page, leaveOpen: true);
            var longest = Math.Max(size.Width, size.Height);
            if (!double.IsFinite(longest) || size.Width <= 0 || size.Height <= 0)
            {
                throw new InvalidDataException("This PDF page has invalid dimensions.");
            }

            var width = Math.Max(1, (int)Math.Round(PdfRasterLongSide * (size.Width / (double)longest)));
            var height = Math.Max(1, (int)Math.Round(PdfRasterLongSide * (size.Height / (double)longest)));
            source.Position = 0;
            cancellationToken.ThrowIfCancellationRequested();
            using var raster = PdfRasterizer.ToImage(source, page, leaveOpen: true,
                options: new RenderOptions(Width: width, Height: height,
                    WithAnnotations: false, WithFormFill: false, WithAspectRatio: false));
#pragma warning restore CA1416
            return await RecognizeAsync(raster, cancellationToken).ConfigureAwait(false);
        }
        catch (PdfException exception)
        {
            throw new InvalidDataException("This PDF page cannot be rendered for OCR.", exception);
        }
        finally
        {
            source.Position = position;
        }
    }

    private static void ValidatePdfImageBounds(Stream source, int pageNumber, CancellationToken cancellationToken)
    {
        using var document = PdfDocument.Open(source);
        var page = document.GetPage(pageNumber);
        var samples = 0L;
        foreach (var image in page.GetImages())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (image.WidthInSamples is <= 0 or > MaximumImageSide ||
                image.HeightInSamples is <= 0 or > MaximumImageSide)
            {
                throw new InvalidDataException("This PDF page has an image outside the supported OCR dimensions.");
            }

            samples += (long)image.WidthInSamples * image.HeightInSamples;
            if (samples > MaximumPdfPageImagePixels)
            {
                throw new InvalidDataException("This PDF page exceeds the OCR image sample limit.");
            }
        }
    }

    /// <summary>Recognizes a single bounded PNG or JPEG with a matching declared media type.</summary>
    public async Task<string> ReadImageAsync(Stream source, string mediaType, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateInput(source);
        if (!SupportsRaster(mediaType))
        {
            throw new InvalidDataException("This image format is unavailable for local OCR.");
        }

        var position = source.Position;
        try
        {
            source.Position = 0;
            using var input = new SKManagedStream(source, disposeManagedStream: false);
            using var codec = SKCodec.Create(input) ?? throw new InvalidDataException("This image cannot be decoded.");
            var format = string.Equals(mediaType, MimeHelper.PNG, StringComparison.OrdinalIgnoreCase)
                ? SKEncodedImageFormat.Png
                : SKEncodedImageFormat.Jpeg;
            var info = codec.Info;
            if (codec.EncodedFormat != format)
            {
                throw new InvalidDataException("This image does not match its declared OCR media type.");
            }

            if (codec.FrameCount > 1 || info.Width is <= 0 or > MaximumImageSide ||
                info.Height is <= 0 or > MaximumImageSide || (long)info.Width * info.Height > MaximumImagePixels)
            {
                throw new InvalidDataException("This image is animated or outside the supported OCR dimensions.");
            }

            var decodeInfo = new SKImageInfo(info.Width, info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var decoded = new SKBitmap(decodeInfo);
            if (codec.GetPixels(decodeInfo, decoded.GetPixels()) != SKCodecResult.Success)
            {
                throw new InvalidDataException("This image cannot be decoded completely.");
            }

            using var raster = new SKBitmap(info.Width, info.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using (var canvas = new SKCanvas(raster))
            {
                canvas.Clear(SKColors.White);
                canvas.DrawBitmap(decoded, 0, 0, SKSamplingOptions.Default);
            }

            return await RecognizeAsync(raster, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            source.Position = position;
        }
    }

    private async Task<string> RecognizeAsync(SKBitmap bitmap, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RecognitionDeadline);
        var recognitionProgress = new RecognitionProgress();
        OcrResult result;
        try
        {
            result = await recognizer.Value.DetectAsync(bitmap, RecognitionOptions, recognitionProgress, deadline.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidDataException("Local OCR exceeded its recognition deadline.", exception);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var text = result.StrRes.Trim();
        // The SDK drops failed and low-confidence lines. Publish only a complete recognized page.
        if (recognitionProgress.Completed == 0 || recognitionProgress.Completed != recognitionProgress.Total ||
            result.TextBlocks.Length != recognitionProgress.Total || text.Length is 0 or > MaximumTextCharacters)
        {
            throw new InvalidDataException("This page did not produce complete, reliable OCR text.");
        }

        return text;
    }

    private static void ValidateInput(Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead || !source.CanSeek || source.Length is <= 0 or > MaximumInputBytes)
        {
            throw new InvalidDataException("Local OCR requires a bounded, seekable document stream.");
        }
    }

    private static RapidOcr CreateRecognizer(LocalPageOcrProfile profile)
    {
        var models = Path.Combine(AppContext.BaseDirectory, RapidOcr.ModelsFolderName, RapidOcr.ModelsVersion);
        var (model, dictionary) = profile == LocalPageOcrProfile.Cyrillic
            ? (CyrillicRecognizer, CyrillicDictionary)
            : (RapidOcr.DefaultRecModelPath, RapidOcr.DefaultKeysFilePath);
        var engine = new RapidOcr();
        try
        {
            engine.InitModels(
                Path.Combine(models, RapidOcr.DefaultDetModelPath),
                Path.Combine(models, RapidOcr.DefaultClsModelPath),
                Path.Combine(models, model),
                Path.Combine(models, dictionary),
                InferenceThreads);
            return engine;
        }
        catch
        {
            engine.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (recognizer.IsValueCreated)
        {
            recognizer.Value.Dispose();
        }
    }

    private sealed class RecognitionProgress : IProgress<(int Completed, int Total)>
    {
        public int Completed { get; private set; }
        public int Total { get; private set; }

        public void Report((int Completed, int Total) value)
        {
            Completed = value.Completed;
            Total = value.Total;
        }
    }
}
