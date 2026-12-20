using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace JupyterSharp.Engine;

/// <summary>
/// Writes an executed notebook as one Markdown file, with its figures as image files in the folder
/// <c>&lt;name&gt;_images</c> next to it. Markdown cells are copied as they are (equations included), code cells become
/// fenced blocks, and each output follows its cell.
/// </summary>
public static partial class MarkdownExporter
{
    /// <summary>One image of the exported notebook: its file name inside the image folder, and its content.</summary>
    public sealed record ExportedImage(string FileName, byte[] Content);

    /// <summary>Writes <paramref name="markdownPath"/> and its image folder. Images left by an earlier export of the same file are replaced.</summary>
    public static void Save(NotebookDocument document, string markdownPath)
    {
        var fullPath = Path.GetFullPath(markdownPath);
        var folderName = Path.GetFileNameWithoutExtension(fullPath) + "_images";
        var folder = Path.Combine(Path.GetDirectoryName(fullPath)!, folderName);
        var (markdown, images) = Convert(document, folderName);

        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        // Only files this exporter named: anything else in the folder is not ours to remove.
        if (Directory.Exists(folder))
            foreach (var file in Directory.GetFiles(folder).Where(f => OwnImageName().IsMatch(Path.GetFileName(f)))) File.Delete(file);
        if (images.Count > 0) Directory.CreateDirectory(folder);
        foreach (var image in images) File.WriteAllBytes(Path.Combine(folder, image.FileName), image.Content);
        File.WriteAllText(fullPath, markdown);
    }

    /// <summary>The Markdown text (LF line ends) and the images it links to, under <paramref name="imageFolder"/>.</summary>
    public static (string Markdown, IReadOnlyList<ExportedImage> Images) Convert(NotebookDocument document, string imageFolder)
    {
        var blocks = new List<string>();
        var images = new List<ExportedImage>();

        foreach (var cell in document.Cells)
        {
            var source = Normalize(cell.Source).Trim('\n');
            if (cell.Kind == "markdown")
            {
                if (source.Length > 0) blocks.Add(source);
                continue;
            }
            if (source.Length > 0) blocks.Add(Fence(source, FenceLanguage(cell.Language)));

            var text = new StringBuilder(); // consecutive text outputs share one block
            var imageNumber = 0;
            foreach (var output in cell.Outputs)
            {
                if (output.OutputType == "error") { AppendText(text, "Error: " + output.ErrorMessage); continue; }
                if (output.Data is not { Count: > 0 } data) continue;

                if (FindImage(data) is var (extension, content))
                {
                    FlushText();
                    AddImage(extension, content);
                }
                else if (data.TryGetValue("text/html", out var html))
                {
                    FlushText();
                    var trimmed = html.Trim();
                    // A sound embedded in the page becomes a file too: viewers drop the player, a link still works.
                    if (WavPlayer().Match(trimmed) is { Success: true } player)
                    {
                        var clip = string.Create(CultureInfo.InvariantCulture, $"cell-{cell.Index:000}-{++imageNumber}.wav");
                        images.Add(new ExportedImage(clip, System.Convert.FromBase64String(player.Groups[1].Value)));
                        blocks.Add($"[Listen (WAV)]({Uri.EscapeDataString(imageFolder)}/{clip})");
                        continue;
                    }
                    // Markdown viewers such as GitHub remove inline SVG, so a chart becomes a file.
                    if (SingleSvg().IsMatch(trimmed)) AddImage("svg", SvgBytes(trimmed));
                    else if (trimmed.Length > 0) blocks.Add(BlankLines().Replace(Normalize(trimmed), "\n")); // a blank line would end the HTML block
                }
                else if (data.TryGetValue("text/markdown", out var rich) || data.TryGetValue("text/latex", out rich))
                {
                    FlushText();
                    blocks.Add(Normalize(rich).Trim('\n'));
                }
                else if (data.TryGetValue("text/plain", out var plain)) AppendText(text, plain);
            }
            FlushText();

            void FlushText()
            {
                var value = text.ToString().Trim('\n');
                text.Clear();
                if (!string.IsNullOrWhiteSpace(value)) blocks.Add(Fence(value, "text"));
            }

            void AddImage(string extension, byte[] content)
            {
                var name = string.Create(CultureInfo.InvariantCulture, $"cell-{cell.Index:000}-{++imageNumber}.{extension}");
                images.Add(new ExportedImage(name, content));
                blocks.Add($"![Figure {images.Count(i => !i.FileName.EndsWith(".wav", StringComparison.Ordinal))}]({Uri.EscapeDataString(imageFolder)}/{name})");
            }
        }

        return (string.Join("\n\n", blocks) + "\n", images);
    }

    private static (string Extension, byte[] Content)? FindImage(IReadOnlyDictionary<string, string> data)
    {
        foreach (var (mime, value) in data)
        {
            var extension = mime switch
            {
                "image/png" => "png", "image/jpeg" => "jpg", "image/gif" => "gif", "image/webp" => "webp", "image/svg+xml" => "svg", _ => null
            };
            if (extension is null) continue;
            // Jupyter stores SVG as text; JupyterSharp kernels send every image as base64.
            if (extension == "svg" && value.TrimStart().StartsWith('<')) return (extension, SvgBytes(value.Trim()));
            return (extension, System.Convert.FromBase64String(value));
        }
        return null;
    }

    /// <summary>An SVG inside HTML may omit its namespace; a file may not.</summary>
    private static byte[] SvgBytes(string svg) =>
        Encoding.UTF8.GetBytes(SvgTag().Match(svg).Value.Contains("xmlns=") ? svg : new Regex("<svg").Replace(svg, "<svg xmlns=\"http://www.w3.org/2000/svg\"", 1));

    private static string FenceLanguage(string language) => language switch { "matsharp" => "matlab", "pysharp" => "python", _ => language };

    private static string Fence(string content, string language)
    {
        var longest = Backticks().Matches(content).Select(m => m.Length).DefaultIfEmpty(0).Max();
        var fence = new string('`', Math.Max(3, longest + 1));
        return $"{fence}{language}\n{content}\n{fence}";
    }

    private static void AppendText(StringBuilder text, string value)
    {
        if (text.Length > 0 && text[^1] != '\n') text.Append('\n');
        text.Append(Normalize(value));
    }

    private static string Normalize(string value) => value.Replace("\r\n", "\n");

    [GeneratedRegex(@"^cell-\d{3,}-\d+\.(png|jpg|gif|webp|svg|wav)$")] private static partial Regex OwnImageName();
    [GeneratedRegex(@"^<svg\b(?:(?!<svg\b).)*</svg>$", RegexOptions.Singleline)] private static partial Regex SingleSvg();
    [GeneratedRegex("<svg[^>]*>")] private static partial Regex SvgTag();
    [GeneratedRegex(@"\n[ \t]*(?:\n[ \t]*)+")] private static partial Regex BlankLines();
    [GeneratedRegex("^<audio\\b[^>]*\\ssrc=\"data:audio/wav;base64,([A-Za-z0-9+/=]+)\"[^>]*>\\s*</audio>$")] private static partial Regex WavPlayer();
    [GeneratedRegex("`+")] private static partial Regex Backticks();
}
