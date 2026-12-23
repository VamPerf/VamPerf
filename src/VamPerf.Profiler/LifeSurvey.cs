using System;
using System.Collections;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;

namespace VamPerf.Profiler
{
    /// <summary>
    /// Research survey for LivingCharacter (v0.7): per Person what VaM itself offers for eyes, eyelids and breathing:
    /// its eye look-at components and their limits, its own blink settings, the built-in morphs whose names sound like
    /// breathing / chest / belly / nostrils / throat, the head and chest controls, and the script plugins on the Person
    /// (class names, as VaM's plugin list shows them). Read-only. File: life_survey_&lt;stamp&gt;.txt in BepInEx\VamPerf.
    /// </summary>
    internal static class LifeSurvey
    {
        public static float After = -1f; // seconds after a scene load; < 0 = off
        private static readonly Regex Names = new Regex("breath|chest|rib|stern|inhal|exhal|abdom|belly|stomach|nostril|flare|throat|swallow|eyes? ?clos|eyelid|squint|pupil", RegexOptions.IgnoreCase);

        public static void OnSceneLoaded()
        {
            if (After < 0 || ProfilerPlugin.Instance == null) return;
            ProfilerPlugin.Instance.StartCoroutine(Later(After));
        }

        private static IEnumerator Later(float seconds)
        {
            float until = Time.realtimeSinceStartup + seconds;
            while (Time.realtimeSinceStartup < until) yield return null;
            try { Dump(); } catch (Exception e) { FramePhases.Log("LifeSurvey failed: " + e); }
        }

        private static string F(float v) { return v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture); }

        private static void Look(StringBuilder sb, string label, LookAtWithLimits l)
        {
            if (l == null) { sb.Append("  ").Append(label).Append(": none\n"); return; }
            sb.AppendFormat("  {0}: '{1}' enabled={2} on={3} update={4} camera={5} target={6} left/right/up/down={7}/{8}/{9}/{10} smooth={11} move={12} adjustLR={13} adjustUD={14} depth={15} minEngage={16} localEuler=({17}, {18}, {19})\n",
                label, l.name, l.enabled, l.on, l.updateTime, l.lookAtCameraLocation, l.target != null ? l.target.name : "null",
                F(l.MaxLeft), F(l.MaxRight), F(l.MaxUp), F(l.MaxDown), F(l.smoothFactor), F(l.MoveFactor), F(l.LeftRightAngleAdjust), F(l.UpDownAngleAdjust),
                F(l.DepthAdjust), F(l.MinEngageDistance), F(l.transform.localEulerAngles.x), F(l.transform.localEulerAngles.y), F(l.transform.localEulerAngles.z));
        }

        private static void Dump()
        {
            var sb = new StringBuilder();
            foreach (var atom in SuperController.singleton.GetAtoms())
            {
                if (atom.type != "Person") continue;
                sb.Append("== ").Append(atom.uid).Append('\n');
                foreach (var e in atom.GetComponentsInChildren<EyesControl>(true))
                {
                    sb.AppendFormat(" EyesControl '{0}' active={1} lookMode={2} lookAt={3}\n", e.name, e.isActiveAndEnabled, e.currentLookMode, e.lookAt != null ? e.lookAt.name : "null");
                    Look(sb, "lookAt1", e.lookAt1); Look(sb, "lookAt2", e.lookAt2);
                }
                foreach (var l in atom.GetComponentsInChildren<DAZMeshEyelidControl>(true))
                {
                    sb.AppendFormat(" Eyelids '{0}' active={1} blinkEnabled={2} lookMorphs={3} space={4}..{5} s time={6}..{7} s downUpRatio={8} weight={9}\n", l.name, l.isActiveAndEnabled,
                        l.GetBoolParamValue("blinkEnabled"), l.GetBoolParamValue("eyelidLookMorphsEnabled"), F(l.blinkSpaceMin), F(l.blinkSpaceMax), F(l.blinkTimeMin), F(l.blinkTimeMax), F(l.blinkDownUpRatio), F(l.currentWeight));
                    sb.AppendFormat("  morphs: topDown '{0}' / '{1}', bottomUp '{2}' / '{3}', topUp '{4}' / '{5}', bottomDown '{6}' / '{7}'\n", l.LeftTopEyelidDownMorphName, l.RightTopEyelidDownMorphName,
                        l.LeftBottomEyelidUpMorphName, l.RightBottomEyelidUpMorphName, l.LeftTopEyelidUpMorphName, l.RightTopEyelidUpMorphName, l.LeftBottomEyelidDownMorphName, l.RightBottomEyelidDownMorphName);
                }
                foreach (var c in atom.freeControllers)
                {
                    if (c == null || !(c.name == "headControl" || c.name == "chestControl" || c.name == "neckControl" || c.name == "abdomen2Control" || c.name == "eyeTargetControl")) continue;
                    sb.AppendFormat(" control {0}: position {1}, rotation {2}\n", c.name, c.currentPositionState, c.currentRotationState);
                }
                foreach (var bank in atom.GetComponentsInChildren<DAZMorphBank>(true))
                {
                    var morphs = bank.morphs;
                    if (morphs == null) continue;
                    int builtIn = 0, hits = 0;
                    var lines = new StringBuilder();
                    foreach (var m in morphs)
                    {
                        if (m == null || m.isRuntime || m.isInPackage) continue;   // only what every VaM has
                        builtIn++;
                        string text = (m.morphName ?? "") + " " + (m.displayName ?? "") + " " + (m.region ?? "");
                        if (!Names.IsMatch(text)) continue;
                        hits++;
                        lines.AppendFormat("   '{0}' shown as '{1}' region '{2}' pose={3} bones={4} value={5} range {6}..{7}\n", m.morphName, m.displayName, m.region, m.isPoseControl,
                            m.hasBoneModificationFormulas, F(m.morphValue), F(m.min), F(m.max));
                    }
                    if (builtIn == 0) continue;
                    sb.AppendFormat(" morph bank '{0}' active={1}: {2} built-in morphs, {3} with a matching name\n", bank.name, bank.isActiveAndEnabled, builtIn, hits).Append(lines);
                }
                foreach (var s in atom.GetComponentsInChildren<MVRScript>(true))
                    sb.AppendFormat(" plugin script '{0}' ({1}) enabled={2}\n", s.storeId, s.GetType().Name, s.enabled);
            }
            string dir = Path.Combine(BepInEx.Paths.BepInExRootPath, "VamPerf");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "life_survey_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt");
            File.WriteAllText(file, sb.ToString());
            FramePhases.Log("LifeSurvey written: " + file);
        }
    }
}
