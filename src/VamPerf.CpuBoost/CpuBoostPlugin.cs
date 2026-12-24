using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using VamPerf.PackageIndex;

namespace VamPerf.CpuBoost
{
    /// <summary>
    /// CpuBoost (off by default): less main-thread and worker work where VaM is CPU-bound (240 Hz desktop, 4-6 Persons,
    /// plugin-heavy scenes, loading). Runtime only. Every part has its own [Parts] switch (off until measured and
    /// look-checked), starts on its own (one that fails stays off, the others run) and gives VaM's values back when it stops.
    /// MisIV-aware: on a non-vanilla Assembly-CSharp each Harmony target is signature-checked (Compat.Find) and a part whose
    /// target is not as expected stays off; a part that MisIV already covers stands down by itself.
    /// A part registers with StartPart(name, create) (not "Start": Unity would take it for its message): create may patch with Harmony, and may return a per-frame tick and a stop.
    /// </summary>
    [BepInPlugin(Guid, "VamPerf CpuBoost", "1.0.0")]
    public class CpuBoostPlugin : BaseUnityPlugin
    {
        public const string Guid = "dev.vamperf.cpuboost";
        internal static ManualLogSource Log;
        internal Harmony Harmony;

        internal sealed class Part { public string Name; public Action<float> Tick; public Action Stop; }
        private readonly List<Part> _parts = new List<Part>();
        private bool _down;
        private static VamPerf.Shared.ModuleStatus _status;   // hub: BepInEx\VamPerf\status\CpuBoost.json
        internal const string MisIVNote = "Not needed with MisIV (MisIV already removes freezes).";   // measured: same fps, 0 freezes either way
        private const string Restart = " (Read when VaM starts: a change takes effect after a restart.)";

