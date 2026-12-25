using System.Diagnostics;

namespace SplashDown.Automation.Tests;

public class AppPathResolverTests
{
    private static AppPathResolver Resolver(
        Dictionary<string, string?> registry,
        params string[] existingFiles)
    {
        var files = new HashSet<string>(existingFiles, StringComparer.OrdinalIgnoreCase);
        return new AppPathResolver(
            exeName => registry.TryGetValue(exeName, out var value) ? value : null,
            path => files.Contains(path),
            Array.Empty<string>());
    }

    [Fact]
    public void TryResolve_OfficeAlias_MapsThroughAppPathsRegistry()
    {
        const string winword = @"C:\Program Files\Microsoft Office\root\Office16\WINWORD.EXE";
        var registry = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["WINWORD.EXE"] = winword
        };
        var resolver = Resolver(registry, winword);

        Assert.True(resolver.TryResolve("word", out var path));
        Assert.Equal(winword, path);

        Assert.True(resolver.TryResolve("WINWORD.EXE", out var direct));
        Assert.Equal(winword, direct);
    }

    [Fact]
    public void TryResolve_BareName_AppendsExeAndStripsQuotes()
    {
        const string excel = @"C:\Program Files\Microsoft Office\root\Office16\EXCEL.EXE";
        var registry = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["EXCEL.EXE"] = "\"" + excel + "\""
        };
        var resolver = Resolver(registry, excel);

        Assert.True(resolver.TryResolve("EXCEL", out var path));
        Assert.Equal(excel, path);
    }

    [Fact]
    public void TryResolve_MissingRegistryEntryOrMissingFile_ReturnsFalse()
    {
        const string missing = @"C:\Program Files\App\missing.exe";
        var registry = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["missing.exe"] = missing
        };
        var resolver = Resolver(registry);

        Assert.False(resolver.TryResolve("missing.exe", out var path));
        Assert.Equal(string.Empty, path);
        Assert.False(resolver.TryResolve("unknown", out _));
        Assert.False(resolver.TryResolve("   ", out _));
        Assert.False(resolver.TryResolve(null, out _));
    }

    [Fact]
    public void TryResolve_RejectsNonExeRelativeAndArgumentBearingRegistryValues()
    {
        var registry = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["script.exe"] = @"C:\Apps\script.cmd",
            ["relative.exe"] = @"Apps\relative.exe",
            ["withargs.exe"] = @"""C:\Apps\withargs.exe"" /q"
        };
        var resolver = Resolver(
            registry,
            @"C:\Apps\script.cmd",
            @"Apps\relative.exe",
            @"C:\Apps\withargs.exe");

        Assert.False(resolver.TryResolve("script.exe", out _));
        Assert.False(resolver.TryResolve("relative.exe", out _));
        Assert.False(resolver.TryResolve("withargs.exe", out _));
    }

    [Fact]
    public void TryResolve_RootedExistingExe_PassesThroughWithoutRegistry()
    {
        const string exe = @"C:\Apps\notepad.exe";
        var registryReads = 0;
        var resolver = new AppPathResolver(
            _ =>
            {
                registryReads++;
                return null;
            },
            path => string.Equals(path, exe, StringComparison.OrdinalIgnoreCase),
            Array.Empty<string>());

        Assert.True(resolver.TryResolve(exe, out var path));
        Assert.Equal(exe, path);
        Assert.Equal(0, registryReads);
        Assert.False(resolver.TryResolve(@"C:\Apps\missing.exe", out _));
    }

    [Fact]
    public async Task LaunchAsync_ResolvedAlias_UsesDirectStartAndDiscreteArguments()
    {
        const string winword = @"C:\Program Files\Microsoft Office\root\Office16\WINWORD.EXE";
        var resolver = Resolver(
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["WINWORD.EXE"] = winword
            },
            winword);
        var starts = new List<ProcessStartInfo>();
        var launcher = new DefaultProcessLauncher(
            resolver,
            info =>
            {
                starts.Add(info);
                return new Process();
            });

        var launched = await launcher.LaunchAsync("word", ["/q", "report.docx"]);

        Assert.True(launched);
        var info = Assert.Single(starts);
        Assert.Equal(winword, info.FileName);
        Assert.False(info.UseShellExecute);
        Assert.Equal(new[] { "/q", "report.docx" }, info.ArgumentList);
        Assert.Equal(string.Empty, info.Arguments);
    }

    [Fact]
    public async Task LaunchAsync_UnknownBareName_FallsBackToDirectStartWithoutShell()
    {
        var resolver = Resolver(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));
        var starts = new List<ProcessStartInfo>();
        var launcher = new DefaultProcessLauncher(
            resolver,
            info =>
            {
                starts.Add(info);
                return new Process();
            });

        await launcher.LaunchAsync("notepad.exe");

        var info = Assert.Single(starts);
        Assert.Equal("notepad.exe", info.FileName);
        Assert.False(info.UseShellExecute);
        Assert.Empty(info.ArgumentList);
    }

    [Theory]
    [InlineData("ms-settings:display")]
    [InlineData("https://example.com")]
    [InlineData("http://localhost:8080/path")]
    public async Task LaunchAsync_VettedProtocolUriWithoutArgs_UsesShellExecute(string uri)
    {
        var launcher = new DefaultProcessLauncher(
            Resolver(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)),
            info =>
            {
                Assert.Equal(uri, info.FileName);
                Assert.True(info.UseShellExecute);
                Assert.Empty(info.ArgumentList);
                return new Process();
            });

        Assert.True(await launcher.LaunchAsync(uri));
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData("https://example.com evil")]
    public async Task LaunchAsync_UnsafeOrInvalidUri_NeverUsesShellExecute(string uri)
    {
        var launcher = new DefaultProcessLauncher(
            Resolver(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)),
            info =>
            {
                Assert.Equal(uri, info.FileName);
                Assert.False(info.UseShellExecute);
                return new Process();
            });

        Assert.True(await launcher.LaunchAsync(uri));
    }

    [Fact]
    public async Task LaunchAsync_VettedUriWithArguments_DoesNotUseShellExecute()
    {
        var launcher = new DefaultProcessLauncher(
            Resolver(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)),
            info =>
            {
                Assert.False(info.UseShellExecute);
                Assert.Equal(new[] { "arg" }, info.ArgumentList);
                return new Process();
            });

        Assert.True(await launcher.LaunchAsync("https://example.com", ["arg"]));
    }

    [Fact]
    public async Task OpenFileAsync_UsesShellExecuteWithNoArguments()
    {
        var starts = new List<ProcessStartInfo>();
        var launcher = new DefaultProcessLauncher(
            Resolver(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)),
            info =>
            {
                starts.Add(info);
                return new Process();
            });
        const string path = @"C:\Users\Test\Documents\report.pdf";

        Assert.True(await launcher.OpenFileAsync(path));

        var info = Assert.Single(starts);
        Assert.Equal(path, info.FileName);
        Assert.True(info.UseShellExecute);
        Assert.Equal(string.Empty, info.Arguments);
        Assert.Empty(info.ArgumentList);
    }

    private static string CreateTempDirectory()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            "SplashDownTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of test-only temp directories.
        }
    }

    [Theory]
    [InlineData("ms teams")]
    [InlineData("teams")]
    [InlineData("Microsoft Teams")]
    [InlineData("ms-teams:")]
    [InlineData("ms-teams")]
    public void TryResolve_StartMenuShortcut_FindsMicrosoftTeamsLnk(string appName)
    {
        var root = CreateTempDirectory();
        try
        {
            var lnk = Path.Combine(root, "Microsoft Teams.lnk");
            File.WriteAllText(lnk, string.Empty);
            var resolver = new AppPathResolver(_ => null, _ => false, [root]);

            Assert.True(resolver.TryResolve(appName, out var resolved));
            Assert.Equal(Path.GetFullPath(lnk), resolved);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void TryResolve_NonAppProtocolForms_AreRejected()
    {
        var root = CreateTempDirectory();
        try
        {
            var lnk = Path.Combine(root, "Microsoft Teams.lnk");
            File.WriteAllText(lnk, string.Empty);
            var resolver = new AppPathResolver(_ => null, _ => false, [root]);

            Assert.False(resolver.TryResolve("http://example.com", out _));
            Assert.False(resolver.TryResolve("https://example.com", out _));
            Assert.False(resolver.TryResolve("ms-settings:display", out _));
            Assert.False(resolver.TryResolve("spotify:track:123", out _));
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Theory]
    [InlineData("vs code")]
    [InlineData("vscode")]
    public void TryResolve_StartMenuShortcut_FindsVisualStudioCodeLnk(string appName)
    {
        var root = CreateTempDirectory();
        try
        {
            var lnk = Path.Combine(root, "Visual Studio Code.lnk");
            File.WriteAllText(lnk, string.Empty);
            var resolver = new AppPathResolver(_ => null, _ => false, [root]);

            Assert.True(resolver.TryResolve(appName, out var resolved));
            Assert.Equal(Path.GetFullPath(lnk), resolved);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public void TryResolve_MsWordAlias_UsesWinwordAppPath()
    {
        const string winword = @"C:\Program Files\Microsoft Office\root\Office16\WINWORD.EXE";
        var resolver = new AppPathResolver(
            name => string.Equals(name, "WINWORD.EXE", StringComparison.OrdinalIgnoreCase)
                ? winword
                : null,
            path => string.Equals(path, winword, StringComparison.OrdinalIgnoreCase),
            Array.Empty<string>());

        Assert.True(resolver.TryResolve("ms word", out var resolved));
        Assert.Equal(winword, resolved);
    }

    [Fact]
    public void TryResolve_StartMenuShortcut_RejectsTraversalAndNonLnk()
    {
        var parent = CreateTempDirectory();
        try
        {
            var root = Path.Combine(parent, "Programs");
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(parent, "Teams.lnk"), string.Empty);
            File.WriteAllText(Path.Combine(root, "Microsoft Teams.lnk.txt"), string.Empty);
            File.WriteAllText(Path.Combine(root, "Microsoft Teams.exe"), string.Empty);
            var resolver = new AppPathResolver(_ => null, _ => false, [root]);

            Assert.False(resolver.TryResolve("Teams", out _));
            Assert.False(resolver.TryResolve("ms teams", out _));
            Assert.False(resolver.TryResolve(@"..\Teams.lnk", out _));
            Assert.False(resolver.TryResolve(Path.Combine(parent, "Teams.lnk"), out _));
        }
        finally
        {
            DeleteTempDirectory(parent);
        }
    }

    [Fact]
    public void TryResolve_StartMenuShortcut_Missing_ReturnsFalse()
    {
        var root = CreateTempDirectory();
        try
        {
            var resolver = new AppPathResolver(_ => null, _ => false, [root]);

            Assert.False(resolver.TryResolve("ms teams", out var resolved));
            Assert.Equal(string.Empty, resolved);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }

    [Fact]
    public async Task LaunchAsync_StartMenuShortcut_Lnk_UsesShellExecuteWithNoArguments()
    {
        var root = CreateTempDirectory();
        try
        {
            var lnk = Path.Combine(root, "Microsoft Teams.lnk");
            File.WriteAllText(lnk, string.Empty);
            var resolver = new AppPathResolver(_ => null, _ => false, [root]);
            var starts = new List<ProcessStartInfo>();
            var launcher = new DefaultProcessLauncher(
                resolver,
                info =>
                {
                    starts.Add(info);
                    return new Process();
                });

            Assert.True(await launcher.LaunchAsync("ms teams"));

            var info = Assert.Single(starts);
            Assert.Equal(Path.GetFullPath(lnk), info.FileName);
            Assert.True(info.UseShellExecute);
            Assert.Equal(string.Empty, info.Arguments);
            Assert.Empty(info.ArgumentList);
        }
        finally
        {
            DeleteTempDirectory(root);
        }
    }
}
