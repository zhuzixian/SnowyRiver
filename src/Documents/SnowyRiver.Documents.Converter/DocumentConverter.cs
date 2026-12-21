using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SnowyRiver.Documents.Converter.Abstractions;
using SnowyRiver.Documents.Converter.Engines;
using SnowyRiver.Documents.Converter.Model;

namespace SnowyRiver.Documents.Converter;

/// <summary>
/// 默认文档转换器实现。当前支持：
/// Word → PDF、Word → XPS、Excel → PDF、Excel → XPS。
/// </summary>
public sealed class DocumentConverter : IDocumentConverter
{
    public void Convert(string sourcePath, string targetPath, ConversionOptions? options = null)
    {
        if (string.IsNullOrEmpty(sourcePath)) throw new ArgumentNullException(nameof(sourcePath));
        if (string.IsNullOrEmpty(targetPath)) throw new ArgumentNullException(nameof(targetPath));

        ConvertFile(sourcePath, targetPath, options, CancellationToken.None).GetAwaiter().GetResult();
    }

    public void Convert(
        Stream source,
        DocFormat sourceFormat,
        Stream target,
        DocFormat targetFormat,
        ConversionOptions? options = null)
        => ConvertCore(source, sourceFormat, target, targetFormat, options, CancellationToken.None);

    public void Convert(
        Stream source,
        DocFormat sourceFormat,
        Stream target,
        DocFormat targetFormat,
        ConversionOptions? options,
        CancellationToken cancellationToken)
        => ConvertCore(source, sourceFormat, target, targetFormat, options, cancellationToken);

    internal void Convert(
        Stream source,
        DocFormat sourceFormat,
        Stream target,
        DocFormat targetFormat,
        ConversionOptions? options,
        string? sourceFileName)
        => ConvertCore(source, sourceFormat, target, targetFormat, options, CancellationToken.None, sourceFileName: sourceFileName);

    public Task ConvertAsync(
        Stream source,
        DocFormat sourceFormat,
        Stream target,
        DocFormat targetFormat,
        ConversionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (target is null) throw new ArgumentNullException(nameof(target));
        return Task.Run(() => ConvertCoreAsync(source, sourceFormat, target, targetFormat, options, cancellationToken,
                asyncInput: true),
            cancellationToken);
    }

