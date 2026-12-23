using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using VamPerf.SmartLoading;

namespace VamPerf.LoadingOverlay
{
    /// <summary>
    /// VamPerf.LoadingOverlay.exe --dir &lt;state folder&gt; --pid &lt;VaM process id&gt; [--dump &lt;folder&gt; --dumpAt "1,4,end"]
    /// Shows SmartLoading's loading screen above VaM's window while VaM loads a scene; its own process, so the motion stays
    /// smooth while VaM is frozen. Reads state.txt, writes answer.txt (PluginTrust) and log.txt in --dir. Exits with VaM.
    /// </summary>
    internal static class Program
    {
        public static string Dir, DumpDir, DumpAt = "";
        public static int VamPid;
        public static System.Diagnostics.Process Vam;
        public static double AnswerAfter; public static string AnswerWith = "AllowOnce"; // test: --answerAt "3:AllowOnce"
        private static StreamWriter _log;

        public static void Log(string s)
        {
            try { if (_log != null) { _log.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + s); _log.Flush(); } } catch (Exception) { }
        }

        [DllImport("user32.dll")] private static extern IntPtr SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();

        [STAThread]
        private static int Main(string[] args)
        {
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (args[i] == "--dir") Dir = args[i + 1];
                else if (args[i] == "--pid") int.TryParse(args[i + 1], out VamPid);
                else if (args[i] == "--dump") DumpDir = args[i + 1];
                else if (args[i] == "--dumpAt") DumpAt = args[i + 1];
                else if (args[i] == "--answerAt") { var a = args[i + 1].Split(':'); double.TryParse(a[0], NumberStyles.Float, CultureInfo.InvariantCulture, out AnswerAfter); if (a.Length > 1) AnswerWith = a[1]; }
            }
            if (string.IsNullOrEmpty(Dir) || VamPid <= 0) return 2;
            Directory.CreateDirectory(Dir);
            try { _log = new StreamWriter(Path.Combine(Dir, "overlay_log.txt"), false); } catch (Exception) { }
            // test hook: never an "Always" answer
            if (AnswerAfter > 0 && AnswerWith != "AllowOnce" && AnswerWith != "DenyOnce" && AnswerWith != "ToVaM") { Log("test answer '" + AnswerWith + "' refused"); AnswerAfter = 0; }
            // VaM's process held open from the start: a process id Windows gives to another program later cannot keep us alive
            try { Vam = System.Diagnostics.Process.GetProcessById(VamPid); var h = Vam.Handle; if (Vam.HasExited) return 3; }
            catch (Exception e) { Log("VaM process not found: " + e.Message); return 3; }
            // physical pixels everywhere (we place ourselves over VaM's client area in pixels)
            try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch (Exception) { try { SetProcessDPIAware(); } catch (Exception) { } }
            Log("start: pid " + VamPid + ", dir " + Dir);
            try
            {
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                // an error in the window must not leave a frozen picture over VaM: log, quit (SmartLoading notices and uses its panel)
                app.DispatcherUnhandledException += (s, e) => { Log("FATAL (UI) " + e.Exception); e.Handled = true; app.Shutdown(1); };
                var w = new OverlayWindow();
                app.Run();
                GC.KeepAlive(w);
            }
            catch (Exception e) { Log("FATAL " + e); return 1; }
            Log("exit");
            return 0;
        }
    }
}
