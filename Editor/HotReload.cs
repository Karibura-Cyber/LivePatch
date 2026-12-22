using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace LivePatch
{
    /// <summary>
    /// Entry point. Connects to the compile server after every domain load, re-applies patches that are still valid,
    /// and makes new ones live on the main thread.
    /// </summary>
    [InitializeOnLoad]
    public static class HotReload
    {
        /// <summary>Raised on the main thread after a patch goes live, with the types it touched.</summary>
        public static event Action<IReadOnlyCollection<Type>> Reloaded;

        internal static string Status = "Off";
        internal static string Problem;
        internal static readonly List<string> History = new List<string>();

        static readonly ConcurrentQueue<Action> Main = new ConcurrentQueue<Action>();
        static readonly HashSet<string> ExternalAssets = new HashSet<string>();
        static TcpClient _client;
        static volatile bool _closing;
        static bool _wasActive = true, _reloadAfterPlay;

        internal static bool Enabled { get { return EditorPrefs.GetBool("LivePatch.Enabled", true); } set { EditorPrefs.SetBool("LivePatch.Enabled", value); } }
        internal static bool AutoFull { get { return EditorPrefs.GetBool("LivePatch.AutoFull", true); } set { EditorPrefs.SetBool("LivePatch.AutoFull", value); } }
        internal static bool LogReloads { get { return EditorPrefs.GetBool("LivePatch.Log", true); } set { EditorPrefs.SetBool("LivePatch.Log", value); } }

        static HotReload()
        {
            if (Application.isBatchMode || AssetDatabase.IsAssetImportWorkerProcess()) return;
            if (!Enabled) { HoldAutoRefresh(false); return; }
            Paths.Touch();
            NativeHelper.Load();
            Problem = Detour.Unsupported();
            if (Problem != null) { HoldAutoRefresh(false); Status = Problem; Debug.LogWarning("[LivePatch] " + Problem); return; }

            // Before anything else runs: these must beat the JIT and Awake().
            foreach (var f in Directory.GetFiles(Paths.Library, "*.noinline")) ApplyNoInline(f);
            RestorePatches();
            HotFieldTransfer.Restore();

            HoldAutoRefresh(true);
            AssemblyReloadEvents.beforeAssemblyReload += () => { _closing = true; HotFieldTransfer.Save(); Close(); };
            EditorApplication.quitting += () => { _closing = true; Send(Wire.Pack(MsgKind.Shutdown, null)); Close(); };
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.ExitingEditMode) HotFieldTransfer.BeforePlay();
                if (s == PlayModeStateChange.EnteredPlayMode) AddedMessages.Install();
                if (s == PlayModeStateChange.EnteredEditMode) HotFieldTransfer.AfterPlay();
                if (s == PlayModeStateChange.EnteredEditMode && _reloadAfterPlay) FullReload();
            };
            EditorApplication.update += Pump;
            EditorApplication.delayCall += Start;
        }

        /// <summary>
        /// Unity normally recompiles and reloads the domain when it regains focus. While LivePatch is active that is held
        /// back; the hold is a native counter that survives domain reloads, so it is taken once per editor session.
        /// </summary>
        static void HoldAutoRefresh(bool hold)
        {
            const string key = "LivePatch.HoldsAutoRefresh";
            if (SessionState.GetBool(key, false) == hold) return;
            SessionState.SetBool(key, hold);
            if (hold) AssetDatabase.DisallowAutoRefresh(); else AssetDatabase.AllowAutoRefresh();
        }

        // ------------------------------------------------------------------ connection

        internal static void Start()
        {
            if (EditorApplication.isCompiling) { EditorApplication.delayCall += Start; return; }
            HotFieldTransfer.Restore();
            InitMsg init;
            try { init = ProjectScanner.Scan(PatchRuntime.Applied); }
            catch (Exception e) { Status = "error"; Debug.LogException(e); return; }
            Status = "Connecting";
            new Thread(() => Listen(init)) { IsBackground = true, Name = "LivePatch" }.Start();
        }

        static void Listen(InitMsg init)
        {
            try
            {
                var client = _client = ServerProcess.Connect(s => Status = s);
                var stream = client.GetStream();
                Wire.Send(stream, init.Pack());
                while (true)
                {
                    var msg = Wire.Receive(stream);
                    if (msg == null) break;
                    try { Handle(msg); }
                    catch (Exception e) { var x = e; Main.Enqueue(() => NeedFull("patch could not be applied: " + x)); }
                }
                if (!_closing) Status = "The compile server stopped. Press Restart server.";
            }
            catch (Exception e) { if (!_closing) { Status = "error: " + e.Message; Main.Enqueue(() => Debug.LogWarning("[LivePatch] " + e.Message)); } }
        }

        static void Handle(byte[] msg)
        {
            var r = new BinaryReader(new MemoryStream(msg));
            switch ((MsgKind)r.ReadByte())
            {
                case MsgKind.Patch:
                    // Loading and JIT-compiling happen here, off the main thread.
                    var prepared = PatchRuntime.Prepare(PatchMsg.Read(r));
                    Main.Enqueue(() => GoLive(prepared, msg));
                    break;
                case MsgKind.Errors:
                    var lines = Wire.ReadStrings(r);
                    Main.Enqueue(() => { Problem = lines.Length == 0 ? null : string.Join("\n", lines); foreach (var l in lines.Take(10)) Debug.LogError(l); StatusWindow.Refresh(); });
                    break;
                case MsgKind.NeedFull: var why = Wire.ReadStrings(r)[0]; Main.Enqueue(() => NeedFull(why)); break;
                case MsgKind.Ready: Wire.ReadStrings(r); Status = "Ready"; Main.Enqueue(StatusWindow.Refresh); break;
                case MsgKind.Log: var text = Wire.ReadStrings(r)[0]; Main.Enqueue(() => Debug.Log("[LivePatch] " + text)); break;
                case MsgKind.AssetChanged: var paths = Wire.ReadStrings(r); Main.Enqueue(() => AssetsChanged(paths)); break;
                case MsgKind.NoInline:
                    {
                        var name = r.ReadString(); var file = Path.Combine(Paths.Library, name + ".noinline");
                        File.WriteAllBytes(file, msg); Main.Enqueue(() => ApplyNoInline(file)); break;
                    }
            }
        }

        static void Send(byte[] m) { try { var c = _client; if (c != null && c.Connected) Wire.Send(c.GetStream(), m); } catch (Exception) { } }
        static void Close() { try { if (_client != null) _client.Close(); } catch (Exception) { } }

        internal static void Restart() { Send(Wire.Pack(MsgKind.Shutdown, null)); Close(); try { File.Delete(Paths.PortFile); } catch (Exception) { } EditorApplication.delayCall += Start; }

        static void ApplyNoInline(string file)
        {
            try
            {
                var r = new BinaryReader(new MemoryStream(File.ReadAllBytes(file))); r.ReadByte();
                var name = r.ReadString(); var mvid = r.ReadString();
                var a = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(x => !x.IsDynamic && x.GetName().Name == name);
                if (a == null || a.ManifestModule.ModuleVersionId.ToString() != mvid) return;
                var tokens = new int[r.ReadInt32()]; for (int i = 0; i < tokens.Length; i++) tokens[i] = r.ReadInt32();
                Detour.DisableInlining(a.ManifestModule, tokens);
            }
            catch (Exception) { }
        }

        // ------------------------------------------------------------------ main thread

        static void Pump()
        {
            Action a;
            while (Main.TryDequeue(out a)) { try { a(); } catch (Exception e) { Debug.LogException(e); } }

            var active = InternalEditorUtility.isApplicationActive;
            if (active && !_wasActive) { Send(Wire.Pack(MsgKind.Rescan, null)); ImportExternalAssets(); }
            _wasActive = active;
        }

        static void GoLive(PreparedPatch p, byte[] raw)
        {
            PatchRuntime.Commit(p);
            File.WriteAllBytes(Path.Combine(Paths.Patches, p.Msg.Id.ToString("000000") + ".patch"), raw);
            Problem = null;
            AddedMessages.Register(p.Added);
            if (p.Fields.Count > 0) ActiveEditorTracker.sharedTracker.ForceRebuild();

            var ms = (DateTime.UtcNow - new DateTime(p.Msg.SavedAtUtcTicks, DateTimeKind.Utc)).TotalMilliseconds;
            var line = string.Format("{0} — {1:0} ms (compile {2:0} ms, {3} methods{4})", string.Join(", ", p.Msg.Files.Select(Path.GetFileName)), ms, p.Msg.CompileMs + p.Msg.BuildMs, p.Msg.Detours.Length, p.Fields.Count > 0 ? ", " + p.Fields.Count + " fields" : "");
            History.Insert(0, line); if (History.Count > 50) History.RemoveAt(50);
            if (LogReloads) Debug.Log("[LivePatch] " + line);
            foreach (var w in p.Msg.Warnings) Debug.LogWarning("[LivePatch] " + w);

            Callbacks.Run(p);
            if (Reloaded != null) Reloaded(p.Types);
            if (!EditorApplication.isPlaying) EditorApplication.QueuePlayerLoopUpdate();
            InternalEditorUtility.RepaintAllViews();
        }

        static void NeedFull(string why)
        {
            Problem = why;
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                _reloadAfterPlay = AutoFull;
                Debug.LogWarning("[LivePatch] full reload needed" + (AutoFull ? " (will run when you exit Play mode): " : ": ") + why);
            }
            else if (AutoFull) { Debug.Log("[LivePatch] full reload: " + why); FullReload(); }
            else Debug.LogWarning("[LivePatch] full reload needed: " + why);
            StatusWindow.Refresh();
        }

        /// <summary>Lets Unity import, compile and reload the domain the normal way, folding all patches into the real assemblies.</summary>
        [MenuItem("Tools/LivePatch/Full Reload %&r", priority = 2)]
        public static void FullReload()
        {
            if (EditorApplication.isPlaying) { _reloadAfterPlay = true; Debug.Log("[LivePatch] will reload after Play mode"); return; }
            _reloadAfterPlay = false;
            ClearPatches();
            AssetDatabase.Refresh();
            if (!EditorApplication.isCompiling) EditorUtility.RequestScriptReload();
        }

        // ------------------------------------------------------------------ patches across domain reloads

        /// <summary>
        /// Entering Play mode reloads the domain but not the assemblies on disk. The same patches still fit, so they are
        /// replayed here, before any scene object wakes up.
        /// </summary>
        static void RestorePatches()
        {
            try
            {
                foreach (var f in Directory.GetFiles(Paths.Patches, "*.patch").OrderBy(x => x, StringComparer.Ordinal))
                {
                    var r = new BinaryReader(new MemoryStream(File.ReadAllBytes(f))); r.ReadByte();
                    var m = PatchMsg.Read(r);
                    if (!PatchRuntime.MatchesBaseline(m)) { ClearPatches(); return; }
                    var p = PatchRuntime.Prepare(m);
                    PatchRuntime.Commit(p); AddedMessages.Register(p.Added);
                }
            }
            catch (Exception e) { ClearPatches(); Debug.LogWarning("[LivePatch] " + e.Message); }
        }
        static void ClearPatches() { foreach (var f in Directory.GetFiles(Paths.Patches)) try { File.Delete(f); } catch (Exception) { } }

        // ------------------------------------------------------------------ other assets

        // Holding back auto refresh would also stop textures, models etc. from updating, so those are imported one by one.
        static void AssetsChanged(string[] paths)
        {
            if (InternalEditorUtility.isApplicationActive) return; // Unity wrote these itself
            foreach (var p in paths) ExternalAssets.Add(p);
        }
        static void ImportExternalAssets()
        {
            if (ExternalAssets.Count == 0) return;
            var all = ExternalAssets.ToArray(); ExternalAssets.Clear();
            var structural = false; var assets = Path.Combine(Paths.Project, "Assets") + Path.DirectorySeparatorChar;
            AssetDatabase.StartAssetEditing();
            try
            {
                foreach (var full in all)
                {
                    var ext = Path.GetExtension(full).ToLowerInvariant();
                    if (ext == ".asmdef" || ext == ".asmref" || ext == ".rsp" || ext == ".dll") { structural = true; continue; }
                    var p = ext == ".meta" ? full.Substring(0, full.Length - 5) : full;
                    if (!p.StartsWith(assets) || p.EndsWith(".cs")) continue;
                    var rel = "Assets/" + p.Substring(assets.Length).Replace('\\', '/');
                    if (File.Exists(p) || Directory.Exists(p)) AssetDatabase.ImportAsset(rel);
                    else structural |= !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(rel)) && PatchRuntime.Applied == 0;
                }
            }
            finally { AssetDatabase.StopAssetEditing(); }
            if (structural) NeedFull("asmdef, dll or deleted asset");
        }
    }

    /// <summary>Calls OnScriptHotReload() — static, or on every live instance — on types a patch touched.</summary>
    internal static class Callbacks
    {
        const string Name = "OnScriptHotReload";
        const BindingFlags Any = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        public static void Run(PreparedPatch p)
        {
            foreach (var t in p.Types)
            {
                if (t.ContainsGenericParameters) continue;
                var m = t.GetMethod(Name, Any, null, Type.EmptyTypes, null);
                var hot = PatchRuntime.Added.FirstOrDefault(a => a.Owner == t && a.Name == Name).Method;
                if (m != null) Invoke(t, m.IsStatic, o => m.Invoke(o, null));
                else if (hot != null) Invoke(t, hot.GetParameters().Length == 0, o => hot.Invoke(null, o == null ? null : new[] { o }));
            }
        }
        static void Invoke(Type t, bool isStatic, Action<object> call)
        {
            try
            {
                if (isStatic) call(null);
                else if (typeof(UnityEngine.Object).IsAssignableFrom(t)) foreach (var o in Resources.FindObjectsOfTypeAll(t)) call(o);
            }
            catch (TargetInvocationException e) { Debug.LogException(e.InnerException); }
        }
    }
}
