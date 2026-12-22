using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace LivePatch
{
    /// <summary>
    /// Redirects a JIT-compiled method by overwriting its first bytes with a jump. Costs one jump per call,
    /// needs no hooks in user code, and also catches pointers Unity cached for Update() and friends.
    /// </summary>
    internal static unsafe class Detour
    {
        /// <summary>Set on Apple silicon, where code pages can only be written through a native helper.</summary>
        public static Action<IntPtr, byte[]> NativeWriter;

        static readonly bool Windows = Environment.OSVersion.Platform == PlatformID.Win32NT;
        static readonly bool Arm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        static readonly bool Mac = RuntimeInformation.IsOSPlatform(OSPlatform.OSX);

        public static bool IsAppleSilicon { get { return Arm64 && Mac; } }

        /// <summary>Null when this runtime can be patched, otherwise the reason it cannot.</summary>
        public static string Unsupported()
        {
            if (Type.GetType("Mono.Runtime") == null) return "This editor does not run on Mono (Unity 7 and later use CoreCLR), which LivePatch does not support yet.";
            if (IntPtr.Size != 8) return "A 64-bit editor is required.";
            if (IsAppleSilicon && NativeWriter == null) return "Xcode Command Line Tools are required. Run: xcode-select --install";
            return null;
        }

        /// <summary>JIT-compiles a method and returns its entry point. Safe on a background thread.</summary>
        public static IntPtr Entry(MethodBase m)
        {
            RuntimeHelpers.PrepareMethod(m.MethodHandle);
            return m.MethodHandle.GetFunctionPointer();
        }

        /// <summary>
        /// Stops the JIT from inlining methods into their callers, where a detour could not reach them.
        /// MonoMethod starts with { uint16 flags; uint16 iflags; uint32 token; } and iflags 0x8 is NOINLINING.
        /// Works for callers that have not been JIT-compiled yet, so it runs right after a domain load.
        /// </summary>
        public static int DisableInlining(Module m, int[] tokens)
        {
            if (Type.GetType("Mono.Runtime") == null) return 0;
            int n = 0; var handle = m.ModuleHandle;
            foreach (var t in tokens)
            {
                var p = (byte*)handle.GetRuntimeMethodHandleFromMetadataToken(t).Value;
                if (p == null || *(int*)(p + 4) != t) continue; // not the layout we expect: leave it alone
                *(ushort*)(p + 2) |= 0x8; n++;
            }
            return n;
        }

        public static void Write(IntPtr from, IntPtr to)
        {
            if (from == to) return;
            if (Arm64)
            {
                // ldr x16, #8 ; br x16 ; .quad target
                var a = new byte[16];
                BitConverter.GetBytes(0x58000050u).CopyTo(a, 0); BitConverter.GetBytes(0xD61F0200u).CopyTo(a, 4); BitConverter.GetBytes(to.ToInt64()).CopyTo(a, 8);
                if (NativeWriter != null) { NativeWriter(from, a); return; }
                Unprotect(from, a.Length); Marshal.Copy(a, 0, from, a.Length); Flush(from, a.Length);
                return;
            }
            Unprotect(from, 16);
            var p = (byte*)from; long rel = to.ToInt64() - (from.ToInt64() + 5);
            if (rel >= int.MinValue && rel <= int.MaxValue && ((long)p & 7) == 0)
            {
                // One aligned 8-byte store: another thread sees either the old code or the complete jump.
                long v = *(long*)p; var b = (byte*)&v; b[0] = 0xE9; *(int*)(b + 1) = (int)rel;
                Volatile.Write(ref *(long*)p, v);
            }
            else { p[0] = 0x48; p[1] = 0xB8; *(long*)(p + 2) = to.ToInt64(); p[10] = 0xFF; p[11] = 0xE0; } // mov rax, target ; jmp rax
        }

        static void Unprotect(IntPtr at, int size)
        {
            if (Windows) { uint old; VirtualProtect(at, (UIntPtr)(uint)size, 0x40, out old); return; }
            long page = 4096; if (Arm64) page = 65536;
            long start = at.ToInt64() & ~(page - 1), end = (at.ToInt64() + size + page - 1) & ~(page - 1);
            mprotect((IntPtr)start, (UIntPtr)(ulong)(end - start), 7);
        }
        static void Flush(IntPtr at, int size)
        {
            if (Windows) FlushInstructionCache(GetCurrentProcess(), at, (UIntPtr)(uint)size);
            else __clear_cache(at, new IntPtr(at.ToInt64() + size));
        }

        [DllImport("kernel32")] static extern bool VirtualProtect(IntPtr a, UIntPtr n, uint prot, out uint old);
        [DllImport("kernel32")] static extern bool FlushInstructionCache(IntPtr p, IntPtr a, UIntPtr n);
        [DllImport("kernel32")] static extern IntPtr GetCurrentProcess();
        [DllImport("libc")] static extern int mprotect(IntPtr a, UIntPtr n, int prot);
        [DllImport("libgcc_s.so.1")] static extern void __clear_cache(IntPtr a, IntPtr b);
    }
}
