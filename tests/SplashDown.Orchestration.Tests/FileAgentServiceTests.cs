using System.IO;
using SplashDown.Automation;
using SplashDown.Core.Interfaces;
using SplashDown.Orchestration;

namespace SplashDown.Orchestration.Tests;

public class FileAgentServiceTests
{
    private static string CreateTempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "s052c_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "downloads"));
        Directory.CreateDirectory(Path.Combine(root, "documents"));
        Directory.CreateDirectory(Path.Combine(root, "desktop"));
        Directory.CreateDirectory(Path.Combine(root, "pictures"));
        return root;
    }

    private static Func<string, string?> ResolverFor(string root)
    {
        return folder => folder?.ToLowerInvariant() switch
        {
            "downloads" => Path.Combine(root, "downloads"),
            "documents" => Path.Combine(root, "documents"),
            "desktop" => Path.Combine(root, "desktop"),
            "pictures" => Path.Combine(root, "pictures"),
            _ => null
        };
    }

    [Fact]
    public async Task OrganizeFlow_CreateFolderMoveRenameOpenPath()
    {
        var root = CreateTempRoot();
        try
        {
            var downloads = Path.Combine(root, "downloads");
            File.WriteAllText(Path.Combine(downloads, "report_1.txt"), "r1");
            File.WriteAllText(Path.Combine(downloads, "report_2.txt"), "r2");
            File.WriteAllText(Path.Combine(downloads, "notes_a.txt"), "n1");
            File.WriteAllText(Path.Combine(downloads, "photo.jpg"), "img");

            var launcher = new FakeProcessLauncher();
            var planner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Organized.", new[]
                {
                    new FileAgentOperation("create_folder", "downloads/sd_files", "", "", "", "", "", false),
                    new FileAgentOperation("move", "downloads/report_*", "downloads/sd_files", "", "", "", "", false),
                    new FileAgentOperation("move", "downloads/notes*", "downloads/sd_files", "", "", "", "", false),
                    new FileAgentOperation("rename", "downloads/photo.jpg", "", "archive_photo.jpg", "", "", "", false),
                    new FileAgentOperation("open_path", "downloads/sd_files", "", "", "", "", "", false)
                })
            });
            var service = new FileAgentService(planner, launcher, ResolverFor(root));

            var result = await service.RunAsync("organize downloads into sd_files", CancellationToken.None);

            Assert.True(result.Ok);
            Assert.Contains("sd_files", Directory.GetDirectories(downloads).Select(Path.GetFileName));
            Assert.True(File.Exists(Path.Combine(downloads, "sd_files", "report_1.txt")));
            Assert.True(File.Exists(Path.Combine(downloads, "sd_files", "report_2.txt")));
            Assert.True(File.Exists(Path.Combine(downloads, "sd_files", "notes_a.txt")));
            Assert.True(File.Exists(Path.Combine(downloads, "archive_photo.jpg")));
            Assert.False(File.Exists(Path.Combine(downloads, "photo.jpg")));
            Assert.Contains(Path.Combine(downloads, "sd_files"), result.OpenedPaths);
            Assert.Single(launcher.OpenedPaths);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task PlainTextFlow_ReadReplaceSaveAs()
    {
        var root = CreateTempRoot();
        try
        {
            var downloads = Path.Combine(root, "downloads");
            File.WriteAllText(Path.Combine(downloads, "source.txt"), "Hello world, hello again.");

            var planner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(false, "Reading.", new[]
                {
                    new FileAgentOperation("read_text", "downloads/source.txt", "", "", "", "", "", false)
                }),
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("replace_text", "downloads/source.txt", "downloads/result.txt", "", "hello", "hi", "", true)
                })
            });
            var service = new FileAgentService(planner, null, ResolverFor(root));

            var result = await service.RunAsync("replace hello with hi and save as result.txt", CancellationToken.None);

            Assert.True(result.Ok);
            Assert.True(File.Exists(Path.Combine(downloads, "result.txt")));
            var content = File.ReadAllText(Path.Combine(downloads, "result.txt"));
            Assert.Contains("hi", content);
            // "Hello" remains (capital H, not matched by case-sensitive replace)
            Assert.Contains("Hello", content);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task PreScan_PrioritizesSubdirectoriesAndSkipsNoise()
    {
        var root = CreateTempRoot();
        try
        {
            var downloads = Path.Combine(root, "downloads");
            Directory.CreateDirectory(Path.Combine(downloads, "sd_files"));
            File.WriteAllText(Path.Combine(downloads, "noise.dll"), "x");
            File.WriteAllText(Path.Combine(downloads, "noise.winmd"), "x");
            File.WriteAllText(Path.Combine(downloads, "noise.pri"), "x");
            File.WriteAllText(Path.Combine(downloads, "target.txt"), "x");

            string? capturedContext = null;
            var planner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", Array.Empty<FileAgentOperation>())
            }, ctx => capturedContext = ctx);
            var service = new FileAgentService(planner, null, ResolverFor(root));

            await service.RunAsync("organize downloads sd_files", CancellationToken.None);

            Assert.NotNull(capturedContext);
            Assert.Contains("sd_files", capturedContext);
            Assert.DoesNotContain("noise.dll", capturedContext);
            Assert.DoesNotContain("noise.winmd", capturedContext);
            Assert.DoesNotContain("noise.pri", capturedContext);
            Assert.Contains("target.txt", capturedContext);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("C:\\Windows\\System32\\cmd.exe")]
    [InlineData("downloads/../../secret.txt")]
    public async Task Sandbox_RejectsTraversalAndOutsidePaths(string path)
    {
        var root = CreateTempRoot();
        try
        {
            var planner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("write_text", path, "", "", "", "", "content", false)
                })
            });
            var service = new FileAgentService(planner, null, ResolverFor(root));

            var result = await service.RunAsync("write file", CancellationToken.None);

            Assert.False(result.Ok || result.Executed.Any(e => e.Contains("Wrote")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Sandbox_RejectsExecutableExtensions()
    {
        var root = CreateTempRoot();
        try
        {
            var planner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("write_text", "downloads/evil.exe", "", "", "", "", "content", false)
                })
            });
            var service = new FileAgentService(planner, null, ResolverFor(root));

            var result = await service.RunAsync("write exe", CancellationToken.None);

            Assert.DoesNotContain(result.Executed, e => e.Contains("Wrote"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task FailedOp_DoesNotReportSuccess()
    {
        var root = CreateTempRoot();
        try
        {
            var downloads = Path.Combine(root, "downloads");
            File.WriteAllText(Path.Combine(downloads, "existing.txt"), "old");

            var planner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("write_text", "downloads/existing.txt", "", "", "", "", "new", false)
                })
            });
            var service = new FileAgentService(planner, null, ResolverFor(root));

            var result = await service.RunAsync("write existing", CancellationToken.None);

            // overwrite=false on existing file should fail
            Assert.DoesNotContain(result.Executed, e => e.Contains("Wrote"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ReplaceText_OverwriteTrue_SucceedsOnExistingDestination()
    {
        var root = CreateTempRoot();
        try
        {
            var downloads = Path.Combine(root, "downloads");
            File.WriteAllText(Path.Combine(downloads, "src.txt"), "hello world");
            File.WriteAllText(Path.Combine(downloads, "dst.txt"), "old content");

            var planner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("replace_text", "downloads/src.txt", "downloads/dst.txt", "", "hello", "hi", "", true)
                })
            });
            var service = new FileAgentService(planner, null, ResolverFor(root));

            var result = await service.RunAsync("replace and save", CancellationToken.None);

            Assert.True(result.Ok);
            var content = File.ReadAllText(Path.Combine(downloads, "dst.txt"));
            Assert.Contains("hi", content);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}

internal sealed class FakeProcessLauncher : IProcessLauncher
{
    public List<string> OpenedPaths { get; } = new();

    public Task<bool> LaunchAsync(string appName) => Task.FromResult(true);

    public Task<bool> OpenFileAsync(string filePath)
    {
        OpenedPaths.Add(filePath);
        return Task.FromResult(true);
    }

    public Task<bool> LaunchAsync(string appName, IReadOnlyList<string> args) => Task.FromResult(true);
}

internal sealed class ScriptedFileAgentPlanner : IFileAgentPlanner
{
    private readonly Queue<FileAgentPlan> _plans;
    private readonly Action<string>? _contextCapture;

    public ScriptedFileAgentPlanner(IEnumerable<FileAgentPlan> plans, Action<string>? contextCapture = null)
    {
        _plans = new Queue<FileAgentPlan>(plans);
        _contextCapture = contextCapture;
    }

    public Task<FileAgentPlan?> PlanAsync(string task, string context, CancellationToken ct = default)
    {
        _contextCapture?.Invoke(context);
        return Task.FromResult<FileAgentPlan?>(_plans.Count > 0 ? _plans.Dequeue() : null);
    }
}