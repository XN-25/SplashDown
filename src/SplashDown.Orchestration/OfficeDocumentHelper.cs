using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace SplashDown.Orchestration;

/// <summary>
/// Pure BCL helper for reading/writing Office documents (.docx, .xlsx, .pptx)
/// and RTF files without external dependencies.
/// </summary>
public static class OfficeDocumentHelper
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace CT = "http://schemas.openxmlformats.org/package/2006/content-types";
    private static readonly XNamespace PKG_REL = "http://schemas.openxmlformats.org/package/2006/relationships";

    public static string ReadDocxText(string path, int maxChars = 16384)
    {
        if (!File.Exists(path))
        {
            return string.Empty;
        }

        try
        {
            using var zip = ZipFile.OpenRead(path);
            var entry = zip.GetEntry("word/document.xml");
            if (entry is null)
            {
                return string.Empty;
            }

            using var stream = entry.Open();
            var doc = XDocument.Load(stream);
            var body = doc.Root?.Element(W + "body");
            if (body is null)
            {
                return string.Empty;
            }

            var sb = new StringBuilder();
            foreach (var para in body.Elements(W + "p"))
            {
                var paraText = new StringBuilder();
                foreach (var node in para.Descendants())
                {
                    if (node.Name == W + "t")
                    {
                        paraText.Append(node.Value);
                    }
                    else if (node.Name == W + "tab")
                    {
                        paraText.Append('\t');
                    }
                    else if (node.Name == W + "br")
                    {
                        paraText.Append('\n');
                    }
                }
                sb.AppendLine(paraText.ToString());
                if (sb.Length >= maxChars)
                {
                    break;
                }
            }

            var result = sb.ToString();
            if (result.Length > maxChars)
            {
                result = result[..maxChars] + "\n... (truncated)";
            }
            return result;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static void WriteDocx(string path, string content, string? embedPhotoPath = null)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // Remove existing file
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

        // [Content_Types].xml
        var ctEntry = zip.CreateEntry("[Content_Types].xml");
        using (var s = ctEntry.Open())
        using (var w = new StreamWriter(s, Encoding.UTF8))
        {
            w.Write(@"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<Types xmlns=""http://schemas.openxmlformats.org/package/2006/content-types"">
  <Default Extension=""rels"" ContentType=""application/vnd.openxmlformats-package.relationships+xml""/>
  <Default Extension=""xml"" ContentType=""application/xml""/>
  <Default Extension=""png"" ContentType=""image/png""/>
  <Default Extension=""jpg"" ContentType=""image/jpeg""/>
  <Default Extension=""jpeg"" ContentType=""image/jpeg""/>
  <Default Extension=""bmp"" ContentType=""image/bmp""/>
  <Default Extension=""gif"" ContentType=""image/gif""/>
  <Override PartName=""/word/document.xml"" ContentType=""application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml""/>
  <Override PartName=""/word/styles.xml"" ContentType=""application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml""/>
</Types>");
        }

        // _rels/.rels
        var relsEntry = zip.CreateEntry("_rels/.rels");
        using (var s = relsEntry.Open())
        using (var w = new StreamWriter(s, Encoding.UTF8))
        {
            w.Write(@"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<Relationships xmlns=""http://schemas.openxmlformats.org/package/2006/relationships"">
  <Relationship Id=""rId1"" Type=""http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument"" Target=""word/document.xml""/>
</Relationships>");
        }

        // word/_rels/document.xml.rels
        var docRelsEntry = zip.CreateEntry("word/_rels/document.xml.rels");
        string? imageRelId = null;
        string? imageExt = null;
        byte[]? imageBytes = null;
        int imageWidth = 0;
        int imageHeight = 0;

        if (!string.IsNullOrWhiteSpace(embedPhotoPath) && File.Exists(embedPhotoPath))
        {
            var ext = Path.GetExtension(embedPhotoPath).ToLowerInvariant();
            if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif")
            {
                imageExt = ext.TrimStart('.');
                if (imageExt == "jpg")
                {
                    imageExt = "jpeg";
                }
                try
                {
                    imageBytes = File.ReadAllBytes(embedPhotoPath);
                    (imageWidth, imageHeight) = GetImageDimensions(imageBytes, ext);
                }
                catch
                {
                    imageBytes = null;
                }
            }
        }

        using (var s = docRelsEntry.Open())
        using (var w = new StreamWriter(s, Encoding.UTF8))
        {
            if (imageBytes is not null)
            {
                imageRelId = "rId2";
                w.Write($@"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<Relationships xmlns=""http://schemas.openxmlformats.org/package/2006/relationships"">
  <Relationship Id=""rId1"" Type=""http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles"" Target=""styles.xml""/>
  <Relationship Id=""{imageRelId}"" Type=""http://schemas.openxmlformats.org/officeDocument/2006/relationships/image"" Target=""media/image1.{imageExt}""/>
</Relationships>");
            }
            else
            {
                w.Write(@"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<Relationships xmlns=""http://schemas.openxmlformats.org/package/2006/relationships"">
  <Relationship Id=""rId1"" Type=""http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles"" Target=""styles.xml""/>
</Relationships>");
            }
        }

        // Embed image
        if (imageBytes is not null && imageRelId is not null)
        {
            var mediaEntry = zip.CreateEntry($"word/media/image1.{imageExt}");
            using (var s = mediaEntry.Open())
            {
                s.Write(imageBytes, 0, imageBytes.Length);
            }
        }

        // word/styles.xml
        var stylesEntry = zip.CreateEntry("word/styles.xml");
        using (var s = stylesEntry.Open())
        using (var w = new StreamWriter(s, Encoding.UTF8))
        {
            w.Write(@"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<w:styles xmlns:w=""http://schemas.openxmlformats.org/wordprocessingml/2006/main"">
  <w:style w:type=""paragraph"" w:styleId=""Heading1""><w:name w:val=""Heading 1""/><w:rPr><w:b/><w:sz w:val=""32""/></w:rPr></w:style>
  <w:style w:type=""paragraph"" w:styleId=""Heading2""><w:name w:val=""Heading 2""/><w:rPr><w:b/><w:sz w:val=""26""/></w:rPr></w:style>
  <w:style w:type=""paragraph"" w:styleId=""Normal""><w:name w:val=""Normal""/><w:rPr><w:sz w:val=""22""/></w:rPr></w:style>
</w:styles>");
        }

        // word/document.xml
        var docEntry = zip.CreateEntry("word/document.xml");
        using (var s = docEntry.Open())
        using (var w = new StreamWriter(s, Encoding.UTF8))
        {
            w.Write(BuildDocumentXml(content, imageRelId, imageWidth, imageHeight));
        }
    }

    private static string BuildDocumentXml(string content, string? imageRelId, int imageWidth, int imageHeight)
    {
        var sb = new StringBuilder();
        sb.Append(@"<?xml version=""1.0"" encoding=""UTF-8"" standalone=""yes""?>
<w:document xmlns:w=""http://schemas.openxmlformats.org/wordprocessingml/2006/main""
            xmlns:r=""http://schemas.openxmlformats.org/officeDocument/2006/relationships""
            xmlns:wp=""http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing""
            xmlns:a=""http://schemas.openxmlformats.org/drawingml/2006/main""
            xmlns:pic=""http://schemas.openxmlformats.org/drawingml/2006/picture"">
  <w:body>");

        var lines = (content ?? string.Empty).Split('\n');
        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd('\r');
            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                sb.Append($"<w:p><w:pPr><w:pStyle w:val=\"Heading1\"/></w:pPr><w:r><w:t xml:space=\"preserve\">{EscapeXml(line[2..])}</w:t></w:r></w:p>");
            }
            else if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                sb.Append($"<w:p><w:pPr><w:pStyle w:val=\"Heading2\"/></w:pPr><w:r><w:t xml:space=\"preserve\">{EscapeXml(line[3..])}</w:t></w:r></w:p>");
            }
            else if (string.IsNullOrWhiteSpace(line))
            {
                sb.Append("<w:p/>");
            }
            else
            {
                sb.Append($"<w:p><w:r><w:t xml:space=\"preserve\">{EscapeXml(line)}</w:t></w:r></w:p>");
            }
        }

        if (imageRelId is not null && imageWidth > 0 && imageHeight > 0)
        {
            // Size up to 6 inches wide (5486400 EMU), preserve aspect ratio
            const int maxEmu = 5486400;
            int cx, cy;
            if (imageWidth >= imageHeight)
            {
                cx = maxEmu;
                cy = (int)((double)imageHeight / imageWidth * maxEmu);
            }
            else
            {
                cy = maxEmu;
                cx = (int)((double)imageWidth / imageHeight * maxEmu);
            }

            sb.Append($@"
  <w:p>
    <w:r>
      <w:drawing>
        <wp:inline distT=""0"" distB=""0"" distL=""0"" distR=""0"">
          <wp:extent cx=""{cx}"" cy=""{cy}""/>
          <wp:effectExtent l=""0"" t=""0"" r=""0"" b=""0""/>
          <wp:docPr id=""1"" name=""Picture 1""/>
          <wp:cNvGraphicFramePr>
            <a:graphicFrameLocks noChangeAspect=""1""/>
          </wp:cNvGraphicFramePr>
          <a:graphic>
            <a:graphicData uri=""http://schemas.openxmlformats.org/drawingml/2006/picture"">
              <pic:pic xmlns:pic=""http://schemas.openxmlformats.org/drawingml/2006/picture"">
                <pic:nvPicPr>
                  <pic:cNvPr id=""0"" name=""image1""/>
                  <pic:cNvPicPr/>
                </pic:nvPicPr>
                <pic:blipFill>
                  <a:blip r:embed=""{imageRelId}""/>
                  <a:stretch><a:fillRect/></a:stretch>
                </pic:blipFill>
                <pic:spPr>
                  <a:xfrm>
                    <a:off x=""0"" y=""0""/>
                    <a:ext cx=""{cx}"" cy=""{cy}""/>
                  </a:xfrm>
                  <a:prstGeom prst=""rect""><a:avLst/></a:prstGeom>
                </pic:spPr>
              </pic:pic>
            </a:graphicData>
          </a:graphic>
        </wp:inline>
      </w:drawing>
    </w:r>
  </w:p>");
        }

        sb.Append(@"
  <w:sectPr>
    <w:pgSz w:w=""12240"" w:h=""15840""/>
    <w:pgMar w:top=""1440"" w:right=""1440"" w:bottom=""1440"" w:left=""1440""/>
  </w:sectPr>
</w:body>
</w:document>");
        return sb.ToString();
    }

    private static string EscapeXml(string text)
    {
        return text
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;")
            .Replace("'", "&apos;");
    }

    private static (int Width, int Height) GetImageDimensions(byte[] bytes, string ext)
    {
        try
        {
            if (ext == ".png" && bytes.Length >= 24)
            {
                // PNG: bytes 16-23 contain width/height as big-endian uint32
                int w = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
                int h = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
                return (w, h);
            }
            if ((ext == ".jpg" || ext == ".jpeg") && bytes.Length > 2)
            {
                // JPEG: scan for SOF marker
                int i = 2;
                while (i < bytes.Length - 8)
                {
                    if (bytes[i] == 0xFF)
                    {
                        byte marker = bytes[i + 1];
                        if (marker == 0xC0 || marker == 0xC1 || marker == 0xC2)
                        {
                            int h = (bytes[i + 5] << 8) | bytes[i + 6];
                            int w = (bytes[i + 7] << 8) | bytes[i + 8];
                            return (w, h);
                        }
                        if (marker == 0xD9)
                        {
                            break;
                        }
                        int len = (bytes[i + 2] << 8) | bytes[i + 3];
                        i += 2 + len;
                    }
                    else
                    {
                        i++;
                    }
                }
            }
            if (ext == ".bmp" && bytes.Length >= 26)
            {
                int w = bytes[18] | (bytes[19] << 8) | (bytes[20] << 16) | (bytes[21] << 24);
                int h = bytes[22] | (bytes[23] << 8) | (bytes[24] << 16) | (bytes[25] << 24);
                return (Math.Abs(w), Math.Abs(h));
            }
            if (ext == ".gif" && bytes.Length >= 10)
            {
                int w = bytes[6] | (bytes[7] << 8);
                int h = bytes[8] | (bytes[9] << 8);
                return (w, h);
            }
        }
        catch
        {
        }
        return (100, 100);
    }

    public static int ReplaceDocxText(string srcPath, string dstPath, string find, string replace)
    {
        if (!File.Exists(srcPath) || string.IsNullOrEmpty(find))
        {
            return 0;
        }

        try
        {
            // Read document.xml from source. Build the updated package in memory
            // so srcPath == dstPath (in-place replace) is safe.
            string xml;
            using (var srcZip = ZipFile.OpenRead(srcPath))
            {
                var entry = srcZip.GetEntry("word/document.xml");
                if (entry is null)
                {
                    return 0;
                }
                using var s = entry.Open();
                using var r = new StreamReader(s, Encoding.UTF8);
                xml = r.ReadToEnd();
            }

            XDocument doc;
            try
            {
                doc = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
            }
            catch
            {
                return 0;
            }

            // Replace within each paragraph's combined text so matches that span
            // multiple w:t runs (common in Word documents) are still replaced.
            int count = 0;
            foreach (var para in doc.Descendants(W + "p"))
            {
                var nodes = para.Descendants(W + "t").ToList();
                if (nodes.Count == 0)
                {
                    continue;
                }
                var combined = string.Concat(nodes.Select(n => n.Value));
                var c = combined.Split(find).Length - 1;
                if (c == 0)
                {
                    continue;
                }
                count += c;
                var replaced = combined.Replace(find, replace);
                nodes[0].Value = replaced;
                nodes[0].SetAttributeValue(XNamespace.Xml + "space", "preserve");
                for (var i = 1; i < nodes.Count; i++)
                {
                    nodes[i].Value = string.Empty;
                }
            }

            if (count == 0)
            {
                return 0;
            }

            var updatedXml = doc.ToString();

            byte[] output;
            using (var srcZip2 = ZipFile.OpenRead(srcPath))
            using (var ms = new MemoryStream())
            {
                using (var dstZip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    foreach (var e in srcZip2.Entries)
                    {
                        var newEntry = dstZip.CreateEntry(e.FullName);
                        using var dst = newEntry.Open();
                        if (e.FullName == "word/document.xml")
                        {
                            using var w = new StreamWriter(dst, new UTF8Encoding(false));
                            w.Write(updatedXml);
                        }
                        else
                        {
                            using var src = e.Open();
                            src.CopyTo(dst);
                        }
                    }
                }
                output = ms.ToArray();
            }

            if (File.Exists(dstPath))
            {
                File.Delete(dstPath);
            }
            File.WriteAllBytes(dstPath, output);
            return count;
        }
        catch
        {
            return 0;
        }
    }

    public static string ReadXlsxText(string path, int maxChars = 16384)
    {
        if (!File.Exists(path))
        {
            return string.Empty;
        }

        try
        {
            using var zip = ZipFile.OpenRead(path);
            var sb = new StringBuilder();

            // Read shared strings
            var sharedStrings = new List<string>();
            var ssEntry = zip.GetEntry("xl/sharedStrings.xml");
            if (ssEntry is not null)
            {
                using var s = ssEntry.Open();
                var doc = XDocument.Load(s);
                var ns = XNamespace.Get("http://schemas.openxmlformats.org/spreadsheetml/2006/main");
                foreach (var si in doc.Descendants(ns + "si"))
                {
                    var text = string.Concat(si.Descendants(ns + "t").Select(t => t.Value));
                    sharedStrings.Add(text);
                }
            }

            // Read sheets
            var sheetEntries = zip.Entries
                .Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) &&
                            e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName)
                .ToList();

            foreach (var sheetEntry in sheetEntries)
            {
                sb.AppendLine($"--- {Path.GetFileNameWithoutExtension(sheetEntry.FullName)} ---");
                using var s = sheetEntry.Open();
                var doc = XDocument.Load(s);
                var ns = XNamespace.Get("http://schemas.openxmlformats.org/spreadsheetml/2006/main");
                foreach (var row in doc.Descendants(ns + "row"))
                {
                    var cells = new List<string>();
                    foreach (var cell in row.Elements(ns + "c"))
                    {
                        var type = cell.Attribute("t")?.Value;
                        string value;
                        if (type == "s")
                        {
                            var idx = int.TryParse(cell.Element(ns + "v")?.Value, out var i) ? i : 0;
                            value = idx < sharedStrings.Count ? sharedStrings[idx] : string.Empty;
                        }
                        else
                        {
                            value = cell.Element(ns + "v")?.Value ?? string.Empty;
                        }
                        cells.Add(value);
                    }
                    sb.AppendLine(string.Join("\t", cells));
                    if (sb.Length >= maxChars)
                    {
                        break;
                    }
                }
                if (sb.Length >= maxChars)
                {
                    break;
                }
            }

            var result = sb.ToString();
            if (result.Length > maxChars)
            {
                result = result[..maxChars] + "\n... (truncated)";
            }
            return result;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static string ReadPptxText(string path, int maxChars = 16384)
    {
        if (!File.Exists(path))
        {
            return string.Empty;
        }

        try
        {
            using var zip = ZipFile.OpenRead(path);
            var sb = new StringBuilder();

            var slideEntries = zip.Entries
                .Where(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) &&
                            e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e =>
                {
                    var name = Path.GetFileNameWithoutExtension(e.FullName);
                    var numStr = new string(name.Where(char.IsDigit).ToArray());
                    return int.TryParse(numStr, out var n) ? n : 0;
                })
                .ToList();

            foreach (var slideEntry in slideEntries)
            {
                sb.AppendLine($"--- {Path.GetFileNameWithoutExtension(slideEntry.FullName)} ---");
                using var s = slideEntry.Open();
                var doc = XDocument.Load(s);
                var ns = XNamespace.Get("http://schemas.openxmlformats.org/drawingml/2006/main");
                foreach (var t in doc.Descendants(ns + "t"))
                {
                    sb.Append(t.Value);
                    sb.Append(' ');
                }
                sb.AppendLine();
                if (sb.Length >= maxChars)
                {
                    break;
                }
            }

            var result = sb.ToString();
            if (result.Length > maxChars)
            {
                result = result[..maxChars] + "\n... (truncated)";
            }
            return result;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static string ReadRtfText(string path, int maxChars = 16384)
    {
        if (!File.Exists(path))
        {
            return string.Empty;
        }

        try
        {
            var rtf = File.ReadAllText(path, Encoding.UTF8);
            var sb = new StringBuilder();
            var i = 0;
            while (i < rtf.Length)
            {
                var c = rtf[i];
                if (c == '\r' || c == '\n')
                {
                    i++;
                    continue;
                }
                if (c == '{' || c == '}')
                {
                    i++;
                    continue;
                }
                if (c != '\\')
                {
                    sb.Append(c);
                    i++;
                }
                else
                {
                    i++;
                    if (i >= rtf.Length)
                    {
                        break;
                    }
                    var next = rtf[i];
                    if (next == '\\' || next == '{' || next == '}')
                    {
                        sb.Append(next);
                        i++;
                    }
                    else if (next == '\'' && i + 2 < rtf.Length)
                    {
                        var hex = rtf.Substring(i + 1, 2);
                        if (int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var code))
                        {
                            sb.Append((char)code);
                        }
                        i += 3;
                    }
                    else if (next == '~')
                    {
                        sb.Append(' ');
                        i++;
                    }
                    else if (next == '*')
                    {
                        i++;
                    }
                    else if (char.IsLetter(next))
                    {
                        var start = i;
                        while (i < rtf.Length && char.IsLetter(rtf[i]))
                        {
                            i++;
                        }
                        var word = rtf[start..i];
                        int? param = null;
                        var paramStart = i;
                        if (i < rtf.Length && (rtf[i] == '-' || char.IsDigit(rtf[i])))
                        {
                            if (rtf[i] == '-')
                            {
                                i++;
                            }
                            while (i < rtf.Length && char.IsDigit(rtf[i]))
                            {
                                i++;
                            }
                            if (int.TryParse(rtf[paramStart..i], out var parsed))
                            {
                                param = parsed;
                            }
                        }
                        if (i < rtf.Length && rtf[i] == ' ')
                        {
                            i++;
                        }
                        if (word == "par" || word == "line")
                        {
                            sb.Append('\n');
                        }
                        else if (word == "tab")
                        {
                            sb.Append('\t');
                        }
                        else if (word == "u" && param is not null)
                        {
                            var code = param.Value < 0 ? param.Value + 65536 : param.Value;
                            if (code >= 0 && code <= 0xFFFF)
                            {
                                sb.Append((char)code);
                            }
                            // RTF \uN is followed by a replacement character; skip it
                            if (i < rtf.Length && rtf[i] != '\\')
                            {
                                i++;
                            }
                        }
                    }
                    else
                    {
                        i++;
                    }
                }

                if (sb.Length >= maxChars)
                {
                    break;
                }
            }

            var result = sb.ToString();
            if (result.Length > maxChars)
            {
                result = result[..maxChars] + "\n... (truncated)";
            }
            return result;
        }
        catch
        {
            return string.Empty;
        }
    }

    public static void WriteRtf(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var sb = new StringBuilder();
        sb.Append(@"{\rtf1\ansi\deff0 ");
        foreach (var line in (content ?? string.Empty).Split('\n'))
        {
            sb.Append(EscapeRtf(line.TrimEnd('\r')));
            sb.Append(@"\par ");
        }
        sb.Append('}');

        File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
    }

    private static string EscapeRtf(string text)
    {
        var sb = new StringBuilder();
        foreach (char c in text)
        {
            if (c == '\\' || c == '{' || c == '}')
            {
                sb.Append('\\');
                sb.Append(c);
            }
            else if (c > 127)
            {
                var code = c > 32767 ? (int)c - 65536 : (int)c;
                sb.Append($"\\u{code}?");
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }
}