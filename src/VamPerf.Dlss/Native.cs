using System;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace VamPerf.Dlss
{
    /// <summary>One frame's DLSS inputs for the render thread. Layout = struct Frame in native\VamPerfDlss\VamPerfDlss.cpp.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct DlssFrame
    {
        public IntPtr Color, Output, Depth, Mv;
        public int RenderW, RenderH, OutW, OutH;
        public float JitterX, JitterY, MvScaleX, MvScaleY;
        public int Reset, Quality, Flags, Preset;   // Preset = NGX render preset (the model), 0 = NVIDIA's default
        public int Eye, InBaseX, OutBaseX;          // VR: one DLSS feature per eye on its half of the double-wide textures; desktop 0
    }

    /// <summary>The native side (native\VamPerfDlss, next to this DLL) with NVIDIA's NGX linked in; NGX loads nvngx_dlss.dll from the same folder.</summary>
    internal static class Native
    {
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibraryW(string path);
        [DllImport("kernel32", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr module, string name);
        // exports by address (Mono resolves a DllImport by name in VaM_Data\\Mono only)
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int InitFn(IntPtr unityTexture);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate IntPtr PtrFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int IntFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate uint UIntFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void VoidFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate float FloatFn();
        internal static InitFn VpInit; internal static PtrFn VpEventFunc; internal static IntFn VpEvents, VpState, VpEvaluated, VpNeedsDriver;
        internal static UIntFn VpLastResult; internal static VoidFn VpShutdown; internal static FloatFn VpGpuMs;
        internal const int EvInit = 10, EvEvaluate = 11, EvRelease = 12, EvShutdown = 13;
        // NVSDK_NGX_DLSS_Feature_Flags
        internal const int FlagHdr = 1, FlagMvLowRes = 2, FlagDepthInverted = 8, FlagAutoExposure = 64;
        internal static string Dir;
        private static IntPtr _initData, _dllDir, _dataDir;

        private static T Fn<T>(IntPtr m, string name) where T : class { var p = GetProcAddress(m, name); if (p == IntPtr.Zero) throw new EntryPointNotFoundException(name); return Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T; }

        internal static bool Load()
        {
            Dir = Path.GetDirectoryName(typeof(Native).Assembly.Location);
            var path = Path.Combine(Dir, "VamPerfDlss.dll");
            if (!File.Exists(path)) { DlssPlugin.Log.LogWarning("DLSS native part missing: " + path); return false; }
            if (!File.Exists(Path.Combine(Dir, "nvngx_dlss.dll"))) { DlssPlugin.Log.LogWarning("NVIDIA's nvngx_dlss.dll is missing next to " + path); return false; }
            var m = LoadLibraryW(path);
            if (m == IntPtr.Zero) { DlssPlugin.Log.LogWarning("DLSS native part did not load (error " + Marshal.GetLastWin32Error() + "): " + path); return false; }
            VpInit = Fn<InitFn>(m, "VpInit"); VpEventFunc = Fn<PtrFn>(m, "VpEventFunc"); VpEvents = Fn<IntFn>(m, "VpEvents"); VpShutdown = Fn<VoidFn>(m, "VpShutdown");
            VpState = Fn<IntFn>(m, "VpState"); VpEvaluated = Fn<IntFn>(m, "VpEvaluated"); VpNeedsDriver = Fn<IntFn>(m, "VpNeedsDriver"); VpLastResult = Fn<UIntFn>(m, "VpLastResult"); VpGpuMs = Fn<FloatFn>(m, "VpGpuMs");
            return true;
        }

        /// <summary>D3D11 device from a Unity texture, then NGX init queued on the render thread (state read later with VpState).</summary>
        internal static bool Start(Texture tex, string dataDir, int logLevel)
        {
            int fl = VpInit(tex.GetNativeTexturePtr());
            DlssPlugin.Log.LogInfo("DLSS native: D3D11 device from the render target, feature level 0x" + fl.ToString("X"));
            if (fl <= 0) return false;
            Directory.CreateDirectory(dataDir);
            _dllDir = Marshal.StringToHGlobalUni(Dir); _dataDir = Marshal.StringToHGlobalUni(dataDir);
            _initData = Marshal.AllocHGlobal(2 * IntPtr.Size + 8);
            Marshal.WriteIntPtr(_initData, 0, _dllDir); Marshal.WriteIntPtr(_initData, IntPtr.Size, _dataDir); Marshal.WriteInt32(_initData, 2 * IntPtr.Size, logLevel);
            Issue(EvInit, _initData);
            return true;
        }

        /// <summary>One event on the render thread, outside any camera (init / release / shutdown).</summary>
        internal static void Issue(int ev, IntPtr data)
        {
            using (var cb = new CommandBuffer { name = "VamPerfDlss" }) { cb.IssuePluginEventAndData(VpEventFunc(), ev, data); Graphics.ExecuteCommandBuffer(cb); }
        }

        internal static string Describe(int state)
        {
            switch (state)
            {
                case 0: return "starting";
                case 1: return "NGX ready";
                case 2: return "DLSS running";
                case -1: return "the DLSS runtime did not start (result 0x" + VpLastResult().ToString("X8") + ")";
                case -2: return "DLSS is not available on this GPU / driver" + (VpNeedsDriver() != 0 ? " (needs a newer graphics driver)" : "") + " (result 0x" + VpLastResult().ToString("X8") + ")";
                case -3: return "DLSS feature could not be created (result 0x" + VpLastResult().ToString("X8") + ")";
                default: return "DLSS evaluate failed (result 0x" + VpLastResult().ToString("X8") + ")";
            }
        }
    }
}