        private void Awake()
        {
            Log = Logger;
            _status = new VamPerf.Shared.ModuleStatus("CpuBoost", Info.Metadata.Version.ToString());
            if (!Config.Bind("General", "Enabled", false, "Turn CpuBoost on/off (off by default). Each part has its own switch in [Parts].").Value) { Logger.LogInfo("CpuBoost disabled in config."); _status.Set(VamPerf.Shared.ModuleStatus.Off, "Switched off in its settings."); return; }
            Compat.Check(Logger);
            Harmony = new Harmony(Guid);
            // ---- Person creation (VaM's own result, measured ~1 s per first load of 2 Persons). MisIV replaces
            // Assembly-CSharp and advertises fast clothing / hair / morph tabs: on a non-vanilla build these stand down.
            bool vanilla = Compat.IsVanilla;
            if (Config.Bind("Parts", "PickerUi", false, "Person creation: VaM rebuilds the clothing / hair pickers of a Person 4 times while building it, although nobody opened them; skipped until a picker is first shown (VaM builds it then, from the same data). Stands down on a non-vanilla Assembly-CSharp (MisIV). " + Restart).Value)
                if (vanilla) StartPart("PickerUi", () => { PersonBuild.Apply(Harmony, Logger, true, false); return new Part { Stop = () => PersonBuild.PickerUiOn = false }; }); else StandDown("PickerUi", "VaM's Assembly-CSharp is not the vanilla build (MisIV?): left to it.");
            if (Config.Bind("Parts", "MorphInitOnce", false, "Person creation: each morph is set up once instead of twice while its morph bank loads. Stands down on a non-vanilla Assembly-CSharp. " + Restart).Value)
                if (vanilla) StartPart("MorphInitOnce", () => { PersonBuild.Apply(Harmony, Logger, false, true); return new Part { Stop = () => PersonBuild.MorphInitOnceOn = false }; }); else StandDown("MorphInitOnce", "VaM's Assembly-CSharp is not the vanilla build (MisIV?): left to it.");
            // ---- physics LOD (6 Persons, the soft body of 2 of them off = frame 11.7 -> 8.9 ms)
            if (Config.Bind("Parts", "SoftBodyLod", false, "Physics LOD: a Person's soft body (breasts / glutes) is switched off while the Person is idle (not possessed, grabbed, touched or touching anyone) and no camera can see it; it is back before the Person comes into view (VaM resets it: no jiggle burst). " + Restart).Value)
                StartPart("SoftBodyLod", () =>
                {
                    SoftBodyLod.Apply(Harmony, Logger);
                    SoftBodyLod.ReturnCheck = Config.Bind("Test", "SoftBodyReturnCheck", "Off", new BepInEx.Configuration.ConfigDescription("Test only: Count = when a soft body comes back, log how many of the Person's hair / cloth simulators were restarted with it (should be 0); VaMReset = the same with VaM's whole reset left in, to compare against. " + Restart, new BepInEx.Configuration.AcceptableValueList<string>("Off", "Count", "VaMReset"))).Value;
                    var watch = PersonWatch.Get();
                    watch.InteractionScripts = Config.Bind("SoftBodyLOD", "InteractionScripts", "BodyLanguage", "A Person running a plugin whose name contains one of these words always keeps full physics (comma separated). " + Restart).Value;
                    var s = new SoftBodyLod(Logger, watch)
                    {
                        HoldSeconds = Config.Bind("SoftBodyLOD", "HoldSeconds", 2f, "How long a Person must be idle and unseen before its soft body goes off. " + Restart).Value,
                        FarMeters = Config.Bind("SoftBodyLOD", "FarMeters", 0f, "Idle Persons farther than this from you lose physics by FarLevel even when seen (0 = only unseen Persons; off until its look is checked in VR). " + Restart).Value,
                        FarLevel = Config.Bind("SoftBodyLOD", "FarLevel", "Off", new BepInEx.Configuration.ConfigDescription("What a far but seen idle Person loses beyond FarMeters: Off = nothing, GlutesOnly = only the glute soft body (about 60 % of the soft-body cost; the breasts keep their physics), Full = all soft body. Unseen idle Persons always lose all of it. " + Restart, new BepInEx.Configuration.AcceptableValueList<string>("Off", "GlutesOnly", "Full"))).Value,
                    };
                    return new Part { Tick = s.Tick, Stop = () => s.RestoreAll("stop") };
                });
            // ---- physics step (GPUCollidersManager.FixedUpdate ~1.2 ms per step with 6 Persons); bit-identical buffers
            if (Config.Bind("Parts", "GpuColliderFeed", false, "Physics: every physics step VaM hands every Person's collider positions to the GPU (hair / cloth collide with them) and asks Unity for each collider's transform up to 4 times; the same values from fewer Unity calls (bit-identical). " + Restart).Value)
                // its prefix replaces VaM's whole method, which a replaced Assembly-CSharp may have changed
                if (!vanilla) StandDown("GpuColliderFeed", "VaM's Assembly-CSharp is not the vanilla build (MisIV?): VaM's own collider feed runs."); else
                StartPart("GpuColliderFeed", () =>
                {
                    var f = new GpuColliderFeed(Logger);
                    GpuColliderFeed.Verify = Config.Bind("Debug", "GpuColliderFeedVerify", false, "Test only: compare every value with VaM's own (slower); the count of differences is logged every 30 s. " + Restart).Value;
                    f.Apply(Harmony);
                    return new Part { Tick = f.Tick, Stop = f.Stop };
                });
            // ---- memory / GPU bandwidth. VaM never sets Unity's texture limit: every texture with mips (skin maps 4096) at full size
            int texLimit = Config.Bind("Parts", "TextureLimit", 0, new BepInEx.Configuration.ConfigDescription("Memory / GPU: 0 = off; 1 = every texture at half its size (a 4096 skin map uses a quarter of the memory), 2 = a quarter. Softer skin and clothing close up; for small graphics cards." + Restart, new BepInEx.Configuration.AcceptableValueRange<int>(0, 2))).Value;
            Logger.LogInfo("CpuBoost: Unity quality as VaM set it: texture limit " + QualitySettings.masterTextureLimit + ", anisotropic " + QualitySettings.anisotropicFiltering + ", lod bias " + QualitySettings.lodBias + ", pixel lights " + QualitySettings.pixelLightCount +
                ", shadows " + QualitySettings.shadows + " / " + QualitySettings.shadowResolution + " / distance " + QualitySettings.shadowDistance + " / cascades " + QualitySettings.shadowCascades + ", MSAA " + QualitySettings.antiAliasing + ", vsync " + QualitySettings.vSyncCount + ", soft particles " + QualitySettings.softParticles);
            if (texLimit > 0)
                StartPart("TextureLimit", () =>
                {
                    int before = QualitySettings.masterTextureLimit;
                    QualitySettings.masterTextureLimit = texLimit;
                    Logger.LogInfo("CpuBoost TextureLimit: textures at 1/" + (1 << texLimit) + " size (VaM's value " + before + " back when off)");
                    return new Part { Stop = () => QualitySettings.masterTextureLimit = before };
                });
            // VaM forces anisotropic filtering on every texture (QualitySettings ForceEnable, logged above); per texture = VaM's runtime
            // textures (anisoLevel 1) get none: less texture bandwidth, softer floors / grazing surfaces
            if (Config.Bind("Parts", "AnisotropicPerTexture", false, "GPU: Unity's anisotropic filtering per texture instead of forced on every texture (VaM forces it): less texture bandwidth; floors and surfaces seen at a grazing angle look softer. " + Restart).Value)
                StartPart("AnisotropicPerTexture", () =>
                {
                    var before = QualitySettings.anisotropicFiltering;
                    QualitySettings.anisotropicFiltering = AnisotropicFiltering.Enable;
                    Logger.LogInfo("CpuBoost AnisotropicPerTexture: anisotropic filtering " + before + " -> Enable (VaM's value back when off)");
                    return new Part { Stop = () => QualitySettings.anisotropicFiltering = before };
                });
            // ---- persistent skin renderers; measured: no gain
            bool onMisIV = Compat.IsMisIV222 && Config.Bind("PersistentSkinDraw", "OnMisIV", true, "Also run next to MisIV's VaM Patch 2.2.2 (its exact build, recognised by hash; checked with 4 and 6 Persons: same look, same fps as MisIV alone). Other non-vanilla builds: always off." + Restart).Value;
            if (Config.Bind("Parts", "PersistentSkinDraw", false, "No measured gain (4 Persons: same fps, same garbage): the skin and clothing / hair of every Person are drawn by persistent renderers instead of VaM's per-frame Graphics.DrawMesh calls. VaM still decides every zone, material and shadow each frame. Stands down on a non-vanilla Assembly-CSharp, except MisIV 2.2.2 with OnMisIV. " + Restart).Value)
                if (!vanilla && !onMisIV) StandDown("PersistentSkinDraw", Compat.IsMisIV222 ? "Next to MisIV's patch it runs only with [PersistentSkinDraw] OnMisIV." : "VaM's Assembly-CSharp is an unknown non-vanilla build."); else
                StartPart("PersistentSkinDraw", () => { var d = new PersistentDraw(Logger); d.Apply(Harmony); if (Config.Bind("PersistentSkinDraw", "Handles", false, "Also the control handles VaM draws in edit mode. " + Restart).Value) try { d.ApplyHandles(Harmony); } catch { d.Stop(); throw; } return new Part { Tick = d.Tick, Stop = d.Stop }; });
            if (!vanilla && onMisIV && _parts.Exists(p => p.Name == "PersistentSkinDraw")) _status.Part("PersistentSkinDraw", VamPerf.Shared.ModuleStatus.Running, MisIVNote);
            var names = new List<string>();
            if (Config.Bind("Parts", "StaticAtoms", false, "EXPERIMENT (small physics saving, ~0.1 ms per frame: Produce 69, 175 of ~300 atoms frozen, 3 off / 3 on): in Play mode, the controller and motion-path scripts of atoms that are not Persons and have not moved for a few seconds are switched off (furniture, props, idle CUAs, empty atoms); woken the moment anything moves, grabs, selects, switches on or resets the atom, at a load and in Edit mode. Plugins and the atoms' own scripts keep running. " + Restart).Value)
                StartPart("StaticAtoms", () =>
                {
                    var s = new StaticAtoms(Logger, Config.Bind("StaticAtoms", "StillSeconds", 3f, "How long an atom must stay still before it is frozen.").Value);
                    s.TestMoveAt = Config.Bind("Test", "StaticAtomsMoveAfterSeconds", 0f, "Test only: this long after the first freeze, one frozen atom is moved 30 cm up and back through its control and the result logged (0 = off).").Value;
                    s.Apply(Harmony);
                    return new Part { Tick = s.Tick, Stop = s.Stop };
                });
            // ---- whole-Person sleep (a woman ~2.7 ms, a man ~1.6 ms of main-thread work per frame with 6 Persons)
            if (Config.Bind("Parts", "PersonSleep", false, "EXPERIMENT (off until its return test passes and the VR check): a Person nobody can see (no camera, mirror or shadow of it in view, outside a wider wake cone, not near you), that is idle (not possessed, grabbed, touched or touching anyone), runs no plugin and has not been posed for a few seconds is put to sleep whole (VaM's runtime-only atom switch: nothing saved); it wakes before it comes into view and settles without a jolt. " + Restart).Value)
                StartPart("PersonSleep", () =>
                {
                    var s = new PersonSleep(Logger, PersonWatch.Get())
                    {
                        HoldSeconds = Config.Bind("PersonSleep", "HoldSeconds", 3f, "How long a Person must be idle, unseen and still before it sleeps. " + Restart).Value,
                        WakeViewWiden = Config.Bind("PersonSleep", "WakeViewWiden", 2f, new BepInEx.Configuration.ConfigDescription("The wake cone: every camera's view widened by this factor (PersonWatch's 'seen' uses 1.35); a sleeping Person wakes in the frame it reaches it. " + Restart, new BepInEx.Configuration.AcceptableValueRange<float>(1.35f, 3f))).Value,
                        NearMeters = Config.Bind("PersonSleep", "NearMeters", 2f, "A Person this close to you never sleeps (also behind you). " + Restart).Value,
                        SettleSeconds = Config.Bind("PersonSleep", "SettleSeconds", 1.5f, "After a wake, the Person's body speeds are limited (0.3 -> 3 m/s) for this long. " + Restart).Value,
                        TestCycles = Config.Bind("Test", "PersonSleepCycles", "", "Test only: 'start:count:sleep:awake' seconds = forced sleep / wake cycles on every Person after a load (rules ignored), each measured.").Value,
                        PluginRule = Config.Bind("PersonSleep", "PluginRule", "NoPlugins", new BepInEx.Configuration.ConfigDescription("NoPlugins = any plugin keeps the Person awake; SafeList = only plugins in SafePlugins may run on a sleeping Person; AnyPlugin = plugins never block. Audio plugins and a playing sound always keep it awake. " + Restart, new BepInEx.Configuration.AcceptableValueList<string>("NoPlugins", "SafeList", "AnyPlugin"))).Value,
                        SafePlugins = Config.Bind("PersonSleep", "SafePlugins", "Glance,Gaze,ColliderEditor,BetterBends,AppearanceSwapper,VUML,VamTimeline", "With PluginRule SafeList: plugins (class or plugin name contains a word) that may run on a sleeping Person. Physics-state plugins (SexyFluids, TittyMagic) stay off this list until the return test proves them. " + Restart).Value,
                        AudioPlugins = Config.Bind("PersonSleep", "AudioPlugins", "VAMMoan,LipSync,Moan,Voice,Audio,Sound", "A Person running one of these never sleeps (its sound must not stop). " + Restart).Value,
                        TestDry = Config.Bind("Test", "PersonSleepDry", false, "Test only: the cycles measured without sleeping (the never-sleep baseline).").Value,
                    };
                    return new Part { Tick = s.Tick, Stop = s.Stop };
                });
            string priceTargets = Config.Bind("Test", "PhysicsPriceTargets", "", "Test only: Persons ('female', 'male' or an atom uid, comma list) whose physics components are switched off one at a time after a load, to price each (logged windows; see PhysicsPrice.cs). Empty = off.").Value.Trim();
            if (priceTargets.Length > 0)
                StartPart("PhysicsPrice", () =>
                {
                    var pp = new PhysicsPrice(Logger, priceTargets, Config.Bind("Test", "PhysicsPriceStartSeconds", 20f, "Test only: seconds after a load before the first window.").Value, Config.Bind("Test", "PhysicsPriceStepSeconds", 12f, "Test only: seconds per window.").Value);
                    return new Part { Tick = pp.Tick, Stop = pp.Stop };
                });
            foreach (var p in _parts) names.Add(p.Name);
            Logger.LogInfo("CpuBoost on" + (Compat.IsVanilla ? "" : " (non-vanilla Assembly-CSharp: patches signature-checked)") + ": " + (names.Count > 0 ? string.Join(", ", names.ToArray()) : "no part switched on"));
            _status.Set(VamPerf.Shared.ModuleStatus.Running);
        }

