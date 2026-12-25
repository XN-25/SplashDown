using SplashDown.Orchestration;

namespace SplashDown.Orchestration.Tests;

public class LocalFileLookupTests
{
    [Fact]
    public void Find_MatchesAllTokensCaseInsensitiveRecursivelyAndSortsNewestFirst()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "SplashDownLookup-" + Guid.NewGuid().ToString("N"));
        var nested = Path.Combine(root, "sub");
        Directory.CreateDirectory(nested);
        try
        {
            var older = Path.Combine(root, "Quarterly-Report-Draft.txt");
            var newer = Path.Combine(nested, "quarterly REPORT final.PDF");
            var unrelated = Path.Combine(root, "Quarterly-Budget.xlsx");
            File.WriteAllBytes(older, new byte[1024]);
            File.WriteAllBytes(newer, new byte[2048]);
            File.WriteAllBytes(unrelated, new byte[512]);
            var olderTime = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
            var newerTime = new DateTime(2026, 1, 3, 10, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(older, olderTime);
            File.SetLastWriteTimeUtc(newer, newerTime);
            var lookup = new LocalFileLookup(_ => root);

            var results = lookup.Find("documents", "quarterly report");

            Assert.Equal(2, results.Count);
            Assert.Equal("quarterly REPORT final.PDF", results[0].Name);
            Assert.Equal(newer, results[0].Path);
            Assert.Equal(2.0, results[0].SizeKb, 3);
            Assert.Equal(newerTime, results[0].ModifiedUtc);
            Assert.Equal("Quarterly-Report-Draft.txt", results[1].Name);
            Assert.Equal(1.0, results[1].SizeKb, 3);
            Assert.Equal(olderTime, results[1].ModifiedUtc);
            Assert.DoesNotContain(
                results,
                item => item.Name.Contains("Budget", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Find_ReturnsAtMostTenNewestMatches()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "SplashDownLookup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var baseTime = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
            for (var i = 0; i < 12; i++)
            {
                var path = Path.Combine(root, $"match-{i:00}.txt");
                File.WriteAllText(path, "x");
                File.SetLastWriteTimeUtc(path, baseTime.AddDays(i));
            }

            var lookup = new LocalFileLookup(_ => root);

            var results = lookup.Find("downloads", "match");

            Assert.Equal(LocalFileLookup.MaxResults, results.Count);
            Assert.Equal(
                new[] { "match-11.txt", "match-10.txt", "match-09.txt" },
                results.Take(3).Select(item => item.Name));
            Assert.Equal("match-02.txt", results[^1].Name);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Find_RespectsMaxScannedFilesCap()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "SplashDownLookup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            for (var i = 0; i < 5; i++)
            {
                File.WriteAllText(Path.Combine(root, $"cap-{i}.txt"), "x");
            }

            var lookup = new LocalFileLookup(_ => root, maxScannedFiles: 2);

            var results = lookup.Find("downloads", "cap");

            Assert.Equal(2, results.Count);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Find_RejectsDisallowedFolderAndEmptyQuery_WithoutResolvingRoot()
    {
        var resolverCalls = 0;
        var lookup = new LocalFileLookup(_ =>
        {
            resolverCalls++;
            return Path.GetTempPath();
        });

        Assert.Empty(lookup.Find("secrets", "report"));
        Assert.Empty(lookup.Find("../../../etc", "report"));
        Assert.Empty(lookup.Find("downloads", "   "));
        Assert.Equal(0, resolverCalls);
        Assert.True(LocalFileLookup.IsAllowedFolder("Downloads"));
        Assert.True(LocalFileLookup.IsAllowedFolder("documents"));
        Assert.True(LocalFileLookup.IsAllowedFolder("DESKTOP"));
        Assert.True(LocalFileLookup.IsAllowedFolder("pictures"));
        Assert.True(LocalFileLookup.IsAllowedFolder(null));
        Assert.False(LocalFileLookup.IsAllowedFolder("windows"));
    }

    [Fact]
    public void Find_MissingRootOrUnresolvableRoot_ReturnsEmpty()
    {
        var missing = Path.Combine(
            Path.GetTempPath(),
            "SplashDownLookup-Missing-" + Guid.NewGuid().ToString("N"));
        var lookup = new LocalFileLookup(_ => missing);
        Assert.Empty(lookup.Find("downloads", "report"));

        var throwing = new LocalFileLookup(_ => throw new IOException("boom"));
        Assert.Empty(throwing.Find("documents", "report"));
    }

    [Fact]
    public void Constructor_RejectsInvalidCapsAndBudgets()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new LocalFileLookup(maxScannedFiles: 0));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new LocalFileLookup(scanBudget: TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new LocalFileLookup(scanBudget: TimeSpan.FromSeconds(-1)));
    }
}
