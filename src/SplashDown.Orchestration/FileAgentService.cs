using System.IO;
using System.Text;
using SplashDown.Automation;
using SplashDown.Cloud;
using SplashDown.Core.Interfaces;

namespace SplashDown.Orchestration;

/// <summary>
/// Sandboxed file/folder/plain-text executor for the file_agent specialist.
/// </summary>
public sealed class FileAgentService : IFileAgent
{
    public const int MaxTurns = 4;
    public const int MaxListEntries = 150;
    public const int MaxReadChars = 16384;
    public const int MaxOperations = 12;

    private static readonly HashSet<string> ExecutableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".bat", ".cmd", ".ps1", ".vbs", ".js", ".scr", ".lnk", ".reg", ".dll"
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".csv", ".json", ".log", ".xml", ".yaml", ".yml", ".ini", ".html", ".htm", ".css",
        ".rtf", ".svg", ".toml", ".env", ".conf", ".cfg", ".sql", ".py", ".cs", ".ts", ".tsx", ".jsx",
        ".java", ".cpp", ".c", ".h", ".rs", ".go", ".rb", ".php", ".tex", ".srt", ".vtt"
    };

    private static readonly string[] AllowedRootNames = ["downloads", "documents", "desktop", "pictures"];

    private readonly IFileAgentPlanner _planner;
    private readonly IProcessLauncher? _launcher;
    private readonly Func<string, string?> _folderResolver;
    private readonly IRunLogSink? _runLog;
    private readonly IFileMediaProcessor? _mediaProcessor;

    public FileAgentService(
        IFileAgentPlanner planner,
        IProcessLauncher? launcher = null,
        Func<string, string?>? folderResolver = null,
        IRunLogSink? runLog = null,
        IFileMediaProcessor? mediaProcessor = null)
    {
        _planner = planner ?? throw new ArgumentNullException(nameof(planner));
        _launcher = launcher;
        _folderResolver = folderResolver ?? LocalFileLookup.ResolveDefaultFolder;
        _runLog = runLog;
        _mediaProcessor = mediaProcessor ?? new WindowsFileMediaProcessor();
    }

    public async Task<FileAgentResult> RunAsync(string task, CancellationToken ct = default)
    {
        var executed = new List<string>();
        var opened = new List<string>();
        var summaries = new List<string>();

        // Pre-scan: resolve root paths mentioned in task
        var context = BuildPreScanContext(task);

        for (var turn = 0; turn < MaxTurns; turn++)
        {
            ct.ThrowIfCancellationRequested();
            var plan = await _planner.PlanAsync(task, context, ct).ConfigureAwait(false);
            if (plan is null)
            {
                return new FileAgentResult(false, "Planner unavailable.", executed, opened, "planner-unavailable");
            }

            if (plan.Operations.Count == 0 && plan.Done)
            {
                var summary = string.IsNullOrWhiteSpace(plan.Summary) ? "Done." : plan.Summary;
                return new FileAgentResult(true, summary, executed, opened, null);
            }

            var receipts = new List<string>();
            var turnHadFailure = false;
            var turnHadSuccess = false;
            foreach (var op in plan.Operations)
            {
                if (executed.Count >= MaxOperations * MaxTurns)
                {
                    break;
                }

                ct.ThrowIfCancellationRequested();
                var (ok, receipt, openedPath) = ExecuteOperation(op);
                if (openedPath is not null)
                {
                    opened.Add(openedPath);
                }

                if (ok)
                {
                    turnHadSuccess = true;
                    executed.Add($"{op.Op}: {receipt}");
                }
                else
                {
                    turnHadFailure = true;
                    executed.Add($"FAILED {op.Op}: {receipt}");
                }
                receipts.Add(ok ? $"OK: {receipt}" : $"FAIL: {receipt}");
                _runLog?.Log("file-agent", $"{op.Op} {receipt}");
            }

            if (plan.Done)
            {
                var summary = string.IsNullOrWhiteSpace(plan.Summary) ? "Done." : plan.Summary;
                if (turnHadFailure && !turnHadSuccess)
                {
                    return new FileAgentResult(false, summary, executed, opened, "all-operations-failed");
                }
                return new FileAgentResult(true, summary, executed, opened, turnHadFailure ? "some-operations-failed" : null);
            }

            if (turnHadFailure && !turnHadSuccess)
            {
                return new FileAgentResult(false, "All operations failed.", executed, opened, "all-operations-failed");
            }

            // Feed receipts back for next turn
            context = "Execution receipts:\n" + string.Join("\n", receipts);
        }

        return new FileAgentResult(false, "Max turns reached.", executed, opened, "max-turns");
    }

    private string BuildPreScanContext(string task)
    {
        var lower = task.ToLowerInvariant();
        var lines = new List<string>();

        // First: inspect any subfolder mentioned in task (e.g. sd_files inside Downloads)
        foreach (var rootName in AllowedRootNames)
        {
            var rootPath = _folderResolver(rootName);
            if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
            {
                continue;
            }

            foreach (var dir in Directory.GetDirectories(rootPath))
            {
                var dirName = Path.GetFileName(dir);
                if (lower.Contains(dirName.ToLowerInvariant()))
                {
                    lines.Add($"Subfolder [{dirName}]: {dir}");
                    try
                    {
                        var entries = Directory.GetFileSystemEntries(dir)
                            .Take(80)
                            .Select(e => Path.GetFileName(e))
                            .ToArray();
                        if (entries.Length > 0)
                        {
                            lines.Add($"  Contents: {string.Join(", ", entries)}");
                        }
                    }
                    catch { }
                }
            }
        }

        // Then: root-level scan with subdirs first, skip noise files
        foreach (var rootName in AllowedRootNames)
        {
            if (lower.Contains(rootName))
            {
                var path = _folderResolver(rootName);
                if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                {
                    lines.Add($"Root [{rootName}]: {path}");
                    try
                    {
                        var dirs = Directory.GetDirectories(path)
                            .Select(d => $"[D] {Path.GetFileName(d)}")
                            .ToList();
                        var files = Directory.GetFiles(path)
                            .Where(f =>
                            {
                                var ext = Path.GetExtension(f);
                                if (lower.Contains(".dll") || lower.Contains("dll"))
                                {
                                    return true;
                                }
                                return !string.Equals(ext, ".dll", StringComparison.OrdinalIgnoreCase) &&
                                       !string.Equals(ext, ".winmd", StringComparison.OrdinalIgnoreCase) &&
                                       !string.Equals(ext, ".pri", StringComparison.OrdinalIgnoreCase) &&
                                       !string.Equals(ext, ".mui", StringComparison.OrdinalIgnoreCase);
                            })
                            .Select(f => $"[F] {Path.GetFileName(f)}")
                            .Take(60 - dirs.Count)
                            .ToList();

                        var entries = dirs.Concat(files).Take(60).ToArray();
                        if (entries.Length > 0)
                        {
                            lines.Add($"  Contents: {string.Join(", ", entries)}");
                        }
                    }
                    catch
                    {
                        // Skip unreadable roots
                    }
                }
            }
        }

        if (lines.Count == 0)
        {
            return "No matching roots found in task. Available roots: downloads, documents, desktop, pictures.";
        }

        return string.Join("\n", lines);
    }

    private (bool Ok, string Receipt, string? OpenedPath) ExecuteOperation(FileAgentOperation op)
    {
        var opName = (op.Op ?? string.Empty).Trim().ToLowerInvariant();
        try
        {
            return opName switch
            {
                "list_dir" => ListDir(op),
                "read_text" or "read_file" => ReadFile(op),
                "create_folder" => CreateFolder(op),
                "move" => Move(op),
                "rename" => Rename(op),
                "write_text" or "write_file" => WriteFile(op),
                "replace_text" => ReplaceFile(op),
                "open_path" => OpenPath(op),
                "convert_photo" or "convert_image" => ConvertPhoto(op),
                "resize_photo" or "resize_image" => ResizePhoto(op),
                _ => (false, $"Unknown op '{op.Op}'.", null)
            };
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    private (bool, string, string?) ListDir(FileAgentOperation op)
    {
        var resolved = ResolvePath(op.Path);
        if (resolved is null)
        {
            return (false, "Path outside allowed roots or invalid.", null);
        }

        if (!Directory.Exists(resolved))
        {
            return (false, $"Directory not found: {resolved}", null);
        }

        var entries = new List<string>();
        try
        {
            foreach (var dir in Directory.GetDirectories(resolved).Take(MaxListEntries))
            {
                entries.Add($"[D] {Path.GetFileName(dir)}");
            }
            foreach (var file in Directory.GetFiles(resolved).Take(MaxListEntries - entries.Count))
            {
                var info = new FileInfo(file);
                entries.Add($"[F] {info.Name} ({info.Length} bytes)");
            }
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }

        var listing = entries.Count == 0 ? "(empty)" : string.Join("; ", entries.Take(MaxListEntries));
        return (true, $"{resolved}: {listing}", null);
    }

    private (bool, string, string?) ReadFile(FileAgentOperation op)
    {
        var resolved = ResolvePath(op.Path);
        if (resolved is null)
        {
            return (false, "Path outside allowed roots or invalid.", null);
        }

        if (!File.Exists(resolved))
        {
            return (false, $"File not found: {resolved}", null);
        }

        var ext = Path.GetExtension(resolved).ToLowerInvariant();

        // Office documents
        if (ext == ".docx")
        {
            var text = OfficeDocumentHelper.ReadDocxText(resolved, MaxReadChars);
            return (true, $"{resolved}: {text}", null);
        }
        if (ext == ".xlsx")
        {
            var text = OfficeDocumentHelper.ReadXlsxText(resolved, MaxReadChars);
            return (true, $"{resolved}: {text}", null);
        }
        if (ext == ".pptx")
        {
            var text = OfficeDocumentHelper.ReadPptxText(resolved, MaxReadChars);
            return (true, $"{resolved}: {text}", null);
        }
        if (ext == ".rtf")
        {
            var text = OfficeDocumentHelper.ReadRtfText(resolved, MaxReadChars);
            return (true, $"{resolved}: {text}", null);
        }
        if (ext == ".pdf")
        {
            var text = _mediaProcessor is not null
                ? _mediaProcessor.ReadPdfTextAsync(resolved, MaxReadChars, CancellationToken.None).GetAwaiter().GetResult()
                : string.Empty;
            return (true, $"{resolved}: {text}", null);
        }

        var photoExts = new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tiff", ".webp" };
        if (photoExts.Contains(ext))
        {
            if (_mediaProcessor is not null)
            {
                var info = _mediaProcessor.ReadPhotoInfoAndOcrAsync(resolved, CancellationToken.None).GetAwaiter().GetResult();
                return (true, $"{resolved}: {info.Width}x{info.Height} {info.Format} ({info.SizeBytes} bytes) OCR: {info.OcrText}", null);
            }
            return (true, $"{resolved}: (photo)", null);
        }

        if (!TextExtensions.Contains(ext))
        {
            return (false, $"Not a supported text file: {ext}", null);
        }

        try
        {
            var text2 = File.ReadAllText(resolved, Encoding.UTF8);
            if (text2.Length > MaxReadChars)
            {
                text2 = text2[..MaxReadChars] + "\n... (truncated)";
            }
            return (true, $"{resolved}: {text2}", null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    private (bool, string, string?) CreateFolder(FileAgentOperation op)
    {
        var resolved = ResolvePath(op.Path);
        if (resolved is null)
        {
            return (false, "Path outside allowed roots or invalid.", null);
        }

        try
        {
            Directory.CreateDirectory(resolved);
            return (true, $"Created/exists: {resolved}", null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    private (bool, string, string?) Move(FileAgentOperation op)
    {
        var srcResolved = ResolvePath(op.Path);
        var dstResolved = ResolvePath(op.Destination);
        if (srcResolved is null || dstResolved is null)
        {
            return (false, "Source or destination outside allowed roots or invalid.", null);
        }

        // Check if path contains wildcards in filename only
        var fileName = Path.GetFileName(srcResolved);
        var dir = Path.GetDirectoryName(srcResolved)!;
        if (fileName.Contains('*') || fileName.Contains('?'))
        {
            // Wildcard move: only in filename, not directory
            if (dir.Contains('*') || dir.Contains('?'))
            {
                return (false, "Wildcards not allowed in directory segments.", null);
            }

            if (!Directory.Exists(dir))
            {
                return (false, $"Source directory not found: {dir}", null);
            }

            if (!Directory.Exists(dstResolved))
            {
                Directory.CreateDirectory(dstResolved);
            }

            var pattern = fileName;
            var files = Directory.GetFiles(dir, pattern);
            if (files.Length == 0)
            {
                return (false, $"No files matched pattern '{pattern}'.", null);
            }

            var moved = new List<string>();
            foreach (var file in files)
            {
                var destFile = Path.Combine(dstResolved, Path.GetFileName(file));
                if (File.Exists(destFile))
                {
                    return (false, $"Destination already exists: {destFile}", null);
                }
                File.Move(file, destFile);
                moved.Add(Path.GetFileName(file));
            }

            return (true, $"Moved {moved.Count} file(s): {string.Join(", ", moved)}", null);
        }

        // Exact move
        if (!File.Exists(srcResolved) && !Directory.Exists(srcResolved))
        {
            return (false, $"Source not found: {srcResolved}", null);
        }

        if (!Directory.Exists(dstResolved))
        {
            Directory.CreateDirectory(dstResolved);
        }

        var targetPath = Path.Combine(dstResolved, Path.GetFileName(srcResolved));
        if (File.Exists(targetPath) || Directory.Exists(targetPath))
        {
            return (false, $"Destination already exists: {targetPath}", null);
        }

        if (File.Exists(srcResolved))
        {
            File.Move(srcResolved, targetPath);
        }
        else
        {
            Directory.Move(srcResolved, targetPath);
        }

        return (true, $"Moved: {srcResolved} -> {targetPath}", null);
    }

    private (bool, string, string?) Rename(FileAgentOperation op)
    {
        var resolved = ResolvePath(op.Path);
        if (resolved is null)
        {
            return (false, "Path outside allowed roots or invalid.", null);
        }

        if (!File.Exists(resolved) && !Directory.Exists(resolved))
        {
            return (false, $"Path not found: {resolved}", null);
        }

        var newName = (op.NewName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(newName) ||
            newName.Contains('/') || newName.Contains('\\') || newName.Contains(".."))
        {
            return (false, "Invalid new_name (no path separators or '..').", null);
        }

        var ext = Path.GetExtension(newName);
        if (ExecutableExtensions.Contains(ext))
        {
            return (false, $"Rejected executable extension: {ext}", null);
        }

        var dir = Path.GetDirectoryName(resolved)!;
        var targetPath = Path.Combine(dir, newName);
        if (File.Exists(targetPath) || Directory.Exists(targetPath))
        {
            return (false, $"Target already exists: {targetPath}", null);
        }

        if (File.Exists(resolved))
        {
            File.Move(resolved, targetPath);
        }
        else
        {
            Directory.Move(resolved, targetPath);
        }

        return (true, $"Renamed: {Path.GetFileName(resolved)} -> {newName}", null);
    }

    private (bool, string, string?) WriteFile(FileAgentOperation op)
    {
        var resolved = ResolvePath(op.Path);
        if (resolved is null)
        {
            return (false, "Path outside allowed roots or invalid.", null);
        }

        var ext = Path.GetExtension(resolved).ToLowerInvariant();
        if (ExecutableExtensions.Contains(ext))
        {
            return (false, $"Rejected executable extension: {ext}", null);
        }

        var isDocx = ext == ".docx";
        var isRtf = ext == ".rtf";
        if (!isDocx && !isRtf && !TextExtensions.Contains(ext))
        {
            return (false, $"Not a supported text file: {ext}", null);
        }

        if (File.Exists(resolved) && !op.Overwrite)
        {
            return (false, $"File exists (overwrite=false): {resolved}", null);
        }

        if (isDocx)
        {
            string? photoPath = null;
            if (!string.IsNullOrWhiteSpace(op.Destination))
            {
                var dstResolved = ResolvePath(op.Destination);
                if (dstResolved is null)
                {
                    return (false, "Destination outside allowed roots or invalid.", null);
                }
                if (!File.Exists(dstResolved))
                {
                    return (false, $"Photo not found: {dstResolved}", null);
                }
                var photoExt = Path.GetExtension(dstResolved).ToLowerInvariant();
                if (photoExt is not (".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif"))
                {
                    return (false, $"Unsupported photo format: {photoExt}", null);
                }
                photoPath = dstResolved;
            }

            try
            {
                OfficeDocumentHelper.WriteDocx(resolved, op.Content ?? string.Empty, photoPath);
                return (true, $"Wrote DOCX: {resolved}", null);
            }
            catch (Exception ex)
            {
                return (false, ex.Message, null);
            }
        }

        if (isRtf)
        {
            try
            {
                OfficeDocumentHelper.WriteRtf(resolved, op.Content ?? string.Empty);
                return (true, $"Wrote RTF: {resolved}", null);
            }
            catch (Exception ex)
            {
                return (false, ex.Message, null);
            }
        }

        try
        {
            EnsureParentDirectory(resolved);
            File.WriteAllText(resolved, op.Content ?? string.Empty, new UTF8Encoding(false));
            return (true, $"Wrote {resolved} ({(op.Content ?? string.Empty).Length} chars)", null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    private (bool, string, string?) ReplaceFile(FileAgentOperation op)
    {
        var resolved = ResolvePath(op.Path);
        if (resolved is null)
        {
            return (false, "Path outside allowed roots or invalid.", null);
        }

        if (!File.Exists(resolved))
        {
            return (false, $"File not found: {resolved}", null);
        }

        var ext = Path.GetExtension(resolved).ToLowerInvariant();
        var find = op.Find ?? string.Empty;
        if (string.IsNullOrEmpty(find))
        {
            return (false, "find must be non-empty.", null);
        }

        var targetPath = resolved;
        if (!string.IsNullOrWhiteSpace(op.Destination))
        {
            var dstResolved = ResolvePath(op.Destination);
            if (dstResolved is null)
            {
                return (false, "Destination outside allowed roots or invalid.", null);
            }
            targetPath = dstResolved;
        }

        var isNewTarget = !string.Equals(targetPath, resolved, StringComparison.OrdinalIgnoreCase);
        if (isNewTarget && File.Exists(targetPath) && !op.Overwrite)
        {
            return (false, $"Destination exists (overwrite=false): {targetPath}", null);
        }

        if (ext == ".docx")
        {
            int count;
            try
            {
                EnsureParentDirectory(targetPath);
                count = OfficeDocumentHelper.ReplaceDocxText(resolved, targetPath, find, op.Replace ?? string.Empty);
            }
            catch (Exception ex)
            {
                return (false, ex.Message, null);
            }
            if (count == 0)
            {
                return (false, $"No matches found for '{find}'.", null);
            }
            return (true, $"Replaced {count} occurrence(s) -> {targetPath}", null);
        }

        if (ext == ".rtf")
        {
            var rtfContent = OfficeDocumentHelper.ReadRtfText(resolved, MaxReadChars);
            var rtfCount = rtfContent.Split(find).Length - 1;
            if (rtfCount == 0)
            {
                return (false, $"No matches found for '{find}'.", null);
            }
            var rtfReplaced = rtfContent.Replace(find, op.Replace ?? string.Empty);
            try
            {
                EnsureParentDirectory(targetPath);
                OfficeDocumentHelper.WriteRtf(targetPath, rtfReplaced);
            }
            catch (Exception ex)
            {
                return (false, ex.Message, null);
            }
            return (true, $"Replaced {rtfCount} occurrence(s) -> {targetPath}", null);
        }

        string content;
        try
        {
            content = File.ReadAllText(resolved, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }

        var count2 = content.Split(find).Length - 1;
        if (count2 == 0)
        {
            return (false, $"No matches found for '{find}'.", null);
        }

        var replaced = content.Replace(find, op.Replace ?? string.Empty);
        try
        {
            EnsureParentDirectory(targetPath);
            File.WriteAllText(targetPath, replaced, new UTF8Encoding(false));
            return (true, $"Replaced {count2} occurrence(s) -> {targetPath}", null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    private (bool, string, string?) ConvertPhoto(FileAgentOperation op)
    {
        var srcResolved = ResolvePath(op.Path);
        var dstResolved = ResolvePath(op.Destination);
        if (srcResolved is null || dstResolved is null)
        {
            return (false, "Source or destination outside allowed roots or invalid.", null);
        }

        var dstExt = Path.GetExtension(dstResolved);
        if (ExecutableExtensions.Contains(dstExt))
        {
            return (false, $"Rejected executable extension: {dstExt}", null);
        }

        if (!File.Exists(srcResolved))
        {
            return (false, $"Source not found: {srcResolved}", null);
        }

        if (File.Exists(dstResolved) && !op.Overwrite)
        {
            return (false, $"Destination exists (overwrite=false): {dstResolved}", null);
        }

        if (_mediaProcessor is null)
        {
            return (false, "Media processor unavailable.", null);
        }

        var targetFormat = string.IsNullOrWhiteSpace(op.Content) ? Path.GetExtension(dstResolved).TrimStart('.') : op.Content.Trim();
        try
        {
            EnsureParentDirectory(dstResolved);
            var ok = _mediaProcessor.ConvertPhotoAsync(srcResolved, dstResolved, targetFormat, CancellationToken.None)
                .GetAwaiter().GetResult();
            return ok ? (true, $"Converted: {srcResolved} -> {dstResolved}", null) : (false, "Conversion failed.", null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    private (bool, string, string?) ResizePhoto(FileAgentOperation op)
    {
        var srcResolved = ResolvePath(op.Path);
        if (srcResolved is null)
        {
            return (false, "Source or destination outside allowed roots or invalid.", null);
        }

        string dstResolved;
        if (string.IsNullOrWhiteSpace(op.Destination))
        {
            dstResolved = srcResolved;
        }
        else
        {
            var resolvedDst = ResolvePath(op.Destination);
            if (resolvedDst is null)
            {
                return (false, "Source or destination outside allowed roots or invalid.", null);
            }
            dstResolved = resolvedDst;
        }

        var dstExt = Path.GetExtension(dstResolved);
        if (ExecutableExtensions.Contains(dstExt))
        {
            return (false, $"Rejected executable extension: {dstExt}", null);
        }

        if (!File.Exists(srcResolved))
        {
            return (false, $"Source not found: {srcResolved}", null);
        }

        if (File.Exists(dstResolved) && !op.Overwrite)
        {
            return (false, $"Destination exists (overwrite=false): {dstResolved}", null);
        }

        if (_mediaProcessor is null)
        {
            return (false, "Media processor unavailable.", null);
        }

        try
        {
            EnsureParentDirectory(dstResolved);
            var ok = _mediaProcessor.ResizePhotoAsync(srcResolved, dstResolved, op.Content ?? string.Empty, CancellationToken.None)
                .GetAwaiter().GetResult();
            return ok ? (true, $"Resized: {srcResolved} -> {dstResolved}", null) : (false, "Resize failed.", null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    private static void EnsureParentDirectory(string path)
    {
        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(parent) && !Directory.Exists(parent))
        {
            Directory.CreateDirectory(parent);
        }
    }

    private (bool, string, string?) OpenPath(FileAgentOperation op)
    {
        var resolved = ResolvePath(op.Path);
        if (resolved is null)
        {
            return (false, "Path outside allowed roots or invalid.", null);
        }

        if (!File.Exists(resolved) && !Directory.Exists(resolved))
        {
            return (false, $"Path not found: {resolved}", null);
        }

        try
        {
            if (_launcher is not null)
            {
                _launcher.OpenFileAsync(resolved).GetAwaiter().GetResult();
            }
            return (true, $"Opened: {resolved}", resolved);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    private string? ResolvePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        // Root shorthand: "downloads", "documents", etc.
        var lower = trimmed.ToLowerInvariant();
        if (Array.IndexOf(AllowedRootNames, lower) >= 0)
        {
            return _folderResolver(lower);
        }

        // Handle "downloads/sd_files" style
        foreach (var rootName in AllowedRootNames)
        {
            if (lower.StartsWith(rootName + "/", StringComparison.Ordinal) ||
                lower.StartsWith(rootName + "\\", StringComparison.Ordinal))
            {
                var sub = trimmed[(rootName.Length + 1)..];
                var rootPath = _folderResolver(rootName);
                if (string.IsNullOrWhiteSpace(rootPath))
                {
                    return null;
                }
                try
                {
                    var full = Path.GetFullPath(Path.Combine(rootPath, sub));
                    var rootFull = Path.GetFullPath(rootPath);
                    if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                    {
                        return null;
                    }
                    // Reject .. traversal
                    if (full.Contains(".."))
                    {
                        return null;
                    }
                    return full;
                }
                catch
                {
                    return null;
                }
            }
        }

        // General path resolution
        try
        {
            var full = Path.GetFullPath(trimmed);
            // Must be inside one of the allowed roots
            foreach (var rootName in AllowedRootNames)
            {
                var rootPath = _folderResolver(rootName);
                if (string.IsNullOrWhiteSpace(rootPath))
                {
                    continue;
                }
                var rootFull = Path.GetFullPath(rootPath);
                if (full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(full, rootFull, StringComparison.OrdinalIgnoreCase))
                {
                    // Reject UNC, drive roots
                    if (full.StartsWith("\\\\", StringComparison.Ordinal))
                    {
                        return null;
                    }
                    return full;
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
    }
}