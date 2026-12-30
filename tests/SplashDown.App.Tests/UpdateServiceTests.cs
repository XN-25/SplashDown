using System.Collections.Generic;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using SplashDown.App;

namespace SplashDown.App.Tests;

public class UpdateServiceTests : IDisposable
{
    private readonly string _directory;

    public UpdateServiceTests()
    {
        _directory = Path.Combine(
            Path.GetTempPath(),
            "SplashDown.UpdateServiceTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private static string ValidHash() => new('a', 64);

    private static byte[] MakeManifestBytes(string version, string downloadUrl, string sha256, string notes = "Release notes")
    {
        var json =
            "{" +
            $"\"version\":\"{version}\"," +
            $"\"downloadUrl\":\"{downloadUrl}\"," +
            $"\"sha256\":\"{sha256}\"," +
            $"\"notes\":\"{notes}\"" +
            "}";
        return Encoding.UTF8.GetBytes(json);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CheckForUpdate_EmptyUrl_ReturnsNotConfigured_WithoutNetworkCall(string? url)
    {
        var called = false;
        var service = new UpdateService(
            (_, _) =>
            {
                called = true;
                return Task.FromResult(Array.Empty<byte>());
            },
            new Version(0, 1, 0));

        var result = await service.CheckForUpdateAsync(url, CancellationToken.None);

        Assert.Equal(UpdateCheckStatus.NotConfigured, result.Status);
        Assert.False(called);
    }

    [Theory]
    [InlineData("http://example.com/latest.json")]
    [InlineData("ftp://example.com/latest.json")]
    [InlineData("file:///C:/latest.json")]
    public async Task CheckForUpdate_HttpNonTlsUrl_FailsClosed(string url)
    {
        var called = false;
        var service = new UpdateService(
            (_, _) =>
            {
                called = true;
                return Task.FromResult(Array.Empty<byte>());
            },
            new Version(0, 1, 0));

        var result = await service.CheckForUpdateAsync(url, CancellationToken.None);

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Contains("HTTPS", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(called);
    }

    [Fact]
    public async Task CheckForUpdate_NotFound_ReturnsFriendlyMessage()
    {
        var service = new UpdateService(
            (_, _) => throw new HttpRequestException("Not Found", null, HttpStatusCode.NotFound),
            new Version(0, 1, 0));

        var result = await service.CheckForUpdateAsync(
            "https://example.com/latest.json",
            CancellationToken.None);

        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.Equal("No published update found yet.", result.Message);
    }

    [Fact]
    public async Task CheckForUpdate_NewerVersion_ReturnsUpdateAvailable()
    {
        var hash = ValidHash();
        var bytes = MakeManifestBytes(
            "0.2.0",
            "https://github.com/XN-25/SplashDown/releases/download/v0.2.0/SplashDown-v0.2.0-win-x64.zip",
            hash);
        var service = new UpdateService(
            (_, _) => Task.FromResult(bytes),
            new Version(0, 1, 0));

        var result = await service.CheckForUpdateAsync(
            "https://github.com/XN-25/SplashDown/releases/latest/download/latest.json",
            CancellationToken.None);

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.NotNull(result.Manifest);
        Assert.Equal("0.2.0", result.Manifest!.Version);
        Assert.Equal(hash, result.Manifest.Sha256);
    }

    [Fact]
    public async Task CheckForUpdateAsync_ParsesManifestWithUtf8Bom()
    {
        var hash = ValidHash();
        var json =
            "{" +
            $"\"version\":\"0.2.0\"," +
            $"\"downloadUrl\":\"https://github.com/XN-25/SplashDown/releases/download/v0.2.0/SplashDown-v0.2.0-win-x64.zip\"," +
            $"\"sha256\":\"{hash}\"," +
            $"\"notes\":\"Release notes\"" +
            "}";
        var bom = Encoding.UTF8.GetPreamble(); // 0xEF, 0xBB, 0xBF
        var bytes = bom.Concat(Encoding.UTF8.GetBytes(json)).ToArray();
        var service = new UpdateService(
            (_, _) => Task.FromResult(bytes),
            new Version(0, 1, 0));

        var result = await service.CheckForUpdateAsync(
            "https://github.com/XN-25/SplashDown/releases/latest/download/latest.json",
            CancellationToken.None);

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.NotNull(result.Manifest);
        Assert.Equal("0.2.0", result.Manifest!.Version);
        Assert.Equal(hash, result.Manifest.Sha256);
    }

    [Theory]
    [InlineData("0.1.0")]
    [InlineData("0.1.0.0")]
    [InlineData("0.0.9")]
    public async Task CheckForUpdate_SameOrOlderVersion_ReturnsUpToDate(string manifestVersion)
    {
        var bytes = MakeManifestBytes(
            manifestVersion,
            "https://github.com/XN-25/SplashDown/releases/download/v0.1.0/SplashDown-v0.1.0-win-x64.zip",
            ValidHash());
        var service = new UpdateService(
            (_, _) => Task.FromResult(bytes),
            new Version(0, 1, 0, 0));

        var result = await service.CheckForUpdateAsync(
            "https://github.com/XN-25/SplashDown/releases/latest/download/latest.json",
            CancellationToken.None);

        Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
        Assert.Null(result.Manifest);
    }

    [Fact]
    public async Task DownloadAndVerify_MatchingSha256_Succeeds()
    {
        var payload = Encoding.UTF8.GetBytes("fake-zip-payload-contents");
        var expectedHash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var manifest = new UpdateManifest(
            "0.2.0",
            "https://example.com/update.zip",
            expectedHash,
            "notes");
        var service = new UpdateService(
            (_, _) => Task.FromResult(payload),
            new Version(0, 1, 0));

        var downloadDir = Path.Combine(_directory, "downloads-ok");
        var result = await service.DownloadAndVerifyAsync(manifest, downloadDir, CancellationToken.None);

        Assert.True(result.Success);
        Assert.NotNull(result.FilePath);
        Assert.True(File.Exists(result.FilePath));
        Assert.Equal(payload, File.ReadAllBytes(result.FilePath!));
    }

    [Fact]
    public async Task DownloadAndVerify_MismatchedSha256_FailsAndDeletesFile()
    {
        var payload = Encoding.UTF8.GetBytes("tampered-zip-payload");
        var wrongHash = new string('0', 64);
        var manifest = new UpdateManifest(
            "0.2.0",
            "https://example.com/update.zip",
            wrongHash,
            "notes");
        var service = new UpdateService(
            (_, _) => Task.FromResult(payload),
            new Version(0, 1, 0));

        var downloadDir = Path.Combine(_directory, "downloads-bad");
        var result = await service.DownloadAndVerifyAsync(manifest, downloadDir, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("Update failed integrity check.", result.Message);
        Assert.Null(result.FilePath);
        Assert.True(Directory.Exists(downloadDir));
        Assert.Empty(Directory.GetFiles(downloadDir));
    }

    [Fact]
    public void ExtractSafely_ZipSlipEntry_IsRejected()
    {
        var zipPath = Path.Combine(_directory, "slip.zip");
        var stagingDir = Path.Combine(_directory, "staging");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("../evil.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("bad");
        }

        Assert.Throws<InvalidDataException>(() => UpdateService.ExtractSafely(zipPath, stagingDir));
        Assert.False(File.Exists(Path.Combine(_directory, "evil.txt")));
    }

    [Fact]
    public void BuildApplyUpdateStartInfo_UsesHiddenWindowStyle()
    {
        var startInfo = UpdateService.BuildApplyUpdateStartInfo("C:\\staging\\apply-update.ps1");

        Assert.Equal("powershell.exe", startInfo.FileName);
        Assert.Contains("-WindowStyle Hidden", startInfo.Arguments, StringComparison.Ordinal);
        Assert.Contains("-ExecutionPolicy Bypass", startInfo.Arguments, StringComparison.Ordinal);
        Assert.Contains("-File \"C:\\staging\\apply-update.ps1\"", startInfo.Arguments, StringComparison.Ordinal);
        Assert.True(startInfo.UseShellExecute);
        Assert.Equal(System.Diagnostics.ProcessWindowStyle.Hidden, startInfo.WindowStyle);
    }

    [Fact]
    public async Task DownloadAndVerifyAsync_ReportsProgressAndVerifiesSha256()
    {
        var payload = Encoding.UTF8.GetBytes("fake-zip-payload-contents");
        var expectedHash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var manifest = new UpdateManifest(
            "0.2.0",
            "https://example.com/update.zip",
            expectedHash,
            "notes");

        var reportedPercents = new List<int>();
        var service = new UpdateService(
            (_, _) => Task.FromResult(payload),
            new Version(0, 1, 0));

        var downloadDir = Path.Combine(_directory, "downloads-progress");
        var result = await service.DownloadAndVerifyAsync(
            manifest,
            downloadDir,
            CancellationToken.None,
            new Progress<int>(pct => reportedPercents.Add(pct)));

        Assert.True(result.Success);
        Assert.NotNull(result.FilePath);
        Assert.Equal(payload, File.ReadAllBytes(result.FilePath!));
        // Give the async Progress<T> callback time to run (no SyncContext in tests).
        await Task.Delay(50);
        Assert.Contains(100, reportedPercents);
    }
}
