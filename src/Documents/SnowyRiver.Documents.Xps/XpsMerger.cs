using System.IO;
using System.IO.Packaging;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Xps.Packaging;

namespace SnowyRiver.Documents.Xps;

public static class XpsMerger
{
    public static byte[]? Merge(IEnumerable<byte[]?>? sourceXpsBytes)
    {
        if (sourceXpsBytes == null)
        {
            return null;
        }

        var memoryStreams = sourceXpsBytes
            .Where(x => x is { Length: > 0 })
            .Select(bytes => new MemoryStream(bytes!, 0, bytes!.Length, writable: false, publiclyVisible: true))
            .ToArray();
        if (memoryStreams.Length == 0)
        {
            throw new ArgumentException("源文档字节数组列表不能为空。", nameof(sourceXpsBytes));
        }
        try
        {
            using var mergedStream = Merge(memoryStreams);
            return mergedStream.ToArray();
        }
        finally
        {
            foreach (var stream in memoryStreams)
                stream.Dispose();
        }
    }

    public static MemoryStream Merge(IEnumerable<MemoryStream> sourceXpsStreams)
    {
        ArgumentNullException.ThrowIfNull(sourceXpsStreams);

        var mergedStream = new MemoryStream();
        try
        {
            WriteMergedDocument(sourceXpsStreams, mergedStream);
            mergedStream.Position = 0;
            return mergedStream;
        }
        catch
        {
            mergedStream.Dispose();
            throw;
        }
    }

    private static void WriteMergedDocument(IEnumerable<MemoryStream> sourceXpsStreams, MemoryStream mergedStream)
    {
        var sourceUriAddedToStore = new List<Uri>();
        var sourcePackages = new List<Package>();
        var sourceDocument = new List<XpsDocument>();
        var sourceViews = new List<MemoryStream>();
        var targetPackageUriPath = $"memory://target_{Guid.NewGuid()}.xps";
        var targetPackageUri = new Uri(targetPackageUriPath);
        using var targetPackage = Package.Open(mergedStream, FileMode.Create, FileAccess.ReadWrite);
        using var mergedXpsDoc = new XpsDocument(targetPackage, CompressionOption.Maximum, targetPackageUriPath);
        try
        {
            PackageStore.AddPackage(targetPackageUri, targetPackage);

            var documentSequence = new FixedDocumentSequence();

            foreach (var sourceStream in sourceXpsStreams)
            {
                if (sourceStream.Length == 0)
                    continue;

                // Each package has its own read cursor, including when the same input is merged concurrently.
                var sourceView = sourceStream.TryGetBuffer(out var bytes)
                    ? new MemoryStream(bytes.Array!, bytes.Offset, bytes.Count, writable: false)
                    : new MemoryStream(sourceStream.ToArray(), writable: false);
                sourceViews.Add(sourceView);

                // 为每个源文档创建唯一的URI
                var sourcePackageUriPath = $"memory://source_{Guid.NewGuid()}.xps";
                var sourcePackageUri = new Uri(sourcePackageUriPath);
                var sourcePackage = Package.Open(sourceView, FileMode.Open, FileAccess.Read);
                sourcePackages.Add(sourcePackage);
                var sourceXpsDoc = new XpsDocument(sourcePackage, CompressionOption.Normal, sourcePackageUriPath);
                sourceDocument.Add(sourceXpsDoc);
                PackageStore.AddPackage(sourcePackageUri, sourcePackage);
                sourceUriAddedToStore.Add(sourcePackageUri);
                var sourceSequence = sourceXpsDoc.GetFixedDocumentSequence();
                if (sourceSequence != null)
                {
                    // 复制文档引用
                    foreach (var sourceDocumentReference in sourceSequence.References)
                    {
                        var targetDocumentReference = new DocumentReference
                        {
                            Source = sourceDocumentReference.Source
                        };
                        // 设置BaseUri以确保资源解析正确
                        ((IUriContext)targetDocumentReference).BaseUri = ((IUriContext)sourceDocumentReference).BaseUri;
                        documentSequence.References.Add(targetDocumentReference);
                    }
                }
            }

            if (documentSequence.References.Count == 0)
                throw new ArgumentException("源文档流中没有可合并的 XPS 文档。", nameof(sourceXpsStreams));

            var xpsWriter = XpsDocument.CreateXpsDocumentWriter(mergedXpsDoc);
            xpsWriter.Write(documentSequence);
        }
        finally
        {
            PackageStore.RemovePackage(targetPackageUri);
            foreach (var sourceUri in sourceUriAddedToStore)
            {
                PackageStore.RemovePackage(sourceUri);
            }

            foreach (var document in sourceDocument)
            {
                document.Close();
            }

            foreach (var package in sourcePackages)
            {
                package.Close();
            }

            foreach (var view in sourceViews)
            {
                view.Dispose();
            }
        }
    }
}
