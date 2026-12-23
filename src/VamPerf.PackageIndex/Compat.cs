using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using BepInEx.Logging;
using HarmonyLib;

namespace VamPerf.PackageIndex
{
    /// <summary>
    /// Compatibility rule: detect a non-vanilla Assembly-CSharp (e.g. MisIV's patch replaces it) and only
    /// patch methods whose signature is exactly what we verified. Anything else is skipped and logged, never crashes.
    /// </summary>
    internal static class Compat
    {
        // VaM 1.22.0.13 Assembly-CSharp.dll
        private const string VanillaSha256 = "b368d7a6bf3c2a51861741d26c13a0e92e687db55c99c6285320717d7e4978db";

        public static bool IsVanilla { get; private set; }
        // MisIV's VaM Patch 2.2.2 (its own Assembly-CSharp, hash of the release the user supplied; black-box checks only)
        private const string MisIV222Sha256 = "2738422caa7e359639216d2608225fc3f9ed86a4068008293e32624c85cd4d69";
        public static bool IsMisIV222 { get; private set; }

        public static void Check(ManualLogSource log)
        {
            try
            {
                string path = typeof(SuperController).Assembly.Location;
                string hash;
                using (var sha = SHA256.Create())
                using (var fs = File.OpenRead(path))
                    hash = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
                IsVanilla = hash == VanillaSha256; IsMisIV222 = hash == MisIV222Sha256;
                if (IsVanilla) log.LogInfo("Assembly-CSharp is vanilla VaM 1.22.0.13");
                else if (IsMisIV222) log.LogInfo("Assembly-CSharp is MisIV's VaM Patch 2.2.2 (patches are signature-checked)");
                else log.LogWarning("Assembly-CSharp is NOT vanilla 1.22.0.13 (sha256 " + hash + "). Patches are signature-checked; mismatches are skipped.");
            }
            catch (Exception e)
            {
                IsVanilla = false;
                log.LogWarning("Could not hash Assembly-CSharp: " + e.Message);
            }
        }

        /// <summary>The declared method with exactly this return type and these parameter types, or null (logged).</summary>
        public static MethodInfo Find(ManualLogSource log, Type type, string name, Type returnType, params Type[] args)
        {
            var m = type == null ? null : AccessTools.DeclaredMethod(type, name, args);
            if (m == null || m.ReturnType != returnType)
            {
                log.LogWarning("Compat: " + (type == null ? "?" : type.FullName) + "." + name + " not found with the expected signature. That patch is disabled.");
                return null;
            }
            return m;
        }
    }
}
