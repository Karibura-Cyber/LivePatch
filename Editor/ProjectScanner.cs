using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Compilation;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace LivePatch
{
    /// <summary>Describes the project to the compile server, using the same inputs Unity gives its own compiler.</summary>
    internal static class ProjectScanner
    {
        public static InitMsg Scan(int appliedPatches)
        {
            var packages = new Dictionary<string, PackageInfo>();
            var watch = new HashSet<string> { Path.Combine(Paths.Project, "Assets") };
            var list = new List<AsmInfo>();
            foreach (var a in CompilationPipeline.GetAssemblies(AssembliesType.Editor))
            {
                if (a.name == typeof(ProjectScanner).Assembly.GetName().Name || a.sourceFiles.Length == 0) continue;
                var first = a.sourceFiles[0].Replace('\\', '/');
                if (first.StartsWith("Packages/"))
                {
                    var p = Package(first, packages);
                    // Packages from a registry are read-only, so there is nothing to reload in them.
                    if (p == null || (p.source != UnityEditor.PackageManager.PackageSource.Embedded && p.source != UnityEditor.PackageManager.PackageSource.Local)) continue;
                    watch.Add(p.resolvedPath);
                }
                list.Add(Describe(a, packages));
            }
            return new InitMsg { ProjectRoot = Paths.Project, AppliedPatches = appliedPatches, WatchDirs = watch.ToArray(), Assemblies = list.ToArray() };
        }

        static AsmInfo Describe(Assembly a, Dictionary<string, PackageInfo> packages)
        {
            var options = a.compilerOptions;
            var defines = new HashSet<string>(a.defines); var refs = new HashSet<string>(a.allReferences.Select(Path.GetFullPath));
            var unsafeCode = options.AllowUnsafeCode;
            var lang = Get<string>(options, "LanguageVersion"); if (string.IsNullOrEmpty(lang)) lang = "9.0";
            foreach (var rsp in options.ResponseFiles ?? new string[0])
            {
                if (!File.Exists(rsp)) continue;
                var data = CompilationPipeline.ParseResponseFile(rsp, Paths.Project, CompilationPipeline.GetSystemAssemblyDirectories(options.ApiCompatibilityLevel));
                defines.UnionWith(data.Defines); refs.UnionWith(data.FullPathReferences); unsafeCode |= data.Unsafe;
                foreach (var o in data.OtherArguments) if (o.StartsWith("-langversion:") || o.StartsWith("/langversion:")) lang = o.Substring(13);
            }
            var asmdef = CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName(a.name);
            var analyzers = (Get<string[]>(options, "RoslynAnalyzerDllPaths") ?? new string[0]).Select(Path.GetFullPath)
                // Unity's own generators only produce editor bookkeeping that a patch never needs.
                .Where(p => !p.Replace('\\', '/').StartsWith(Paths.Contents.Replace('\\', '/'))).ToArray();
            return new AsmInfo
            {
                Name = a.name, OutputPath = Path.GetFullPath(a.outputPath), LangVersion = lang, AllowUnsafe = unsafeCode, IsEditor = (a.flags & AssemblyFlags.EditorAssembly) != 0,
                RootDir = string.IsNullOrEmpty(asmdef) ? "" : Path.GetDirectoryName(Full(asmdef, packages)),
                Sources = a.sourceFiles, FullPaths = a.sourceFiles.Select(s => Full(s, packages)).ToArray(),
                References = refs.ToArray(), Defines = defines.ToArray(), Analyzers = analyzers
            };
        }

        static T Get<T>(object o, string property) where T : class { var p = o.GetType().GetProperty(property); return p == null ? null : p.GetValue(o, null) as T; }

        static PackageInfo Package(string path, Dictionary<string, PackageInfo> cache)
        {
            var name = path.Split('/')[1]; PackageInfo p;
            if (!cache.TryGetValue(name, out p)) cache[name] = p = PackageInfo.FindForAssetPath("Packages/" + name + "/package.json");
            return p;
        }

        /// <summary>"Packages/com.x/…" is a virtual path; everything else is relative to the project.</summary>
        static string Full(string path, Dictionary<string, PackageInfo> packages)
        {
            path = path.Replace('\\', '/');
            if (path.StartsWith("Packages/"))
            {
                var p = Package(path, packages);
                if (p != null) return Path.GetFullPath(p.resolvedPath + path.Substring(("Packages/" + p.name).Length));
            }
            return Path.GetFullPath(path);
        }
    }
}
