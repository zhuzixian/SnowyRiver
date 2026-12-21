using System.IO;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using SnowyRiver.Documents.Converter;
using SnowyRiver.Documents.Converter.Abstractions;

namespace SnowyRiver.Documents.Converter.Tests;

public class WordToPdfTests
{
    [Fact]
    public void Convert_SimpleDocx_To_Pdf_Should_Produce_NonEmpty_Stream()
    {
        using var docxStream = BuildSimpleDocx();
        using var pdfStream = new MemoryStream();

        var converter = new DocumentConverter();
        converter.Convert(docxStream, DocFormat.Word, pdfStream, DocFormat.Pdf,
            options: null, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(pdfStream.Length > 0, "PDF 输出应非空");

        // PDF 文件以 %PDF- 开头
        var bytes = pdfStream.ToArray();
        Assert.Equal((byte)'%', bytes[0]);
        Assert.Equal((byte)'P', bytes[1]);
        Assert.Equal((byte)'D', bytes[2]);
        Assert.Equal((byte)'F', bytes[3]);
    }

    [Fact]
    public void EveryConversionReceivesSystemFontFallbacks()
    {
        var converter = new DocumentConverter();
        var firstOptions = new ConversionOptions { EnableSystemFontScan = true };
        var secondOptions = new ConversionOptions { EnableSystemFontScan = true };
        secondOptions.FallbackFontFamilies.Insert(0, "noto sans cjk sc");

        foreach (var options in new[] { firstOptions, secondOptions })
        {
            using var docx = BuildSimpleDocx();
            using var pdf = new MemoryStream();
            converter.Convert(docx, DocFormat.Word, pdf, DocFormat.Pdf,
                options, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Contains("Source Han Sans SC", options.FallbackFontFamilies);
        }

        Assert.Equal("noto sans cjk sc", secondOptions.FallbackFontFamilies[0]);
        Assert.Single(secondOptions.FallbackFontFamilies,
            family => string.Equals(family, "Noto Sans CJK SC", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CancellationAtRenderingStopsTheConversionBeforeWriting()
    {
        using var source = BuildSimpleDocx();
        using var target = new MemoryStream();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var progress = new CallbackProgress(value =>
        {
            if (value.Stage == ConversionStage.Rendering) cancellation.Cancel();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DocumentConverter().ConvertWithDiagnosticsAsync(
            source, DocFormat.Word, target, DocFormat.Pdf, progress: progress, cancellationToken: cancellation.Token));
        Assert.Equal(0, target.Length);
    }

    [Fact]
    public async Task CancellationDuringOutputIsReportedAfterRendering()
    {
        using var source = BuildSimpleDocx();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var target = new CancelAfterWriteStream(cancellation);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new DocumentConverter().ConvertWithDiagnosticsAsync(
            source, DocFormat.Word, target, DocFormat.Pdf, cancellationToken: cancellation.Token));
        Assert.True(target.Length > 0);
    }

    private sealed class CancelAfterWriteStream(CancellationTokenSource cancellation) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            base.Write(buffer, offset, count);
            cancellation.Cancel();
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            base.Write(buffer);
            cancellation.Cancel();
        }
    }

    private sealed class CallbackProgress(Action<ConversionProgress> callback) : IProgress<ConversionProgress>
    {
        public void Report(ConversionProgress value) => callback(value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedFileConversionPreservesExistingOutput(bool useAsync)
    {
        var directory = Directory.CreateTempSubdirectory("SnowyRiver-");
        var sourcePath = Path.Combine(directory.FullName, "invalid.docx");
        var targetPath = Path.Combine(directory.FullName, "existing.pdf");
        var cancellationToken = TestContext.Current.CancellationToken;
        try
        {
            await File.WriteAllTextAsync(sourcePath, "invalid document", cancellationToken);
            await File.WriteAllTextAsync(targetPath, "previous output", cancellationToken);
            var converter = new DocumentConverter();

            if (useAsync)
                await Assert.ThrowsAsync<FileFormatException>(() =>
                    converter.ConvertAsync(sourcePath, targetPath, cancellationToken: cancellationToken));
            else
                Assert.Throws<FileFormatException>(() => converter.Convert(sourcePath, targetPath));

            Assert.Equal("previous output", await File.ReadAllTextAsync(targetPath, cancellationToken));
            Assert.Equal(2, directory.EnumerateFiles().Count());
        }
        finally
        {
            File.Delete(sourcePath);
            File.Delete(targetPath);
            directory.Delete();
        }
    }

    private static MemoryStream BuildSimpleDocx()
    {
        var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document, autoSave: true))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new Document(
                new Body(
                    new Paragraph(
                        new ParagraphProperties(
                            new ParagraphStyleId { Val = "Heading1" }),
                        new Run(new Text("测试标题"))),
                    new Paragraph(
                        new ParagraphProperties(
                            new Indentation { FirstLine = "420" },
                            new SpacingBetweenLines { Before = "120", After = "120" }),
                        new Run(new Text("第一段正文，包含中文与 English 混排。"))),
                    new Paragraph(
                        new Run(new Text("第二段，"),
                                new RunProperties(new Bold())),
                        new Run(new RunProperties(new Bold()), new Text("加粗部分"))),
                    new SectionProperties(
                        new PageSize { Width = 11906, Height = 16838 },
                        new PageMargin { Top = 1440, Bottom = 1440, Left = 1440, Right = 1440 })
                ));
        }
        ms.Position = 0;
        return ms;
    }
}
