#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;
using Xunit.v3;

[assembly: AssemblyFixture(typeof(SnowyRiver.Tests.Isolation.WorkingDirectoryFixture))]
[assembly: TestCollectionOrderer(typeof(SnowyRiver.Tests.Isolation.IsolationOrderer))]
[assembly: TestClassOrderer(typeof(SnowyRiver.Tests.Isolation.IsolationOrderer))]
[assembly: TestMethodOrderer(typeof(SnowyRiver.Tests.Isolation.IsolationOrderer))]
[assembly: TestCaseOrderer(typeof(SnowyRiver.Tests.Isolation.IsolationOrderer))]

namespace SnowyRiver.Tests.Isolation;

public sealed class WorkingDirectoryFixture : IDisposable
{
    private readonly string? _originalDirectory;
    private readonly string? _testDirectory;
    private readonly string? _report;

    public WorkingDirectoryFixture()
    {
        _testDirectory = Environment.GetEnvironmentVariable("SNOWYRIVER_TEST_WORKING_DIRECTORY");
        if (_testDirectory is null)
            return;

        _report = Environment.GetEnvironmentVariable("SNOWYRIVER_TEST_WORKING_DIRECTORY_REPORT")
            ?? throw new InvalidOperationException("The test working directory report path is required.");

        // The native runner switches to the assembly directory before starting its fixtures.
        if (Directory.EnumerateFileSystemEntries(_testDirectory).Any())
            throw new InvalidOperationException($"The test working directory is not empty: {_testDirectory}");

        _originalDirectory = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(_testDirectory);
    }

    public void Dispose()
    {
        if (_originalDirectory is null || _report is null)
            return;

        try
        {
            var currentDirectory = Directory.GetCurrentDirectory();
            if (!string.Equals(currentDirectory, _testDirectory, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"A test changed the working directory to {currentDirectory}.");

            File.WriteAllText(_report, currentDirectory);
        }
        finally
        {
            Directory.SetCurrentDirectory(_originalDirectory);
        }
    }
}

public sealed class IsolationOrderer : ITestCollectionOrderer, ITestClassOrderer, ITestMethodOrderer, ITestCaseOrderer
{
    private static readonly string? Order = Environment.GetEnvironmentVariable("SNOWYRIVER_TEST_ORDER");

    IReadOnlyCollection<T> ITestCollectionOrderer.OrderTestCollections<T>(IReadOnlyCollection<T> collections)
        => OrderTests(collections, collection => collection.UniqueID, DefaultTestCollectionOrderer.Instance.OrderTestCollections);

    IReadOnlyCollection<T?> ITestClassOrderer.OrderTestClasses<T>(IReadOnlyCollection<T?> classes) where T : default
        => OrderTests(classes, testClass => testClass?.UniqueID, DefaultTestClassOrderer.Instance.OrderTestClasses);

    IReadOnlyCollection<T?> ITestMethodOrderer.OrderTestMethods<T>(IReadOnlyCollection<T?> methods) where T : default
        => OrderTests(methods, method => method?.UniqueID, DefaultTestMethodOrderer.Instance.OrderTestMethods);

    IReadOnlyCollection<T> ITestCaseOrderer.OrderTestCases<T>(IReadOnlyCollection<T> cases)
        => OrderTests(cases, testCase => testCase.UniqueID, DefaultTestCaseOrderer.Instance.OrderTestCases);

    private static IReadOnlyCollection<T> OrderTests<T>(IReadOnlyCollection<T> tests, Func<T, string?> key,
        Func<IReadOnlyCollection<T>, IReadOnlyCollection<T>> defaultOrder)
        => Order switch
        {
            "forward" => tests.OrderBy(key, StringComparer.Ordinal).ToArray(),
            "reverse" => tests.OrderByDescending(key, StringComparer.Ordinal).ToArray(),
            _ => defaultOrder(tests),
        };
}
