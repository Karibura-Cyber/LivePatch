// Shared between the Unity editor assembly and the out-of-process compile server.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace LivePatch
{
    internal enum MsgKind : byte { Hello = 1, Init, Rescan, Shutdown, Ready, Patch, Errors, NeedFull, AssetChanged, Log, NoInline }

    internal enum HotFieldKind : byte { Added, AttributesChanged, Removed }

    internal sealed class AsmInfo
    {
        public string Name, OutputPath, RootDir, LangVersion;
        public bool AllowUnsafe, IsEditor;
        /// <summary>Paths as Unity reports them, and the matching absolute paths.</summary>
        public string[] Sources, FullPaths, References, Defines, Analyzers;

        public void Write(BinaryWriter w)
        {
            w.Write(Name); w.Write(OutputPath); w.Write(RootDir); w.Write(LangVersion); w.Write(AllowUnsafe); w.Write(IsEditor);
            Wire.Write(w, Sources); Wire.Write(w, FullPaths); Wire.Write(w, References); Wire.Write(w, Defines); Wire.Write(w, Analyzers);
        }
        public static AsmInfo Read(BinaryReader r)
        {
            return new AsmInfo
            {
                Name = r.ReadString(), OutputPath = r.ReadString(), RootDir = r.ReadString(), LangVersion = r.ReadString(),
                AllowUnsafe = r.ReadBoolean(), IsEditor = r.ReadBoolean(),
                Sources = Wire.ReadStrings(r), FullPaths = Wire.ReadStrings(r), References = Wire.ReadStrings(r),
                Defines = Wire.ReadStrings(r), Analyzers = Wire.ReadStrings(r)
            };
        }
    }

    internal sealed class InitMsg
    {
        public string ProjectRoot;
        public int AppliedPatches;
        public string[] WatchDirs;
        public AsmInfo[] Assemblies;

        public byte[] Pack()
        {
            return Wire.Pack(MsgKind.Init, w =>
            {
                w.Write(ProjectRoot); w.Write(AppliedPatches); Wire.Write(w, WatchDirs);
                w.Write(Assemblies.Length); foreach (var a in Assemblies) a.Write(w);
            });
        }
        public static InitMsg Read(BinaryReader r)
        {
            var m = new InitMsg { ProjectRoot = r.ReadString(), AppliedPatches = r.ReadInt32(), WatchDirs = Wire.ReadStrings(r) };
            m.Assemblies = new AsmInfo[r.ReadInt32()];
            for (int i = 0; i < m.Assemblies.Length; i++) m.Assemblies[i] = AsmInfo.Read(r);
            return m;
        }
    }

    internal struct DetourEntry { public string Assembly, Name; public int Target, Replacement; }

    internal struct AddedMethodEntry { public string Assembly, Name; public int OwnerType, Method; }

    internal struct HotFieldEntry { public string Assembly, Name; public int OwnerType, Holder; public HotFieldKind Kind; public bool IsStatic, IsSerialized; }

    internal sealed class PatchMsg
    {
        public int Id;
        public string AssemblyName;
        public byte[] Dll, Pdb;
        public string[] Files, Warnings;
        /// <summary>Alternating assembly name / MVID the patch was built against.</summary>
        public string[] Baselines;
        public DetourEntry[] Detours;
        public AddedMethodEntry[] AddedMethods;
        public HotFieldEntry[] Fields;
        public double DetectMs, CompileMs, BuildMs;
        public long SavedAtUtcTicks;

        public byte[] Pack()
        {
            return Wire.Pack(MsgKind.Patch, w =>
            {
                w.Write(Id); w.Write(AssemblyName);
                w.Write(Dll.Length); w.Write(Dll); w.Write(Pdb.Length); w.Write(Pdb);
                Wire.Write(w, Files); Wire.Write(w, Warnings); Wire.Write(w, Baselines);
                w.Write(Detours.Length);
                foreach (var d in Detours) { w.Write(d.Assembly); w.Write(d.Name); w.Write(d.Target); w.Write(d.Replacement); }
                w.Write(AddedMethods.Length);
                foreach (var d in AddedMethods) { w.Write(d.Assembly); w.Write(d.Name); w.Write(d.OwnerType); w.Write(d.Method); }
                w.Write(Fields.Length);
                foreach (var f in Fields) { w.Write(f.Assembly); w.Write(f.Name); w.Write(f.OwnerType); w.Write(f.Holder); w.Write((byte)f.Kind); w.Write(f.IsStatic); w.Write(f.IsSerialized); }
                w.Write(DetectMs); w.Write(CompileMs); w.Write(BuildMs); w.Write(SavedAtUtcTicks);
            });
        }
        public static PatchMsg Read(BinaryReader r)
        {
            var m = new PatchMsg { Id = r.ReadInt32(), AssemblyName = r.ReadString() };
            m.Dll = r.ReadBytes(r.ReadInt32()); m.Pdb = r.ReadBytes(r.ReadInt32());
            m.Files = Wire.ReadStrings(r); m.Warnings = Wire.ReadStrings(r); m.Baselines = Wire.ReadStrings(r);
            m.Detours = new DetourEntry[r.ReadInt32()];
            for (int i = 0; i < m.Detours.Length; i++)
                m.Detours[i] = new DetourEntry { Assembly = r.ReadString(), Name = r.ReadString(), Target = r.ReadInt32(), Replacement = r.ReadInt32() };
            m.AddedMethods = new AddedMethodEntry[r.ReadInt32()];
            for (int i = 0; i < m.AddedMethods.Length; i++)
                m.AddedMethods[i] = new AddedMethodEntry { Assembly = r.ReadString(), Name = r.ReadString(), OwnerType = r.ReadInt32(), Method = r.ReadInt32() };
            m.Fields = new HotFieldEntry[r.ReadInt32()];
            for (int i = 0; i < m.Fields.Length; i++)
                m.Fields[i] = new HotFieldEntry { Assembly = r.ReadString(), Name = r.ReadString(), OwnerType = r.ReadInt32(), Holder = r.ReadInt32(), Kind = (HotFieldKind)r.ReadByte(), IsStatic = r.ReadBoolean(), IsSerialized = r.ReadBoolean() };
            m.DetectMs = r.ReadDouble(); m.CompileMs = r.ReadDouble(); m.BuildMs = r.ReadDouble(); m.SavedAtUtcTicks = r.ReadInt64();
            return m;
        }
    }

    internal static class Wire
    {
        public static void Write(BinaryWriter w, string[] a) { a = a ?? new string[0]; w.Write(a.Length); foreach (var s in a) w.Write(s ?? ""); }
        public static string[] ReadStrings(BinaryReader r) { var a = new string[r.ReadInt32()]; for (int i = 0; i < a.Length; i++) a[i] = r.ReadString(); return a; }

        public static byte[] Pack(MsgKind kind, Action<BinaryWriter> body)
        {
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write((byte)kind);
            if (body != null) body(w);
            w.Flush();
            return ms.ToArray();
        }
        public static byte[] PackStrings(MsgKind kind, params string[] a) { return Pack(kind, w => Write(w, a)); }

        public static void Send(Stream s, byte[] msg)
        {
            var frame = new byte[msg.Length + 4];
            BitConverter.GetBytes(msg.Length).CopyTo(frame, 0);
            msg.CopyTo(frame, 4);
            lock (s) { s.Write(frame, 0, frame.Length); s.Flush(); }
        }
        /// <summary>Returns null when the peer closed the connection.</summary>
        public static byte[] Receive(Stream s)
        {
            var head = ReadExact(s, 4);
            return head == null ? null : ReadExact(s, BitConverter.ToInt32(head, 0));
        }
        static byte[] ReadExact(Stream s, int n)
        {
            var b = new byte[n]; int o = 0;
            while (o < n) { int k = s.Read(b, o, n - o); if (k <= 0) return null; o += k; }
            return b;
        }
    }
}
