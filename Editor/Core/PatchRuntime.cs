using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace LivePatch
{
    internal struct AddedMethod { public Type Owner; public string Name; public MethodInfo Method; }

    /// <summary>A patch that has been loaded and JIT-compiled but is not live yet.</summary>
    internal sealed class PreparedPatch
    {
        public PatchMsg Msg;
        public KeyValuePair<IntPtr, IntPtr>[] Jumps;
        public List<HotField> Fields = new List<HotField>();
        public List<AddedMethod> Added = new List<AddedMethod>();
        public HashSet<Type> Types = new HashSet<Type>();
    }

    internal static class PatchRuntime
    {
        static readonly Dictionary<string, Assembly> Loaded = new Dictionary<string, Assembly>();
        static bool _hooked;

        /// <summary>Owner type → field name → current state.</summary>
        public static readonly Dictionary<Type, Dictionary<string, HotField>> Fields = new Dictionary<Type, Dictionary<string, HotField>>();
        public static readonly List<AddedMethod> Added = new List<AddedMethod>();
        public static int Applied;

        static Assembly Find(string name)
        {
            lock (Loaded)
            {
                Assembly a;
                if (Loaded.TryGetValue(name, out a)) return a;
                foreach (var x in AppDomain.CurrentDomain.GetAssemblies()) if (!x.IsDynamic && x.GetName().Name == name) return Loaded[name] = x;
                return null;
            }
        }

        public static bool MatchesBaseline(PatchMsg p)
        {
            for (int i = 0; i + 1 < p.Baselines.Length; i += 2)
            {
                var a = Find(p.Baselines[i]);
                if (a != null && a.ManifestModule.ModuleVersionId.ToString() != p.Baselines[i + 1]) return false;
            }
            return true;
        }

        /// <summary>All the slow work (load, resolve, JIT). Runs on the network thread so the main thread only writes jumps.</summary>
        public static PreparedPatch Prepare(PatchMsg p)
        {
            if (!_hooked) { _hooked = true; AppDomain.CurrentDomain.AssemblyResolve += (s, e) => Find(new AssemblyName(e.Name).Name); }
            var asm = Assembly.Load(p.Dll, p.Pdb);
            lock (Loaded) Loaded[p.AssemblyName] = asm;
            var module = asm.ManifestModule;
            var r = new PreparedPatch { Msg = p, Jumps = new KeyValuePair<IntPtr, IntPtr>[p.Detours.Length] };
            for (int i = 0; i < p.Detours.Length; i++)
            {
                var d = p.Detours[i]; var target = Find(d.Assembly);
                if (target == null) throw new InvalidOperationException("assembly not loaded: " + d.Assembly);
                var from = target.ManifestModule.ResolveMethod(d.Target); var to = module.ResolveMethod(d.Replacement);
                r.Jumps[i] = new KeyValuePair<IntPtr, IntPtr>(Detour.Entry(from), Detour.Entry(to));
                r.Types.Add(from.DeclaringType);
            }
            foreach (var f in p.Fields)
            {
                var h = new HotField { Owner = Find(f.Assembly).ManifestModule.ResolveType(f.OwnerType), Name = f.Name, Kind = f.Kind, IsStatic = f.IsStatic, IsSerialized = f.IsSerialized };
                if (f.Kind != HotFieldKind.Removed) h.Bind(module.ResolveType(f.Holder));
                r.Fields.Add(h); r.Types.Add(h.Owner);
            }
            foreach (var m in p.AddedMethods)
            {
                var owner = Find(m.Assembly).ManifestModule.ResolveType(m.OwnerType);
                r.Added.Add(new AddedMethod { Owner = owner, Name = m.Name, Method = (MethodInfo)module.ResolveMethod(m.Method) }); r.Types.Add(owner);
            }
            return r;
        }

        /// <summary>Makes a prepared patch live. Main thread only.</summary>
        public static void Commit(PreparedPatch p)
        {
            foreach (var j in p.Jumps) Detour.Write(j.Key, j.Value);
            foreach (var f in p.Fields)
            {
                Dictionary<string, HotField> map;
                if (!Fields.TryGetValue(f.Owner, out map)) Fields[f.Owner] = map = new Dictionary<string, HotField>();
                HotField old;
                // New attributes on a field that was itself added at runtime: keep its storage, use the new drawer info.
                if (f.Kind == HotFieldKind.AttributesChanged && map.TryGetValue(f.Name, out old) && old.Storage != null) f.Storage = old.Storage;
                else if (f.Kind == HotFieldKind.Added) f.Storage = f;
                else if (f.Kind == HotFieldKind.Removed && map.TryGetValue(f.Name, out old)) f.Storage = old.Storage;
                map[f.Name] = f;
            }
            Added.AddRange(p.Added);
            Applied = p.Msg.Id;
        }

        public static IEnumerable<HotField> FieldsOf(Type t)
        {
            for (; t != null; t = t.BaseType) { Dictionary<string, HotField> m; if (Fields.TryGetValue(t, out m)) foreach (var f in m.Values) yield return f; }
        }
    }
}
