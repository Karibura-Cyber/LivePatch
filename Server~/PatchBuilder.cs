// Turns "what changed in this assembly" into a tiny patch assembly.
//
// Roslyn emits the assembly with its new source, then the changed methods are lifted out of it with
// Mono.Cecil. Every reference to an existing type, method or field is pointed back at the assembly that
// is already loaded in the editor, so type identity, live objects and statics are all preserved.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace LivePatch.Server
{
    sealed class RudeEditException : Exception { public RudeEditException(string m) : base(m) { } }

    /// <summary>Where something that did not exist in the original assembly lives now.</summary>
    sealed class Home { public string Asm, Ns; public string[] Path; public string Member; public int Token; public bool IsValueType; }

    /// <summary>What the editor process knows about one user assembly.</summary>
    sealed class HotAssembly
    {
        public string Name;
        public ModuleDefinition Original;
        public readonly Dictionary<string, TypeDefinition> OriginalTypes = new Dictionary<string, TypeDefinition>();
        public readonly HashSet<string> KnownMethods = new HashSet<string>(), KnownFields = new HashSet<string>();
        public Dictionary<string, Home> TypeHomes = new Dictionary<string, Home>();
        public Dictionary<string, Home> MethodHomes = new Dictionary<string, Home>();
        public Dictionary<string, Home> FieldHomes = new Dictionary<string, Home>();
        public readonly Dictionary<string, int> HomeTokens = new Dictionary<string, int>();
        readonly HashSet<string> _indexed = new HashSet<string>();

        public HotAssembly(string name, byte[] dll)
        {
            Name = name;
            Original = ModuleDefinition.ReadModule(new MemoryStream(dll));
            foreach (var t in Original.GetTypes()) OriginalTypes[t.FullName] = t;
        }
        void Index(string type)
        {
            if (!_indexed.Add(type) || !OriginalTypes.TryGetValue(type, out var t)) return;
            foreach (var m in t.Methods) KnownMethods.Add(Sig.Method(m));
            foreach (var f in t.Fields) KnownFields.Add(Sig.Field(f));
        }
        public bool TypeExists(string n) => OriginalTypes.ContainsKey(n) || TypeHomes.ContainsKey(n);
        public bool HasMethod(string type, string key) { Index(type); return KnownMethods.Contains(key); }
        public bool HasField(string type, string key) { Index(type); return KnownFields.Contains(key); }
    }

    static class Sig
    {
        public static bool Generated(string name) => name.Length > 0 && name[0] == '<';
        public static bool Generated(TypeReference t)
        {
            for (var x = t.GetElementType(); x != null; x = x.DeclaringType) if (Generated(x.Name)) return true;
            return false;
        }
        static readonly Regex Ordinals = new Regex(@"\d+(_\d+)*$", RegexOptions.Compiled);
        public static string Stable(string name) => Generated(name) ? Ordinals.Replace(name, "#") : name;

        public static string Type(TypeReference t, bool stable = false)
        {
            switch (t)
            {
                case GenericParameter p: return (p.Type == GenericParameterType.Method ? "!!" : "!") + p.Position;
                case GenericInstanceType g: return Type(g.ElementType, stable) + "<" + string.Join(",", g.GenericArguments.Select(a => Type(a, stable))) + ">";
                case ArrayType a: return Type(a.ElementType, stable) + "[" + new string(',', a.Rank - 1) + "]";
                case ByReferenceType b: return Type(b.ElementType, stable) + "&";
                case PointerType p: return Type(p.ElementType, stable) + "*";
                case TypeSpecification s: return s.GetType().Name + ":" + Type(s.ElementType, stable);
            }
            if (!stable || !Generated(t)) return t.FullName;
            return (t.DeclaringType != null ? Type(t.DeclaringType, true) + "/" : t.Namespace + ".") + Stable(t.Name);
        }
        public static string Method(MethodReference m)
        {
            m = m.GetElementMethod();
            return Type(m.DeclaringType.GetElementType()) + "::" + m.Name + "`" + m.GenericParameters.Count +
                   "(" + string.Join(",", m.Parameters.Select(p => Type(p.ParameterType))) + ")" + Type(m.ReturnType);
        }
        public static string Field(FieldReference f) => Type(f.DeclaringType.GetElementType()) + "::" + f.Name + ":" + Type(f.FieldType);
        public static string Display(MethodReference m) => m.DeclaringType.Name + "." + m.Name;

        public static string Attrs(ICustomAttributeProvider p)
        {
            if (!p.HasCustomAttributes) return "";
            var sb = new StringBuilder();
            foreach (var a in p.CustomAttributes)
            {
                if (a.AttributeType.Namespace == "System.Runtime.CompilerServices" || a.AttributeType.Name == "DebuggerBrowsableAttribute") continue;
                sb.Append(a.AttributeType.FullName).Append('(');
                foreach (var c in a.ConstructorArguments) Arg(sb, c);
                foreach (var c in a.Properties) { sb.Append(c.Name).Append('='); Arg(sb, c.Argument); }
                foreach (var c in a.Fields) { sb.Append(c.Name).Append('='); Arg(sb, c.Argument); }
                sb.Append(')');
            }
            return sb.ToString();
        }
        static void Arg(StringBuilder sb, CustomAttributeArgument a)
        {
            if (a.Value is CustomAttributeArgument[] arr) foreach (var x in arr) Arg(sb, x);
            else if (a.Value is CustomAttributeArgument inner) Arg(sb, inner);
            else sb.Append(a.Value).Append(',');
        }
    }

    sealed class FieldSnap { public string Type, Attrs, Const; public bool Static, Serialized; }

    sealed class TypeSnap
    {
        public string Shape; public bool IsValueType, IsEnum;
        public readonly Dictionary<string, string> Methods = new Dictionary<string, string>();
        public readonly Dictionary<string, FieldSnap> Fields = new Dictionary<string, FieldSnap>();

        public static bool IsSerialized(FieldDefinition f)
        {
            if (f.IsStatic || f.IsLiteral || f.IsInitOnly || f.IsNotSerialized) return false;
            return f.IsPublic || f.CustomAttributes.Any(a => a.AttributeType.Name == "SerializeField" || a.AttributeType.Name == "SerializeReference");
        }
        public static TypeSnap Of(TypeDefinition t)
        {
            var s = new TypeSnap { IsValueType = t.IsValueType, IsEnum = t.IsEnum };
            s.Shape = (t.BaseType == null ? "" : Sig.Type(t.BaseType)) + "|" + string.Join(",", t.Interfaces.Select(i => Sig.Type(i.InterfaceType)).OrderBy(x => x, StringComparer.Ordinal));
            foreach (var m in t.Methods) if (!Sig.Generated(m.Name)) s.Methods[Sig.Method(m)] = Hash(m);
            foreach (var f in t.Fields)
                s.Fields[f.Name] = new FieldSnap { Type = Sig.Type(f.FieldType), Attrs = Sig.Attrs(f), Const = f.HasConstant ? Convert.ToString(f.Constant, System.Globalization.CultureInfo.InvariantCulture) ?? "null" : null, Static = f.IsStatic, Serialized = IsSerialized(f) };
            return s;
        }

        // The full normalised text is the "hash": exact, and small because only edited files are tracked.
        static string Hash(MethodDefinition m) { var sb = new StringBuilder(); Hash(sb, m, new HashSet<object>()); return sb.ToString(); }
        static void Hash(StringBuilder sb, MethodDefinition m, HashSet<object> seen)
        {
            if (!m.HasBody || !seen.Add(m)) return;
            foreach (var v in m.Body.Variables) sb.Append(Sig.Type(v.VariableType, true)).Append(';');
            var index = new Dictionary<Instruction, int>();
            foreach (var i in m.Body.Instructions) index[i] = index.Count;
            var tail = new List<MethodDefinition>();
            foreach (var i in m.Body.Instructions)
            {
                sb.Append('\n').Append(i.OpCode.Name).Append(' ');
                switch (i.Operand)
                {
                    case null: break;
                    case Instruction t: sb.Append(index[t]); break;
                    case Instruction[] ts: foreach (var t in ts) sb.Append(index[t]).Append(','); break;
                    case ParameterDefinition p: sb.Append(p.Index); break;
                    case VariableDefinition v: sb.Append(v.Index); break;
                    case TypeReference t: sb.Append(Sig.Type(t, true)); Follow(t, tail, seen); break;
                    case FieldReference f:
                        sb.Append(Sig.Type(f.DeclaringType, true)).Append("::").Append(f.Name.StartsWith("<>9__") ? "<>9__#" : f.Name).Append(':').Append(Sig.Type(f.FieldType, true));
                        if (f is FieldDefinition fd && fd.InitialValue != null && fd.InitialValue.Length > 0) sb.Append(Convert.ToBase64String(fd.InitialValue));
                        break;
                    case MethodReference r:
                        sb.Append(Sig.Type(r.DeclaringType, true)).Append("::").Append(Sig.Stable(r.Name)).Append('(');
                        foreach (var p in r.Parameters) sb.Append(Sig.Type(p.ParameterType, true)).Append(',');
                        sb.Append(')').Append(Sig.Type(r.ReturnType, true));
                        if (r is GenericInstanceMethod g) foreach (var a in g.GenericArguments) { sb.Append('<').Append(Sig.Type(a, true)); Follow(a, tail, seen); }
                        if (r.DeclaringType.GetElementType() is TypeDefinition dt && (Sig.Generated(r.Name) || Sig.Generated(dt)))
                        {
                            var rk = Sig.Method(r); var d = dt.Methods.FirstOrDefault(x => Sig.Method(x) == rk);
                            if (d != null) tail.Add(d); Follow(dt, tail, seen);
                        }
                        break;
                    default: sb.Append(Convert.ToString(i.Operand, System.Globalization.CultureInfo.InvariantCulture)); break;
                }
            }
            foreach (var h in m.Body.ExceptionHandlers)
                sb.Append("\nEH").Append(h.HandlerType).Append(index[h.TryStart]).Append(',').Append(index[h.HandlerStart]).Append(h.CatchType == null ? "" : Sig.Type(h.CatchType, true));
            foreach (var d in tail) Hash(sb, d, seen);
        }
        /// <summary>Signatures of everything a method calls, looking through its lambdas, local functions and state machines.</summary>
        public static HashSet<string> Calls(MethodDefinition m) { var r = new HashSet<string>(); Calls(m, r, new HashSet<object>()); return r; }
        static void Calls(MethodDefinition m, HashSet<string> result, HashSet<object> seen)
        {
            if (!m.HasBody || !seen.Add(m)) return;
            var tail = new List<MethodDefinition>();
            foreach (var v in m.Body.Variables) Follow(v.VariableType.GetElementType(), tail, seen);
            foreach (var i in m.Body.Instructions)
            {
                if (i.Operand is TypeReference t) Follow(t.GetElementType(), tail, seen);
                if (!(i.Operand is MethodReference r)) continue;
                result.Add(Sig.Method(r));
                var type = r.DeclaringType.GetElementType() as TypeDefinition;
                if (type == null || !(Sig.Generated(r.Name) || Sig.Generated(type))) continue;
                Follow(type, tail, seen);
                var key = Sig.Method(r); var d = type.Methods.FirstOrDefault(x => Sig.Method(x) == key); if (d != null) tail.Add(d);
            }
            foreach (var d in tail) Calls(d, result, seen);
        }

        // State machines are only reached through their type, so pull all their methods in.
        static void Follow(TypeReference t, List<MethodDefinition> tail, HashSet<object> seen)
        {
            if (t.GetElementType() is TypeDefinition d && d.Name != "<>c" && Sig.Generated(d) && seen.Add(d)) tail.AddRange(d.Methods);
        }
    }

    sealed class PatchResult
    {
        public byte[] Dll, Pdb;
        public List<DetourEntry> Detours = new List<DetourEntry>();
        public List<AddedMethodEntry> Added = new List<AddedMethodEntry>();
        public List<HotFieldEntry> Fields = new List<HotFieldEntry>();
        public List<string> Warnings = new List<string>();
        public bool Empty;
        public Action Commit;
    }

    sealed class PatchBuilder
    {
        const string RuntimeAssembly = "LivePatch.Editor";
        readonly Dictionary<string, HotAssembly> _world;
        readonly RefResolver _resolver;
        readonly HotAssembly _asm;
        readonly ModuleDefinition _src, _dst;
        readonly int _id;
        readonly PatchResult _result = new PatchResult();
        readonly Dictionary<string, TypeDefinition> _srcTypes = new Dictionary<string, TypeDefinition>();
        readonly Dictionary<TypeDefinition, TypeDefinition> _copiedTypes = new Dictionary<TypeDefinition, TypeDefinition>();
        readonly Dictionary<MethodDefinition, MethodDefinition> _methods = new Dictionary<MethodDefinition, MethodDefinition>();
        readonly Dictionary<FieldDefinition, FieldDefinition> _fields = new Dictionary<FieldDefinition, FieldDefinition>();
        readonly Dictionary<string, FieldDefinition> _holders = new Dictionary<string, FieldDefinition>();
        readonly Dictionary<GenericParameter, GenericParameter> _gps = new Dictionary<GenericParameter, GenericParameter>();
        readonly Dictionary<string, TypeDefinition> _containers = new Dictionary<string, TypeDefinition>();
        readonly Dictionary<string, TypeReference> _typeRefs = new Dictionary<string, TypeReference>();
        readonly Dictionary<string, AssemblyNameReference> _asmRefs = new Dictionary<string, AssemblyNameReference>();
        readonly Dictionary<string, Document> _docs = new Dictionary<string, Document>();
        readonly Queue<Action> _work = new Queue<Action>();
        readonly List<Action> _afterWrite = new List<Action>(), _commit = new List<Action>();
        /// <summary>Generic methods that get a new version in this patch (or, for other assemblies, in this batch).</summary>
        readonly HashSet<string> _replaced;
        /// <summary>Generic parameters of the method being cloned. A type's parameters become the clone's own, so this differs per clone.</summary>
        Dictionary<GenericParameter, GenericParameter> _context;
        /// <summary>Set while mapping a member's signature, where "!0" means the declaring type's argument and must not be substituted.</summary>
        Func<GenericParameter, TypeReference> _signature;
        MethodReference _storeGet;

        public PatchBuilder(Dictionary<string, HotAssembly> world, HotAssembly asm, ModuleDefinition src, int id, string patchName, RefResolver resolver, HashSet<string> replaced = null)
        {
            _replaced = replaced ?? new HashSet<string>();
            _resolver = resolver; _world = world; _asm = asm; _src = src; _id = id;
            foreach (var t in src.GetTypes()) _srcTypes[t.FullName] = t;
            var ad = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition(patchName, new Version(0, 0, 0, 0)), patchName + ".dll", new ModuleParameters { Kind = ModuleKind.Dll, AssemblyResolver = resolver });
            _dst = ad.MainModule;
            _dst.AssemblyReferences.Clear();
            var core = src.AssemblyReferences.FirstOrDefault(r => r.Name == "netstandard") ?? src.AssemblyReferences.FirstOrDefault(r => r.Name == "mscorlib");
            if (core != null) AsmRef(core.Name);
        }

        public HashSet<string> Replaced => _replaced;

        public PatchResult Build(Dictionary<string, TypeSnap> before, Dictionary<string, TypeSnap> after)
        {
            foreach (var kv in after)
            {
                if (!_srcTypes.TryGetValue(kv.Key, out var type)) continue;
                if (!_asm.TypeExists(kv.Key)) { if (type.DeclaringType == null || _asm.TypeExists(type.DeclaringType.FullName)) CopyType(type); continue; }
                before.TryGetValue(kv.Key, out var old);
                if (old == null) continue; // moved between files
                DiffType(type, old, kv.Value);
            }
            PatchCallers(after);
            while (_work.Count > 0) _work.Dequeue()();

            if (_result.Detours.Count == 0 && _dst.Types.Count <= 1 && _result.Fields.Count == 0 && _afterWrite.Count == 0) { _result.Empty = true; _result.Commit = () => { }; return _result; }
            AddAccessBypass();
            var ms = new MemoryStream(); var pdb = new MemoryStream();
            _dst.Assembly.Write(ms, new WriterParameters { WriteSymbols = true, SymbolStream = pdb, SymbolWriterProvider = new PortablePdbWriterProvider() });
            _result.Dll = ms.ToArray(); _result.Pdb = pdb.ToArray();
            foreach (var a in _afterWrite) a();
            _result.Commit = () => { _resolver.Set(_dst.Assembly); foreach (var a in _commit) a(); };
            return _result;
        }

        // ------------------------------------------------------------------ diff

        void DiffType(TypeDefinition type, TypeSnap old, TypeSnap now)
        {
            if (old.Shape != now.Shape) throw new RudeEditException(type.Name + ": base type or interface list changed");
            if (now.IsEnum) return;
            bool addedStatic = false;
            foreach (var f in type.Fields)
            {
                old.Fields.TryGetValue(f.Name, out var was);
                var isNew = was == null || was.Type != now.Fields[f.Name].Type || was.Static != f.IsStatic;
                if (f.IsLiteral || (!isNew && was.Attrs == now.Fields[f.Name].Attrs && was.Serialized == now.Fields[f.Name].Serialized)) continue;
                if (type.IsValueType && !f.IsStatic && isNew) throw new RudeEditException(type.Name + "." + f.Name + ": struct layout changed");
                if (type.HasGenericParameters && isNew) throw new RudeEditException(type.Name + "." + f.Name + ": field added to a generic type");
                var key = Sig.Field(f);
                var exists = _asm.HasField(type.FullName, key);
                if (isNew) addedStatic |= f.IsStatic;
                if (!exists && !_asm.FieldHomes.ContainsKey(key)) HolderFor(f);
                else if (!type.IsValueType && !type.HasGenericParameters && !f.IsStatic) AttributeHolder(f);
            }
            foreach (var kv in old.Fields)
            {
                if (now.Fields.TryGetValue(kv.Key, out var n) && n.Const == null) continue;
                if (kv.Value.Const != null || kv.Value.Static) continue;
                if (type.IsValueType) throw new RudeEditException(type.Name + "." + kv.Key + ": struct layout changed");
                var name = kv.Key; var ser = kv.Value.Serialized;
                _afterWrite.Add(() => Owner(type, (a, t) => _result.Fields.Add(new HotFieldEntry { Assembly = a, OwnerType = t, Name = name, Kind = HotFieldKind.Removed, IsSerialized = ser })));
            }

            foreach (var m in type.Methods.ToArray())
            {
                if (Sig.Generated(m.Name) || !m.HasBody) continue;
                var key = Sig.Method(m);
                if (old.Methods.TryGetValue(key, out var was) && was == now.Methods[key]) continue;
                if (m.IsConstructor && m.IsStatic)
                {
                    if (!addedStatic) _result.Warnings.Add(Sig.Display(m) + ": static initializers are not re-run");
                    continue;
                }
                Patch(type, m, key, was != null);
            }
            foreach (var key in old.Methods.Keys)
            {
                if (now.Methods.ContainsKey(key) || !key.EndsWith(")System.Void") || key.Contains("::.")) continue;
                Stub(type, key);
            }
        }

        static readonly HashSet<string> UnityMessages = new HashSet<string> { "Awake", "Start", "Update", "LateUpdate", "FixedUpdate", "Reset" };

        static bool IsGeneric(MethodReference m) => m.HasGenericParameters || m.DeclaringType.GetElementType().HasGenericParameters;

        /// <summary>
        /// The JIT compiles a generic method many times and shares some of those copies through a hidden argument, so there
        /// is no single place to put a jump. Instead a new version is emitted and everything that calls the method is
        /// patched to call that version. This only works if every caller can be found by reading the code.
        /// </summary>
        void Replace(TypeDefinition type, MethodDefinition m, string key)
        {
            if (m.IsConstructor) throw new RudeEditException(Sig.Display(m) + ": constructor or field initializer of a generic type changed");
            if (m.IsVirtual) throw new RudeEditException(Sig.Display(m) + ": virtual, override or interface method of a generic type changed");
            if (!m.IsStatic && (UnityMessages.Contains(m.Name) || (m.Name.StartsWith("On") && m.ReturnType.FullName == "System.Void" && !m.HasGenericParameters && m.IsPrivate))) throw new RudeEditException(Sig.Display(m) + ": Unity message in a generic type changed");
            _replaced.Add(key);
            CloneMethod(m);
        }

        void PatchCallers(Dictionary<string, TypeSnap> after)
        {
            if (_replaced.Count == 0) return;
            var candidates = after.Keys.Where(k => _srcTypes.ContainsKey(k) && _asm.TypeExists(k)).SelectMany(k => _srcTypes[k].Methods)
                .Where(m => m.HasBody && !Sig.Generated(m.Name) && !_methods.ContainsKey(m)).Select(m => (m, calls: TypeSnap.Calls(m))).ToList();
            // A generic caller becomes a new version itself, and then its own callers need patching.
            for (var again = true; again;)
            {
                again = false;
                foreach (var c in candidates.ToArray())
                {
                    if (_methods.ContainsKey(c.m)) { candidates.Remove(c); continue; }
                    if (!c.calls.Overlaps(_replaced)) continue;
                    candidates.Remove(c); again = true;
                    if (c.m.IsConstructor && c.m.IsStatic) continue;
                    Patch(c.m.DeclaringType, c.m, Sig.Method(c.m), true);
                }
            }
        }

        void Patch(TypeDefinition type, MethodDefinition m, string key, bool existed)
        {
            foreach (var a in m.CustomAttributes.Concat(type.CustomAttributes))
                if (a.AttributeType.Name == "BurstCompileAttribute") { _result.Warnings.Add(Sig.Display(m) + ": Burst-compiled code is not replaced"); break; }

            var known = _asm.HasMethod(type.FullName, key);
            _asm.MethodHomes.TryGetValue(key, out var home);
            if (!known && home == null)
            {
                if (m.IsConstructor) throw new RudeEditException(Sig.Display(m) + ": constructor added");
                if (m.IsVirtual && !m.IsNewSlot) throw new RudeEditException(Sig.Display(m) + ": override added");
                CloneMethod(m);
                return;
            }
            if (IsGeneric(m)) { Replace(type, m, key); return; }
            // A struct instance method must keep the instance calling convention: with a hidden return buffer the
            // argument order differs between "static f(ref T)" and "T.f()".
            var clone = MakeClone(m, asInstance: known && type.IsValueType && !m.IsStatic);
            Detour(type, key, home, clone, Sig.Display(m));
        }

        void Detour(TypeDefinition type, string key, Home home, MethodDefinition clone, string name)
        {
            _afterWrite.Add(() =>
            {
                string a; int token;
                if (home != null) { a = home.Asm; token = home.Token; }
                else if (_asm.TypeHomes.TryGetValue(type.FullName, out var th)) { a = th.Asm; token = _homeTokens[key]; }
                else { a = _asm.Name; token = _asm.OriginalTypes[type.FullName].Methods.First(x => Sig.Method(x) == key).MetadataToken.ToInt32(); }
                _result.Detours.Add(new DetourEntry { Assembly = a, Target = token, Replacement = clone.MetadataToken.ToInt32(), Name = name });
            });
        }

        /// <summary>Tokens of members that belong to types introduced by an earlier patch.</summary>
        Dictionary<string, int> _homeTokens => _asm.HomeTokens;

        /// <summary>A deleted void method (think Update) becomes empty so Unity's cached pointer stops doing work.</summary>
        void Stub(TypeDefinition type, string key)
        {
            _asm.MethodHomes.TryGetValue(key, out var home);
            if (type.HasGenericParameters || key.Contains("!!")) return;
            if (home == null && !_asm.HasMethod(type.FullName, key)) return;
            MethodDefinition model = null;
            if (home == null && _asm.OriginalTypes.TryGetValue(type.FullName, out var ot)) model = ot.Methods.First(x => Sig.Method(x) == key);
            if (home == null && (model == null || !model.HasBody || model.IsVirtual || model.HasGenericParameters)) return;
            var name = key.Substring(key.IndexOf("::") + 2); name = name.Substring(0, name.IndexOf('`'));
            // Parameters are never read, and void has no return buffer, so an empty signature is enough.
            var stub = new MethodDefinition(name + "_removed", MethodAttributes.Public | MethodAttributes.Static, _dst.TypeSystem.Void);
            stub.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            Container(type).Methods.Add(stub);
            Detour(type, key, home, stub, type.Name + "." + name + " (removed)");
        }

        void Owner(TypeDefinition type, Action<string, int> use)
        {
            if (_asm.TypeHomes.TryGetValue(type.FullName, out var h)) use(h.Asm, h.Token);
            else if (_asm.OriginalTypes.TryGetValue(type.FullName, out var t)) use(_asm.Name, t.MetadataToken.ToInt32());
        }

        // ------------------------------------------------------------------ method cloning

        TypeDefinition Container(TypeDefinition owner, bool valueType = false)
        {
            var key = owner.FullName + (valueType ? "|v" : "");
            if (_containers.TryGetValue(key, out var c)) return c;
            var root = owner; while (root.DeclaringType != null) root = root.DeclaringType;
            var name = owner.FullName.Substring(root.Namespace.Length).TrimStart('.').Replace('/', '_').Replace('`', '_') + "__Hot" + _id + (valueType ? "v" : "");
            c = new TypeDefinition(root.Namespace, name, TypeAttributes.Public | TypeAttributes.BeforeFieldInit | TypeAttributes.Sealed, valueType ? Core("System", "ValueType", false) : _dst.TypeSystem.Object);
            if (valueType) c.IsSequentialLayout = true;
            _dst.Types.Add(c);
            return _containers[key] = c;
        }

        TypeReference Core(string ns, string name, bool vt) => new TypeReference(ns, name, _dst, _dst.TypeSystem.CoreLibrary, vt);

        MethodDefinition CloneMethod(MethodDefinition m)
        {
            if (_methods.TryGetValue(m, out var done)) return done;
            if (m.IsConstructor) throw new RudeEditException(Sig.Display(m) + ": constructor added");
            var clone = MakeClone(m, false);
            if (Sig.Generated(m.Name)) return clone;
            var key = Sig.Method(m); var type = m.DeclaringType; var cont = clone.DeclaringType;
            var home = new Home { Asm = _dst.Assembly.Name.Name, Ns = cont.Namespace, Path = new[] { cont.Name }, Member = clone.Name };
            _commit.Add(() => _asm.MethodHomes[key] = home);
            _afterWrite.Add(() =>
            {
                home.Token = clone.MetadataToken.ToInt32();
                if (IsGeneric(m)) return;
                Owner(type, (a, t) => _result.Added.Add(new AddedMethodEntry { Assembly = a, OwnerType = t, Name = m.Name, Method = home.Token }));
            });
            return clone;
        }

        MethodDefinition MakeClone(MethodDefinition m, bool asInstance)
        {
            var clone = new MethodDefinition(m.IsConstructor ? "ctor" : m.Name, MethodAttributes.Public | MethodAttributes.HideBySig | (asInstance ? 0 : MethodAttributes.Static), _dst.TypeSystem.Void);
            clone.ImplAttributes = MethodImplAttributes.NoInlining;
            if (asInstance) clone.HasThis = true;
            _methods[m] = clone;
            Container(m.DeclaringType, asInstance).Methods.Add(clone);
            // Foo<T>.M<U>(x) becomes static M<T, U>(Foo<T> self, x).
            var context = new Dictionary<GenericParameter, GenericParameter>();
            In(context, () =>
            {
                CopyGenericParameters(m.DeclaringType, clone); CopyGenericParameters(m, clone);
                if (m.HasThis && !asInstance)
                {
                    var self = SelfType(m.DeclaringType, clone);
                    clone.Parameters.Add(new ParameterDefinition("self", ParameterAttributes.None, m.DeclaringType.IsValueType ? new ByReferenceType(self) : self));
                }
                CopySignature(m, clone);
            });
            _work.Enqueue(() => In(context, () => CopyBody(m, clone)));
            return clone;
        }

        /// <summary>Runs with the given generic context and restores the previous one; copying a type can start in the middle of anything.</summary>
        void In(Dictionary<GenericParameter, GenericParameter> context, Action body)
        {
            var (c, g) = (_context, _signature); _context = context; _signature = null;
            try { body(); } finally { _context = c; _signature = g; }
        }
        TypeReference SignatureType(TypeReference t, Func<GenericParameter, TypeReference> parameter = null)
        {
            var old = _signature; _signature = parameter ?? (p => p);
            try { return Map(t); } finally { _signature = old; }
        }
        TypeReference SelfType(TypeReference type, IGenericParameterProvider owner)
        {
            var e = Map(type.GetElementType()); var n = type.GetElementType().GenericParameters.Count; if (n == 0) return e;
            var g = new GenericInstanceType(e); for (int i = 0; i < n; i++) g.GenericArguments.Add(owner.GenericParameters[i]); return g;
        }

        void CopySignature(MethodDefinition m, MethodDefinition to)
        {
            to.ReturnType = Map(m.ReturnType);
            foreach (var p in m.Parameters)
            {
                var np = new ParameterDefinition(p.Name, p.Attributes, Map(p.ParameterType));
                if (p.HasConstant) np.Constant = p.Constant;
                to.Parameters.Add(np);
            }
        }

        void CopyGenericParameters(IGenericParameterProvider from, IGenericParameterProvider to)
        {
            var map = _context ?? _gps;
            foreach (var g in from.GenericParameters) { var n = new GenericParameter(g.Name, to) { Attributes = g.Attributes & ~GenericParameterAttributes.VarianceMask }; if (to is TypeDefinition) n.Attributes = g.Attributes; to.GenericParameters.Add(n); map[g] = n; }
            foreach (var g in from.GenericParameters) foreach (var c in g.Constraints) map[g].Constraints.Add(new GenericParameterConstraint(Map(c.ConstraintType)));
        }

        void CopyBody(MethodDefinition m, MethodDefinition to)
        {
            to.Body.InitLocals = m.Body.InitLocals;
            var vars = new Dictionary<VariableDefinition, VariableDefinition>();
            foreach (var v in m.Body.Variables) { var nv = new VariableDefinition(Map(v.VariableType)); to.Body.Variables.Add(nv); vars[v] = nv; }
            var map = CopyInstructions(m, m.Body.Instructions, to, vars, null);
            foreach (var h in m.Body.ExceptionHandlers)
                to.Body.ExceptionHandlers.Add(new ExceptionHandler(h.HandlerType)
                {
                    TryStart = At(map, h.TryStart), TryEnd = At(map, h.TryEnd), HandlerStart = At(map, h.HandlerStart), HandlerEnd = At(map, h.HandlerEnd),
                    FilterStart = At(map, h.FilterStart), CatchType = h.CatchType == null ? null : Map(h.CatchType)
                });
            if (to.Body.Instructions.Count > 0 && m.DebugInformation.HasSequencePoints)
            {
                var il = to.Body.Instructions;
                var scope = new ScopeDebugInformation(il[0], null);
                foreach (var kv in vars) if (m.DebugInformation.TryGetName(kv.Key, out var n)) scope.Variables.Add(new VariableDebugInformation(kv.Value, n));
                to.DebugInformation.Scope = scope;
            }
        }
        static Instruction At(Dictionary<Instruction, Instruction> map, Instruction i) => i == null ? null : map[i];

        Dictionary<Instruction, Instruction> CopyInstructions(MethodDefinition m, IEnumerable<Instruction> source, MethodDefinition to, Dictionary<VariableDefinition, VariableDefinition> vars, Func<Instruction, Instruction> special)
        {
            var il = to.Body.Instructions;
            var map = new Dictionary<Instruction, Instruction>();
            var fix = new List<Action>();
            var points = m.DebugInformation.HasSequencePoints ? m.DebugInformation.GetSequencePointMapping() : null;
            foreach (var i in source)
            {
                int first = il.Count;
                var s = special == null ? null : special(i);
                if (s != null) il.Add(s); else Emit(i, m, to, vars, map, fix);
                if (il.Count == first) il.Add(Instruction.Create(OpCodes.Nop));
                map[i] = il[first];
                if (points != null && points.TryGetValue(i, out var sp))
                    to.DebugInformation.SequencePoints.Add(new SequencePoint(il[first], Doc(sp.Document)) { StartLine = sp.StartLine, StartColumn = sp.StartColumn, EndLine = sp.EndLine, EndColumn = sp.EndColumn });
            }
            foreach (var f in fix) f();
            return map;
        }

        Document Doc(Document d)
        {
            if (_docs.TryGetValue(d.Url, out var n)) return n;
            return _docs[d.Url] = new Document(d.Url) { Language = d.Language, LanguageVendor = d.LanguageVendor, Type = d.Type, HashAlgorithm = d.HashAlgorithm, Hash = d.Hash };
        }

        static OpCode Long(OpCode o)
        {
            if (o.OperandType != OperandType.ShortInlineBrTarget) return o;
            switch (o.Code)
            {
                case Code.Br_S: return OpCodes.Br; case Code.Brfalse_S: return OpCodes.Brfalse; case Code.Brtrue_S: return OpCodes.Brtrue;
                case Code.Beq_S: return OpCodes.Beq; case Code.Bge_S: return OpCodes.Bge; case Code.Bgt_S: return OpCodes.Bgt;
                case Code.Ble_S: return OpCodes.Ble; case Code.Blt_S: return OpCodes.Blt; case Code.Bne_Un_S: return OpCodes.Bne_Un;
                case Code.Bge_Un_S: return OpCodes.Bge_Un; case Code.Bgt_Un_S: return OpCodes.Bgt_Un; case Code.Ble_Un_S: return OpCodes.Ble_Un;
                case Code.Blt_Un_S: return OpCodes.Blt_Un; case Code.Leave_S: return OpCodes.Leave;
            }
            return o;
        }

        void Emit(Instruction i, MethodDefinition from, MethodDefinition to, Dictionary<VariableDefinition, VariableDefinition> vars, Dictionary<Instruction, Instruction> map, List<Action> fix)
        {
            var il = to.Body.Instructions; var op = Long(i.OpCode);
            switch (i.Operand)
            {
                case null: il.Add(Instruction.Create(op)); return;
                case Instruction t: { var n = Instruction.Create(op, i); il.Add(n); fix.Add(() => n.Operand = map[t]); return; }
                case Instruction[] ts: { var n = Instruction.Create(op, new Instruction[0]); il.Add(n); fix.Add(() => n.Operand = ts.Select(t => map[t]).ToArray()); return; }
                case VariableDefinition v:
                    if (!vars.TryGetValue(v, out var nv)) { nv = new VariableDefinition(Map(v.VariableType)); to.Body.Variables.Add(nv); vars[v] = nv; }
                    il.Add(Instruction.Create(op, nv)); return;
                case ParameterDefinition p:
                    {
                        var shift = from.HasThis && !to.HasThis ? 1 : 0;
                        var np = p == from.Body.ThisParameter ? (to.HasThis ? to.Body.ThisParameter : to.Parameters[0]) : to.Parameters[p.Index + shift];
                        // "self" adds a parameter, so a short form index can overflow; the long form is always valid.
                        il.Add(Instruction.Create(op.Code == Code.Ldarg_S ? OpCodes.Ldarg : op.Code == Code.Ldarga_S ? OpCodes.Ldarga : op.Code == Code.Starg_S ? OpCodes.Starg : op, np)); return;
                    }
                case FieldReference f: EmitField(op, f, to, il); return;
                case MethodReference r:
                    {
                        var target = MapMethod(r, out var becameStatic);
                        if (becameStatic)
                        {
                            if (op.Code == Code.Ldvirtftn) { il.Add(Instruction.Create(OpCodes.Pop)); op = OpCodes.Ldftn; }
                            else if (op.Code == Code.Callvirt) op = OpCodes.Call;
                            else if (op.Code == Code.Newobj) throw new RudeEditException(Sig.Display(r) + ": constructor added");
                        }
                        il.Add(Instruction.Create(op, target)); return;
                    }
                case TypeReference t: il.Add(Instruction.Create(op, Map(t))); return;
                case CallSite c:
                    {
                        var n = new CallSite(Map(c.ReturnType)) { HasThis = c.HasThis, ExplicitThis = c.ExplicitThis, CallingConvention = c.CallingConvention };
                        foreach (var p in c.Parameters) n.Parameters.Add(new ParameterDefinition(Map(p.ParameterType)));
                        il.Add(Instruction.Create(op, n)); return;
                    }
                case string s: il.Add(Instruction.Create(op, s)); return;
                case sbyte b: il.Add(Instruction.Create(op, b)); return;
                case byte b: il.Add(Instruction.Create(op, b)); return;
                case int n32: il.Add(Instruction.Create(op, n32)); return;
                case long n64: il.Add(Instruction.Create(op, n64)); return;
                case float f32: il.Add(Instruction.Create(op, f32)); return;
                case double f64: il.Add(Instruction.Create(op, f64)); return;
            }
            throw new RudeEditException("IL operand: " + i.Operand.GetType().Name);
        }

        void EmitField(OpCode op, FieldReference f, MethodDefinition to, Mono.Collections.Generic.Collection<Instruction> il)
        {
            var target = MapField(f, out var holder);
            if (!holder) { il.Add(Instruction.Create(op, target)); return; }
            if (il.Count > 0 && (il[il.Count - 1].OpCode.Code == Code.Volatile || il[il.Count - 1].OpCode.Code == Code.Unaligned)) { var p = il[il.Count - 1]; p.OpCode = OpCodes.Nop; p.Operand = null; }
            if (op.Code == Code.Ldfld || op.Code == Code.Ldflda)
            {
                il.Add(Instruction.Create(OpCodes.Call, StoreGet(target.DeclaringType)));
                il.Add(Instruction.Create(op, target));
            }
            else if (op.Code == Code.Stfld)
            {
                var tmp = new VariableDefinition(target.FieldType); to.Body.Variables.Add(tmp);
                il.Add(Instruction.Create(OpCodes.Stloc, tmp));
                il.Add(Instruction.Create(OpCodes.Call, StoreGet(target.DeclaringType)));
                il.Add(Instruction.Create(OpCodes.Ldloc, tmp));
                il.Add(Instruction.Create(op, target));
            }
            else il.Add(Instruction.Create(op, target)); // static access: same opcode, different home
        }

        MethodReference StoreGet(TypeReference holder)
        {
            var store = new TypeReference("LivePatch", "HotFieldStore", _dst, AsmRef(RuntimeAssembly), false);
            if (_storeGet == null)
            {
                _storeGet = new MethodReference("Get", _dst.TypeSystem.Void, store) { HasThis = false };
                var g = new GenericParameter(_storeGet); _storeGet.GenericParameters.Add(g);
                _storeGet.ReturnType = g; _storeGet.Parameters.Add(new ParameterDefinition(_dst.TypeSystem.Object));
            }
            var inst = new GenericInstanceMethod(_storeGet); inst.GenericArguments.Add(holder);
            return inst;
        }

        // ------------------------------------------------------------------ added fields

        FieldDefinition HolderFor(FieldDefinition f)
        {
            var key = Sig.Field(f);
            if (_holders.TryGetValue(key, out var done)) return done;
            if (f.DeclaringType.IsValueType && !f.IsStatic) throw new RudeEditException(f.DeclaringType.Name + "." + f.Name + ": struct layout changed");
            if (f.DeclaringType.HasGenericParameters) throw new RudeEditException(f.DeclaringType.Name + "." + f.Name + ": field added to a generic type");
            var serialized = TypeSnap.IsSerialized(f);
            var value = MakeHolder(f, "Field", serialized);
            _holders[key] = value;
            Initializer(f, value);
            var h = value.DeclaringType; var type = f.DeclaringType;
            var home = new Home { Asm = _dst.Assembly.Name.Name, Ns = h.Namespace, Path = new[] { h.Name }, Member = "value" };
            _commit.Add(() => _asm.FieldHomes[key] = home);
            _afterWrite.Add(() => Owner(type, (a, t) => _result.Fields.Add(new HotFieldEntry { Assembly = a, OwnerType = t, Holder = h.MetadataToken.ToInt32(), Name = f.Name, Kind = HotFieldKind.Added, IsStatic = f.IsStatic, IsSerialized = serialized })));
            return value;
        }

        FieldDefinition MakeHolder(FieldDefinition f, string prefix, bool serialized)
        {
            var clean = Regex.Replace(f.DeclaringType.FullName + "_" + f.Name, @"[^\w]", "_");
            var h = new TypeDefinition("LivePatch.Hot", prefix + "_" + clean + "__" + _id + "_" + _dst.Types.Count, TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit | (serialized ? TypeAttributes.Serializable : 0), _dst.TypeSystem.Object);
            _dst.Types.Add(h);
            var value = new FieldDefinition("value", FieldAttributes.Public | (f.IsStatic ? FieldAttributes.Static : 0), Map(f.FieldType));
            h.Fields.Add(value);
            CopyAttributes(f, value);
            var ctor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, _dst.TypeSystem.Void);
            ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
            ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Call, new MethodReference(".ctor", _dst.TypeSystem.Void, _dst.TypeSystem.Object) { HasThis = true }));
            ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            h.Methods.Add(ctor);
            return value;
        }

        void AttributeHolder(FieldDefinition f)
        {
            var h = MakeHolder(f, "Attr", TypeSnap.IsSerialized(f)).DeclaringType; var type = f.DeclaringType; var ser = TypeSnap.IsSerialized(f);
            _afterWrite.Add(() => Owner(type, (a, t) => _result.Fields.Add(new HotFieldEntry { Assembly = a, OwnerType = t, Holder = h.MetadataToken.ToInt32(), Name = f.Name, Kind = HotFieldKind.AttributesChanged, IsSerialized = ser })));
        }

        /// <summary>Lifts "= expr" for one field out of the constructor and into the holder's constructor.</summary>
        void Initializer(FieldDefinition f, FieldDefinition value)
        {
            var type = f.DeclaringType;
            var ctor = type.Methods.FirstOrDefault(c => c.IsConstructor && c.IsStatic == f.IsStatic && c.HasBody && !(!c.IsStatic && c.Body.Instructions.Any(i => i.OpCode.Code == Code.Call && i.Operand is MethodDefinition d && d.IsConstructor && !d.IsStatic && d.DeclaringType == type)));
            if (ctor == null) return;
            var segment = new List<Instruction>();
            foreach (var i in ctor.Body.Instructions)
            {
                if (!f.IsStatic && i.OpCode.Code == Code.Call && i.Operand is MethodReference b && b.Name == ".ctor") return;
                segment.Add(i);
                if (i.OpCode.Code != (f.IsStatic ? Code.Stsfld : Code.Stfld) || !(i.Operand is FieldReference t) || t.DeclaringType != type) continue;
                if (t.Name != f.Name) { segment.Clear(); continue; }
                var h = value.DeclaringType; MethodDefinition into; int insertAt;
                if (f.IsStatic)
                {
                    into = new MethodDefinition(".cctor", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, _dst.TypeSystem.Void);
                    h.Methods.Add(into); insertAt = 0;
                }
                else { into = h.Methods[0]; insertAt = 2; }
                _work.Enqueue(() =>
                {
                    var tail = into.Body.Instructions.Skip(insertAt).ToList();
                    while (into.Body.Instructions.Count > insertAt) into.Body.Instructions.RemoveAt(insertAt);
                    CopyInstructions(ctor, segment, into, new Dictionary<VariableDefinition, VariableDefinition>(), x => x == i ? Instruction.Create(i.OpCode, value) : null);
                    into.DebugInformation.SequencePoints.Clear();
                    if (tail.Count == 0) tail.Add(Instruction.Create(OpCodes.Ret));
                    foreach (var x in tail) into.Body.Instructions.Add(x);
                });
                return;
            }
        }

        // ------------------------------------------------------------------ type copying

        TypeDefinition CopyType(TypeDefinition t)
        {
            if (_copiedTypes.TryGetValue(t, out var c)) return c;
            if (t.DeclaringType != null && NeedsCopy(t.DeclaringType)) { CopyType(t.DeclaringType); return _copiedTypes[t]; }
            if (t.DeclaringType != null && t.DeclaringType.HasGenericParameters && !Sig.Generated(t)) throw new RudeEditException(t.DeclaringType.Name + ": type nested in a generic type was added");
            c = Shell(t, t.DeclaringType != null);
            if (t.DeclaringType != null) Container(t.DeclaringType).NestedTypes.Add(c); else _dst.Types.Add(c);
            In(null, () => Fill(t, c));
            return c;
        }

        TypeDefinition Shell(TypeDefinition t, bool nested)
        {
            var name = t.Name;
            var c = new TypeDefinition(nested ? "" : t.Namespace, name, (t.Attributes & ~TypeAttributes.VisibilityMask & ~TypeAttributes.HasSecurity) | (nested ? TypeAttributes.NestedPublic : TypeAttributes.Public)) { PackingSize = t.PackingSize, ClassSize = t.ClassSize };
            _copiedTypes[t] = c;
            foreach (var n in t.NestedTypes) c.NestedTypes.Add(Shell(n, true));
            return c;
        }

        void Fill(TypeDefinition t, TypeDefinition c)
        {
            CopyGenericParameters(t, c);
            foreach (var f in t.Fields)
            {
                var nf = new FieldDefinition(f.Name, f.Attributes, _dst.TypeSystem.Object); c.Fields.Add(nf); _fields[f] = nf;
            }
            foreach (var m in t.Methods)
            {
                var nm = new MethodDefinition(m.Name, m.Attributes & ~MethodAttributes.HasSecurity, _dst.TypeSystem.Void) { ImplAttributes = m.ImplAttributes, HasThis = m.HasThis, CallingConvention = m.CallingConvention, SemanticsAttributes = m.SemanticsAttributes };
                c.Methods.Add(nm); _methods[m] = nm;
            }
            foreach (var n in t.NestedTypes) Fill(n, _copiedTypes[n]);
            if (t.BaseType != null) c.BaseType = Map(t.BaseType);
            foreach (var i in t.Interfaces) c.Interfaces.Add(new InterfaceImplementation(Map(i.InterfaceType)));
            foreach (var f in t.Fields)
            {
                var nf = _fields[f]; nf.FieldType = Map(f.FieldType);
                if (f.HasConstant) nf.Constant = f.Constant;
                if (f.InitialValue != null && f.InitialValue.Length > 0) nf.InitialValue = f.InitialValue;
                if (f.HasLayoutInfo) nf.Offset = f.Offset;
                CopyAttributes(f, nf);
            }
            foreach (var m in t.Methods)
            {
                var nm = _methods[m]; CopyGenericParameters(m, nm); CopySignature(m, nm); CopyAttributes(m, nm);
                foreach (var o in m.Overrides) nm.Overrides.Add(MapMethod(o, out _));
                if (m.IsPInvokeImpl && m.PInvokeInfo != null)
                {
                    var mr = _dst.ModuleReferences.FirstOrDefault(x => x.Name == m.PInvokeInfo.Module.Name);
                    if (mr == null) _dst.ModuleReferences.Add(mr = new ModuleReference(m.PInvokeInfo.Module.Name));
                    nm.PInvokeInfo = new PInvokeInfo(m.PInvokeInfo.Attributes, m.PInvokeInfo.EntryPoint, mr);
                }
                if (m.HasBody) { var mm = m; _work.Enqueue(() => CopyBody(mm, nm)); }
            }
            foreach (var p in t.Properties)
            {
                var np = new PropertyDefinition(p.Name, p.Attributes, Map(p.PropertyType)) { GetMethod = p.GetMethod == null ? null : _methods[p.GetMethod], SetMethod = p.SetMethod == null ? null : _methods[p.SetMethod] };
                CopyAttributes(p, np); c.Properties.Add(np);
            }
            foreach (var e in t.Events)
                c.Events.Add(new EventDefinition(e.Name, e.Attributes, Map(e.EventType)) { AddMethod = e.AddMethod == null ? null : _methods[e.AddMethod], RemoveMethod = e.RemoveMethod == null ? null : _methods[e.RemoveMethod] });
            CopyAttributes(t, c);
            if (Sig.Generated(t)) return;

            // From now on this type exists in the editor; later patches must refer to this copy.
            var full = t.FullName;
            var path = new List<string>(); TypeReference x2 = c; for (; x2 != null; x2 = x2.DeclaringType) { path.Insert(0, x2.Name); if (x2.DeclaringType == null) break; }
            var home = new Home { Asm = _dst.Assembly.Name.Name, Ns = x2.Namespace, Path = path.ToArray(), IsValueType = t.IsValueType };
            var mk = t.Methods.Select(m => (Sig.Method(m), _methods[m])).ToList(); var fk = t.Fields.Select(f => Sig.Field(f)).ToList();
            _afterWrite.Add(() => home.Token = c.MetadataToken.ToInt32());
            _commit.Add(() =>
            {
                _asm.TypeHomes[full] = home;
                foreach (var (k, d) in mk) { _asm.KnownMethods.Add(k); _homeTokens[k] = d.MetadataToken.ToInt32(); }
                foreach (var k in fk) _asm.KnownFields.Add(k);
            });
        }

        void CopyAttributes(ICustomAttributeProvider from, ICustomAttributeProvider to)
        {
            foreach (var a in from.CustomAttributes)
            {
                if (a.AttributeType is TypeDefinition || a.AttributeType.Namespace.StartsWith("System.Runtime.CompilerServices")) { if (Sig.Generated(a.AttributeType) || a.AttributeType.Namespace.StartsWith("System.Runtime.CompilerServices") || a.AttributeType.Namespace.StartsWith("Microsoft.CodeAnalysis")) continue; }
                var n = new CustomAttribute(MapMethod(a.Constructor, out _));
                foreach (var c in a.ConstructorArguments) n.ConstructorArguments.Add(MapArg(c));
                foreach (var c in a.Properties) n.Properties.Add(new CustomAttributeNamedArgument(c.Name, MapArg(c.Argument)));
                foreach (var c in a.Fields) n.Fields.Add(new CustomAttributeNamedArgument(c.Name, MapArg(c.Argument)));
                to.CustomAttributes.Add(n);
            }
        }
        CustomAttributeArgument MapArg(CustomAttributeArgument a)
        {
            var v = a.Value;
            if (v is TypeReference t) v = Map(t);
            else if (v is CustomAttributeArgument inner) v = MapArg(inner);
            else if (v is CustomAttributeArgument[] arr) v = arr.Select(MapArg).ToArray();
            return new CustomAttributeArgument(Map(a.Type), v);
        }

        // ------------------------------------------------------------------ reference mapping

        AssemblyNameReference AsmRef(string name)
        {
            if (_asmRefs.TryGetValue(name, out var r)) return r;
            AssemblyNameReference model = name == _asm.Name ? _src.Assembly.Name : _src.AssemblyReferences.FirstOrDefault(x => x.Name == name);
            r = new AssemblyNameReference(name, model?.Version ?? new Version(0, 0, 0, 0));
            if (model != null) { r.PublicKeyToken = model.PublicKeyToken; r.Culture = model.Culture; }
            _dst.AssemblyReferences.Add(r);
            return _asmRefs[name] = r;
        }

        string ScopeName(TypeReference t)
        {
            while (t.DeclaringType != null) t = t.DeclaringType;
            return t.Scope is AssemblyNameReference a && !(t.Scope is AssemblyNameDefinition) ? a.Name : _asm.Name;
        }
        bool NeedsCopy(TypeDefinition t) => Sig.Generated(t) || !_asm.TypeExists(t.FullName);

        TypeReference Map(TypeReference t)
        {
            switch (t)
            {
                case GenericParameter p: if (_signature != null) return _signature(p); if (_context != null && _context.TryGetValue(p, out var cp)) return cp; return _gps.TryGetValue(p, out var np) ? np : p;
                case GenericInstanceType g: { var n = new GenericInstanceType(Map(g.ElementType)); foreach (var a in g.GenericArguments) n.GenericArguments.Add(Map(a)); return n; }
                case ArrayType a: { var n = new ArrayType(Map(a.ElementType), a.Rank); if (!a.IsVector) { n.Dimensions.Clear(); foreach (var d in a.Dimensions) n.Dimensions.Add(d); } return n; }
                case ByReferenceType b: return new ByReferenceType(Map(b.ElementType));
                case PointerType p: return new PointerType(Map(p.ElementType));
                case PinnedType p: return new PinnedType(Map(p.ElementType));
                case RequiredModifierType r: return new RequiredModifierType(Map(r.ModifierType), Map(r.ElementType));
                case OptionalModifierType o: return new OptionalModifierType(Map(o.ModifierType), Map(o.ElementType));
                case SentinelType s: return new SentinelType(Map(s.ElementType));
                case FunctionPointerType f:
                    { var n = new FunctionPointerType { HasThis = f.HasThis, ExplicitThis = f.ExplicitThis, CallingConvention = f.CallingConvention, ReturnType = Map(f.ReturnType) }; foreach (var p in f.Parameters) n.Parameters.Add(new ParameterDefinition(Map(p.ParameterType))); return n; }
            }
            if (t.Namespace == "System" && t.DeclaringType == null && !(t is TypeDefinition))
            {
                var ts = _dst.TypeSystem;
                switch (t.Name)
                {
                    case "Void": return ts.Void; case "Object": return ts.Object; case "String": return ts.String; case "Boolean": return ts.Boolean; case "Char": return ts.Char;
                    case "SByte": return ts.SByte; case "Byte": return ts.Byte; case "Int16": return ts.Int16; case "UInt16": return ts.UInt16; case "Int32": return ts.Int32; case "UInt32": return ts.UInt32;
                    case "Int64": return ts.Int64; case "UInt64": return ts.UInt64; case "Single": return ts.Single; case "Double": return ts.Double; case "IntPtr": return ts.IntPtr; case "UIntPtr": return ts.UIntPtr; case "TypedReference": return ts.TypedReference;
                }
            }
            var scope = ScopeName(t);
            var local = scope == _asm.Name;
            if (local && _srcTypes.TryGetValue(t.FullName, out var def) && NeedsCopy(def)) return CopyType(def);
            var key = scope + "|" + t.FullName;
            if (_typeRefs.TryGetValue(key, out var cached)) return cached;
            TypeReference result;
            if (_world.TryGetValue(scope, out var hot) && hot.TypeHomes.TryGetValue(t.FullName, out var home)) result = HomeRef(home, home.Path.Length, t.IsValueType);
            else result = new TypeReference(t.Namespace, t.Name, _dst, AsmRef(scope), t.IsValueType) { DeclaringType = t.DeclaringType == null ? null : Map(t.DeclaringType) };
            return _typeRefs[key] = result;
        }

        TypeReference HomeRef(Home h, int depth, bool valueType)
        {
            var r = new TypeReference(depth == 1 ? h.Ns : "", h.Path[depth - 1], _dst, AsmRef(h.Asm), valueType);
            if (depth > 1) r.DeclaringType = HomeRef(h, depth - 1, false);
            return r;
        }

        MethodReference MapMethod(MethodReference m, out bool becameStatic)
        {
            var element = m is GenericInstanceMethod gm ? gm.ElementMethod : m;
            var target = MapElement(element, out becameStatic, out var moved);
            // A moved method carries its type's arguments as well: Foo<int>.M<string> is now M<int, string>.
            var args = new List<TypeReference>();
            if (moved && m.DeclaringType is GenericInstanceType gt) args.AddRange(gt.GenericArguments);
            if (m is GenericInstanceMethod gi) args.AddRange(gi.GenericArguments);
            if (args.Count == 0) return target;
            var n = new GenericInstanceMethod(target); foreach (var a in args) n.GenericArguments.Add(Map(a));
            return n;
        }

        MethodReference MapElement(MethodReference m, out bool becameStatic, out bool moved)
        {
            becameStatic = moved = false;
            var decl = m.DeclaringType.GetElementType();
            if (!(m.DeclaringType is ArrayType))
            {
                var scope = ScopeName(decl); var key = Sig.Method(m);
                if (scope == _asm.Name && _srcTypes.TryGetValue(decl.FullName, out var owner))
                {
                    var def = m as MethodDefinition ?? owner.Methods.First(x => Sig.Method(x) == key);
                    if (NeedsCopy(owner))
                    {
                        CopyType(owner); var copy = _methods[def];
                        return m.DeclaringType is GenericInstanceType || owner.HasGenericParameters ? External(m) : copy;
                    }
                    var replaced = _replaced.Contains(key);
                    if (replaced || !_asm.HasMethod(owner.FullName, key) || _asm.MethodHomes.ContainsKey(key))
                    {
                        becameStatic = def.HasThis; moved = true;
                        return !replaced && _asm.MethodHomes.TryGetValue(key, out var h) ? HomeMethod(h, m) : CloneMethod(def);
                    }
                }
                else if (_world.TryGetValue(scope, out var hot) && hot.MethodHomes.TryGetValue(key, out var h)) { becameStatic = m.HasThis; moved = true; return HomeMethod(h, m); }
            }
            return External(m);
        }

        MethodReference HomeMethod(Home h, MethodReference m)
        {
            var r = new MethodReference(h.Member, _dst.TypeSystem.Void, HomeRef(h, h.Path.Length, false)) { HasThis = false };
            var declared = m.DeclaringType.GetElementType(); var n = declared.GenericParameters.Count;
            for (int i = 0; i < n + m.GenericParameters.Count; i++) r.GenericParameters.Add(new GenericParameter(r));
            TypeReference Sub(GenericParameter p) => r.GenericParameters[p.Type == GenericParameterType.Type ? p.Position : n + p.Position];
            r.ReturnType = SignatureType(m.ReturnType, Sub);
            if (m.HasThis) { var self = SelfType(declared, r); r.Parameters.Add(new ParameterDefinition(declared.IsValueType ? new ByReferenceType(self) : self)); }
            foreach (var p in m.Parameters) r.Parameters.Add(new ParameterDefinition(SignatureType(p.ParameterType, Sub)));
            return r;
        }

        MethodReference External(MethodReference m)
        {
            var r = new MethodReference(m.Name, _dst.TypeSystem.Void, Map(m.DeclaringType)) { HasThis = m.HasThis, ExplicitThis = m.ExplicitThis, CallingConvention = m.CallingConvention };
            foreach (var _ in m.GenericParameters) r.GenericParameters.Add(new GenericParameter(r));
            r.ReturnType = SignatureType(m.ReturnType);
            foreach (var p in m.Parameters) r.Parameters.Add(new ParameterDefinition(SignatureType(p.ParameterType)));
            return r;
        }

        FieldReference MapField(FieldReference f, out bool holder)
        {
            holder = false;
            var decl = f.DeclaringType.GetElementType();
            var scope = ScopeName(decl); var key = Sig.Field(f);
            if (scope == _asm.Name && _srcTypes.TryGetValue(decl.FullName, out var owner))
            {
                var def = f as FieldDefinition ?? owner.Fields.First(x => x.Name == f.Name);
                if (NeedsCopy(owner))
                {
                    CopyType(owner);
                    return owner.HasGenericParameters ? new FieldReference(f.Name, SignatureType(f.FieldType), Map(f.DeclaringType)) : _fields[def];
                }
                if (!_asm.HasField(owner.FullName, key))
                {
                    holder = true;
                    return _asm.FieldHomes.TryGetValue(key, out var h) ? new FieldReference("value", SignatureType(f.FieldType), HomeRef(h, 1, false)) : HolderFor(def);
                }
            }
            else if (_world.TryGetValue(scope, out var hot) && !hot.HasField(decl.FullName, key) && hot.FieldHomes.TryGetValue(key, out var h)) { holder = true; return new FieldReference("value", SignatureType(f.FieldType), HomeRef(h, 1, false)); }
            return new FieldReference(f.Name, SignatureType(f.FieldType), Map(f.DeclaringType));
        }

        // ------------------------------------------------------------------ private access

        /// <summary>Patched code touches private members from another assembly; this is what makes the runtime allow it.</summary>
        void AddAccessBypass()
        {
            var attr = new TypeDefinition("System.Runtime.CompilerServices", "IgnoresAccessChecksToAttribute", TypeAttributes.Public | TypeAttributes.Sealed, Core("System", "Attribute", false));
            var ctor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, _dst.TypeSystem.Void);
            ctor.Parameters.Add(new ParameterDefinition(_dst.TypeSystem.String));
            ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
            ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Call, new MethodReference(".ctor", _dst.TypeSystem.Void, attr.BaseType) { HasThis = true }));
            ctor.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            attr.Methods.Add(ctor); _dst.Types.Add(attr);
            foreach (var r in _dst.AssemblyReferences.Select(x => x.Name).ToArray())
            {
                var a = new CustomAttribute(ctor); a.ConstructorArguments.Add(new CustomAttributeArgument(_dst.TypeSystem.String, r));
                _dst.Assembly.CustomAttributes.Add(a);
            }
            _dst.CustomAttributes.Add(new CustomAttribute(new MethodReference(".ctor", _dst.TypeSystem.Void, Core("System.Security", "UnverifiableCodeAttribute", false)) { HasThis = true }));
            var sec = new SecurityDeclaration(SecurityAction.RequestMinimum);
            var sa = new SecurityAttribute(Core("System.Security.Permissions", "SecurityPermissionAttribute", false));
            sa.Properties.Add(new CustomAttributeNamedArgument("SkipVerification", new CustomAttributeArgument(_dst.TypeSystem.Boolean, true)));
            sec.SecurityAttributes.Add(sa); _dst.Assembly.SecurityDeclarations.Add(sec);
        }
    }
}
