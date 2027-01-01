using System.IO;
using System.IO.Compression;
using System.Text;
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

    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAC0lEQVR4nGNgAAIAAAUAAXpeqz8AAAAASUVORK5CYII=");

    private static void WriteZip(string path, params (string Name, string Content)[] entries)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var entry = zip.CreateEntry(name);
            using var stream = entry.Open();
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.Write(content);
        }
    }

    private static string ReadZipEntry(string path, string entryName)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry(entryName);
        Assert.NotNull(entry);
        using var stream = entry!.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    [Fact]
    public async Task DocxFlow_WriteEmbedsPhotoReadsReplacesSaveAsAndInPlace()
    {
        var root = CreateTempRoot();
        try
        {
            var pictures = Path.Combine(root, "pictures");
            var documents = Path.Combine(root, "documents");
            File.WriteAllBytes(Path.Combine(pictures, "photo.png"), OnePixelPng);

            var planner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("write_file", "documents/report.docx", "pictures/photo.png", "", "", "", "# Heading\nHello World\n\nBody text", false),
                    new FileAgentOperation("read_text", "documents/report.docx", "", "", "", "", "", false),
                    new FileAgentOperation("replace_text", "documents/report.docx", "documents/report_copy.docx", "", "World", "There", "", false),
                    new FileAgentOperation("replace_text", "documents/report_copy.docx", "", "", "There", "Universe", "", false),
                    new FileAgentOperation("read_text", "documents/report_copy.docx", "", "", "", "", "", false)
                })
            });
            var service = new FileAgentService(planner, null, ResolverFor(root));

            var result = await service.RunAsync("create docx with photo, then replace text", CancellationToken.None);

            Assert.True(result.Ok);
            Assert.Equal(5, result.Executed.Count);
            var reportPath = Path.Combine(documents, "report.docx");
            var copyPath = Path.Combine(documents, "report_copy.docx");
            Assert.True(File.Exists(reportPath));
            Assert.True(File.Exists(copyPath));

            Assert.Contains("Wrote DOCX", result.Executed[0]);
            Assert.Contains("Hello World", result.Executed[1]);
            Assert.Contains("Heading", result.Executed[1]);
            Assert.Contains("Replaced 1 occurrence(s)", result.Executed[2]);
            Assert.Contains("report_copy.docx", result.Executed[2]);
            Assert.Contains("Replaced 1 occurrence(s)", result.Executed[3]);
            Assert.Contains("Universe", result.Executed[4]);
            Assert.DoesNotContain("There", result.Executed[4]);

            using (var zip = ZipFile.OpenRead(reportPath))
            {
                var names = zip.Entries.Select(e => e.FullName).ToList();
                Assert.Contains("[Content_Types].xml", names);
                Assert.Contains("_rels/.rels", names);
                Assert.Contains("word/document.xml", names);
                Assert.Contains("word/_rels/document.xml.rels", names);
                Assert.Contains("word/media/image1.png", names);
                Assert.Contains("word/styles.xml", names);
            }

            var documentXml = ReadZipEntry(reportPath, "word/document.xml");
            Assert.Contains("Hello World", documentXml);
            Assert.Contains("r:embed=\"rId2\"", documentXml);
            Assert.Contains("<wp:extent cx=\"5486400\" cy=\"5486400\"/>", documentXml);
            var rels = ReadZipEntry(reportPath, "word/_rels/document.xml.rels");
            Assert.Contains("media/image1.png", rels);

            var copyDocumentXml = ReadZipEntry(copyPath, "word/document.xml");
            Assert.Contains("Universe", copyDocumentXml);
            Assert.DoesNotContain("There", copyDocumentXml);
            Assert.DoesNotContain("World", copyDocumentXml);
            using (var copyZip = ZipFile.OpenRead(copyPath))
            {
                Assert.NotNull(copyZip.GetEntry("word/media/image1.png"));
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task DocxGuards_RejectOverwriteBadPhotoDestinationAndInvalidReplace()
    {
        var root = CreateTempRoot();
        try
        {
            var pictures = Path.Combine(root, "pictures");
            var documents = Path.Combine(root, "documents");
            var existingPath = Path.Combine(documents, "existing.docx");
            var realPath = Path.Combine(documents, "real.docx");
            var takenPath = Path.Combine(documents, "taken.docx");
            File.WriteAllText(existingPath, "sentinel");
            File.WriteAllText(takenPath, "keep");
            File.WriteAllText(Path.Combine(pictures, "not_a_photo.txt"), "x");
            OfficeDocumentHelper.WriteDocx(realPath, "Hello World");

            var planner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("write_file", "documents/existing.docx", "", "", "", "", "overwrite attempt", false),
                    new FileAgentOperation("write_file", "documents/bad_photo.docx", "../outside.png", "", "", "", "body", true),
                    new FileAgentOperation("write_file", "documents/missing_photo.docx", "pictures/nope.png", "", "", "", "body", true),
                    new FileAgentOperation("write_file", "documents/bad_ext.docx", "pictures/not_a_photo.txt", "", "", "", "body", true),
                    new FileAgentOperation("replace_text", "documents/real.docx", "../outside.docx", "", "Hello", "Hi", "", true),
                    new FileAgentOperation("replace_text", "documents/real.docx", "", "", "", "Hi", "", true),
                    new FileAgentOperation("replace_text", "documents/real.docx", "documents/taken.docx", "", "Hello", "Hi", "", false),
                    new FileAgentOperation("replace_text", "documents/real.docx", "", "", "Nope", "Hi", "", false)
                })
            });
            var service = new FileAgentService(planner, null, ResolverFor(root));

            var result = await service.RunAsync("guarded docx operations", CancellationToken.None);

            Assert.False(result.Ok);
            Assert.Equal(8, result.Executed.Count);
            Assert.Contains("File exists (overwrite=false)", result.Executed[0]);
            Assert.Contains("Destination outside allowed roots or invalid.", result.Executed[1]);
            Assert.Contains("Photo not found", result.Executed[2]);
            Assert.Contains("Unsupported photo format: .txt", result.Executed[3]);
            Assert.Contains("Destination outside allowed roots or invalid.", result.Executed[4]);
            Assert.Contains("find must be non-empty.", result.Executed[5]);
            Assert.Contains("Destination exists (overwrite=false)", result.Executed[6]);
            Assert.Contains("No matches found for 'Nope'.", result.Executed[7]);
            Assert.Equal("sentinel", File.ReadAllText(existingPath));
            Assert.Equal("keep", File.ReadAllText(takenPath));
            Assert.False(File.Exists(Path.Combine(documents, "bad_photo.docx")));
            Assert.False(File.Exists(Path.Combine(documents, "missing_photo.docx")));
            Assert.False(File.Exists(Path.Combine(documents, "bad_ext.docx")));
            Assert.Contains("Hello World", OfficeDocumentHelper.ReadDocxText(realPath));

            var overwritePlanner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("write_file", "documents/existing.docx", "", "", "", "", "replaced", false),
                    new FileAgentOperation("write_file", "documents/existing.docx", "", "", "", "", "replaced", true)
                })
            });
            var overwriteService = new FileAgentService(overwritePlanner, null, ResolverFor(root));
            var overwriteResult = await overwriteService.RunAsync("overwrite docx", CancellationToken.None);

            Assert.True(overwriteResult.Ok);
            Assert.Contains("File exists (overwrite=false)", overwriteResult.Executed[0]);
            Assert.Contains("Wrote DOCX", overwriteResult.Executed[1]);
            Assert.Contains("replaced", OfficeDocumentHelper.ReadDocxText(existingPath));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Xlsx_Read_ExtractsSharedStringsAndCells()
    {
        var root = CreateTempRoot();
        try
        {
            var downloads = Path.Combine(root, "downloads");
            WriteZip(
                Path.Combine(downloads, "book.xlsx"),
                ("xl/sharedStrings.xml",
                 "<?xml version=\"1.0\" encoding=\"UTF-8\"?><sst xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><si><t>Name</t></si><si><t>Alice</t></si></sst>"),
                ("xl/worksheets/sheet1.xml",
                 "<?xml version=\"1.0\" encoding=\"UTF-8\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"s\"><v>0</v></c><c r=\"B1\" t=\"s\"><v>1</v></c><c r=\"C1\"><v>42</v></c></row></sheetData></worksheet>"));

            var planner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("read_text", "downloads/book.xlsx", "", "", "", "", "", false)
                })
            });
            var service = new FileAgentService(planner, null, ResolverFor(root));

            var result = await service.RunAsync("read xlsx", CancellationToken.None);

            Assert.True(result.Ok);
            Assert.Contains("--- sheet1 ---", result.Executed[0]);
            Assert.Contains("Name\tAlice\t42", result.Executed[0]);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Pptx_Read_ExtractsSlidesInOrder()
    {
        var root = CreateTempRoot();
        try
        {
            var downloads = Path.Combine(root, "downloads");
            const string ns = "xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"";
            string Slide(string text) =>
                $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><p:sld {ns}><p:cSld><p:spTree><p:sp><p:txBody><a:p><a:r><a:t>{text}</a:t></a:r></a:p></p:txBody></p:sp></p:spTree></p:cSld></p:sld>";
            WriteZip(
                Path.Combine(downloads, "deck.pptx"),
                ("ppt/slides/slide1.xml", Slide("Title One")),
                ("ppt/slides/slide2.xml", Slide("Slide Two")));

            var planner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("read_text", "downloads/deck.pptx", "", "", "", "", "", false)
                })
            });
            var service = new FileAgentService(planner, null, ResolverFor(root));

            var result = await service.RunAsync("read pptx", CancellationToken.None);

            Assert.True(result.Ok);
            var receipt = result.Executed[0];
            Assert.Contains("--- slide1 ---", receipt);
            Assert.Contains("Title One", receipt);
            Assert.Contains("--- slide2 ---", receipt);
            Assert.Contains("Slide Two", receipt);
            Assert.True(receipt.IndexOf("Title One", StringComparison.Ordinal) < receipt.IndexOf("Slide Two", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task RtfFlow_WriteReadReplaceSaveAsInPlaceAndOverwriteGuard()
    {
        var root = CreateTempRoot();
        try
        {
            var documents = Path.Combine(root, "documents");
            var planner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("write_file", "documents/note.rtf", "", "", "", "", "Hello RTF\nSecond line", false),
                    new FileAgentOperation("read_text", "documents/note.rtf", "", "", "", "", "", false),
                    new FileAgentOperation("replace_text", "documents/note.rtf", "documents/note2.rtf", "", "RTF", "Document", "", false),
                    new FileAgentOperation("read_text", "documents/note2.rtf", "", "", "", "", "", false),
                    new FileAgentOperation("replace_text", "documents/note.rtf", "", "", "Second", "Updated", "", false),
                    new FileAgentOperation("read_text", "documents/note.rtf", "", "", "", "", "", false)
                })
            });
            var service = new FileAgentService(planner, null, ResolverFor(root));

            var result = await service.RunAsync("rtf workflow", CancellationToken.None);

            Assert.True(result.Ok);
            Assert.Contains("Wrote RTF", result.Executed[0]);
            Assert.Contains("Hello RTF", result.Executed[1]);
            Assert.Contains("Second line", result.Executed[1]);
            Assert.Contains("Replaced 1 occurrence(s)", result.Executed[2]);
            Assert.Contains("Hello Document", result.Executed[3]);
            Assert.Contains("Replaced 1 occurrence(s)", result.Executed[4]);
            Assert.Contains("Updated line", result.Executed[5]);
            Assert.StartsWith(@"{\rtf1", File.ReadAllText(Path.Combine(documents, "note2.rtf")));

            var guardPlanner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("write_file", "documents/note.rtf", "", "", "", "", "replacement", false)
                })
            });
            var guardService = new FileAgentService(guardPlanner, null, ResolverFor(root));
            var guardResult = await guardService.RunAsync("overwrite rtf without flag", CancellationToken.None);

            Assert.False(guardResult.Ok);
            Assert.Contains("File exists (overwrite=false)", guardResult.Executed[0]);
            Assert.Contains("Updated line", OfficeDocumentHelper.ReadRtfText(Path.Combine(documents, "note.rtf")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task PythonAndSqlFiles_WriteAndReadBack()
    {
        var root = CreateTempRoot();
        try
        {
            var planner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("write_file", "downloads/hello.py", "", "", "", "", "print('hello')\n", false),
                    new FileAgentOperation("write_file", "downloads/query.sql", "", "", "", "", "SELECT 1;", false),
                    new FileAgentOperation("read_text", "downloads/hello.py", "", "", "", "", "", false),
                    new FileAgentOperation("read_text", "downloads/query.sql", "", "", "", "", "", false)
                })
            });
            var service = new FileAgentService(planner, null, ResolverFor(root));

            var result = await service.RunAsync("write code files", CancellationToken.None);

            Assert.True(result.Ok);
            Assert.Contains("print('hello')", File.ReadAllText(Path.Combine(root, "downloads", "hello.py")));
            Assert.Contains("SELECT 1;", File.ReadAllText(Path.Combine(root, "downloads", "query.sql")));
            Assert.Contains("print('hello')", result.Executed[2]);
            Assert.Contains("SELECT 1;", result.Executed[3]);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task PdfRead_UsesMediaProcessor()
    {
        var root = CreateTempRoot();
        try
        {
            var pdfPath = Path.Combine(root, "downloads", "paper.pdf");
            File.WriteAllText(pdfPath, "%PDF-1.4 dummy");
            var media = new FakeFileMediaProcessor { PdfText = "Extracted PDF text" };
            var planner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("read_text", "downloads/paper.pdf", "", "", "", "", "", false)
                })
            });
            var service = new FileAgentService(planner, null, ResolverFor(root), null, media);

            var result = await service.RunAsync("read pdf", CancellationToken.None);

            Assert.True(result.Ok);
            Assert.Contains("Extracted PDF text", result.Executed[0]);
            Assert.Equal(1, media.PdfCalls);
            Assert.Equal(pdfPath, media.LastPdfPath);
            Assert.Equal(FileAgentService.MaxReadChars, media.LastPdfMaxChars);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task PhotoRead_UsesMediaProcessorForInfoAndOcr()
    {
        var root = CreateTempRoot();
        try
        {
            var photoPath = Path.Combine(root, "pictures", "shot.png");
            File.WriteAllBytes(photoPath, OnePixelPng);
            var media = new FakeFileMediaProcessor
            {
                PhotoInfo = new PhotoInfoResult(640, 480, "PNG", 1234, "Hello OCR\nLine 2")
            };
            var planner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("read_text", "pictures/shot.png", "", "", "", "", "", false)
                })
            });
            var service = new FileAgentService(planner, null, ResolverFor(root), null, media);

            var result = await service.RunAsync("read photo", CancellationToken.None);

            Assert.True(result.Ok);
            Assert.Contains("640x480 PNG (1234 bytes) OCR: Hello OCR", result.Executed[0]);
            Assert.Contains("Line 2", result.Executed[0]);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ConvertPhoto_UsesMediaProcessorAndEnforcesGuards()
    {
        var root = CreateTempRoot();
        try
        {
            var pictures = Path.Combine(root, "pictures");
            var documents = Path.Combine(root, "documents");
            File.WriteAllBytes(Path.Combine(pictures, "a.png"), OnePixelPng);
            File.WriteAllText(Path.Combine(documents, "existing.jpg"), "keep");
            var media = new FakeFileMediaProcessor();

            var successPlanner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("convert_photo", "pictures/a.png", "documents/converted/out.jpg", "", "", "", "", false)
                })
            });
            var successService = new FileAgentService(successPlanner, null, ResolverFor(root), null, media);
            var success = await successService.RunAsync("convert photo", CancellationToken.None);

            Assert.True(success.Ok);
            Assert.Contains("Converted:", success.Executed[0]);
            Assert.Single(media.ConvertCalls);
            Assert.Equal(Path.Combine(pictures, "a.png"), media.ConvertCalls[0].Src);
            Assert.Equal(Path.Combine(documents, "converted", "out.jpg"), media.ConvertCalls[0].Dst);
            Assert.Equal("jpg", media.ConvertCalls[0].Format);
            Assert.True(File.Exists(Path.Combine(documents, "converted", "out.jpg")));

            var guardPlanner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("convert_photo", "pictures/a.png", "documents/existing.jpg", "", "", "", "", false),
                    new FileAgentOperation("convert_photo", "pictures/a.png", "downloads/evil.exe", "", "", "", "", true),
                    new FileAgentOperation("convert_photo", "pictures/a.png", "../outside.jpg", "", "", "", "", true),
                    new FileAgentOperation("convert_photo", "pictures/missing.png", "documents/out2.jpg", "", "", "", "", false)
                })
            });
            var guardService = new FileAgentService(guardPlanner, null, ResolverFor(root), null, media);
            var failed = await guardService.RunAsync("bad conversions", CancellationToken.None);

            Assert.False(failed.Ok);
            Assert.Equal(4, failed.Executed.Count);
            Assert.Contains("Destination exists (overwrite=false)", failed.Executed[0]);
            Assert.Contains("Rejected executable extension: .exe", failed.Executed[1]);
            Assert.Contains("Source or destination outside allowed roots or invalid.", failed.Executed[2]);
            Assert.Contains("Source not found", failed.Executed[3]);
            Assert.Single(media.ConvertCalls);
            Assert.Equal("keep", File.ReadAllText(Path.Combine(documents, "existing.jpg")));

            media.ConvertResult = false;
            var failedPlanner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("convert_photo", "pictures/a.png", "documents/out3.jpg", "", "", "", "", false)
                })
            });
            var failedService = new FileAgentService(failedPlanner, null, ResolverFor(root), null, media);
            var processorFailed = await failedService.RunAsync("convert fails", CancellationToken.None);
            Assert.False(processorFailed.Ok);
            Assert.Contains("Conversion failed.", processorFailed.Executed[0]);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ResizePhoto_UsesMediaProcessorSupportsInPlaceAndEnforcesGuards()
    {
        var root = CreateTempRoot();
        try
        {
            var pictures = Path.Combine(root, "pictures");
            var documents = Path.Combine(root, "documents");
            var bannerPath = Path.Combine(pictures, "banner.jpg");
            File.WriteAllBytes(bannerPath, new byte[] { 9, 8, 7 });
            var media = new FakeFileMediaProcessor();

            var successPlanner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("resize_photo", "pictures/banner.jpg", "documents/small.jpg", "", "", "", "width=400", false)
                })
            });
            var successService = new FileAgentService(successPlanner, null, ResolverFor(root), null, media);
            var success = await successService.RunAsync("resize photo", CancellationToken.None);

            Assert.True(success.Ok);
            Assert.Contains("Resized:", success.Executed[0]);
            Assert.Single(media.ResizeCalls);
            Assert.Equal(bannerPath, media.ResizeCalls[0].Src);
            Assert.Equal(Path.Combine(documents, "small.jpg"), media.ResizeCalls[0].Dst);
            Assert.Equal("width=400", media.ResizeCalls[0].Spec);
            Assert.True(File.Exists(Path.Combine(documents, "small.jpg")));

            var noOverwritePlanner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("resize_photo", "pictures/banner.jpg", "", "", "", "", "50%", false),
                    new FileAgentOperation("resize_photo", "pictures/banner.jpg", "downloads/evil.bat", "", "", "", "50%", true),
                    new FileAgentOperation("resize_photo", "pictures/banner.jpg", "../outside.jpg", "", "", "", "50%", true),
                    new FileAgentOperation("resize_photo", "pictures/missing.jpg", "documents/out2.jpg", "", "", "", "50%", false)
                })
            });
            var noOverwriteService = new FileAgentService(noOverwritePlanner, null, ResolverFor(root), null, media);
            var failed = await noOverwriteService.RunAsync("bad resizes", CancellationToken.None);

            Assert.False(failed.Ok);
            Assert.Equal(4, failed.Executed.Count);
            Assert.Contains("Destination exists (overwrite=false)", failed.Executed[0]);
            Assert.Contains("Rejected executable extension: .bat", failed.Executed[1]);
            Assert.Contains("Source or destination outside allowed roots or invalid.", failed.Executed[2]);
            Assert.Contains("Source not found", failed.Executed[3]);
            Assert.Single(media.ResizeCalls);

            var inPlacePlanner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("resize_photo", "pictures/banner.jpg", "", "", "", "", "50%", true)
                })
            });
            var inPlaceService = new FileAgentService(inPlacePlanner, null, ResolverFor(root), null, media);
            var inPlace = await inPlaceService.RunAsync("resize in place", CancellationToken.None);

            Assert.True(inPlace.Ok);
            Assert.Equal(2, media.ResizeCalls.Count);
            Assert.Equal(bannerPath, media.ResizeCalls[1].Src);
            Assert.Equal(bannerPath, media.ResizeCalls[1].Dst);
            Assert.Equal("50%", media.ResizeCalls[1].Spec);

            media.ResizeResult = false;
            var failedPlanner = new ScriptedFileAgentPlanner(new[]
            {
                new FileAgentPlan(true, "Done.", new[]
                {
                    new FileAgentOperation("resize_photo", "pictures/banner.jpg", "documents/out3.jpg", "", "", "", "50%", false)
                })
            });
            var failedService = new FileAgentService(failedPlanner, null, ResolverFor(root), null, media);
            var processorFailed = await failedService.RunAsync("resize fails", CancellationToken.None);
            Assert.False(processorFailed.Ok);
            Assert.Contains("Resize failed.", processorFailed.Executed[0]);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("800x600", 1000, 800, 800, 600)]
    [InlineData("800*600", 1000, 800, 800, 600)]
    [InlineData("width=400", 800, 600, 400, 300)]
    [InlineData("w=400", 800, 600, 400, 300)]
    [InlineData("height=300", 800, 600, 400, 300)]
    [InlineData("h=300", 800, 600, 400, 300)]
    [InlineData("50%", 800, 600, 400, 300)]
    [InlineData(" 25% ", 801, 601, 200, 150)]
    public void ParseResizeDimensions_ComputesExpectedSize(
        string spec, int srcWidth, int srcHeight, int expectedWidth, int expectedHeight)
    {
        var result = WindowsFileMediaProcessor.ParseResizeDimensions(spec, srcWidth, srcHeight);

        Assert.NotNull(result);
        Assert.Equal(expectedWidth, result!.Value.Width);
        Assert.Equal(expectedHeight, result.Value.Height);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0x100")]
    [InlineData("100x0")]
    [InlineData("0%")]
    [InlineData("-10%")]
    [InlineData("bad")]
    [InlineData("width=0")]
    [InlineData("height=-5")]
    public void ParseResizeDimensions_RejectsInvalidSpecs(string? spec)
    {
        Assert.Null(WindowsFileMediaProcessor.ParseResizeDimensions(spec!, 800, 600));
        Assert.Null(WindowsFileMediaProcessor.ParseResizeDimensions(spec ?? "50%", 0, 600));
        Assert.Null(WindowsFileMediaProcessor.ParseResizeDimensions(spec ?? "50%", 800, 0));
    }
}

