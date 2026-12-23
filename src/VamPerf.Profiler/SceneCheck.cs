using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace VamPerf.Profiler
{
    /// <summary>
    /// For "does module X change anything?" checks: right when a scene finishes loading, writes each Person's state
    /// (clothing, hair, morph counts, non-default morph values, favorites) to state_*.txt, and takes a screenshot
    /// N seconds later. Diff the txt files of an on and an off run; look at the screenshots.
    /// </summary>
    internal static class SceneCheck
    {
        public static float ScreenshotDelay = -1f; // < 0 = off
        public static float AnatomyTestAfter = -1f; // < 0 = off
        private static readonly BepInEx.Logging.ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("VamPerf SceneCheck");

        public static void OnSceneLoaded()
        {
            if (AnatomyTestAfter >= 0 && ProfilerPlugin.Instance != null) ProfilerPlugin.Instance.StartCoroutine(AnatomyTest());
            if (ScreenshotDelay < 0 || ProfilerPlugin.Instance == null) return;
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            try { File.WriteAllText(Path.Combine(ProfilerPlugin.OutDir, "state_" + stamp + ".txt"), DumpPersons()); }
            catch (Exception e) { Log.LogWarning("[SceneCheck] state dump failed: " + e); }
            ProfilerPlugin.Instance.StartCoroutine(Shot(Path.Combine(ProfilerPlugin.OutDir, "shot_" + stamp + ".png")));
        }

        private static IEnumerator Shot(string path)
        {
            float until = Time.realtimeSinceStartup + ScreenshotDelay;
            while (Time.realtimeSinceStartup < until) yield return null;
            ScreenCapture.CaptureScreenshot(path);
            Log.LogInfo("[SceneCheck] screenshot " + path);
        }

        private static string AnatomyState(DAZCharacterSelector cs)
        {
            var skin = cs.selectedCharacter != null ? cs.selectedCharacter.skin : null;
            var parts = HarmonyLib.Traverse.Create(cs).Field("maleAnatomyComponents").GetValue<DAZMaleAnatomy[]>();
            int bodies = 0, live = 0;
            if (parts != null) foreach (var p in parts) if (p != null) foreach (var rb in p.GetComponentsInChildren<Rigidbody>()) { bodies++; if (rb.detectCollisions) live++; }
            return "skin " + Bits(skin != null ? skin.materialsEnabled : null) + " mesh " + Bits(skin != null && skin.dazMesh != null ? skin.dazMesh.materialsEnabled : null) + " colliders " + live + "/" + bodies;
        }

        // Test for PackageIndex SyncAnatomyOnce (a test run only: it changes the Persons' clothing, nothing is saved): per Person
        // an installed clothing item that is marked "disable anatomy" is put on (VaM's single call: anatomy off), then VaM's
        // RemoveAllClothing runs (one of the bulk loops: the anatomy must be back at its end), then on / off once more by
        // single calls. The logged states must be the same with and without the part.
        private static IEnumerator AnatomyTest()
        {
            float until = Time.realtimeSinceStartup + AnatomyTestAfter;
            while (Time.realtimeSinceStartup < until) yield return null;
            var atoms = new List<Atom>(SuperController.singleton.GetAtoms());
            atoms.Sort((a, b) => string.CompareOrdinal(a.uid, b.uid));
            foreach (var atom in atoms)
            {
                if (atom.type != "Person") continue;
                var cs = atom.GetComponentInChildren<DAZCharacterSelector>(true);
                if (cs == null || cs.clothingItems == null) continue;
                DAZClothingItem item = null; int marked = 0, worn = 0;
                foreach (var c in cs.clothingItems)
                {
                    if (c == null) continue;
                    if (c.active) worn++;
                    if (!c.disableAnatomy) continue;
                    marked++;
                    if (item == null && !c.active) item = c;
                }
                Log.LogInfo("[AnatomyTest] " + atom.uid + ": " + cs.clothingItems.Length + " clothing items, " + worn + " worn, " + marked + " marked 'disable anatomy'; step 0 (as loaded): " + AnatomyState(cs));
                if (item == null) { Log.LogInfo("[AnatomyTest] " + atom.uid + ": no such item to put on"); continue; }
                string[] steps = { "item on", "RemoveAllClothing", "item on again", "item off" };
                for (int i = 0; i < steps.Length; i++)
                {
                    string err = null;
                    try
                    {
                        if (i == 0 || i == 2) cs.SetActiveClothingItem(item, true);
                        else if (i == 1) cs.RemoveAllClothing();
                        else cs.SetActiveClothingItem(item, false);
                    }
                    catch (Exception e) { err = e.Message; }
                    Log.LogInfo("[AnatomyTest] " + atom.uid + ": step " + (i + 1) + " (" + steps[i] + "): " + AnatomyState(cs) + (err != null ? "  ERROR " + err : ""));
                    for (int f = 0; f < 30; f++) yield return null;
                }
            }
            Log.LogInfo("[AnatomyTest] done");
        }

        private static string DumpPersons()
        {
            var sb = new StringBuilder();
            var atoms = new List<Atom>(SuperController.singleton.GetAtoms());
            atoms.Sort((a, b) => string.CompareOrdinal(a.uid, b.uid));
            foreach (var atom in atoms)
            {
                if (atom.type != "Person") continue;
                var cs = atom.GetComponentInChildren<DAZCharacterSelector>(true);
                if (cs == null) continue;
                sb.AppendLine("=== " + atom.uid + "  gender=" + cs.gender + "  character=" + (cs.selectedCharacter != null ? cs.selectedCharacter.name : "-"));
                // what VaM's SyncAnatomy decides: which skin / mesh materials are drawn, which anatomy colliders are live
                try
                {
                    var skin = cs.selectedCharacter != null ? cs.selectedCharacter.skin : null;
                    sb.AppendLine("anatomy: skin materials " + Bits(skin != null ? skin.materialsEnabled : null) + "  mesh materials " + Bits(skin != null && skin.dazMesh != null ? skin.dazMesh.materialsEnabled : null));
                    var parts = HarmonyLib.Traverse.Create(cs).Field("maleAnatomyComponents").GetValue<DAZMaleAnatomy[]>();
                    int bodies = 0, live = 0;
                    if (parts != null) foreach (var p in parts) if (p != null) foreach (var rb in p.GetComponentsInChildren<Rigidbody>()) { bodies++; if (rb.detectCollisions) live++; }
                    sb.AppendLine("anatomy colliders: " + live + " of " + bodies + " live");
                }
                catch (Exception e) { sb.AppendLine("anatomy: not readable (" + e.Message + ")"); }
                Items(sb, "clothing", cs.clothingItems);
                Items(sb, "hair", cs.hairItems);
                Bank(sb, "femaleMorphBank1", cs.femaleMorphBank1);
                Bank(sb, "femaleMorphBank2", cs.femaleMorphBank2);
                Bank(sb, "femaleMorphBank3", cs.femaleMorphBank3);
                Bank(sb, "maleMorphBank1", cs.maleMorphBank1);
                Bank(sb, "maleMorphBank2", cs.maleMorphBank2);
                Bank(sb, "maleMorphBank3", cs.maleMorphBank3);
                SelectorUI(sb, "clothingSelectorFemaleUI", cs.clothingSelectorFemaleUI);
                SelectorUI(sb, "clothingSelectorMaleUI", cs.clothingSelectorMaleUI);
                SelectorUI(sb, "hairSelectorFemaleUI", cs.hairSelectorFemaleUI);
                SelectorUI(sb, "hairSelectorMaleUI", cs.hairSelectorMaleUI);
            }
            return sb.ToString();
        }

        // What the clothing/hair browser would show. GetOtherTags() first = a "first access" by code, so a UI whose
        // widgets were deferred (PackageIndex LazyItemUI) is built here, the same way a plugin would trigger it.
        private static void SelectorUI(StringBuilder sb, string name, GenerateDAZDynamicSelectorUI ui)
        {
            if (ui == null) { sb.AppendLine(name + ": null"); return; }
            ui.GetOtherTags();
            var t = HarmonyLib.Traverse.Create(ui);
            var filtered = t.Field("filteredDynamicItems").GetValue<List<DAZDynamicItem>>();
            var toggles = t.Field("dynamicItemToToggle").GetValue<Dictionary<DAZDynamicItem, UnityEngine.UI.Toggle>>();
            sb.AppendLine(name + ": " + (filtered == null ? "no list" : filtered.Count + " shown") + ", " + (toggles == null ? "no" : toggles.Count.ToString()) + " toggles");
            if (filtered == null) return;
            var rows = new List<string>();
            foreach (var i in filtered)
            {
                if (i == null) { rows.Add("  (destroyed)"); continue; }
                string on = toggles != null && toggles.TryGetValue(i, out var tg) && tg != null ? (tg.isOn ? "on" : "off") : "-";
                rows.Add("  " + i.uid + " [" + on + "]");
            }
            foreach (var r in rows) sb.AppendLine(r); // keep VaM's order: it is part of what the UI shows
        }

        private static string Bits(bool[] a)
        {
            if (a == null) return "-";
            var c = new char[a.Length];
            for (int i = 0; i < a.Length; i++) c[i] = a[i] ? '1' : '0';
            return new string(c);
        }

        private static void Items(StringBuilder sb, string what, DAZDynamicItem[] items)
        {
            if (items == null) { sb.AppendLine(what + ": null"); return; }
            var active = new List<string>();
            var hidden = new List<string>();
            foreach (var i in items)
            {
                if (i == null) continue;
                if (i.active) active.Add(i.uid);
                if (i.isHidden) hidden.Add(i.uid);
            }
            active.Sort(StringComparer.Ordinal);
            hidden.Sort(StringComparer.Ordinal);
            sb.AppendLine(what + ": " + items.Length + " installed, active: " + string.Join(" | ", active.ToArray()));
            sb.AppendLine(what + " hidden (" + hidden.Count + "): " + string.Join(" | ", hidden.ToArray()));
        }

        private static void Bank(StringBuilder sb, string name, DAZMorphBank bank)
        {
            if (bank == null) return;
            var set = new List<string>();
            int favorites = 0;
            foreach (var m in bank.morphs)
            {
                if (m == null) continue;
                if (m.favorite) favorites++;
                if (m.morphValue != m.startValue) set.Add(m.uid + "=" + m.morphValue.ToString("F4", System.Globalization.CultureInfo.InvariantCulture));
            }
            set.Sort(StringComparer.Ordinal);
            sb.AppendLine(name + ": " + bank.morphs.Count + " morphs, " + favorites + " favorites, " + set.Count + " non-default");
            foreach (var s in set) sb.AppendLine("  " + s);
        }
    }
}
