using BepInEx;

namespace VamPerf.SmartShadows
{
    /// <summary>
    /// Cheaper shadows without changing how the scene looks where it matters. Runtime only (Unity Light components),
    /// VaM's stored scene/light settings are never changed. Every part has its own switch; the module is off by default.
    /// (Measured and dropped: per-zone skin shadow casters "CasterTrim", no gain; soft -> hard
    /// shadows, VaM already makes point/spot lights Hard.)
    /// </summary>
    [BepInPlugin(Guid, "VamPerf SmartShadows", "1.0.0")]
    public class SmartShadowsPlugin : BaseUnityPlugin
    {
        public const string Guid = "dev.vamperf.smartshadows";
        private ShadowBudget _budget;
        private PixelLightBudget _pixel;

        private void Awake()
        {
            if (!Config.Bind("General", "Enabled", false, "Turn SmartShadows on/off (off until verified).").Value)
            {
                Logger.LogInfo("SmartShadows disabled in config.");
                return;
            }
            bool log = Config.Bind("Debug", "LogDecisions", true, "Log which lights keep their shadows / pixel lighting whenever that changes.").Value;
            if (Config.Bind("Parts", "PixelLightBudget", false,
                "v0.2 (off by default): per Person in view only the MaxPixelLightsPerPerson lights that light it most stay per-pixel; " +
                "other lights that reach a Person become per-vertex at runtime (no per-pixel pass, no shadow). Lights reaching no Person and directional lights are untouched.").Value)
            {
                _pixel = new PixelLightBudget(Config.Bind("PixelLightBudget", "MaxPixelLightsPerPerson", 3,
                    "Pixel lights kept per Person (by intensity x distance falloff x spot cone at the Person).").Value, log, Logger,
                    Config.Bind("Test", "PixelLightBudgetSteps", "", "Test only: on/off at seconds after a load, e.g. 20:on;40:off (starts off when set).").Value);
                Logger.LogInfo("PixelLightBudget on");
            }
            if (!Config.Bind("Parts", "ShadowBudget", true,
                "Part 2: only the most important lights (by contribution to the Persons in view) keep their shadows.").Value) return;
            int renders = Config.Bind("ShadowBudget", "BudgetRenders", 8,
                "Shadow-map renders per frame: point light = 6, spot = 1, directional = cascades. The strongest light always keeps its shadow; " +
                "the rest goes to the best contribution per render. 8 = Scene A face close-ups identical to stock.").Value;
            bool adaptive = Config.Bind("ShadowBudget", "Adaptive", true,
                "Keep ALL shadows while there is headroom; step down toward BudgetRenders only when the frame cost p95 > 97% of the " +
                "target (10.8 ms at 90 Hz; VR: SteamVR app GPU time, desktop: frame time) or > 1% missed frames over 5 s; step up " +
                "again when p95 < 85.5% (9.5 ms). With hysteresis, no flicker. Desktop with vsync, a frame-rate target or a frame cap: " +
                "the frame time is the pace, not the cost, so there only a median frame time above the pace steps down (hitches do not). Off = fixed BudgetRenders.").Value;
            float target = Config.Bind("ShadowBudget", "TargetFrameMs", 0f, "Frame budget in ms; 0 = 1000 / headset refresh (desktop: the pace when frames are paced, else 11.1).").Value;
            _budget = new ShadowBudget(renders, adaptive, target, log, Logger);
            Logger.LogInfo("ShadowBudget on: " + (adaptive ? "adaptive, minimum " : "fixed ") + renders + " shadow renders");
        }

        private void Update()
        {
            try { _budget?.Tick(); _pixel?.Tick(); }
            catch (System.Exception e)
            {
                Logger.LogError("stopped for this session, lights given back: " + e);
                try { _budget?.RestoreAll(); } catch { }
                try { _pixel?.RestoreAll(); } catch { }
                _budget = null; _pixel = null;
            }
        }

        private void OnDestroy() { _budget?.RestoreAll(); _pixel?.RestoreAll(); }
    }
}