        private void StandDown(string name, string why) { Logger.LogInfo(name + " stands down: " + why); _status.Part(name, VamPerf.Shared.ModuleStatus.StoodDown, why); }

        /// <summary>For a part that stops itself inside one of its hooks.</summary>
        internal static void Stopped(string name, Exception e) { _status.Part(name, VamPerf.Shared.ModuleStatus.Failed, "Stopped for this session after an error, VaM's own code runs again: " + e.Message); }

        /// <summary>Starts one part; an exception leaves it off and the others run.</summary>
        private void StartPart(string name, Func<Part> create)
        {
            try { var p = create() ?? new Part(); p.Name = name; _parts.Add(p); _status.Part(name, VamPerf.Shared.ModuleStatus.Running); }
            catch (Exception e) { Logger.LogError(name + " could not start and stays off: " + e); _status.Part(name, VamPerf.Shared.ModuleStatus.Failed, "Could not start: " + e.Message); }
        }

        private void Update()
        {
            if (_parts.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            for (int i = _parts.Count - 1; i >= 0; i--)
            {
                var p = _parts[i];
                if (p.Tick == null) continue;
                try { p.Tick(now); }
                catch (Exception e) { Logger.LogError(p.Name + " stopped for this session: " + e); StopPart(p); _parts.RemoveAt(i); _status.Part(p.Name, VamPerf.Shared.ModuleStatus.Failed, "Stopped for this session after an error; VaM's own values are back."); }
            }
        }

        private static void StopPart(Part p) { try { if (p.Stop != null) p.Stop(); } catch (Exception e) { Log.LogWarning(p.Name + ": giving VaM's values back failed: " + e.Message); } }

        private void OnApplicationQuit() { Shutdown(); }
        private void OnDestroy() { Shutdown(); }
        private void Shutdown()
        {
            if (_down) return;
            _down = true;
            foreach (var p in _parts) StopPart(p);
            _parts.Clear();
        }
    }
}
