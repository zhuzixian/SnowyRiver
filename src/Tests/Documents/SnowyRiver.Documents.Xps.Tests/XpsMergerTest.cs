using System.IO;

using System.IO.Compression;
using System.Threading;
using System.Xml.Linq;

namespace SnowyRiver.Documents.Xps.Tests;

public class XpsMergerTest
{
    [WpfFact]
    public void MergeRejectsAbsentOrEmptyStreams()
    {
        using var empty = new MemoryStream();
        Assert.Throws<ArgumentNullException>("sourceXpsStreams", () => XpsMerger.Merge((IEnumerable<MemoryStream>)null!));
        Assert.Throws<ArgumentException>("sourceXpsStreams", () => XpsMerger.Merge(Array.Empty<MemoryStream>()));
        Assert.Throws<ArgumentException>("sourceXpsStreams", () => XpsMerger.Merge([empty]));
    }

    [WpfFact]
    public async Task FailedMergePreservesInputPositionForRetry()
    {
        var token = TestContext.Current.CancellationToken;
        using var valid = new MemoryStream(await File.ReadAllBytesAsync(Path.Combine("Assets", "test1.xps"), token));
        using var malformed = new MemoryStream([1, 2, 3]);
        valid.Position = 19;
        malformed.Position = 1;

        Assert.NotNull(Record.Exception(() => { using var result = XpsMerger.Merge([valid, malformed]); }));
        Assert.Equal(19, valid.Position);
        Assert.Equal(1, malformed.Position);

        using var retry = XpsMerger.Merge([valid]);
        Assert.Equal(0, retry.Position);
        Assert.True(retry.Length > 0);
        Assert.Equal(19, valid.Position);
    }

    [WpfFact]
    public async Task ConcurrentFailedMergesCanRetryWithSharedOriginalStreams()
    {
        var token = TestContext.Current.CancellationToken;
        var first = await File.ReadAllBytesAsync(Path.Combine("Assets", "test1.xps"), token);
        var second = await File.ReadAllBytesAsync(Path.Combine("Assets", "test2.xps"), token);
        var padded = new byte[first.Length + 24];
        first.CopyTo(padded, 12);
        using var segment = new MemoryStream(padded, 12, first.Length, writable: false, publiclyVisible: true);
        using var hidden = new MemoryStream(second, writable: false);
        segment.Position = 19;
        hidden.Position = 37;

        const int workerCount = 4;
        const int roundsPerWorker = 6;
        using var start = new Barrier(workerCount);
        var workers = new Task[workerCount];
        for (var index = 0; index < workers.Length; index++)
        {
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            workers[index] = completed.Task;
            var thread = new Thread(() =>
            {
                try
                {
                    using var malformed = new MemoryStream([1, 2, 3]);
                    Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(10), token));
                    for (var round = 0; round < roundsPerWorker; round++)
                    {
                        token.ThrowIfCancellationRequested();
                        if (round % 2 == 0)
                        {
                            Assert.NotNull(Record.Exception(() => { using var failed = XpsMerger.Merge([segment, malformed]); }));
                        }
                        else
                        {
                            var injected = new IOException("Test input enumeration failure.");
                            IEnumerable<MemoryStream> InterruptedInputs()
                            {
                                yield return hidden;
                                throw injected;
                            }
                            Assert.Same(injected, Assert.Throws<IOException>(() => XpsMerger.Merge(InterruptedInputs())));
                        }

                        using var retry = XpsMerger.Merge([segment, hidden]);
                        Assert.Equal(0, retry.Position);
                        Assert.Equal(2, CountDocuments(retry));
                        Assert.Equal(19, segment.Position);
                        Assert.Equal(37, hidden.Position);
                    }
                    completed.SetResult();
                }
                catch (Exception exception)
                {
                    completed.SetException(exception);
                }
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        await Task.WhenAll(workers);
    }

    [WpfFact]
    public async Task MergedStreamCanBeCopiedFromItsInitialPosition()
    {
        var token = TestContext.Current.CancellationToken;
        using var source = new MemoryStream(await File.ReadAllBytesAsync(Path.Combine("Assets", "test1.xps"), token));
        using var merged = XpsMerger.Merge([source]);
        using var copied = new MemoryStream();
        Assert.Equal(0, merged.Position);
        await merged.CopyToAsync(copied, token);
        Assert.Equal(merged.Length, copied.Length);
        Assert.True(copied.Length > 0);
    }

    [WpfFact]
    public async Task TestMergeXpsBytes()
    {
        const string basePath = "Assets";
        var token = TestContext.Current.CancellationToken;
        var bytes1 = await File.ReadAllBytesAsync(Path.Combine(basePath, "test1.xps"), token);
        var bytes2 = await File.ReadAllBytesAsync(Path.Combine(basePath, "test2.xps"), token);
        var mergedBytes = XpsMerger.Merge([bytes1, bytes2]);
        Assert.NotNull(mergedBytes);
        using var merged = new MemoryStream(mergedBytes);
        Assert.Equal(2, CountDocuments(merged));
    }

    private static int CountDocuments(Stream stream)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        var sequence = Assert.Single(archive.Entries, entry => entry.Name.EndsWith(".fdseq", StringComparison.OrdinalIgnoreCase));
        using var sequenceStream = sequence.Open();
        var document = XDocument.Load(sequenceStream);
        XNamespace xps = "http://schemas.microsoft.com/xps/2005/06";
        return document.Root!.Elements(xps + "DocumentReference").Count();
    }
}
