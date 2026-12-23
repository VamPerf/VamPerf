using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace VamPerf.Profiler
{
    /// <summary>
    /// Compatibility check (MisIV test): which methods are patched at runtime and by whom (Harmony owner ids
    /// per prefix / postfix / transpiler / finalizer), and the SHA-256 of the Assembly-CSharp.dll VaM runs on. Methods
    /// that more than one owner patches are listed first. Read-only. File: harmony_report_&lt;stamp&gt;.txt in BepInEx\VamPerf.
    /// </summary>
    internal static class HarmonyReport
    {
        public static float After = -1f; // seconds after a scene load; < 0 = off
        private static bool _done;

        public static void OnSceneLoaded()
        {
            if (After < 0 || _done || ProfilerPlugin.Instance == null) return;
            _done = true; // once per VaM start: every plugin has patched by then
            ProfilerPlugin.Instance.StartCoroutine(Later(After));
        }

        private static IEnumerator Later(float seconds)
        {
            float until = Time.realtimeSinceStartup + seconds;
            while (Time.realtimeSinceStartup < until) yield return null;
            try { Dump(); } catch (Exception e) { FramePhases.Log("HarmonyReport failed: " + e); }
        }

        private static string Owners(Patches p)
        {
            var parts = new[] { "prefix", "postfix", "transpiler", "finalizer" };
            var lists = new[] { p.Prefixes, p.Postfixes, p.Transpilers, p.Finalizers };
            var sb = new StringBuilder();
            for (int i = 0; i < 4; i++)
                if (lists[i].Count > 0) sb.Append(' ').Append(parts[i]).Append('=').Append(string.Join("+", lists[i].Select(x => x.owner).Distinct().ToArray()));
            return sb.ToString();
        }

        private static void Dump()
        {
            var sb = new StringBuilder();
            string asm = typeof(SuperController).Assembly.Location;
            string sha;
            using (var h = SHA256.Create()) using (var fs = File.OpenRead(asm)) sha = BitConverter.ToString(h.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
            sb.Append("Assembly-CSharp.dll ").Append(sha).Append(sha == "b368d7a6bf3c2a51861741d26c13a0e92e687db55c99c6285320717d7e4978db" ? " (vanilla 1.22.0.13)" : " (NOT vanilla)").Append('\n');
            var rows = Harmony.GetAllPatchedMethods().Select(m =>
            {
                var p = Harmony.GetPatchInfo(m);
                int owners = p == null ? 0 : p.Owners.Count;
                return new { Name = (m.DeclaringType != null ? m.DeclaringType.FullName : "?") + "." + m.Name, Owners = owners, Text = p == null ? "" : Owners(p) };
            }).OrderByDescending(r => r.Owners > 1).ThenBy(r => r.Name).ToList();
            sb.Append(rows.Count).Append(" patched methods, ").Append(rows.Count(r => r.Owners > 1)).Append(" patched by more than one owner\n");
            foreach (var r in rows) sb.Append(r.Owners > 1 ? "SHARED " : "       ").Append(r.Name).Append(r.Text).Append('\n');
            string dir = Path.Combine(BepInEx.Paths.BepInExRootPath, "VamPerf");
            string file = Path.Combine(dir, "harmony_report_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".txt");
            File.WriteAllText(file, sb.ToString());
            FramePhases.Log("HarmonyReport: " + rows.Count + " patched methods (" + rows.Count(r => r.Owners > 1) + " shared), Assembly-CSharp " + sha.Substring(0, 12) + " -> " + file);
        }
    }
}
