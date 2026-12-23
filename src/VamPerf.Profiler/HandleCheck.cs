using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using BepInEx.Logging;

namespace VamPerf.Profiler
{
    /// <summary>
    /// Test only (RuntimeHandleCheck; a PROOF RUN, never switch it on in a session that measures something else): shows what
    /// VaM's Mono does with FileStream.SafeFileHandle. On that runtime every access of the property makes a NEW
    /// SafeFileHandle that owns the stream's raw handle and is not kept by the stream; when the garbage collector
    /// finalizes it, it closes the handle number again, by then possibly the handle of another file ("IOException: Invalid
    /// handle" on files of other plugins).
    /// The check: file A is opened, its SafeFileHandle taken twice (one is dropped = the proof, the other is made harmless
    /// at once), A closed; file B is opened (Windows usually hands out the same number); garbage collections until the write
    /// to B fails or half a second has passed. Nothing is left behind that could fire later: when B's handle was closed under
    /// it, B's stream is not closed again (the number may already belong to someone else); when the proof did not happen,
    /// the dropped handle object is found again through a weak reference and made harmless.
    /// </summary>
    internal static class HandleCheck
    {
        public static void Run(ManualLogSource log, string dir)
        {
            string a = Path.Combine(dir, "handlecheck_a.tmp"), b = Path.Combine(dir, "handlecheck_b.tmp");
            try
            {
                bool sameObject;
                WeakReference dropped;
                IntPtr raw = OpenTakeClose(a, out sameObject, out dropped);
                var fb = new FileStream(b, FileMode.Create, FileAccess.Write, FileShare.None);
#pragma warning disable 618
                bool sameNumber = fb.Handle == raw;
#pragma warning restore 618
                string failure = null;
                for (int i = 0; i < 20 && failure == null; i++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    try { fb.WriteByte(1); fb.Flush(); }
                    catch (IOException e) { failure = e.Message; }
                    if (failure == null) Thread.Sleep(25);
                }
                if (failure != null) GC.SuppressFinalize(fb); // its handle was closed under it: not closed a second time
                else
                {
                    var h = dropped != null ? dropped.Target as SafeHandle : null;
                    if (h != null) { h.SetHandleAsInvalid(); GC.SuppressFinalize(h); }
                    fb.Dispose();
                }
                log.LogInfo("runtime handle check: FileStream.SafeFileHandle returned " + (sameObject ? "the same object twice" : "a NEW object on each access")
                    + "; the next file got " + (sameNumber ? "the same handle number" : "another handle number") + "; after garbage collection "
                    + (failure != null ? "the write to the next file FAILED: " + failure : "the write to the next file worked"));
            }
            catch (Exception e) { log.LogInfo("runtime handle check: ended with " + e.GetType().Name + ": " + e.Message); }
            finally
            {
                try { File.Delete(a); } catch { }
                try { File.Delete(b); } catch { }
            }
        }

        // in a method of its own, so that nothing on the caller's stack keeps the handle objects alive
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static IntPtr OpenTakeClose(string path, out bool sameObject, out WeakReference dropped)
        {
            using (var fa = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                SafeHandle h1 = fa.SafeFileHandle, h2 = fa.SafeFileHandle;
                sameObject = ReferenceEquals(h1, h2);
                dropped = sameObject ? null : new WeakReference(h1, true); // still reachable after its finalizer ran
                if (!sameObject) { h2.SetHandleAsInvalid(); GC.SuppressFinalize(h2); } // one dropped object proves it; the second must not fire as well
#pragma warning disable 618
                return fa.Handle;
#pragma warning restore 618
            }
        }
    }
}
