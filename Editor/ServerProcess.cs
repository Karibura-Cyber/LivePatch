using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace LivePatch
{
    internal static class Paths
    {
        // Resolved on the main thread, then used from background threads.
        public static readonly string Project = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        public static readonly string Library = Path.Combine(Project, "Library", "LivePatch");
        public static readonly string Patches = Path.Combine(Library, "patches");
        public static readonly string PortFile = Path.Combine(Library, "server.port");
        public static readonly string Contents = EditorApplication.applicationContentsPath;
        public static readonly string Package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(Paths).Assembly).resolvedPath;
        public static void Touch() { Directory.CreateDirectory(Library); Directory.CreateDirectory(Patches); }
    }

    /// <summary>
    /// The compile server runs on the .NET runtime and Roslyn that ship inside the Unity editor, so there is nothing to
    /// install. It is compiled from source on first use and outlives domain reloads, which keeps Roslyn warm.
    /// </summary>
    internal static class ServerProcess
    {
        const string Dll = "LivePatch.Server.dll";

        public static TcpClient Connect(Action<string> status)
        {
            var c = TryConnect();
            if (c != null) return c;
            string dotnet, csc; Locate(out dotnet, out csc);
            var dir = Build(dotnet, csc, status);
            status("Starting the compile server");
            if (File.Exists(Paths.PortFile)) File.Delete(Paths.PortFile);
            var psi = Info(dotnet, Quote(Path.Combine(dir, Dll)) + " " + Quote(Paths.PortFile) + " " + Process.GetCurrentProcess().Id);
            psi.RedirectStandardOutput = psi.RedirectStandardError = false;
            Process.Start(psi);
            for (int i = 0; i < 400; i++) { Thread.Sleep(25); if (File.Exists(Paths.PortFile) && (c = TryConnect()) != null) return c; }
            throw new Exception("compile server did not start");
        }

        static TcpClient TryConnect()
        {
            try
            {
                if (!File.Exists(Paths.PortFile)) return null;
                var l = File.ReadAllLines(Paths.PortFile);
                var c = new TcpClient(); c.Connect("127.0.0.1", int.Parse(l[0])); c.NoDelay = true;
                Wire.Send(c.GetStream(), Wire.PackStrings(MsgKind.Hello, l[1]));
                return c;
            }
            catch (Exception) { return null; }
        }

        static void Locate(out string dotnet, out string csc)
        {
            var exe = Path.DirectorySeparatorChar == '\\' ? "dotnet.exe" : "dotnet";
            var roots = new[] { Paths.Contents, Path.Combine(Paths.Contents, "Resources"), Path.Combine(Paths.Contents, "Resources", "Scripting") };
            dotnet = roots.SelectMany(r => new[] { Path.Combine(r, "NetCoreRuntime", exe), Path.Combine(r, "DotNetSdk", exe) }).FirstOrDefault(File.Exists);
            csc = roots.Select(r => Path.Combine(r, "DotNetSdkRoslyn", "csc.dll")).FirstOrDefault(File.Exists);
            // Unity has moved these folders between versions; fall back to looking for them.
            if (dotnet == null) dotnet = Directory.GetFiles(Paths.Contents, exe, SearchOption.AllDirectories).FirstOrDefault(f => Directory.Exists(Path.Combine(Path.GetDirectoryName(f), "shared")));
            if (csc == null) csc = Directory.GetFiles(Paths.Contents, "csc.dll", SearchOption.AllDirectories).FirstOrDefault(f => File.Exists(Path.Combine(Path.GetDirectoryName(f), "Microsoft.CodeAnalysis.CSharp.dll")));
            if (dotnet == null || csc == null) throw new Exception("could not find Unity's bundled .NET runtime or Roslyn under " + Paths.Contents);
        }

        static string Build(string dotnet, string csc, Action<string> status)
        {
            var sources = Directory.GetFiles(Path.Combine(Paths.Package, "Server~"), "*.cs").Concat(new[] { Path.Combine(Paths.Package, "Editor", "Core", "Protocol.cs") }).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            string hash;
            using (var md5 = MD5.Create())
                hash = BitConverter.ToString(md5.ComputeHash(Encoding.UTF8.GetBytes(csc + string.Concat(sources.Select(File.ReadAllText))))).Replace("-", "").Substring(0, 12);
            var dir = Path.Combine(Paths.Library, "server-" + hash);
            if (File.Exists(Path.Combine(dir, "ok"))) return dir;

            status("Building the compile server (first run only)");
            Directory.CreateDirectory(dir);
            var fx = Directory.GetDirectories(Path.Combine(Path.GetDirectoryName(dotnet), "shared", "Microsoft.NETCore.App")).OrderBy(d => { Version v; return Version.TryParse(Path.GetFileName(d).Split('-')[0], out v) ? v : new Version(0, 0); }).Last();
            var roslyn = Path.GetDirectoryName(csc); var cecil = Path.Combine(Paths.Package, "Server~", "Mono.Cecil.dll");
            var refs = Directory.GetFiles(fx, "*.dll").Where(f =>
            {
                var n = Path.GetFileName(f);
                return !n.Contains("Native") && (n.StartsWith("System.") || n == "mscorlib.dll" || n == "netstandard.dll");
            }).ToList();
            foreach (var n in new[] { "Microsoft.CodeAnalysis.dll", "Microsoft.CodeAnalysis.CSharp.dll" }) { refs.Add(Path.Combine(roslyn, n)); File.Copy(Path.Combine(roslyn, n), Path.Combine(dir, n), true); }
            refs.Add(cecil); File.Copy(cecil, Path.Combine(dir, "Mono.Cecil.dll"), true);
            // Some Unity versions ship newer copies of these next to Roslyn than in the runtime.
            foreach (var n in new[] { "System.Collections.Immutable.dll", "System.Reflection.Metadata.dll" })
            {
                var local = Path.Combine(roslyn, n); if (!File.Exists(local)) continue;
                var shared = refs.FindIndex(r => Path.GetFileName(r) == n);
                if (shared >= 0 && System.Reflection.AssemblyName.GetAssemblyName(refs[shared]).Version >= System.Reflection.AssemblyName.GetAssemblyName(local).Version) continue;
                if (shared >= 0) refs[shared] = local; else refs.Add(local);
                File.Copy(local, Path.Combine(dir, n), true);
            }
            var rsp = new StringBuilder("-nostdlib\n-target:exe\n-langversion:9\n-optimize+\n-nologo\n-out:" + Quote(Path.Combine(dir, Dll)) + "\n");
            foreach (var r in refs) rsp.Append("-r:").Append(Quote(r)).Append('\n');
            foreach (var s in sources) rsp.Append(Quote(s)).Append('\n');
            File.WriteAllText(Path.Combine(dir, "server.rsp"), rsp.ToString());
            string output;
            if (Run(dotnet, Quote(csc) + " -noconfig @" + Quote(Path.Combine(dir, "server.rsp")), out output) != 0) throw new Exception("could not build the compile server:\n" + output);
            File.WriteAllText(Path.Combine(dir, "LivePatch.Server.runtimeconfig.json"),
                "{\"runtimeOptions\":{\"framework\":{\"name\":\"Microsoft.NETCore.App\",\"version\":\"" + Path.GetFileName(fx) + "\"},\"configProperties\":{\"System.GC.Concurrent\":true}}}");
            File.WriteAllText(Path.Combine(dir, "ok"), "");
            foreach (var old in Directory.GetDirectories(Paths.Library, "server-*")) if (old != dir) try { Directory.Delete(old, true); } catch (Exception) { }
            return dir;
        }

        static string Quote(string s) { return "\"" + s + "\""; }

        static ProcessStartInfo Info(string exe, string args)
        {
            var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Paths.Project };
            psi.EnvironmentVariables["DOTNET_MULTILEVEL_LOOKUP"] = "0";
            psi.EnvironmentVariables["DOTNET_ROOT"] = "";
            return psi;
        }

        public static int Run(string exe, string args, out string output)
        {
            using (var p = Process.Start(Info(exe, args)))
            {
                var err = new StringBuilder();
                p.ErrorDataReceived += (s, e) => { if (e.Data != null) err.AppendLine(e.Data); };
                p.BeginErrorReadLine();
                output = p.StandardOutput.ReadToEnd(); p.WaitForExit(); output += err;
                return p.ExitCode;
            }
        }
    }
}
