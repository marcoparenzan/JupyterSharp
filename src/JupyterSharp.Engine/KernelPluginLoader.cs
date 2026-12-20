using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using JupyterSharp.Kernels.Abstractions;

namespace JupyterSharp.Engine;

/// <summary>
/// Discovers and loads kernel plugins. Every kernel is one: the four shipped with JupyterSharp
/// (csharp, fsharp, powershell, powerfx), which JupyterSharp.Host and the CLI publish into their own
/// <c>kernels/&lt;id&gt;</c> folders, and those each library implements in its own repo (PySharp, MatSharp,
/// NDSharp, ...). The search always covers <c>&lt;host base dir&gt;/kernels/*</c>, then the directories of
/// <paramref name="kernelPathsOverride"/> if given (e.g. the CLI's <c>--kernel-paths</c>), else of
/// <c>JUPYTERSHARP_KERNEL_PATHS</c> (an OS path-list, one directory per plugin — each expected to be that
/// plugin project's own <c>dotnet publish</c> output). A configured directory replaces a bundled one that holds the same
/// plugin assembly, and a later configured directory an earlier one: the choice is made before anything is loaded, because
/// one process cannot load two copies of an assembly (see <see cref="SelectPluginDirectories"/>).
///
/// Every plugin loads into the default load context via <see cref="Assembly.LoadFrom"/>, which —
/// specifically for this case — comes with .NET's own "LoadFrom context" dependency probing: an
/// assembly that can't otherwise be resolved is looked for beside the assembly that requested it,
/// so a plugin's own private dependencies (everything <c>dotnet publish</c> copied into its
/// folder) are found automatically with no code here.
///
/// An earlier version of this loader gave each plugin its own collectible
/// <see cref="System.Runtime.Loader.AssemblyLoadContext"/> for stronger version isolation between
/// plugins (relevant since e.g. the Ralf plugin drags in Azure SDK/Speech SDK versions). That
/// produced a reproducible failure instead: running a builtin kernel (C# *or* F#, both of which do
/// their own dynamic/JIT compilation) before a plugin's first use made that plugin's own
/// same-folder dependency resolution start failing with "operation is not legal in the current
/// state" — evidence of the two dynamic-compilation engines interacting with custom
/// AssemblyLoadContexts in a way not fully understood, not something to ship. A single shared load
/// context is the simpler, correct-first choice for what this actually is: a handful of known plugins
/// on one person's machine, not an untrusted multi-tenant plugin host — version conflicts between
/// them are a real but much smaller risk than a host that intermittently fails to load a kernel.
/// </summary>
public static class KernelPluginLoader
{
    public static IReadOnlyDictionary<string, IKernelPlugin> DiscoverPlugins(TextWriter warnings, IEnumerable<string>? kernelPathsOverride = null)
    {
        var plugins = new Dictionary<string, IKernelPlugin>();
        foreach (var directory in ResolvePluginDirectories(kernelPathsOverride))
        {
            try
            {
                var plugin = LoadPlugin(directory);
                if (plugin is null)
                {
                    warnings.WriteLine($"JupyterSharp: no IKernelPlugin found in '{directory}', skipping.");
                    continue;
                }
                plugins[plugin.KernelId] = plugin;
            }
            catch (Exception ex)
            {
                warnings.WriteLine($"JupyterSharp: failed to load kernel plugin from '{directory}': {ex.Message}");
            }
        }
        return plugins;
    }

