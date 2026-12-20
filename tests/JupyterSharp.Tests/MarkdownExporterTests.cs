using System.Text;
using JupyterSharp.Engine;
using Xunit;

namespace JupyterSharp.Tests;

public class MarkdownExporterTests
{
    private static NotebookDocument Document(params NotebookCell[] cells)
    {
        var document = new NotebookDocument();
        for (var i = 0; i < cells.Length; i++) { cells[i].Index = i; document.Cells.Add(cells[i]); }
        return document;
    }

    private static NotebookCell Code(string language, string source, params NotebookOutput[] outputs) =>
        new() { Language = language, Source = source, Outputs = [.. outputs] };

    [Fact]
    public void Equations_code_text_and_figures_keep_their_order()
    {
        var png = new byte[] { 0x89, 1, 2, 3 };
        var (markdown, images) = MarkdownExporter.Convert(Document(
            new NotebookCell { Kind = "markdown", Language = "markdown", Source = "# Title\r\n$$H=\\frac{1}{1+sRC}$$\n" },
            Code("matsharp", "x = 1", NotebookOutput.Display("text/plain", "x = 1\n"), NotebookOutput.Display("text/plain", "y = 2"),
                NotebookOutput.Display("image/png", System.Convert.ToBase64String(png)), NotebookOutput.Display("text/plain", "z = 3"))), "my lesson_images");

        Assert.Equal("# Title\n$$H=\\frac{1}{1+sRC}$$\n\n```matlab\nx = 1\n```\n\n```text\nx = 1\ny = 2\n```\n\n" +
            "![Figure 1](my%20lesson_images/cell-001-1.png)\n\n```text\nz = 3\n```\n", markdown);
        Assert.Equal(png, Assert.Single(images).Content);
    }

    [Fact]
    public void Svg_becomes_a_file_with_a_namespace_and_other_html_stays()
    {
        var (markdown, images) = MarkdownExporter.Convert(Document(
            Code("csharp", "", NotebookOutput.Display("text/html", "<svg width='1'><g/></svg>"), NotebookOutput.Display("text/html", "<b>a</b>\n\n<i>b</i>"))), "n_images");

        Assert.Equal("<svg xmlns=\"http://www.w3.org/2000/svg\" width='1'><g/></svg>", Encoding.UTF8.GetString(Assert.Single(images).Content));
        Assert.Equal("![Figure 1](n_images/cell-000-1.svg)\n\n<b>a</b>\n<i>b</i>\n", markdown);
    }

    [Fact]
    public void An_embedded_sound_becomes_a_wav_file_with_a_link()
    {
        var (markdown, images) = MarkdownExporter.Convert(Document(
            Code("matsharp", "", NotebookOutput.Display("text/html", "<audio controls src=\"data:audio/wav;base64,AQID\"></audio>"))), "n_images");

        Assert.Equal("[Listen (WAV)](n_images/cell-000-1.wav)\n", markdown);
        Assert.Equal([1, 2, 3], Assert.Single(images).Content);
    }

    [Fact]
    public void Fence_is_longer_than_the_backticks_inside() =>
        Assert.Equal("````csharp\nvar a = \"```\";\n````\n", MarkdownExporter.Convert(Document(Code("csharp", "var a = \"```\";")), "x").Markdown);

    [Fact]
    public void Save_replaces_old_figures_and_leaves_other_files()
    {
        var folder = Directory.CreateTempSubdirectory("jupytersharp-md-").FullName;
        try
        {
            var images = Directory.CreateDirectory(Path.Combine(folder, "lesson_images")).FullName;
            File.WriteAllText(Path.Combine(images, "cell-009-1.png"), "old");
            File.WriteAllText(Path.Combine(images, "photo.png"), "mine");
            MarkdownExporter.Save(Document(Code("matsharp", "plot(1)", NotebookOutput.Display("image/png", "AQID"))), Path.Combine(folder, "lesson.md"));

            Assert.Equal(["cell-000-1.png", "photo.png"], Directory.GetFiles(images).Select(Path.GetFileName).Order());
            Assert.Contains("(lesson_images/cell-000-1.png)", File.ReadAllText(Path.Combine(folder, "lesson.md")));
        }
        finally { Directory.Delete(folder, true); }
    }
}