internal sealed class FakeFileMediaProcessor : IFileMediaProcessor
{
    public int PdfCalls { get; private set; }
    public string? LastPdfPath { get; private set; }
    public int LastPdfMaxChars { get; private set; }
    public string PdfText { get; set; } = "PDF page text";
    public PhotoInfoResult PhotoInfo { get; set; } = new(640, 480, "PNG", 1234, "Hello OCR");
    public List<(string Src, string Dst, string Format)> ConvertCalls { get; } = new();
    public List<(string Src, string Dst, string Spec)> ResizeCalls { get; } = new();
    public bool ConvertResult { get; set; } = true;
    public bool ResizeResult { get; set; } = true;

    public Task<PhotoInfoResult> ReadPhotoInfoAndOcrAsync(string path, CancellationToken ct = default)
    {
        return Task.FromResult(PhotoInfo);
    }

    public Task<string> ReadPdfTextAsync(string path, int maxChars, CancellationToken ct = default)
    {
        PdfCalls++;
        LastPdfPath = path;
        LastPdfMaxChars = maxChars;
        return Task.FromResult(PdfText);
    }

    public Task<bool> ConvertPhotoAsync(string srcPath, string dstPath, string targetFormat, CancellationToken ct = default)
    {
        ConvertCalls.Add((srcPath, dstPath, targetFormat));
        if (!ConvertResult)
        {
            return Task.FromResult(false);
        }
        var dir = Path.GetDirectoryName(dstPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }
        File.WriteAllBytes(dstPath, new byte[] { 1, 2, 3 });
        return Task.FromResult(true);
    }

    public Task<bool> ResizePhotoAsync(string srcPath, string dstPath, string spec, CancellationToken ct = default)
    {
        ResizeCalls.Add((srcPath, dstPath, spec));
        if (!ResizeResult)
        {
            return Task.FromResult(false);
        }
        var dir = Path.GetDirectoryName(dstPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }
        File.WriteAllBytes(dstPath, new byte[] { 4, 5, 6 });
        return Task.FromResult(true);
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