    private static IEnumerable<string> ResolvePluginDirectories(IEnumerable<string>? overridePaths)
    {
        var bundledRoot = Path.Combine(AppContext.BaseDirectory, "kernels");
        IEnumerable<string> bundled = Directory.Exists(bundledRoot) ? Directory.GetDirectories(bundledRoot).Order(StringComparer.Ordinal) : [];
        var configured = overridePaths
            ?? (Environment.GetEnvironmentVariable("JUPYTERSHARP_KERNEL_PATHS") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return SelectPluginDirectories(bundled, configured.Where(Directory.Exists));
    }

    /// <summary>
    /// One directory per plugin assembly, in load order. The order matters because all plugins share one load context and a
    /// dependency is taken from the first folder that has it: a configured plugin that replaces a bundled one comes first, so
    /// it finds its own dependencies and not the bundled plugins' older copies; then the other bundled plugins; then the
    /// configured plugins that replace nothing.
    /// </summary>
    internal static IReadOnlyList<string> SelectPluginDirectories(IEnumerable<string> bundled, IEnumerable<string> configured)
    {
        // A folder without a main assembly stands for itself, so that the caller can still warn about it.
        static string Key(string directory) => MainAssembly(directory) is { } path ? Path.GetFileName(path) : Path.GetFullPath(directory);

        var bundledByKey = bundled.Select(directory => (Key: Key(directory), Directory: directory)).ToList();
        var configuredByKey = new List<(string Key, string Directory)>();
        foreach (var directory in configured)
        {
            var key = Key(directory);
            configuredByKey.RemoveAll(entry => SameKey(entry.Key, key));
            configuredByKey.Add((key, directory));
        }

        bool IsBundled(string key) => bundledByKey.Any(entry => SameKey(entry.Key, key));
        bool IsConfigured(string key) => configuredByKey.Any(entry => SameKey(entry.Key, key));
        return [.. configuredByKey.Where(entry => IsBundled(entry.Key)).Select(entry => entry.Directory),
            .. bundledByKey.Where(entry => !IsConfigured(entry.Key)).Select(entry => entry.Directory),
            .. configuredByKey.Where(entry => !IsBundled(entry.Key)).Select(entry => entry.Directory)];

        static bool SameKey(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A `dotnet publish` output has exactly one &lt;name&gt;.deps.json, next to its matching main DLL; every other
    /// DLL in the folder is a dependency and has no deps.json of its own.</summary>
    private static string? MainAssembly(string directory) =>
        Directory.GetFiles(directory, "*.dll").FirstOrDefault(dll => File.Exists(Path.ChangeExtension(dll, ".deps.json")));

    private static IKernelPlugin? LoadPlugin(string directory)
    {
        if (MainAssembly(directory) is not { } mainAssemblyPath) return null;

        RegisterNativeProbing(directory);
        var assembly = Assembly.LoadFrom(mainAssemblyPath);
        RegisterDependencyResolver(mainAssemblyPath);
        var pluginType = assembly.GetTypes().FirstOrDefault(t =>
            typeof(IKernelPlugin).IsAssignableFrom(t) && t is { IsAbstract: false, IsInterface: false });
        return pluginType is null ? null : (IKernelPlugin)Activator.CreateInstance(pluginType)!;
    }

    private static readonly List<AssemblyDependencyResolver> Resolvers = new();
    private static readonly List<string> PluginDirectories = new();
    private static bool _resolvingHooked;

    /// <summary>LoadFrom finds a plugin's managed dependencies only when they sit next to it. Assemblies that a package
    /// ships per platform (<c>runtimes/&lt;rid&gt;/lib/...</c>, e.g. PowerShell's System.Management.Automation) are only known
    /// to the plugin's own <c>.deps.json</c>: resolve them through it, still in the default load context.
    /// This handler runs <i>before</i> .NET's own LoadFrom probing (the Resolving event comes first), so it must do what that probing does too:
    /// a dependency that <c>deps.json</c> does not list (a project reference copied beside the plugin, such as MathemaSharp.Geometry) is looked for
    /// in the plugin folders. Without that, an assembly loaded here is no longer "a LoadFrom assembly" and its own dependencies are not probed.</summary>
    private static void RegisterDependencyResolver(string mainAssemblyPath)
    {
        lock (Resolvers)
        {
            Resolvers.Add(new AssemblyDependencyResolver(mainAssemblyPath));
            PluginDirectories.Add(Path.GetDirectoryName(mainAssemblyPath)!);
            if (_resolvingHooked) return;
            _resolvingHooked = true;
            AssemblyLoadContext.Default.Resolving += (context, name) =>
            {
                AssemblyDependencyResolver[] resolvers;
                string[] directories;
                lock (Resolvers) { resolvers = Resolvers.ToArray(); directories = PluginDirectories.ToArray(); }
                foreach (var resolver in resolvers)
                    if (resolver.ResolveAssemblyToPath(name) is { } path && File.Exists(path)) return context.LoadFromAssemblyPath(path);
                if (name.Name is null) return null;
                foreach (var directory in directories)
                {
                    var candidate = Path.Combine(directory, name.Name + ".dll");
                    if (File.Exists(candidate)) return context.LoadFromAssemblyPath(candidate);
                }
                return null;
            };
        }
    }

    private static readonly List<string> NativeDirectories = new();
    private static bool _nativeHooked;

    /// <summary>LoadFrom resolves managed dependencies next to the plugin but not native ones (SkiaSharp, OpenCvSharp, ...),
    /// so probe the plugin's <c>runtimes/&lt;rid&gt;/native</c> folder and its root for them.</summary>
    private static void RegisterNativeProbing(string directory)
    {
        lock (NativeDirectories)
        {
            var rid = RuntimeInformation.RuntimeIdentifier;
            var arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
            var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
            NativeDirectories.Add(Path.Combine(directory, "runtimes", $"{os}-{arch}", "native"));
            NativeDirectories.Add(Path.Combine(directory, "runtimes", rid, "native"));
            NativeDirectories.Add(directory);
            if (_nativeHooked) return;
            _nativeHooked = true;
            AssemblyLoadContext.Default.ResolvingUnmanagedDll += (_, name) =>
            {
                string[] candidates = OperatingSystem.IsWindows() ? new[] { name, name + ".dll" }
                    : OperatingSystem.IsMacOS() ? new[] { name, name + ".dylib", "lib" + name + ".dylib" }
                    : new[] { name, name + ".so", "lib" + name + ".so" };
                string[] dirs;
                lock (NativeDirectories) dirs = NativeDirectories.ToArray();
                foreach (var dir in dirs)
                    foreach (var c in candidates)
                    {
                        var path = Path.Combine(dir, c);
                        if (File.Exists(path) && NativeLibrary.TryLoad(path, out var handle)) return handle;
                    }
                return IntPtr.Zero;
            };
        }
    }
}
