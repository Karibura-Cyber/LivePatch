using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace LivePatch.Server
{
    static class Program
    {
        static readonly Workspace Ws = new Workspace();
        static readonly HashSet<string> Pending = new HashSet<string>(Workspace.PathComparer), PendingAssets = new HashSet<string>(Workspace.PathComparer);
        static readonly AutoResetEvent Wake = new AutoResetEvent(false);
        static readonly List<FileSystemWatcher> Watchers = new List<FileSystemWatcher>();
        static string[] _watchDirs = new string[0];
        static Stream _client;
        static CancellationTokenSource _warm = new CancellationTokenSource();
        static volatile bool _ready;
        static long _firstEventTicks;
        static bool _failed;

        static int Main(string[] args)
        {
            var portFile = args[0]; var parent = int.Parse(args[1]);
            var token = Guid.NewGuid().ToString("N");
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            File.WriteAllText(portFile + ".tmp", ((IPEndPoint)listener.LocalEndpoint).Port + "\n" + token + "\n" + Process.GetCurrentProcess().Id);
            if (File.Exists(portFile)) File.Delete(portFile);
            File.Move(portFile + ".tmp", portFile);

            Ws.Log = s => Send(Wire.PackStrings(MsgKind.Log, s));
            new Thread(() => ExitWithParent(parent)) { IsBackground = true }.Start();
            new Thread(CompileLoop) { IsBackground = true, Priority = ThreadPriority.AboveNormal }.Start();
            while (true)
            {
                using (var c = listener.AcceptTcpClient())
                {
                    c.NoDelay = true;
                    var s = c.GetStream();
                    try { Serve(s, token); } catch (IOException) { /* domain reload or editor exit */ } catch (Exception e) { Console.Error.WriteLine(e); }
                    if (_client == s) _client = null;
                }
            }
        }

        static void ExitWithParent(int pid)
        {
            try { Process.GetProcessById(pid).WaitForExit(); } catch (Exception) { }
            Environment.Exit(0);
        }

        static void Send(byte[] m) { var c = _client; if (c == null) return; try { Wire.Send(c, m); } catch (Exception) { } }

        static void Serve(Stream s, string token)
        {
            var hello = Wire.Receive(s);
            if (hello == null) return;
            var r = new BinaryReader(new MemoryStream(hello));
            if ((MsgKind)r.ReadByte() != MsgKind.Hello || Wire.ReadStrings(r)[0] != token) return;
            _client = s;
            while (true)
            {
                var msg = Wire.Receive(s);
                if (msg == null) return;
                r = new BinaryReader(new MemoryStream(msg));
                switch ((MsgKind)r.ReadByte())
                {
                    case MsgKind.Init: Init(InitMsg.Read(r)); break;
                    case MsgKind.Rescan: Rescan(); break;
                    case MsgKind.Shutdown: Environment.Exit(0); break;
                }
            }
        }

        static void Init(InitMsg init)
        {
            var sw = Stopwatch.StartNew();
            var fp = Workspace.FingerprintOf(init);
            _warm.Cancel();
            lock (Ws)
            {
                var same = fp == Ws.Fingerprint;
                if (!same || (init.AppliedPatches == 0 && Ws.PatchCount > 0))
                {
                    _ready = false;
                    Ws.Load(init); Ws.Fingerprint = fp;
                    lock (Pending) Pending.Clear();
                }
                if (Ws.PatchCount != init.AppliedPatches)
                    Send(Wire.PackStrings(MsgKind.NeedFull, "the compile server restarted while patches were active"));
                Watch(init.WatchDirs);
                _ready = true;
            }
            Send(Wire.PackStrings(MsgKind.Ready, ((int)sw.Elapsed.TotalMilliseconds).ToString()));
            _warm = new CancellationTokenSource(); var t = _warm.Token;
            new Thread(() =>
            {
                foreach (var a in Ws.Inlinable().ToArray())
                    Send(Wire.Pack(MsgKind.NoInline, w => { w.Write(a.name); w.Write(a.mvid); w.Write(a.tokens.Count); foreach (var x in a.tokens) w.Write(x); }));
                Ws.WarmUp(t); Send(Wire.PackStrings(MsgKind.Ready, "warm")); }) { IsBackground = true }.Start();
            Wake.Set();
        }

        static void Watch(string[] dirs)
        {
            if (dirs.SequenceEqual(_watchDirs)) return;
            foreach (var w in Watchers) w.Dispose();
            Watchers.Clear(); _watchDirs = dirs;
            foreach (var d in dirs.Where(Directory.Exists))
            {
                var w = new FileSystemWatcher(Path.GetFullPath(d)) { IncludeSubdirectories = true, InternalBufferSize = 65536, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime };
                w.Changed += (_, e) => Touch(e.FullPath); w.Created += (_, e) => Touch(e.FullPath); w.Deleted += (_, e) => Touch(e.FullPath);
                w.Renamed += (_, e) => { Touch(e.OldFullPath); Touch(e.FullPath); };
                w.Error += (_, e) => Rescan();
                w.EnableRaisingEvents = true; Watchers.Add(w);
            }
        }

        static void Touch(string path)
        {
            var name = Path.GetFileName(path);
            // Same rules Unity uses to ignore files.
            if (name.Length == 0 || name[0] == '.' || name.EndsWith("~") || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || path.Contains("~" + Path.DirectorySeparatorChar)) return;
            var cs = name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
            lock (Pending)
            {
                if (Pending.Count == 0) Interlocked.Exchange(ref _firstEventTicks, Stopwatch.GetTimestamp());
                (cs ? Pending : PendingAssets).Add(path);
            }
            Wake.Set();
        }

        static void Rescan()
        {
            if (!_ready) return;
            string[] files; lock (Ws) files = Ws.AllFiles().ToArray();
            foreach (var f in files) if (Ws.Changed(f)) Touch(f);
        }

        static void CompileLoop()
        {
            while (true)
            {
                Wake.WaitOne();
                // Editors save in several steps (temp file, rename, touch). A few quiet milliseconds is enough to coalesce them.
                while (Wake.WaitOne(4)) { }
                if (!_ready) continue;
                string[] files, assets; long started;
                lock (Pending) { files = Pending.ToArray(); assets = PendingAssets.ToArray(); Pending.Clear(); PendingAssets.Clear(); started = Interlocked.Read(ref _firstEventTicks); }
                if (assets.Length > 0) Send(Wire.PackStrings(MsgKind.AssetChanged, assets));
                if (files.Length == 0) continue;
                lock (Ws)
                {
                    var saved = files.Where(File.Exists).Select(File.GetLastWriteTimeUtc).DefaultIfEmpty(DateTime.UtcNow).Max();
                    var detect = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
                    try
                    {
                        files = files.Where(Ws.Changed).ToArray();
                        // A failed edit that was undone leaves nothing to compile, but the editor still shows the old problem.
                        if (files.Length == 0) { if (_failed) { _failed = false; Send(Wire.PackStrings(MsgKind.Errors)); } continue; }
                        var sent = Ws.Apply(files, p => { p.DetectMs = detect; p.SavedAtUtcTicks = saved.Ticks; Send(p.Pack()); });
                        _failed = false;
                        // Tells the editor to clear earlier errors when a save produced no code change.
                        if (sent == 0) Send(Wire.PackStrings(MsgKind.Errors));
                    }
                    catch (CompileFailed e) { Requeue(files); Send(Wire.PackStrings(MsgKind.Errors, e.Lines)); }
                    catch (RudeEditException e) { Requeue(files); Send(Wire.PackStrings(MsgKind.NeedFull, e.Message)); }
                    catch (Exception e) { Requeue(files); Send(Wire.PackStrings(MsgKind.NeedFull, "internal: " + e)); }
                }
            }
        }

        /// <summary>A failed file goes into the next batch, so fixing file B also retries file A that depended on it.</summary>
        static void Requeue(string[] files) { _failed = true; lock (Pending) foreach (var f in files) Pending.Add(f); }
    }
}
