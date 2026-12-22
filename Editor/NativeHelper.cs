using System;
using System.IO;
using System.Runtime.InteropServices;

namespace LivePatch
{
    /// <summary>Builds and loads the tiny native writer Apple silicon needs. Does nothing on other machines.</summary>
    internal static class NativeHelper
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void WriteFn(IntPtr dst, byte[] src, UIntPtr n);
        [DllImport("libSystem.B.dylib")] static extern IntPtr dlopen(string path, int mode);
        [DllImport("libSystem.B.dylib")] static extern IntPtr dlsym(IntPtr lib, string name);
        static WriteFn _fn;

        public static void Load()
        {
            if (!Detour.IsAppleSilicon || Detour.NativeWriter != null) return;
            var lib = Path.Combine(Paths.Library, "ir_write.dylib");
            try
            {
                if (!File.Exists(lib))
                {
                    string output;
                    if (ServerProcess.Run("/usr/bin/clang", "-dynamiclib -O2 -arch arm64 -o \"" + lib + "\" \"" + Path.Combine(Paths.Package, "Native~", "ir_write.c") + "\"", out output) != 0) return;
                }
                var h = dlopen(lib, 2); if (h == IntPtr.Zero) return;
                var f = dlsym(h, "ir_write"); if (f == IntPtr.Zero) return;
                _fn = (WriteFn)Marshal.GetDelegateForFunctionPointer(f, typeof(WriteFn));
                Detour.NativeWriter = (at, bytes) => _fn(at, bytes, (UIntPtr)(uint)bytes.Length);
            }
            catch (Exception) { }
        }
    }
}