    public Task ConvertAsync(
        string sourcePath,
        string targetPath,
        ConversionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(sourcePath)) throw new ArgumentNullException(nameof(sourcePath));
        if (string.IsNullOrEmpty(targetPath)) throw new ArgumentNullException(nameof(targetPath));
        return Task.Run(() => ConvertFile(sourcePath, targetPath, options, cancellationToken, asyncInput: true), cancellationToken);
    }

    private static async Task ConvertFile(string sourcePath, string targetPath, ConversionOptions? options,
        CancellationToken cancellationToken, bool asyncInput = false)
    {
        var sourceFormat = InferFormat(sourcePath);
        var targetFormat = InferFormat(targetPath);
        var destination = Path.GetFullPath(targetPath);
        var temporaryPath = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetRandomFileName());
        var ownsTemporaryFile = false;
        try
        {
            using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
                asyncInput ? FileOptions.Asynchronous | FileOptions.SequentialScan : FileOptions.None))
            using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write))
            {
                ownsTemporaryFile = true;
                await ConvertCoreAsync(source, sourceFormat, output, targetFormat, options, cancellationToken,
                    sourceFileName: sourcePath, privateOutput: true, asyncInput: asyncInput).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(destination))
                File.Replace(temporaryPath, destination, destinationBackupFileName: null);
            else
                File.Move(temporaryPath, destination);
            ownsTemporaryFile = false;
        }
        finally
        {
            if (ownsTemporaryFile)
                File.Delete(temporaryPath);
        }
    }

    public Task<ConversionResult> ConvertWithDiagnosticsAsync(
        Stream source,
        DocFormat sourceFormat,
        Stream target,
        DocFormat targetFormat,
        ConversionOptions? options = null,
        IProgress<ConversionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (target is null) throw new ArgumentNullException(nameof(target));
        return Task.Run(async () =>
        {
            var result = new ConversionResult();
            await ConvertCoreAsync(source, sourceFormat, target, targetFormat, options, cancellationToken, result,
                progress, asyncInput: true).ConfigureAwait(false);
            return result;
        }, cancellationToken);
    }

    public byte[] Convert(
        byte[] source,
        DocFormat sourceFormat,
        DocFormat targetFormat,
        ConversionOptions? options = null)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        using var sourceStream = new MemoryStream(source, writable: false);
        using var targetStream = new MemoryStream();
        Convert(sourceStream, sourceFormat, targetStream, targetFormat, options);
        return targetStream.ToArray();
    }

    public byte[] Convert(
        byte[] source,
        DocFormat sourceFormat,
        DocFormat targetFormat,
        ConversionOptions? options,
        CancellationToken cancellationToken)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        using var sourceStream = new MemoryStream(source, writable: false);
        using var targetStream = new MemoryStream();
        ConvertCore(sourceStream, sourceFormat, targetStream, targetFormat, options, cancellationToken, privateOutput: true);
        return targetStream.ToArray();
    }

    public Task<byte[]> ConvertAsync(
        byte[] source,
        DocFormat sourceFormat,
        DocFormat targetFormat,
        ConversionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        return Task.Run(() =>
        {
            using var sourceStream = new MemoryStream(source, writable: false);
            using var targetStream = new MemoryStream();
            ConvertCore(sourceStream, sourceFormat, targetStream, targetFormat, options, cancellationToken, privateOutput: true);
            return targetStream.ToArray();
        }, cancellationToken);
    }

    public Task<(byte[] data, ConversionResult diagnostics)> ConvertWithDiagnosticsAsync(
        byte[] source,
        DocFormat sourceFormat,
        DocFormat targetFormat,
        ConversionOptions? options = null,
        IProgress<ConversionProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        return Task.Run(() =>
        {
            using var sourceStream = new MemoryStream(source, writable: false);
            using var targetStream = new MemoryStream();
            var result = new ConversionResult();
            ConvertCore(sourceStream, sourceFormat, targetStream, targetFormat, options, cancellationToken, result, progress, privateOutput: true);
            return (targetStream.ToArray(), result);
        }, cancellationToken);
    }

    private static void ConvertCore(
        Stream source, DocFormat sourceFormat, Stream target, DocFormat targetFormat,
        ConversionOptions? options, CancellationToken cancellationToken, ConversionResult? result = null,
        IProgress<ConversionProgress>? progress = null, string? sourceFileName = null, bool privateOutput = false)
        => ConvertCoreAsync(source, sourceFormat, target, targetFormat, options, cancellationToken, result, progress,
            sourceFileName, privateOutput).GetAwaiter().GetResult();

    private static async Task ConvertCoreAsync(
        Stream source,
        DocFormat sourceFormat,
        Stream target,
        DocFormat targetFormat,
        ConversionOptions? options,
        CancellationToken cancellationToken,
        ConversionResult? result = null,
        IProgress<ConversionProgress>? progress = null,
        string? sourceFileName = null,
        bool privateOutput = false,
        bool asyncInput = false)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (target is null) throw new ArgumentNullException(nameof(target));
        var opt = options ?? new ConversionOptions();
        var log = opt.LoggerFactory?.CreateLogger("SnowyRiver.Documents.Converter.DocumentConverter");
        var diag = result?.Diagnostics;

        cancellationToken.ThrowIfCancellationRequested();
        // 集中字体注册（QuestPDF 全局注册即可，多次调用幂等：同名字体只注册一次。）
        TryRegisterFonts(opt, log, diag);

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new ConversionProgress { Stage = ConversionStage.Reading, Percent = 0.0, Message = sourceFormat.ToString() });
        cancellationToken.ThrowIfCancellationRequested();

        // The third-party document readers use synchronous, seekable I/O. Isolate them from caller streams.
        using var stagedInput = asyncInput && sourceFormat is (DocFormat.Word or DocFormat.Excel or DocFormat.PowerPoint) &&
            source.GetType() != typeof(MemoryStream)
            ? OpenTemporaryBuffer(FileOptions.Asynchronous)
            : null;
        if (stagedInput != null)
        {
            await source.CopyToAsync(stagedInput, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            stagedInput.Position = 0;
            source = stagedInput;
        }

        // 1) 源 → IR
        log?.LogDebug("Reading source as {SourceFormat}.", sourceFormat);
        IrDocument ir = sourceFormat switch
        {
            DocFormat.Word => WordReader.Read(source, opt, diag, cancellationToken, stagedInput != null),
            DocFormat.Excel => ExcelReader.Read(source, opt, diag, sourceFileName, cancellationToken),
            DocFormat.PowerPoint => PowerPointReader.Read(source, opt, diag, cancellationToken, stagedInput != null),
            _ => throw new NotSupportedException($"暂不支持从 {sourceFormat} 读取，仅支持 Word / Excel / PowerPoint 作为源。"),
        };
        if (result != null) result.SourceBlockCount = ir.Blocks.Count;

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new ConversionProgress { Stage = ConversionStage.Rendering, Percent = 0.5, Message = targetFormat.ToString() });
        cancellationToken.ThrowIfCancellationRequested();

        // 2) IR → 目标
        log?.LogDebug("Rendering IR as {TargetFormat}.", targetFormat);
        switch (targetFormat)
        {
            case DocFormat.Pdf:
                if (!privateOutput && cancellationToken.CanBeCanceled)
                {
                    using var staged = OpenTemporaryBuffer();
                    PdfRenderer.Render(ir, staged, opt, diag, cancellationToken);
                    staged.Position = 0;
                    cancellationToken.ThrowIfCancellationRequested();
                    // The target can be a forward-only stream. Once copying starts, finish the commit.
                    staged.CopyTo(target);
                }
                else
                {
                    PdfRenderer.Render(ir, target, opt, diag, cancellationToken);
                }
                break;
            case DocFormat.Xps:
                {
#if SR_WINDOWS
                    if (opt.UseDirectXps)
                    {
                        XpsRenderer.RenderIrToXps(ir, target, opt, cancellationToken, excelLayout: sourceFormat == DocFormat.Excel);
                    }
                    else
                    {
                        using var pdfMem = new MemoryStream();
                        PdfRenderer.Render(ir, pdfMem, opt, diag, cancellationToken);
                        pdfMem.Position = 0;
                        cancellationToken.ThrowIfCancellationRequested();
                        XpsRenderer.RenderPdfToXps(pdfMem, target, opt, cancellationToken);
                    }
                    break;
#else
                    throw new PlatformNotSupportedException(
                        "XPS 输出当前仅在 Windows TFM (net11.0-windows) 下可用，请改用 net11.0-windows 目标或选择 PDF 输出。");
#endif
                }
            default:
                throw new NotSupportedException($"暂不支持目标格式 {targetFormat}，仅支持 PDF / XPS。");
        }

        if (privateOutput) cancellationToken.ThrowIfCancellationRequested();
        try
        {
            progress?.Report(new ConversionProgress { Stage = ConversionStage.Finalizing, Percent = 1.0 });
        }
        catch (Exception ex)
        {
            // Completion progress is observational. The target has already been committed.
            diag?.Warn(DiagCodes.COMPLETION_PROGRESS_FAIL, ex.Message, stage: DiagnosticStage.Finalizing);
        }
    }

    private static FileStream OpenTemporaryBuffer(FileOptions options = FileOptions.None)
        => new(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 81920, options | FileOptions.DeleteOnClose | FileOptions.SequentialScan);

    internal static void CopyInput(Stream source, Stream buffer, CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled)
        {
            source.CopyTo(buffer);
            return;
        }

        var bytes = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int count = source.Read(bytes, 0, bytes.Length);
                if (count == 0) break;
                buffer.Write(bytes, 0, count);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static void TryRegisterFonts(ConversionOptions opt, ILogger? log, ConversionDiagnostics? diag)
    {
        // 第十轮：先扫描宿主系统字体并补全 CJK 回退链；再注册显式注入的字体。
        Engines.FontRegistry.EnsureRegistered(opt, log, diag);
        try
        {
            foreach (var bytes in opt.EmbeddedFontStreams)
            {
                if (bytes is null || bytes.Length == 0) continue;
                using var ms = new MemoryStream(bytes, writable: false);
                QuestPDF.Drawing.FontManager.RegisterFontFromStream(ms);
            }
            foreach (var path in opt.EmbeddedFontPaths)
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                QuestPDF.Drawing.FontManager.RegisterFontFromStream(fs);
            }
        }
        catch (Exception ex)
        {
            log?.LogWarning(ex, "Failed to register embedded fonts.");
            diag?.Warn("FONT_REGISTER_FAIL", $"嵌入字体注册失败：{ex.Message}");
        }
    }

    private static DocFormat InferFormat(string path)
    {
        var ext = Path.GetExtension(path)?.ToLowerInvariant();
        return ext switch
        {
            ".docx" => DocFormat.Word,
            ".xlsx" => DocFormat.Excel,
            ".pptx" => DocFormat.PowerPoint,
            ".pdf" => DocFormat.Pdf,
            ".xps" => DocFormat.Xps,
            _ => throw new NotSupportedException($"无法根据扩展名推断格式：{ext}"),
        };
    }
}
