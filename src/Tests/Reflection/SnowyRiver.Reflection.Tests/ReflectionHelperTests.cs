namespace SnowyRiver.Reflection.Tests;

public sealed class ReflectionHelperTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AssemblyScanContinuesPastAnUnreadableCandidate(bool lockFile)
    {
        // The public scanner examines the application base directory. Each test owns a unique subdirectory.
        var scratch = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"reflection-test-{Guid.NewGuid():N}"));
        try
        {
            var candidate = Path.Combine(scratch.FullName, "unreadable-candidate.dll");
            using var fileLock = lockFile ? File.Open(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None) : null;
            if (fileLock is null)
                File.WriteAllBytes(candidate, [1, 2, 3]);
            else
                fileLock.Write([1, 2, 3]);

            var found = ReflectionHelper.GetAllReferencedAssemblies().ToArray();

            Assert.Contains(typeof(ReflectionHelper).Assembly, found);
            Assert.Contains(typeof(ReflectionHelperTests).Assembly, found);
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }
}
