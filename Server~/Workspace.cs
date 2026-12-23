// Keeps every hot-reloadable assembly parsed and bound in memory.
//
// Two tricks keep a save fast no matter how big the project is:
//  1. Only edited files keep their method bodies. Every other file is a "skeleton": bodies become "throw null"
//     and private members of ordinary classes are dropped, because nobody outside can depend on them.
//  2. Only the edited files plus the skeletons they can reach by name are compiled, and those skeletons keep
//     only the members whose names appear in the edited files. If that guess is ever wrong the compile fails,
//     and EmitChecked retries with the whole assembly, so the shortcut costs time at worst, never correctness.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace LivePatch.Server
{
    sealed class BodyStripper : CSharpSyntaxRewriter
    {
        static readonly BlockSyntax Block = (BlockSyntax)SyntaxFactory.ParseStatement("{throw null;}");
        static readonly ArrowExpressionClauseSyntax Arrow = SyntaxFactory.ArrowExpressionClause(SyntaxFactory.ParseExpression("throw null"));
        static BlockSyntax B(BlockSyntax b) => b == null ? null : Block;
        static ArrowExpressionClauseSyntax A(ArrowExpressionClauseSyntax a) => a == null || a.Expression is RefExpressionSyntax ? a : Arrow;
        public override SyntaxNode VisitMethodDeclaration(MethodDeclarationSyntax n) => n.WithBody(B(n.Body)).WithExpressionBody(A(n.ExpressionBody));
        public override SyntaxNode VisitConstructorDeclaration(ConstructorDeclarationSyntax n) => n.WithBody(B(n.Body)).WithExpressionBody(A(n.ExpressionBody));
        public override SyntaxNode VisitDestructorDeclaration(DestructorDeclarationSyntax n) => n.WithBody(B(n.Body)).WithExpressionBody(A(n.ExpressionBody));
        public override SyntaxNode VisitOperatorDeclaration(OperatorDeclarationSyntax n) => n.WithBody(B(n.Body)).WithExpressionBody(A(n.ExpressionBody));
        public override SyntaxNode VisitConversionOperatorDeclaration(ConversionOperatorDeclarationSyntax n) => n.WithBody(B(n.Body)).WithExpressionBody(A(n.ExpressionBody));
        public override SyntaxNode VisitAccessorDeclaration(AccessorDeclarationSyntax n) => n.WithBody(B(n.Body)).WithExpressionBody(A(n.ExpressionBody));
        public override SyntaxNode VisitPropertyDeclaration(PropertyDeclarationSyntax n) => n.WithExpressionBody(A(n.ExpressionBody)).WithAccessorList((AccessorListSyntax)Visit(n.AccessorList));
        public override SyntaxNode VisitIndexerDeclaration(IndexerDeclarationSyntax n) => n.WithExpressionBody(A(n.ExpressionBody)).WithAccessorList((AccessorListSyntax)Visit(n.AccessorList));
        static bool Private(SyntaxTokenList m)
        {
            foreach (var t in m)
                switch (t.Kind()) { case SyntaxKind.PublicKeyword: case SyntaxKind.ProtectedKeyword: case SyntaxKind.InternalKeyword: case SyntaxKind.PartialKeyword: return false; }
            return true;
        }
        public override SyntaxNode VisitClassDeclaration(ClassDeclarationSyntax n)
        {
            if (!n.Modifiers.Any(SyntaxKind.PartialKeyword))
                n = n.WithMembers(SyntaxFactory.List(n.Members.Where(m =>
                    !(m is FieldDeclarationSyntax f && Private(f.Modifiers) && !f.Modifiers.Any(SyntaxKind.ConstKeyword)) &&
                    !(m is MethodDeclarationSyntax d && d.ExplicitInterfaceSpecifier == null && Private(d.Modifiers)) &&
                    !(m is PropertyDeclarationSyntax p && p.ExplicitInterfaceSpecifier == null && Private(p.Modifiers)))));
            return base.VisitClassDeclaration(n);
        }
        public override SyntaxNode VisitFieldDeclaration(FieldDeclarationSyntax n) => n;
        public override SyntaxNode VisitEnumDeclaration(EnumDeclarationSyntax n) => n;
        public override SyntaxNode VisitDelegateDeclaration(DelegateDeclarationSyntax n) => n;
    }

    /// <summary>Removes skeleton members that no edited file mentions, cutting the dependency chain they would pull in.</summary>
    sealed class Slimmer : CSharpSyntaxRewriter
    {
        readonly HashSet<string> _names; public readonly HashSet<string> Dropped = new HashSet<string>();
        public Slimmer(HashSet<string> names) { _names = names; }
        bool Unused(string n) { if (_names.Contains(n)) return false; Dropped.Add(n); return true; }

        public override SyntaxNode VisitClassDeclaration(ClassDeclarationSyntax n)
        {
            if (n.Modifiers.Any(SyntaxKind.PartialKeyword)) return n;
            // Methods and properties may implement an interface; then they have to stay.
            var free = n.BaseList == null || (n.BaseList.Types.Count == 1 && !LooksLikeInterface(n.BaseList.Types[0].Type));
            return n.WithMembers(SyntaxFactory.List(n.Members.Where(m => !Drop(m, free)).Select(m => (MemberDeclarationSyntax)Visit(m))));
        }
        static bool LooksLikeInterface(TypeSyntax t)
        {
            var id = t is QualifiedNameSyntax q ? q.Right : t is AliasQualifiedNameSyntax a ? a.Name : t as SimpleNameSyntax; if (id == null) return true;
            var s = id.Identifier.ValueText; return s.Length > 1 && s[0] == 'I' && char.IsUpper(s[1]);
        }
        bool Drop(MemberDeclarationSyntax m, bool free)
        {
            if (m is FieldDeclarationSyntax f) return !f.Modifiers.Any(SyntaxKind.ConstKeyword) && f.Declaration.Variables.All(v => Unused(v.Identifier.ValueText));
            if (!free || m.Modifiers.Any(SyntaxKind.OverrideKeyword) || m.Modifiers.Any(SyntaxKind.AbstractKeyword)) return false;
            if (m is MethodDeclarationSyntax d) return d.ExplicitInterfaceSpecifier == null && Unused(d.Identifier.ValueText);
            if (m is PropertyDeclarationSyntax p) return p.ExplicitInterfaceSpecifier == null && Unused(p.Identifier.ValueText);
            if (m is EventFieldDeclarationSyntax e) return e.Declaration.Variables.All(v => Unused(v.Identifier.ValueText));
            return false;
        }
        public override SyntaxNode VisitStructDeclaration(StructDeclarationSyntax n) => n;
        public override SyntaxNode VisitInterfaceDeclaration(InterfaceDeclarationSyntax n) => n;
        public override SyntaxNode VisitEnumDeclaration(EnumDeclarationSyntax n) => n;
        public override SyntaxNode VisitMethodDeclaration(MethodDeclarationSyntax n) => n;
        public override SyntaxNode VisitConstructorDeclaration(ConstructorDeclarationSyntax n) => n;
        public override SyntaxNode VisitPropertyDeclaration(PropertyDeclarationSyntax n) => n;
        public override SyntaxNode VisitFieldDeclaration(FieldDeclarationSyntax n) => n;
        public override SyntaxNode VisitOperatorDeclaration(OperatorDeclarationSyntax n) => n;
    }

    /// <summary>Lets Cecil look up enum types used in attributes, using exactly the references Unity compiles with.</summary>
    sealed class RefResolver : IAssemblyResolver
    {
        readonly Dictionary<string, string> _paths = new Dictionary<string, string>();
        readonly Dictionary<string, AssemblyDefinition> _loaded = new Dictionary<string, AssemblyDefinition>();
        public RefResolver(IEnumerable<string> paths) { foreach (var p in paths) _paths[Path.GetFileNameWithoutExtension(p)] = p; }
        public void Set(AssemblyDefinition a) => _loaded[a.Name.Name] = a;
        public AssemblyDefinition Resolve(AssemblyNameReference n) => Resolve(n, null);
        public AssemblyDefinition Resolve(AssemblyNameReference n, ReaderParameters _)
        {
            if (_loaded.TryGetValue(n.Name, out var a)) return a;
            if (!_paths.TryGetValue(n.Name, out var p)) throw new AssemblyResolutionException(n);
            return _loaded[n.Name] = AssemblyDefinition.ReadAssembly(new MemoryStream(File.ReadAllBytes(p)), new ReaderParameters { AssemblyResolver = this });
        }
        public void Dispose() { }
    }

    sealed class SourceDoc
    {
        public string UnityPath, FullPath, Text;
        /// <summary>Tree in the last good compilation; a skeleton until the file is edited.</summary>
        public SyntaxTree Current;
        public bool Full;
        HashSet<string> _identifiers;
        /// <summary>Every identifier in the source text, bodies included.</summary>
        public HashSet<string> Identifiers => _identifiers ??= Ids(SyntaxFactory.ParseTokens(Text));
        /// <summary>Identifiers left in the slim skeleton, and the names this file declares.</summary>
        public HashSet<string> SlimIds, Types = new HashSet<string>(), Extensions = new HashSet<string>(), Namespaces = new HashSet<string>();
        public bool Always;
        SyntaxTree _slim; HashSet<string> _dropped;
        /// <summary>Returns an action that undoes later widening of this skeleton (used by warm-up probes).</summary>
        public Action Freeze() { var (a, b, c) = (_slim, _dropped, SlimIds); return () => { _slim = a; _dropped = b; SlimIds = c; }; }
        public SyntaxTree Slim(HashSet<string> names)
        {
            if (_slim != null && !_dropped.Overlaps(names)) return _slim;
            var s = new Slimmer(names);
            _slim = Current.WithRootAndOptions(s.Visit(Current.GetRoot()), Current.Options);
            _dropped = s.Dropped; SlimIds = Ids(_slim.GetRoot().DescendantTokens());
            return _slim;
        }

        public static HashSet<string> Ids(IEnumerable<SyntaxToken> tokens)
        {
            var r = new HashSet<string>();
            foreach (var t in tokens) if (t.IsKind(SyntaxKind.IdentifierToken)) r.Add(t.ValueText);
            return r;
        }
        public bool Mentions(HashSet<string> names) => names.Any(Identifiers.Contains);
        public void Edited(string text) { Text = text; _identifiers = null; }

        /// <summary>Records what a tree declares, so other files can find it by name.</summary>
        public void Index(SyntaxTree tree)
        {
            Types.Clear(); Extensions.Clear(); Namespaces.Clear();
            var root = (CompilationUnitSyntax)tree.GetRoot();
            Always = root.AttributeLists.Count > 0 || root.Usings.Any(u => u.ToString().TrimStart().StartsWith("global "));
            foreach (var n in root.DescendantNodes(x => !(x is BaseMethodDeclarationSyntax) && !(x is BasePropertyDeclarationSyntax) && !(x is BaseFieldDeclarationSyntax)))
            {
                if (n is BaseTypeDeclarationSyntax b) Types.Add(b.Identifier.ValueText);
                else if (n is DelegateDeclarationSyntax d) Types.Add(d.Identifier.ValueText);
                else if (n is MethodDeclarationSyntax m && m.ParameterList.Parameters.Count > 0 && m.ParameterList.Parameters[0].Modifiers.Any(SyntaxKind.ThisKeyword)) Extensions.Add(m.Identifier.ValueText);
                else if (Workspace.NamespaceName(n) != null) { string ns = null; for (var x = n; x != null; x = x.Parent) { var part = Workspace.NamespaceName(x); if (part != null) ns = ns == null ? part : part + "." + ns; } Namespaces.Add(ns); }
            }
        }
    }

    sealed class Project
    {
        public AsmInfo Info; public HotAssembly Hot; public string Mvid;
        public CSharpParseOptions Parse;
        public CSharpCompilation Empty, Compilation;
        /// <summary>The tree each file currently contributes to Compilation.</summary>
        public Dictionary<SourceDoc, SyntaxTree> Trees = new Dictionary<SourceDoc, SyntaxTree>();
        public Dictionary<string, List<SourceDoc>> ByType = new Dictionary<string, List<SourceDoc>>(), ByExtension = new Dictionary<string, List<SourceDoc>>();
        public SyntaxTree NamespaceTree;
        CSharpCompilation _whole;
        /// <summary>Every file of the assembly. Only bound on demand; used by dependants and as a safety net.</summary>
        public CSharpCompilation Whole => _whole ??= Empty.AddSyntaxTrees(Docs.Values.Select(d => d.Current));
        public void Invalidate() => _whole = null;

        // Names the compiler looks up without them appearing in the source.
        static readonly string[] ImplicitTypes = { "IsExternalInit", "CallerArgumentExpressionAttribute", "AsyncMethodBuilderAttribute", "RequiredMemberAttribute", "CompilerFeatureRequiredAttribute", "SetsRequiredMembersAttribute", "InterpolatedStringHandlerAttribute" };
        static readonly string[] ImplicitExtensions = { "GetAwaiter", "GetEnumerator", "GetAsyncEnumerator", "Deconstruct", "Add", "Select", "SelectMany", "Where", "Join", "GroupBy", "GroupJoin", "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending", "Cast" };

        public void Register(SourceDoc d)
        {
            foreach (var t in d.Types) Put(ByType, t, d);
            foreach (var t in d.Extensions) Put(ByExtension, t, d);
        }
        public void Unregister(SourceDoc d) { foreach (var l in ByType.Values) l.Remove(d); foreach (var l in ByExtension.Values) l.Remove(d); }
        static void Put(Dictionary<string, List<SourceDoc>> m, string k, SourceDoc d) { if (!m.TryGetValue(k, out var l)) m[k] = l = new List<SourceDoc>(); if (!l.Contains(d)) l.Add(d); }

        /// <summary>Untouched files whose declarations could be needed to bind code that uses these identifiers.</summary>
        public HashSet<SourceDoc> Closure(HashSet<string> names)
        {
            var seen = new HashSet<string>(); var found = new HashSet<SourceDoc>(); var queue = new Queue<IEnumerable<string>>(); queue.Enqueue(names);
            void Take(SourceDoc d) { if (!d.Full && found.Add(d)) { d.Slim(names); queue.Enqueue(d.SlimIds); } }
            foreach (var d in Docs.Values) if (d.Always) Take(d);
            foreach (var n in ImplicitTypes) if (ByType.TryGetValue(n, out var l)) l.ForEach(Take);
            foreach (var n in ImplicitExtensions) if (ByExtension.TryGetValue(n, out var l)) l.ForEach(Take);
            while (queue.Count > 0)
                foreach (var id in queue.Dequeue())
                {
                    if (!seen.Add(id)) continue;
                    if (ByType.TryGetValue(id, out var l)) l.ForEach(Take);
                    if (ByType.TryGetValue(id + "Attribute", out l)) l.ForEach(Take);
                    if (ByExtension.TryGetValue(id, out l)) l.ForEach(Take);
                }
            return found;
        }
        public GeneratorDriver Driver;
        public RefResolver Resolver;
        public readonly Dictionary<string, SourceDoc> Docs = new Dictionary<string, SourceDoc>(Workspace.PathComparer);
        public Dictionary<string, TypeSnap> Snapshot = new Dictionary<string, TypeSnap>();
        public bool Edited;
       
    }

    sealed class CompileFailed : Exception { public string[] Lines; public CompileFailed(string[] l) : base("compile") { Lines = l; } }

    sealed class Workspace
    {
        public static readonly StringComparer PathComparer = Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        readonly Dictionary<string, Project> _projects = new Dictionary<string, Project>();
        readonly Dictionary<string, HotAssembly> _world = new Dictionary<string, HotAssembly>();
        readonly Dictionary<string, MetadataReference> _refs = new Dictionary<string, MetadataReference>();
        readonly Dictionary<string, Assembly> _analyzers = new Dictionary<string, Assembly>();
        public string Fingerprint = "", ProjectRoot;
        public int PatchCount;
        public Action<string> Log = _ => { };

        public static string FingerprintOf(InitMsg m)
        {
            using (var md5 = MD5.Create())
            {
                var sb = new StringBuilder();
                foreach (var a in m.Assemblies)
                    sb.Append(a.Name).Append('=').Append(File.Exists(a.OutputPath) ? Convert.ToBase64String(md5.ComputeHash(File.ReadAllBytes(a.OutputPath))) : "-").Append(';');
                return sb.ToString();
            }
        }

        public void Load(InitMsg init)
        {
            _projects.Clear(); _world.Clear(); PatchCount = 0; ProjectRoot = init.ProjectRoot;
            Parallel.ForEach(init.Assemblies.Where(a => File.Exists(a.OutputPath)), info =>
            {
                var p = new Project { Info = info, Hot = new HotAssembly(info.Name, File.ReadAllBytes(info.OutputPath)) };
                p.Resolver = new RefResolver(info.References.Where(File.Exists));
                p.Mvid = p.Hot.Original.Mvid.ToString();
                if (!LanguageVersionFacts.TryParse(info.LangVersion, out var lang)) lang = LanguageVersion.CSharp9;
                p.Parse = new CSharpParseOptions(lang, DocumentationMode.None, SourceCodeKind.Regular, info.Defines);
                var docs = new SourceDoc[info.Sources.Length];
                Parallel.For(0, docs.Length, i =>
                {
                    if (!File.Exists(info.FullPaths[i])) return;
                    var d = new SourceDoc { UnityPath = info.Sources[i], FullPath = Path.GetFullPath(info.FullPaths[i]), Text = ReadShared(info.FullPaths[i]) };
                    var full = ParseText(p, d, d.Text);
                    d.Index(full); d.Current = Strip(full);
                    docs[i] = d;
                });
                foreach (var d in docs) if (d != null) { p.Docs[d.FullPath] = d; p.Register(d); }
                lock (_projects) { _projects[info.Name] = p; _world[info.Name] = p.Hot; }
            });
            foreach (var p in _projects.Values)
            {
                var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Debug, allowUnsafe: p.Info.AllowUnsafe,
                    generalDiagnosticOption: ReportDiagnostic.Suppress, warningLevel: 0, deterministic: true, concurrentBuild: true);
                // Empty namespaces keep "using X;" valid when no file from X is included.
                p.NamespaceTree = CSharpSyntaxTree.ParseText(string.Concat(p.Docs.Values.SelectMany(d => d.Namespaces).Distinct().Select(n => "namespace " + n + " { }\n")), p.Parse, "");
                p.Empty = CSharpCompilation.Create(p.Info.Name, new[] { p.NamespaceTree }, p.Info.References.Where(File.Exists).Select(Ref), options);
                p.Driver = MakeDriver(p);
                // Generators may look at anything, so those assemblies always compile whole.
                p.Trees = Needed(p, new HashSet<string>());
                p.Compilation = p.Empty.AddSyntaxTrees(p.Trees.Values);
            }
        }

        /// <summary>Emit everything once so Roslyn is JIT-compiled and symbols are bound before the first save.</summary>
        public void WarmUp(CancellationToken cancel)
        {
            foreach (var p in _projects.Values.OrderByDescending(p => p.Docs.Count))
            {
                if (cancel.IsCancellationRequested) return;
                lock (this) { try { Emit(p, p.Compilation, out _); } catch (CompileFailed e) { Log("warm-up " + p.Info.Name + ": " + string.Join(" | ", e.Lines.Take(3))); } }
            }
            // Run the real edit path on a few files and throw the result away, so the first save is already fast.
            int probes = 0;
            foreach (var p in _projects.Values)
                foreach (var d in p.Docs.Values.OrderByDescending(d => d.Text.Length).Take(2))
                {
                    if (cancel.IsCancellationRequested || probes++ >= 6) return;
                    lock (this)
                    {
                        if (d.Full) continue;
                        var undo = p.Docs.Values.Select(x => x.Freeze()).ToList();
                        try
                        {
                            var full = ParseText(p, d, d.Text);
                            var map = Needed(p, d.Identifiers); map[d] = full;
                            var m = Emit(p, Morph(p.Compilation, p.Trees, map), out _);
                            var after = Snap(m, new[] { full }); var before = Snap(m, new[] { full });
                            foreach (var t in before.Values) foreach (var k in t.Methods.Keys.ToArray()) t.Methods[k] = "";
                            new PatchBuilder(_world, p.Hot, m, 0, "warm", p.Resolver).Build(before, after);
                        }
                        catch (Exception) { }
                        undo.ForEach(u => u());
                    }
                }
        }

        /// <summary>Tokens of methods small enough for Mono's JIT to inline (its limit is 20 bytes of IL, 60 with AggressiveInlining).</summary>
        public IEnumerable<(string name, string mvid, List<int> tokens)> Inlinable()
        {
            foreach (var p in _projects.Values)
            {
                var l = new List<int>();
                lock (this)
                    foreach (var t in p.Hot.Original.GetTypes())
                    {
                        if (t.HasGenericParameters || t.IsInterface || Sig.Generated(t)) continue;
                        foreach (var m in t.Methods)
                            if (m.HasBody && !m.HasGenericParameters && !m.NoInlining && !Sig.Generated(m.Name) && m.Body.CodeSize <= (m.AggressiveInlining ? 128 : 32)) l.Add(m.MetadataToken.ToInt32());
                    }
                yield return (p.Info.Name, p.Mvid, l);
            }
        }

        public static string ReadShared(string path)
        {
            for (int i = 0; ; i++)
                try { using (var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) using (var r = new StreamReader(s, Encoding.UTF8, true)) return r.ReadToEnd(); }
                catch (IOException) when (i < 20) { Thread.Sleep(3); }
        }

        SyntaxTree ParseText(Project p, SourceDoc d, string text) => CSharpSyntaxTree.ParseText(SourceText.From(text, Encoding.UTF8, SourceHashAlgorithm.Sha256), p.Parse, d.UnityPath);
        static SyntaxTree Strip(SyntaxTree t) => t.WithRootAndOptions(new BodyStripper().Visit(t.GetRoot()), t.Options);

        MetadataReference Ref(string path)
        {
            if (!_refs.TryGetValue(path + File.GetLastWriteTimeUtc(path).Ticks, out var r)) _refs[path + File.GetLastWriteTimeUtc(path).Ticks] = r = MetadataReference.CreateFromImage(File.ReadAllBytes(path), filePath: path);
            return r;
        }

        // ------------------------------------------------------------------ source generators

        GeneratorDriver MakeDriver(Project p)
        {
            if (p.Info.Analyzers.Length == 0) return null;
            try { return MakeDriverCore(p); }
            catch (Exception e) { Log("source generators disabled for " + p.Info.Name + ": " + e.Message); return null; }
        }
        // Reflection instead of AnalyzerFileReference: that API differs between the Roslyn versions Unity has shipped.
        GeneratorDriver MakeDriverCore(Project p)
        {
            var gens = new List<ISourceGenerator>();
            foreach (var path in p.Info.Analyzers.Where(File.Exists))
            {
                if (!_analyzers.TryGetValue(path, out var a)) _analyzers[path] = a = Assembly.LoadFrom(path);
                Type[] types; try { types = a.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                foreach (var t in types.Where(t => !t.IsAbstract && t.IsDefined(typeof(GeneratorAttribute), false)))
                {
                    var g = Activator.CreateInstance(t);
                    if (g is ISourceGenerator sg) gens.Add(sg);
                    else // IIncrementalGenerator, Roslyn 4+
                        gens.Add((ISourceGenerator)typeof(Compilation).Assembly.GetType("Microsoft.CodeAnalysis.GeneratorExtensions").GetMethods().First(m => m.Name == "AsSourceGenerator" && m.GetParameters()[0].ParameterType.IsInstanceOfType(g)).Invoke(null, new[] { g }));
                }
            }
            return gens.Count == 0 ? null : CSharpGeneratorDriver.Create(gens, null, p.Parse, null);
        }

        // ------------------------------------------------------------------ compile

        static Dictionary<SourceDoc, SyntaxTree> Needed(Project p, HashSet<string> names) =>
            p.Driver != null ? p.Docs.Values.ToDictionary(d => d, d => d.Current) : p.Closure(names).ToDictionary(d => d, d => d.Slim(names));

        /// <summary>Turns one compilation into another by swapping only the trees that differ, so Roslyn can reuse the rest.</summary>
        static CSharpCompilation Morph(CSharpCompilation c, Dictionary<SourceDoc, SyntaxTree> from, Dictionary<SourceDoc, SyntaxTree> to)
        {
            var add = new List<SyntaxTree>(); var remove = new List<SyntaxTree>();
            foreach (var kv in to)
                if (!from.TryGetValue(kv.Key, out var old)) add.Add(kv.Value);
                else if (old != kv.Value) c = c.ReplaceSyntaxTree(old, kv.Value);
            foreach (var kv in from) if (!to.ContainsKey(kv.Key)) remove.Add(kv.Value);
            if (remove.Count > 0) c = c.RemoveSyntaxTrees(remove);
            return add.Count > 0 ? c.AddSyntaxTrees(add) : c;
        }

        /// <summary>
        /// Emits; if that fails, checks the edited files against the whole assembly before blaming the user, in
        /// case the by-name search ever misses something.
        /// </summary>
        ModuleDefinition EmitChecked(Project p, CSharpCompilation c, Func<CSharpCompilation> whole, out double ms)
        {
            try { return Emit(p, c, out ms); }
            catch (CompileFailed) when (p.Driver == null)
            {
                var w = whole();
                var broken = c.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error && d.Location.SourceTree != null).Select(d => d.Location.SourceTree).Distinct().ToList();
                if (broken.Any(t => w.ContainsSyntaxTree(t) && w.GetSemanticModel(t).GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))) throw;
                Log("compiling the whole assembly " + p.Info.Name);
                return Emit(p, w, out ms);
            }
        }

        ModuleDefinition Emit(Project p, CSharpCompilation c, out double ms)
        {
            var sw = Stopwatch.StartNew();
            // An edited neighbour is referenced through its live compilation, so new API is visible across asmdefs.
            foreach (var r in c.References.ToArray())
            {
                var name = r is PortableExecutableReference pe && pe.FilePath != null ? Path.GetFileNameWithoutExtension(pe.FilePath) : (r as CompilationReference)?.Compilation.AssemblyName;
                if (name != null && _projects.TryGetValue(name, out var dep) && dep.Edited && !(r is CompilationReference cr && cr.Compilation == dep.Whole))
                    c = c.ReplaceReference(r, dep.Whole.ToMetadataReference());
            }
            Compilation toEmit = c;
            if (p.Driver != null) p.Driver = p.Driver.RunGeneratorsAndUpdateCompilation(c, out toEmit, out _);
            var dll = new MemoryStream(); var pdb = new MemoryStream();
            var result = toEmit.Emit(dll, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
            if (!result.Success)
                throw new CompileFailed(result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).OrderBy(d => d.Location.SourceSpan.Start).Select(d =>
                {
                    var l = d.Location.GetLineSpan();
                    return l.Path + "(" + (l.StartLinePosition.Line + 1) + "," + (l.StartLinePosition.Character + 1) + "): error " + d.Id + ": " + d.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
                }).Distinct().ToArray());
            dll.Position = 0; pdb.Position = 0;
            var module = ModuleDefinition.ReadModule(dll, new ReaderParameters { AssemblyResolver = p.Resolver, ReadSymbols = true, SymbolStream = pdb, SymbolReaderProvider = new PortablePdbReaderProvider() });
            p.Resolver.Set(module.Assembly);
            ms = sw.Elapsed.TotalMilliseconds;
            return module;
        }

        static Dictionary<string, TypeSnap> Snap(ModuleDefinition m, IEnumerable<SyntaxTree> trees)
        {
            var names = DeclaredTypes(trees);
            var r = new Dictionary<string, TypeSnap>();
            foreach (var t in m.GetTypes()) if (names.Contains(t.FullName)) r[t.FullName] = TypeSnap.Of(t);
            return r;
        }
        static HashSet<string> DeclaredTypes(IEnumerable<SyntaxTree> trees)
        {
            var names = new HashSet<string>();
            foreach (var t in trees) foreach (var n in t.GetRoot().DescendantNodes(x => !(x is BaseMethodDeclarationSyntax) && !(x is BasePropertyDeclarationSyntax) && !(x is FieldDeclarationSyntax)))
                    if (n is BaseTypeDeclarationSyntax || n is DelegateDeclarationSyntax) names.Add(MetadataName(n));
            return names;
        }
        // Matched by shape because file-scoped namespaces do not exist in the oldest supported Roslyn.
        public static string NamespaceName(SyntaxNode n) => n is MemberDeclarationSyntax && n.GetType().Name.EndsWith("NamespaceDeclarationSyntax") ? n.ChildNodes().OfType<NameSyntax>().First().ToString() : null;

        static string MetadataName(SyntaxNode n)
        {
            string name = null, ns = null;
            for (; n != null; n = n.Parent)
            {
                string part = null; int arity = 0;
                if (n is TypeDeclarationSyntax t) { part = t.Identifier.ValueText; arity = t.TypeParameterList?.Parameters.Count ?? 0; }
                else if (n is BaseTypeDeclarationSyntax b) part = b.Identifier.ValueText;
                else if (n is DelegateDeclarationSyntax d) { part = d.Identifier.ValueText; arity = d.TypeParameterList?.Parameters.Count ?? 0; }
                else { var x = NamespaceName(n); if (x != null) ns = ns == null ? x : x + "." + ns; }
                if (part == null) continue;
                if (arity > 0) part += "`" + arity;
                name = name == null ? part : part + "/" + name;
            }
            return ns == null ? name : ns + "." + name;
        }

        Project Owner(string path, out string unityPath)
        {
            unityPath = path;
            foreach (var p in _projects.Values) if (p.Docs.TryGetValue(path, out var d)) { unityPath = d.UnityPath; return p; }
            unityPath = Path.GetRelativePath(ProjectRoot, path).Replace('\\', '/');
            Project best = null; int len = -1;
            foreach (var p in _projects.Values)
            {
                if (p.Info.RootDir.Length == 0) continue;
                var root = Path.GetFullPath(p.Info.RootDir) + Path.DirectorySeparatorChar;
                if (path.StartsWith(root, PathComparer == StringComparer.Ordinal ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) && root.Length > len) { best = p; len = root.Length; }
            }
            if (best != null) return best;
            var parts = unityPath.Split('/');
            var first = parts.Length > 1 && (parts[1] == "Plugins" || parts[1] == "Standard Assets");
            var name = "Assembly-CSharp" + (parts.Contains("Editor") ? "-Editor" : "") + (first ? "-firstpass" : "");
            return _projects.TryGetValue(name, out var q) ? q : null;
        }

        public bool Changed(string path)
        {
            foreach (var p in _projects.Values) if (p.Docs.TryGetValue(path, out var d)) return !File.Exists(path) || ReadShared(path) != d.Text;
            return File.Exists(path);
        }
        public IEnumerable<string> AllFiles() => _projects.Values.SelectMany(p => p.Docs.Keys);

        /// <summary>Compiles a batch of saved files. One patch per affected assembly, dependencies first.</summary>
        public int Apply(IEnumerable<string> paths, Action<PatchMsg> send)
        {
            var batches = new Dictionary<Project, List<(string path, string unity)>>();
            foreach (var path in paths)
            {
                var p = Owner(path, out var unity);
                if (p == null) continue;
                if (!batches.TryGetValue(p, out var l)) batches[p] = l = new List<(string, string)>();
                l.Add((path, unity));
            }
            int sent = 0;
            // Sent one by one: if a later assembly fails, the editor must still get the patches that were committed.
            void Out(PatchMsg m) { if (m != null && m.Id != 0) { sent++; send(m); } }
            foreach (var p in batches.Keys.OrderBy(k => batches.Keys.Count(o => o != k && References(k, o))).ToList())
            {
                var replaced = new HashSet<string>();
                Out(ApplyTo(p, batches[p], replaced));
                if (replaced.Count == 0) continue;
                // Other assemblies may call the generic methods that just got a new version.
                foreach (var user in _projects.Values.Where(u => u != p && References(u, p)).OrderBy(u => _projects.Values.Count(o => References(u, o))).ToList())
                {
                    batches.TryGetValue(user, out var own);
                    Out(ApplyTo(user, own ?? new List<(string, string)>(), replaced));
                }
            }
            return sent;
        }

        static bool References(Project user, Project used) => user.Info.References.Any(r => Path.GetFileNameWithoutExtension(r) == used.Info.Name);

        PatchMsg ApplyTo(Project p, List<(string path, string unity)> files, HashSet<string> replaced)
        {
            double compile = 0; var sw = new Stopwatch(); double ms;
            CSharpCompilation baseline = null, next = null; Dictionary<SourceDoc, SyntaxTree> nextTrees = null;
            var texts = new Dictionary<SourceDoc, string>(); var added = new List<SourceDoc>(); var removed = new List<SourceDoc>();
            var newTrees = new Dictionary<SourceDoc, SyntaxTree>(); var oldTrees = new Dictionary<SourceDoc, SyntaxTree>();

            foreach (var (path, unity) in files)
            {
                p.Docs.TryGetValue(path, out var d);
                if (!File.Exists(path)) { if (d != null) removed.Add(d); continue; }
                var text = ReadShared(path);
                if (text.Length == 0 && d != null && d.Text.Length > 0) continue; // caught mid-save; another event follows
                if (d == null)
                {
                    d = new SourceDoc { UnityPath = unity, FullPath = path, Text = text, Full = true }; added.Add(d);
                    newTrees[d] = ParseText(p, d, text); texts[d] = text;
                }
                else if (text != d.Text) texts[d] = text;
            }
            if (texts.Count == 0 && removed.Count == 0)
            {
                if (replaced.Count == 0) return null;
                var names = new HashSet<string>(replaced.Select(MemberName));
                foreach (var d in p.Docs.Values) if (d.Mentions(names)) texts[d] = d.Text;
                if (texts.Count == 0) return null;
                CheckReach(p, texts.Count);
            }

            if (added.Count > 0)
            {
                foreach (var d in added) d.Index(newTrees[d]);
                var ns = CSharpSyntaxTree.ParseText(p.NamespaceTree.GetText() + string.Concat(added.SelectMany(d => d.Namespaces).Distinct().Select(n => "namespace " + n + " { }\n")), p.Parse, "");
                p.Empty = p.Empty.ReplaceSyntaxTree(p.NamespaceTree, ns); p.Compilation = p.Compilation.ReplaceSyntaxTree(p.NamespaceTree, ns); p.NamespaceTree = ns; p.Invalidate();
            }

            void Rebuild()
            {
                foreach (var kv in texts)
                {
                    var d = kv.Key; if (newTrees.ContainsKey(d)) continue;
                    // The first edit of a file needs its old bodies too, to know which methods really changed.
                    var old = oldTrees[d] = d.Full ? d.Current : ParseText(p, d, d.Text);
                    newTrees[d] = ReferenceEquals(kv.Value, d.Text) ? old : old.WithChangedText(SourceText.From(kv.Value, Encoding.UTF8, SourceHashAlgorithm.Sha256));
                }
                // Both the old and the new text decide which skeletons are needed.
                var names = new HashSet<string>();
                foreach (var d in p.Docs.Values) if (d.Full || newTrees.ContainsKey(d)) names.UnionWith(d.Identifiers);
                foreach (var t in newTrees.Values) names.UnionWith(SourceDoc.Ids(t.GetRoot().DescendantTokens()));
                var common = new Dictionary<SourceDoc, SyntaxTree>(p.Trees);
                foreach (var kv in Needed(p, names)) common[kv.Key] = kv.Value;
                var olds = new Dictionary<SourceDoc, SyntaxTree>(common); foreach (var kv in oldTrees) olds[kv.Key] = kv.Value;
                nextTrees = common; foreach (var kv in newTrees) nextTrees[kv.Key] = kv.Value; foreach (var d in removed) nextTrees.Remove(d);
                baseline = Morph(p.Compilation, p.Trees, olds); next = Morph(p.Compilation, p.Trees, nextTrees);
            }
            Rebuild();

            CSharpCompilation WholeNext() => p.Empty.AddSyntaxTrees(p.Docs.Values.Where(d => !removed.Contains(d)).Select(d => newTrees.TryGetValue(d, out var t) ? t : d.Current).Concat(added.Select(d => newTrees[d])));
            CSharpCompilation WholeOld() => p.Empty.AddSyntaxTrees(p.Docs.Values.Select(d => oldTrees.TryGetValue(d, out var t) ? t : d.Current));
            Dictionary<string, TypeSnap> Baseline()
            {
                // Files edited earlier already have an up-to-date snapshot; only newly edited ones need the extra emit.
                var fresh = oldTrees.Where(o => !o.Key.Full).Select(o => o.Value).ToList();
                if (fresh.Count == 0) return p.Snapshot;
                var m = EmitChecked(p, baseline, WholeOld, out ms); compile += ms;
                var merged = new Dictionary<string, TypeSnap>(p.Snapshot);
                foreach (var kv in Snap(m, fresh)) merged[kv.Key] = kv.Value;
                return merged;
            }
            Dictionary<string, TypeSnap> SnapNext(ModuleDefinition m) => Snap(m, p.Docs.Values.Where(d => d.Full && !newTrees.ContainsKey(d) && !removed.Contains(d)).Select(d => d.Current).Concat(newTrees.Values));

            var module = EmitChecked(p, next, WholeNext, out ms); compile += ms;
            var before = Baseline();
            var after = SnapNext(module);

            // If a signature or constant went away, or a generic method got a new version, its users in untouched files
            // must be recompiled as well. A generic user is replaced too, so this repeats until nothing new turns up.
            while (true)
            {
                var gone = Disappeared(before, after); gone.UnionWith(GenericNames(module, before, after, replaced));
                if (gone.Count == 0) break;
                var users = p.Docs.Values.Where(d => !d.Full && !newTrees.ContainsKey(d) && !removed.Contains(d) && d.Mentions(gone)).ToList();
                if (users.Count == 0) break;
                CheckReach(p, texts.Count + users.Count);
                foreach (var u in users) texts[u] = u.Text;
                Rebuild();
                module = EmitChecked(p, next, WholeNext, out ms); compile += ms;
                before = Baseline();
                after = SnapNext(module);
            }

            sw.Start();
            var id = PatchCount + 1;
            var name = "LivePatch.Patch." + id + "." + Guid.NewGuid().ToString("N").Substring(0, 6);
            var r = new PatchBuilder(_world, p.Hot, module, id, name, p.Resolver, replaced).Build(before, after);
            r.Commit();
            // Remember types that vanished (moved file, half-finished edit) so they are still diffed if they return.
            foreach (var kv in before) if (!after.ContainsKey(kv.Key)) after[kv.Key] = kv.Value;
            foreach (var d in added) p.Docs[d.FullPath] = d;
            foreach (var d in removed) { p.Docs.Remove(d.FullPath); p.Unregister(d); }
            // Files that were only pulled in as users go back to being skeletons, or they would slow down every later save.
            var pulled = newTrees.Keys.Where(d => !d.Full && ReferenceEquals(texts[d], d.Text)).ToList();
            if (pulled.Count > 0)
            {
                var final = new Dictionary<SourceDoc, SyntaxTree>(nextTrees);
                foreach (var d in pulled) { if (p.Trees.TryGetValue(d, out var t)) final[d] = t; else final.Remove(d); }
                // A partial type can also live in a file that stays edited; keep tracking that one.
                var keep = DeclaredTypes(final.Where(kv => kv.Key.Full || newTrees.ContainsKey(kv.Key) && !pulled.Contains(kv.Key)).Select(kv => kv.Value));
                foreach (var n in DeclaredTypes(pulled.Select(d => newTrees[d]))) if (!keep.Contains(n)) after.Remove(n);
                next = Morph(next, nextTrees, final); nextTrees = final;
                foreach (var d in pulled) newTrees.Remove(d);
            }
            p.Snapshot = after; p.Compilation = next; p.Trees = nextTrees; p.Edited = true;
            foreach (var kv in newTrees) { kv.Key.Current = kv.Value; kv.Key.Full = true; kv.Key.Edited(texts[kv.Key]); kv.Key.Index(kv.Value); p.Register(kv.Key); }
            p.Invalidate();
            if (r.Empty) return new PatchMsg { Id = 0 };
            PatchCount = id;
            return new PatchMsg
            {
                Id = id, AssemblyName = name, Dll = r.Dll, Pdb = r.Pdb, Files = files.Select(f => f.unity).ToArray(), Warnings = r.Warnings.Distinct().ToArray(),
                Baselines = _projects.Values.SelectMany(x => new[] { x.Info.Name, x.Mvid }).ToArray(),
                Detours = r.Detours.ToArray(), AddedMethods = r.Added.ToArray(), Fields = r.Fields.ToArray(), CompileMs = compile, BuildMs = sw.Elapsed.TotalMilliseconds
            };
        }

        const int MaxFiles = 100;
        /// <summary>Beyond this, recompiling every user one by one is slower than letting Unity reload.</summary>
        static void CheckReach(Project p, int files)
        {
            if (files > MaxFiles) throw new RudeEditException(p.Info.Name + ": the edited generic method, signature or constant is used by " + files + " files; a full reload is faster");
        }

        static string MemberName(string key)
        {
            var n = key.Substring(key.IndexOf("::") + 2); n = n.Substring(0, n.IndexOf('`'));
            return n.StartsWith("get_") || n.StartsWith("set_") || n.StartsWith("add_") ? n.Substring(4) : n.StartsWith("remove_") ? n.Substring(7) : n;
        }

        /// <summary>Names of generic methods that this edit replaces, directly or because they call one that is.</summary>
        static IEnumerable<string> GenericNames(ModuleDefinition module, Dictionary<string, TypeSnap> before, Dictionary<string, TypeSnap> after, HashSet<string> replaced)
        {
            var keys = new HashSet<string>(replaced); var generic = new List<(string key, MethodDefinition m)>();
            foreach (var t in module.GetTypes())
            {
                if (!after.TryGetValue(t.FullName, out var now) || !before.TryGetValue(t.FullName, out var old)) continue;
                foreach (var m in t.Methods)
                {
                    if (!m.HasBody || Sig.Generated(m.Name) || !(m.HasGenericParameters || t.HasGenericParameters)) continue;
                    var k = Sig.Method(m); generic.Add((k, m));
                    if (old.Methods.TryGetValue(k, out var was) && was != now.Methods[k]) keys.Add(k);
                }
            }
            if (keys.Count == 0) return keys;
            var calls = generic.Select(g => (g.key, calls: TypeSnap.Calls(g.m))).ToList();
            while (calls.Any(c => !keys.Contains(c.key) && c.calls.Overlaps(keys)))
                foreach (var c in calls) if (c.calls.Overlaps(keys)) keys.Add(c.key);
            return keys.Select(MemberName);
        }

        static HashSet<string> Disappeared(Dictionary<string, TypeSnap> before, Dictionary<string, TypeSnap> after)
        {
            var names = new HashSet<string>();
            foreach (var kv in before)
            {
                if (!after.TryGetValue(kv.Key, out var now)) { names.Add(kv.Key.Split('.', '/').Last().Split('`')[0]); continue; }
                foreach (var m in kv.Value.Methods.Keys)
                    if (!now.Methods.ContainsKey(m))
                    {
                        var n = m.Substring(m.IndexOf("::") + 2); n = n.Substring(0, n.IndexOf('`'));
                        if (n == ".ctor") n = kv.Key.Split('.', '/').Last().Split('`')[0];
                        else if (n.StartsWith("get_") || n.StartsWith("set_") || n.StartsWith("add_")) n = n.Substring(4);
                        names.Add(n);
                    }
                foreach (var f in kv.Value.Fields)
                    if (!Sig.Generated(f.Key) && (!now.Fields.TryGetValue(f.Key, out var x) || x.Type != f.Value.Type || x.Const != f.Value.Const || x.Static != f.Value.Static)) names.Add(f.Key);
            }
            return names;
        }
    }
}
