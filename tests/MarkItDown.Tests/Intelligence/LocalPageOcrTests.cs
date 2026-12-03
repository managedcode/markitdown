using ManagedCode.MimeTypes;
using MarkItDown.Intelligence.Providers.Local;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace MarkItDown.Tests;

public sealed class LocalPageOcrTests
{
    [Fact]
    public async Task ReadsUkrainianRasterAndExactScannedPageWithTheExplicitCyrillicProfile()
    {
        const string expected = "Українська інструкція";
        var imagePath = TestAssetLoader.GetAssetPath(TestAssetCatalog.CyrillicOcrReferencePng);
        var pdf = Path.Combine(AppContext.BaseDirectory, $"local-cyrillic-page-ocr-{Guid.NewGuid():N}.pdf");
        try
        {
            using (var bitmap = SKBitmap.Decode(imagePath))
            using (var output = File.Create(pdf))
            using (var writer = SKDocument.CreatePdf(output))
            {
                writer.BeginPage(bitmap.Width, bitmap.Height);
                writer.EndPage();
                var scanned = writer.BeginPage(bitmap.Width, bitmap.Height);
                scanned.DrawBitmap(bitmap, 0, 0, SKSamplingOptions.Default);
                writer.EndPage();
                writer.Close();
            }

            using (var document = PdfDocument.Open(pdf))
            {
                Assert.True(string.IsNullOrWhiteSpace(document.GetPage(2).Text));
                Assert.Single(document.GetPage(2).GetImages());
            }

            using var ocr = new LocalPageOcr(LocalPageOcrProfile.Cyrillic);
            await using var raster = File.OpenRead(imagePath);
            Assert.Equal(expected, await ocr.ReadImageAsync(raster, MimeHelper.PNG));

            await using var scannedPdf = File.OpenRead(pdf);
            Assert.Equal(expected, await ocr.ReadPdfPageAsync(scannedPdf, 2));
            await Assert.ThrowsAsync<InvalidDataException>(() => ocr.ReadPdfPageAsync(scannedPdf, 1));
        }
        finally
        {
            File.Delete(pdf);
        }
    }

    [Fact]
    public async Task ReadsTheOriginalRasterAndOnlyTheRequestedScannedPdfPage()
    {
        const string phrase = "primary color";
        const string firstPage = "First page contains only an unrelated text layer.";
        var jpeg = TestAssetLoader.GetAssetPath(TestAssetCatalog.LlmWorkflowJpg);
        var pdf = Path.Combine(AppContext.BaseDirectory, $"local-page-ocr-{Guid.NewGuid():N}.pdf");
        try
        {
            using (var bitmap = SKBitmap.Decode(jpeg))
            using (var source = File.OpenRead(jpeg))
            using (var writer = new PdfDocumentBuilder())
            {
                var font = writer.AddStandard14Font(Standard14Font.Helvetica);
                writer.AddPage(bitmap.Width, bitmap.Height).AddText(firstPage, 24, new PdfPoint(60, 110), font);
                writer.AddPage(bitmap.Width, bitmap.Height).AddJpeg(source, new PdfRectangle(0, 0, bitmap.Width, bitmap.Height));
                await File.WriteAllBytesAsync(pdf, writer.Build());
            }

            using (var document = PdfDocument.Open(pdf))
            {
                Assert.Contains(firstPage, document.GetPage(1).Text, StringComparison.Ordinal);
                Assert.True(string.IsNullOrWhiteSpace(document.GetPage(2).Text));
                Assert.Single(document.GetPage(2).GetImages());
            }

            using var ocr = new LocalPageOcr();
            await using var image = File.OpenRead(jpeg);
            var imageText = await ocr.ReadImageAsync(image, MimeHelper.GetMimeType(jpeg)!);
            Assert.Contains(phrase, imageText, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, image.Position);

            await using var scannedPdf = File.OpenRead(pdf);
            var pageText = await ocr.ReadPdfPageAsync(scannedPdf, 2);
            Assert.Contains(phrase, pageText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(firstPage, pageText, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, scannedPdf.Position);
            await Assert.ThrowsAsync<InvalidDataException>(() => ocr.ReadImageAsync(image, MimeHelper.PNG));
        }
        finally
        {
            File.Delete(pdf);
        }
    }
}
