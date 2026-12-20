using JupyterSharp.Engine;

namespace JupyterSharp.Tests;

/// <summary>Which folder a kernel is loaded from when it is both bundled and configured (J-17).</summary>
public sealed class KernelPluginSelectionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("jupytersharp-select-").FullName;

    public void Dispose() => Directory.Delete(_root, true);

    private string Plugin(string folder, string assembly)
    {
        var path = Directory.CreateDirectory(Path.Combine(_root, folder)).FullName;
        File.WriteAllText(Path.Combine(path, "ADependency.dll"), "");
        File.WriteAllText(Path.Combine(path, assembly + ".dll"), "");
        File.WriteAllText(Path.Combine(path, assembly + ".deps.json"), "{}");
        return path;
    }

    [Fact]
    public void AConfiguredPluginReplacesTheBundledOneAndIsLoadedFirst()
    {
        var csharp = Plugin("b/csharp", "CSharp.Kernel");
        var bundledMat = Plugin("b/matsharp", "Mat.Kernel");
        var ralf = Plugin("c/ralf", "Ralf.Kernel");
        var configuredMat = Plugin("c/matsharp", "Mat.Kernel");
        Assert.Equal([configuredMat, csharp, ralf], KernelPluginLoader.SelectPluginDirectories([csharp, bundledMat], [ralf, configuredMat]));
    }

    [Fact]
    public void TheLastConfiguredCopyWins()
    {
        var first = Plugin("1", "Mat.Kernel");
        var second = Plugin("2", "Mat.Kernel");
        Assert.Equal([second], KernelPluginLoader.SelectPluginDirectories([], [first, second]));
    }

    [Fact]
    public void WithoutDuplicatesTheOrderIsBundledThenConfigured()
    {
        var a = Plugin("a", "A.Kernel");
        var b = Plugin("b", "B.Kernel");
        var empty = Directory.CreateDirectory(Path.Combine(_root, "empty")).FullName;
        Assert.Equal([a, b, empty], KernelPluginLoader.SelectPluginDirectories([a], [b, empty]));
    }
}
