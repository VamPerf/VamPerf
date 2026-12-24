using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

// Batch build of the SkinShader asset bundle (Unity 2018.1.9f2 = VaM's version):
//   Unity.exe -batchmode -quit -projectPath <this project> -executeMethod VamPerfBuild.Build -logFile <log>
// VR is switched on with single-pass stereo (what VaM renders with), so the single-pass-stereo shader variants are
// compiled into the bundle; Direct3D 11 only.
public static class VamPerfBuild
{
    public const string BundleName = "vamperf_skinshader";
    public const string RealismBundle = "vamperf_realism"; // RealismStack's own post passes (Assets/VamPerf/Realism)

    public static void Build()
    {
        PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows64, false);
        PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneWindows64, new[] { GraphicsDeviceType.Direct3D11 });
        PlayerSettings.stereoRenderingPath = StereoRenderingPath.SinglePass;
        // VR on ONLY while building: a project saved with VR on makes the editor start SteamVR when it opens
        // . The script also passes -vrmode None.
        PlayerSettings.virtualRealitySupported = true;
        UnityEditorInternal.VR.VREditor.SetVREnabledDevicesOnTargetGroup(BuildTargetGroup.Standalone, new[] { "OpenVR" });
        bool ok;
        try
        {
            foreach (var guid in AssetDatabase.FindAssets("t:Shader t:ComputeShader", new[] { "Assets/VamPerf" }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                // Unity 2018.1 does not notice a change in an included .cginc: reimport every shader (unchanged variants come from the shader
                // cache), and ForceRebuildAssetBundle below writes the bundles whatever Unity thinks changed
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
                AssetImporter.GetAtPath(path).assetBundleName = path.Contains("/Realism/") ? RealismBundle : BundleName;
            }
            // VAMPERF_PROBE (calibration probes, test only) is a shader_feature: its variants are built only when a material in
            // the bundle uses it. Test builds (-vamperfProbe) add such materials; the shipped bundle has none (half the size).
            const string probeDir = "Assets/VamPerf/ProbeKeep";
            bool probe = System.Array.IndexOf(System.Environment.GetCommandLineArgs(), "-vamperfProbe") >= 0;
            if (AssetDatabase.IsValidFolder(probeDir)) AssetDatabase.DeleteAsset(probeDir);
            if (probe)
            {
                AssetDatabase.CreateFolder("Assets/VamPerf", "ProbeKeep");
                foreach (string name in new[] { "VamPerf/SkinPreIntegratedComputeBuff", "VamPerf/SkinPreIntegratedTessComputeBuff", "VamPerf/ClothComputeBuff" })
                {
                    var s = Shader.Find(name);
                    if (s == null) { Debug.LogError("VamPerfBuild: " + name + " not found for the probe material"); continue; }
                    var m = new Material(s);
                    m.EnableKeyword("VAMPERF_PROBE");
                    string p = probeDir + "/" + name.Substring(name.IndexOf('/') + 1) + ".mat";
                    AssetDatabase.CreateAsset(m, p);
                    AssetImporter.GetAtPath(p).assetBundleName = BundleName;
                }
                Debug.Log("VamPerfBuild: probe variants included (test build)");
            }
            AssetDatabase.SaveAssets();
            string outDir = Path.GetFullPath(Path.Combine(Application.dataPath, probe ? "../../bundles/probe" : "../../bundles")); // a test build never lies where the installer looks
            Directory.CreateDirectory(outDir);
            ok = BuildPipeline.BuildAssetBundles(outDir, BuildAssetBundleOptions.ChunkBasedCompression | BuildAssetBundleOptions.ForceRebuildAssetBundle, BuildTarget.StandaloneWindows64) != null;
            if (ok) Debug.Log("VamPerfBuild: built " + Path.Combine(outDir, BundleName));
        }
        finally
        {
            PlayerSettings.virtualRealitySupported = false;
            AssetDatabase.SaveAssets();
        }
        if (!ok) { Debug.LogError("VamPerfBuild: bundle build failed"); EditorApplication.Exit(1); }
    }
}
