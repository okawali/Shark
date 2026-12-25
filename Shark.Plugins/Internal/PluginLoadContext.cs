using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;

namespace Shark.Plugins.Internal
{
    internal sealed class PluginLoadContext : AssemblyLoadContext
    {
        private static readonly HashSet<string> SharedExactAssemblies = new(StringComparer.OrdinalIgnoreCase)
        {
            "Shark.Commons",
            "Microsoft.Extensions.Configuration.Abstractions",
            "Microsoft.Extensions.DependencyInjection.Abstractions",
            "Microsoft.Extensions.Logging.Abstractions",
            "Microsoft.Extensions.Options",
            "netstandard",
            "mscorlib",
            "Microsoft.CSharp"
        };

        private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        private readonly string _assemblyPath;
        private readonly string _directory;
        private readonly string _directoryPrefix;
        private readonly AssemblyDependencyResolver _resolver;
        private readonly AssemblyLoadContext _hostContext;

        public string AssemblyPath => _assemblyPath;

        public PluginLoadContext(string assemblyPath)
            : base(Path.GetFileNameWithoutExtension(assemblyPath), isCollectible: false)
        {
            _assemblyPath = Path.GetFullPath(assemblyPath);
            _directory = Path.GetDirectoryName(_assemblyPath)
                ?? throw new InvalidOperationException($"Cannot determine directory for plugin assembly '{_assemblyPath}'.");
            _directoryPrefix = _directory.EndsWith(Path.DirectorySeparatorChar)
                ? _directory
                : _directory + Path.DirectorySeparatorChar;
            _resolver = new AssemblyDependencyResolver(_assemblyPath);
            _hostContext = GetLoadContext(typeof(PluginLoadContext).Assembly) ?? Default;
        }

        public Assembly LoadPluginAssembly() => LoadFromAssemblyPath(_assemblyPath);

        internal static bool IsSharedHostAssembly(string assemblySimpleName)
        {
            if (SharedExactAssemblies.Contains(assemblySimpleName))
            {
                return true;
            }

            if (assemblySimpleName.Equals("System", StringComparison.OrdinalIgnoreCase)
                || assemblySimpleName.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
                || assemblySimpleName.StartsWith("Microsoft.Win32.", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (string.IsNullOrEmpty(assemblyName.Name))
            {
                return null;
            }

            // Share ONLY explicit plugin contract + runtime BCL assemblies with the host context.
            if (IsSharedHostAssembly(assemblyName.Name))
            {
                try
                {
                    return _hostContext.LoadFromAssemblyName(assemblyName);
                }
                catch (Exception exception) when (exception is FileNotFoundException or FileLoadException or BadImageFormatException)
                {
                    // Fall through to plugin-local resolution if the host does not contain this assembly.
                }
            }

            // Resolve plugin-private dependencies via deps.json FIRST so they stay isolated from host packages (e.g., YamlDotNet).
            var path = _resolver.ResolveAssemblyToPath(assemblyName);
            if (path is not null && File.Exists(path))
            {
                return LoadFromAssemblyPath(path);
            }

            // Support loose assemblies & satellite assemblies while enforcing strict containment within _directory.
            if (!IsSafeFileNameSegment(assemblyName.Name))
            {
                return null;
            }

            var culture = assemblyName.CultureName;
            string candidateDirectory = string.IsNullOrEmpty(culture) || culture.Equals("neutral", StringComparison.OrdinalIgnoreCase)
                ? _directory
                : Path.GetFullPath(Path.Combine(_directory, culture));

            string candidatePath = Path.GetFullPath(Path.Combine(candidateDirectory, assemblyName.Name + ".dll"));
            if (!IsPathWithinPluginDirectory(candidatePath))
            {
                return null;
            }

            return File.Exists(candidatePath) ? LoadFromAssemblyPath(candidatePath) : null;
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            if (path is not null && File.Exists(path))
            {
                return LoadUnmanagedDllFromPath(path);
            }

            foreach (var name in GetNativeLibraryNames(unmanagedDllName))
            {
                string candidatePath = Path.IsPathRooted(name)
                    ? name
                    : Path.GetFullPath(Path.Combine(_directory, name));

                if (!Path.IsPathRooted(name) && !IsPathWithinPluginDirectory(candidatePath))
                {
                    continue;
                }

                if (File.Exists(candidatePath))
                {
                    return LoadUnmanagedDllFromPath(candidatePath);
                }
            }

            // Let the runtime continue with its normal system-library search.
            return IntPtr.Zero;
        }

        private bool IsPathWithinPluginDirectory(string fullPath)
        {
            return fullPath.StartsWith(_directoryPrefix, PathComparison);
        }

        private static bool IsSafeFileNameSegment(string segment)
        {
            return !string.IsNullOrEmpty(segment)
                && !segment.Contains(Path.DirectorySeparatorChar)
                && !segment.Contains(Path.AltDirectorySeparatorChar)
                && !segment.Contains("..", StringComparison.Ordinal);
        }

        private static IEnumerable<string> GetNativeLibraryNames(string name)
        {
            if (Path.IsPathRooted(name))
            {
                yield return name;
                yield break;
            }

            if (OperatingSystem.IsWindows())
            {
                yield return name;
                if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                    && !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    yield return name + ".dll";
                }
                yield break;
            }

            var extension = OperatingSystem.IsMacOS() ? ".dylib" : ".so";
            var prefixAllowed = !name.Contains(Path.DirectorySeparatorChar);
            var hasSoSuffix = OperatingSystem.IsLinux()
                && (name.EndsWith(".so", StringComparison.Ordinal) || name.Contains(".so.", StringComparison.Ordinal));

            string[] candidates = hasSoSuffix
                ? [name, name + extension]
                : [name + extension, name];

            foreach (var candidate in candidates)
            {
                yield return candidate;
                if (prefixAllowed) yield return "lib" + candidate;
            }
        }
    }
}
