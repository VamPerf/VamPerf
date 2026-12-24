using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using VamPerf.PackageIndex;

namespace VamPerf.CpuBoost
{
    /// <summary>
    /// CpuBoost, part "Person creation" (profiled: Scene A first load, 2 Person builds):
    /// PickerUi: VaM rebuilds the clothing / hair picker UIs (tab buttons, page controls, thumbnails) 8 times while a Person is
    ///   built although nobody has opened them (0.87 s). While a picker was never built (GenerateTabbedUI.controlPositions null)
    ///   its ResyncUI is skipped: VaM builds it in GenerateTabbedUI.Start the first time it is shown, from the same data.
    /// (The prefs-path memo is PackageIndex's own UserPrefsPathMemo part since v0.1: not repeated here.)
    /// MorphInitOnce: DAZMorphBank.Init initialises every morph twice (once when added, again in InitMorphs) (0.15 s); the first
    ///   is skipped, and any skipped morph the second pass did not reach is initialised when the bank's Init ends.
    /// Every part: any exception = that part off for the session (VaM's own code runs again).
    /// </summary>
    internal static class PersonBuild
    {
        private static ManualLogSource _log;
        internal static bool PickerUiOn, MorphInitOnceOn;

        public static void Apply(Harmony h, ManualLogSource log, bool pickerUi, bool morphInitOnce)
        {
            _log = log;
            _main = System.Threading.Thread.CurrentThread.ManagedThreadId; // Apply runs in the plugin's Awake = Unity's main thread
            var self = typeof(PersonBuild);
            if (pickerUi)
            {
                var resync = Compat.Find(log, typeof(GenerateDAZDynamicSelectorUI), "ResyncUI", typeof(void));
                var start = AccessTools.Method(typeof(GenerateTabbedUI), "Start");
                if (resync != null && start != null && ControlPositions != null && GotoTab != null)
                {
                    h.Patch(resync, prefix: new HarmonyMethod(self, nameof(ResyncUiPrefix)));
                    h.Patch(start, postfix: new HarmonyMethod(self, nameof(StartPostfix)));
                    PickerUiOn = true;
                }
                else throw new System.Exception("VaM's picker UI is not as expected");
            }
            if (morphInitOnce)
            {
                var bankInit = Compat.Find(log, typeof(DAZMorphBank), "Init", typeof(void));
                var add = Compat.Find(log, typeof(DAZMorphBank), "AddMorphUsingSubBanks", typeof(bool), typeof(DAZMorph));
                var morphInit = Compat.Find(log, typeof(DAZMorph), "Init", typeof(void));
                if (bankInit != null && add != null && morphInit != null)
                {
                    h.Patch(bankInit, prefix: new HarmonyMethod(self, nameof(BankInitPrefix)), finalizer: new HarmonyMethod(self, nameof(BankInitFinalizer)));
                    h.Patch(add, prefix: new HarmonyMethod(self, nameof(AddPrefix)), finalizer: new HarmonyMethod(self, nameof(AddFinalizer)));
                    h.Patch(morphInit, prefix: new HarmonyMethod(self, nameof(MorphInitPrefix)));
                    MorphInitOnceOn = true;
                }
                else throw new System.Exception("VaM's morph bank is not as expected");
            }
        }

        private static void Off(string part, System.Exception e, ref bool flag)
        {
            flag = false;
            _log.LogError("CpuBoost " + part + ": stopped after an error, VaM's own code runs again: " + e);
            CpuBoostPlugin.Stopped(part, e);
        }

        // ---- PickerUi ----
        private static readonly FieldInfo ControlPositions = AccessTools.Field(typeof(GenerateTabbedUI), "controlPositions");
        private static readonly FieldInfo CurrentPrefItem = AccessTools.Field(typeof(GenerateDAZDynamicSelectorUI), "currentUserPrefItem");
        private static readonly MethodInfo GotoTab = AccessTools.Method(typeof(GenerateDAZDynamicSelectorUI), "GotoTabWithItem");
        private static readonly HashSet<GenerateDAZDynamicSelectorUI> Skipped = new HashSet<GenerateDAZDynamicSelectorUI>();
        internal static int SkippedCount;

