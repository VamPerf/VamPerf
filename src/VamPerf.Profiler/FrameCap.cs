using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEngine.Experimental.LowLevel;
using UnityEngine.Experimental.PlayerLoop;

namespace VamPerf.Profiler
{
    /// <summary>
    /// Frame-rate cap for tests (TEST RULES: 90 fps, lower load, like a real 90 Hz headset). Unity ignores
    /// targetFrameRate in VR and the SteamVR null driver does not pace frames, so we wait ourselves: inserted into
    /// Unity's player loop in EarlyUpdate right after PresentBeforeUpdate (previous frame presented / handed to the
    /// compositor) and before XRUpdate (new head pose). Waiting at the end of a frame instead would sit between
    /// "pose" and "submit" and be counted as GPU time by SteamVR. Sleep for the bulk, spin the last 1.5 ms.
    /// LastWaitTicks = this frame's wait (FramePhases reports it as cap_ms, separate from the work).
    /// </summary>
    internal static class FrameCap
    {
        public static float Fps; // 0 = off
        public static long LastWaitTicks;
        private static long _lastRelease;
        private static readonly long Freq = Stopwatch.Frequency;

        public static bool On => Fps > 0f;

        // Windows' default timer resolution is 15.6 ms, so Sleep(1) can oversleep a whole frame: ask for 1 ms while
        // the cap runs (as most games do) and give it back when VaM quits.
        [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);
        private static bool _period;

        private struct VamPerfFrameCap { } // marker type for our player-loop entry
        // Unity keeps only a native pointer to the delegate: hold it here so it is never garbage-collected.
        private static readonly PlayerLoopSystem.UpdateFunction WaitFn = Wait;
        private static readonly BepInEx.Logging.ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("VamPerf FrameCap");

        /// <summary>Insert the wait into the player loop; returns where it went (for the log).</summary>
        public static string Install()
        {
            var loop = PlayerLoop.GetDefaultPlayerLoop();
            var top = loop.subSystemList;
            for (int i = 0; i < top.Length; i++)
            {
                if (top[i].type != typeof(EarlyUpdate)) continue;
                var subs = top[i].subSystemList;
                int at = Array.FindIndex(subs, s => s.type == typeof(EarlyUpdate.PresentBeforeUpdate));
                int xr = Array.FindIndex(subs, s => s.type == typeof(EarlyUpdate.XRUpdate));
                int pos = at >= 0 ? at + 1 : (xr >= 0 ? xr : 0);
                var list = new System.Collections.Generic.List<PlayerLoopSystem>(subs);
                list.Insert(pos, new PlayerLoopSystem { type = typeof(VamPerfFrameCap), updateDelegate = WaitFn });
                top[i].subSystemList = list.ToArray();
                loop.subSystemList = top;
                PlayerLoop.SetPlayerLoop(loop);
                _installed = true;
                // earliest point of quitting: take the entry out before Unity starts tearing down
                UnityEngine.Application.wantsToQuit += () => { End(); return true; };
                UnityEngine.Application.quitting += End;
                AppDomain.CurrentDomain.ProcessExit += (s, e) => End();
                AppDomain.CurrentDomain.DomainUnload += (s, e) => End();
                return string.Format("EarlyUpdate[{0}] (after PresentBeforeUpdate={1}, XRUpdate at {2})", pos, at >= 0, xr >= 0 ? xr + 1 : -1);
            }
            return "EarlyUpdate not found: cap NOT installed";
        }

        /// <summary>Called on application quit (before Unity tears down): take our entry out of the player loop,
        /// otherwise Unity can still call the delegate during shutdown and crash (seen: 0xC0000005 after OpenVR Shutdown).</summary>
        public static void End()
        {
            if (_installed)
            {
                Fps = 0f;
                PlayerLoop.SetPlayerLoop(PlayerLoop.GetDefaultPlayerLoop());
                _installed = false;
                try { Log.LogInfo("frame cap removed from the player loop"); } catch { }
                try { System.IO.File.WriteAllText(System.IO.Path.Combine(ProfilerPlugin.OutDir, "framecap_removed.txt"), DateTime.Now.ToString("o")); } catch { }
            }
            if (_period) { timeEndPeriod(1); _period = false; }
        }

        private static bool _installed;

        public static void Wait()
        {
            if (!On) return;
            if (!_period) { timeBeginPeriod(1); _period = true; }
            long interval = (long)(Freq / Fps);
            long now = Stopwatch.GetTimestamp();
            long target = _lastRelease + interval;
            long start = now;
            if (_lastRelease != 0 && now < target)
            {
                long spinFrom = target - Freq * 3 / 2000; // last 1.5 ms: spin
                while (true)
                {
                    now = Stopwatch.GetTimestamp();
                    if (now >= target) break;
                    if (now < spinFrom) Thread.Sleep(1); else Thread.SpinWait(50);
                }
            }
            LastWaitTicks = now - start;
            _lastRelease = now;
        }
    }
}