        private static bool ResyncUiPrefix(GenerateDAZDynamicSelectorUI __instance)
        {
            if (!PickerUiOn) return true;
            try
            {
                if (ControlPositions.GetValue(__instance) != null) return true; // built once: VaM keeps it in step
                Skipped.Add(__instance); SkippedCount++;
                return false;
            }
            catch (System.Exception e) { Off("PickerUi", e, ref PickerUiOn); return true; }
        }

        private static void StartPostfix(GenerateTabbedUI __instance)
        {
            // VaM's ResyncUI ends on the page of the item in use; Start alone opens page 1
            var ui = __instance as GenerateDAZDynamicSelectorUI;
            if (ui == null || !Skipped.Remove(ui)) return;
            try { var item = CurrentPrefItem.GetValue(ui); if (item != null) GotoTab.Invoke(ui, new[] { item }); }
            catch (System.Exception e) { Off("PickerUi", e, ref PickerUiOn); }
        }

        // ---- MorphInitOnce ----
        // main thread only: VaM's character worker threads also enter DAZMorphBank.Init (GetMorph and the other accessors call it);
        // a worker's Init ran into this shared state = "Collection was modified" and deferrals on the wrong thread
        private static int _main = -1;
        private static bool OnMain { get { return System.Threading.Thread.CurrentThread.ManagedThreadId == _main; } }
        private static DAZMorphBank _initBank;   // the bank whose Init is running (Init is not re-entered across banks on the main thread)
        private static int _addDepth;
        private static readonly List<DAZMorph> Deferred = new List<DAZMorph>();
        private static readonly HashSet<DAZMorph> Pending = new HashSet<DAZMorph>();
        internal static int MorphSkipped, MorphRepaired;

        private static void BankInitPrefix(DAZMorphBank __instance, out bool __state)
        {
            __state = false;
            if (!MorphInitOnceOn || _initBank != null || !OnMain) return;
            _initBank = __instance; __state = true;
        }

        private static System.Exception BankInitFinalizer(bool __state, System.Exception __exception)
        {
            if (!__state) return __exception;
            // skipping ends BEFORE the repair: a repaired Init may load further morphs ("Collection was modified")
            _initBank = null; _addDepth = 0;
            var left = new List<DAZMorph>();
            foreach (var m in Deferred) if (Pending.Contains(m)) left.Add(m);
            Deferred.Clear(); Pending.Clear();
            try { foreach (var m in left) { MorphRepaired++; m.Init(); } } // not reached by InitMorphs: initialised as VaM did it
            catch (System.Exception e) { Off("MorphInitOnce", e, ref MorphInitOnceOn); }
            return __exception;
        }

        private static void AddPrefix(DAZMorphBank __instance, out bool __state)
        {
            __state = MorphInitOnceOn && __instance == _initBank && OnMain;
            if (__state) _addDepth++;
        }

        private static System.Exception AddFinalizer(bool __state, System.Exception __exception)
        {
            if (__state) _addDepth--;
            return __exception;
        }

        private static bool MorphInitPrefix(DAZMorph __instance)
        {
            if (!MorphInitOnceOn || _initBank == null || !OnMain) return true;
            if (_addDepth > 0 && !__instance.isDemandLoaded) // the add-time Init during the bank's Init: InitMorphs does it again
            {
                if (Pending.Add(__instance)) { Deferred.Add(__instance); MorphSkipped++; }
                return false;
            }
            Pending.Remove(__instance); // the real (second) Init runs now
            return true;
        }

        public static string Stats()
        {
            return "picker rebuilds skipped " + SkippedCount
                + ", morph inits skipped " + MorphSkipped + " (repaired at bank end " + MorphRepaired + ")";
        }
    }
}
