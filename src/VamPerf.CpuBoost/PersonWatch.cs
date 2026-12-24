using System.Collections.Generic;
using UnityEngine;

namespace VamPerf.CpuBoost
{
    /// <summary>
    /// Shared per-Person state for CpuBoost's LOD parts (SoftBodyLod, a plugin throttle, cloth / hair LOD): for every Person
    /// in the scene, 4 times a second, whether it is BUSY (possessed, a control grabbed, a VR hand inside its box, its box touching another
    /// Person's, or it runs a plugin named in InteractionScripts) and whether any rendering camera can SEE it (a widened view of every
    /// camera that draws the skin's layer, a visible mirror = everyone seen, its shadow within ShadowReach of the body falling into such a
    /// view), and its distance from the viewer. Main thread only. One instance per CpuBoost module (Shared); Tick may be called by several
    /// parts in one frame, it updates once.
    /// </summary>
    internal sealed class PersonWatch
    {
        public static PersonWatch Shared { get; private set; }
        public static PersonWatch Get() { return Shared ?? (Shared = new PersonWatch()); }

        public float ViewWiden = 1.35f, BoxMarginMeters = 0.4f;
        public string InteractionScripts = "BodyLanguage";

        public sealed class Info
        {
            public Atom Atom; public Bounds Box, Core; public int LayerMask = ~0; public FreeControllerV3[] Body;
            public DAZCharacterSelector Sel; public DAZCharacter Character;
            public string Plugin;  // interaction plugin it runs (null = none)
            public List<JSONStorableBool> Timelines = new List<JSONStorableBool>(); // its Timeline plugins' "Is Playing" (busy while one plays)
            public string Busy;    // why it is busy (null = idle)
            public string SeenBy;  // what sees it (null = unseen)
            public float Dist;     // metres to its box from the viewer or a nearer camera that draws it
            public bool Idle { get { return Busy == null; } }
            public bool Seen { get { return SeenBy != null; } }
        }
        private readonly List<Info> _persons = new List<Info>();
        public List<Info> Persons { get { return _persons; } }
        /// <summary>+1 on every update (4 / s) and every rescan.</summary>
        public int Version { get; private set; }
        /// <summary>Persons came or went or changed character since this counter last moved (consumers re-read their own per-Person data).</summary>
        public int ScanVersion { get; private set; }

        private float _next, _nextScan; private int _frame = -1, _atomSig = -1;
        private readonly Plane[] _planes = new Plane[6];
        private readonly List<MirrorReflection> _mirrors = new List<MirrorReflection>();
        private readonly List<Light> _lights = new List<Light>();
        private readonly Dictionary<Atom, CustomUnityAssetLoader> _loaders = new Dictionary<Atom, CustomUnityAssetLoader>();

        public Info Find(Atom a) { foreach (var p in _persons) if (p.Atom == a) return p; return null; }

        /// <summary>Main thread, every frame; returns true in the frames the state was updated.</summary>
        public bool Tick(float now)
        {
            if (Time.frameCount == _frame) return false;
            _frame = Time.frameCount;
            var sc = SuperController.singleton;
            if (sc == null || sc.isLoading) { if (_persons.Count > 0) Clear(); return false; }
            if (now < _next) return false;
            _next = now + 0.25f;
            if (now >= _nextScan) { Scan(sc); _nextScan = now + 2f; }
            foreach (var p in _persons) { p.Core = BoxOf(p, 0.05f); p.Box = BoxOf(p, BoxMarginMeters); }
            var cams = _cams = Viewers();
            bool mirror = MirrorShowing();
            Vector3 eye = sc.centerCameraTarget != null ? sc.centerCameraTarget.transform.position : Vector3.zero;
            foreach (var p in _persons)
            {
                if (p.Atom == null) continue;
                p.Busy = Busy(sc, p);
                p.SeenBy = mirror ? "a mirror" : Seen(cams, p.Box, p.LayerMask) ?? ShadowSeen(cams, p.Core, p.LayerMask);
                float d2 = p.Box.SqrDistance(eye);
                foreach (var c in cams) if ((c.cullingMask & p.LayerMask) != 0) d2 = Mathf.Min(d2, p.Box.SqrDistance(c.transform.position));
                p.Dist = Mathf.Sqrt(d2);
            }
            Version++;
            return true;
        }

        public void Clear() { _persons.Clear(); _mirrors.Clear(); _lights.Clear(); _loaders.Clear(); _nextScan = 0f; _atomSig = -1; ScanVersion++; Version++; }

        private void Scan(SuperController sc)
        {
            bool changed = false;
            var here = new HashSet<Atom>();
            foreach (var a in sc.GetAtoms())
            {
                if (a == null || a.type != "Person") continue;
                here.Add(a);
                var p = Find(a);
                if (p == null) { p = new Info { Atom = a }; _persons.Add(p); changed = true; }
                p.Plugin = InteractionPlugin(a);
                // Timeline (AcidBubbles, CC BY-SA; its storable name read from its source): a Person counts as busy only while an animation plays
                p.Timelines.Clear();
                foreach (var s in Scripts(a)) if (s.GetType().FullName.IndexOf("VamTimeline", System.StringComparison.Ordinal) >= 0) { var ip = s.GetBoolJSONParam("Is Playing"); if (ip != null) p.Timelines.Add(ip); }
                if (p.Sel == null) p.Sel = a.GetComponentInChildren<DAZCharacterSelector>(true);
                var ch = p.Sel != null ? p.Sel.selectedCharacter : null;
                var skin = ch != null ? ch.skin : null;
                // read every scan (cheap): VaM moves the skin to its draw layer after the Person is built (a layer cached early let a
                // camera that draws no Persons count as seeing them)
                p.LayerMask = skin != null ? 1 << skin.gameObject.layer : ~0;
                if (ch != p.Character) { p.Character = ch; changed = true; }
                if (p.Body == null || p.Body.Length == 0 || changed)
                {
                    var body = new List<FreeControllerV3>();
                    if (a.freeControllers != null) foreach (var c in a.freeControllers) if (c != null && BodyControls.Contains(c.name)) body.Add(c);
                    p.Body = body.ToArray();
                }
            }
            // mirrors + lights: searched only when the scene's atoms change (FindObjectsOfType every 2 s scans every object); the
            // signature covers a delete + an add within one scan
            int sig = 17;
            foreach (var a in sc.GetAtoms())
            {
                sig = unchecked(sig * 31 + (a != null ? a.GetInstanceID() : 0));
                if (a == null || a.type != "CustomUnityAsset") continue;
                // its object, with any light or mirror in it, comes under the loader once the bundle is read, long after the atom
                CustomUnityAssetLoader l;
                if (!_loaders.TryGetValue(a, out l)) _loaders[a] = l = a.GetComponentInChildren<CustomUnityAssetLoader>(true);
                if (l != null) for (int i = 0; i < l.transform.childCount; i++) sig = unchecked(sig * 31 + l.transform.GetChild(i).GetInstanceID());
            }
            if (sig != _atomSig)
            {
                _atomSig = sig;
                _mirrors.Clear(); _lights.Clear();
                foreach (var m in Object.FindObjectsOfType<MirrorReflection>()) _mirrors.Add(m);
                foreach (var l in Object.FindObjectsOfType<Light>()) _lights.Add(l);
            }
            for (int i = _persons.Count - 1; i >= 0; i--)
                if (_persons[i].Atom == null || !here.Contains(_persons[i].Atom)) { _persons.RemoveAt(i); changed = true; }
            if (changed) ScanVersion++;
        }

        // the controls at the body itself (the eye target and other free controls can sit metres away and made one Person's
        // box cover everyone)
        private static readonly HashSet<string> BodyControls = new HashSet<string> { "hipControl", "pelvisControl", "abdomenControl", "abdomen2Control",
            "chestControl", "neckControl", "headControl", "lShoulderControl", "rShoulderControl", "lArmControl", "rArmControl", "lElbowControl", "rElbowControl",
            "lHandControl", "rHandControl", "lThighControl", "rThighControl", "lKneeControl", "rKneeControl", "lFootControl", "rFootControl", "lToeControl", "rToeControl" };

        // the Person's box: its body controls (VaM's own handles at the body parts) + a margin
        private static Bounds BoxOf(Info p, float margin)
        {
            var a = p.Atom;
            var fc = p.Body != null && p.Body.Length > 0 ? p.Body : a.freeControllers;
            var b = new Bounds(a.transform.position, Vector3.zero);
            bool first = true;
            if (fc != null) foreach (var c in fc) if (c != null) { if (first) { b = new Bounds(c.transform.position, Vector3.zero); first = false; } else b.Encapsulate(c.transform.position); }
            b.Expand(margin * 2f);
            return b;
        }

        // every camera that renders into the screen or a texture (eye / monitor cameras, WindowCamera atoms); our own test cameras too
        private static List<Camera> Viewers()
        {
            var list = new List<Camera>();
            foreach (var c in Camera.allCameras) if (c != null && c.enabled && c.gameObject.activeInHierarchy) list.Add(c);
            return list;
        }

        private bool MirrorShowing()
        {
            foreach (var m in _mirrors)
            {
                if (m == null || !m.isActiveAndEnabled) continue;
                var r = m.GetComponent<Renderer>();
                if (r == null || r.isVisible) return true;
            }
            return false;
        }

        private List<Camera> _cams;
        /// <summary>Every frame, cheap: is this Person's box (from the last update) in a camera's widened view now? For a consumer that must
        /// react before the next 4 Hz update (a Person coming into view waited up to 250 ms).</summary>
        public bool InViewNow(Info p) { return _cams != null && p != null && Seen(_cams, p.Box, p.LayerMask) != null; }

        private string Seen(List<Camera> cams, Bounds box, int layerMask)
        {
            foreach (var c in cams)
            {
                if (c == null || (c.cullingMask & layerMask) == 0) continue; // null: a camera gone since the last update (InViewNow) // a camera that does not draw the skin's layer (VaM's ScreenCameraClear)
                // a wider view than the camera's own, so a reduced Person is back before it comes into view
                float fov = Mathf.Min(170f, c.fieldOfView * ViewWiden);
                var proj = Matrix4x4.Perspective(fov, c.aspect * ViewWiden, Mathf.Max(0.01f, c.nearClipPlane), c.farClipPlane);
                GeometryUtility.CalculateFrustumPlanes(proj * c.worldToCameraMatrix, _planes);
                if (GeometryUtility.TestPlanesAABB(_planes, box) || box.Contains(c.transform.position)) return c.name;
            }
            return null;
        }

        // the Person's shadow counts as seen: per shadowed light that reaches the box, each corner swept away from the
        // light up to ShadowReach (a downward ray ends at the floor under the Person); tested as Steps short boxes along the sweep
        private const int Steps = 6;
        private const float ShadowReach = 2f; // m from the body: a shadow thrown farther (far wall, light range) is large and soft: the full range kept everyone "seen"
        private readonly Vector3[] _from = new Vector3[8], _dir = new Vector3[8];
        private readonly float[] _len = new float[8];
        private string ShadowSeen(List<Camera> cams, Bounds box, int layer)
        {
            float floor = box.min.y - 0.5f;
            Vector3 mn = box.min, mx = box.max;
            foreach (var l in _lights)
            {
                if (l == null || !l.isActiveAndEnabled || l.shadows == LightShadows.None || l.intensity <= 0f || (l.cullingMask & layer) == 0) continue;
                bool dirLight = l.type == LightType.Directional;
                Vector3 lp = l.transform.position;
                if (!dirLight && box.SqrDistance(lp) > l.range * l.range) continue;
                for (int k = 0; k < 8; k++)
                {
                    var c = new Vector3((k & 1) != 0 ? mx.x : mn.x, (k & 2) != 0 ? mx.y : mn.y, (k & 4) != 0 ? mx.z : mn.z);
                    Vector3 d; float len;
                    if (dirLight) { d = l.transform.forward; len = ShadowReach; }
                    else { d = c - lp; float m = d.magnitude; if (m < 1e-4f) { d = Vector3.down; m = 1f; } else d /= m; len = Mathf.Min(ShadowReach, Mathf.Max(0f, l.range - m)); }
                    if (d.y < -1e-3f) len = Mathf.Min(len, Mathf.Max(0f, c.y - floor) / -d.y);
                    _from[k] = c; _dir[k] = d; _len[k] = len;
                }
                for (int s = 0; s < Steps; s++)
                {
                    float a = s / (float)Steps, b = (s + 1) / (float)Steps;
                    var seg = new Bounds(_from[0] + _dir[0] * (_len[0] * a), Vector3.zero);
                    for (int k = 0; k < 8; k++) { seg.Encapsulate(_from[k] + _dir[k] * (_len[k] * a)); seg.Encapsulate(_from[k] + _dir[k] * (_len[k] * b)); }
                    string by = Seen(cams, seg, layer); // cameras that draw Persons (VaM's ScreenUICamera draws UI only)
                    if (by != null) return "its shadow (" + l.name + ") in view of " + by;
                }
            }
            return null;
        }

        // why this Person must keep full quality (null = idle)
        private string Busy(SuperController sc, Info p)
        {
            var fc = p.Atom.freeControllers;
            if (fc != null) foreach (var c in fc) if (c != null && (c.possessed || c.isGrabbing)) return c.possessed ? "possessed" : "grabbed";
            foreach (var t in p.Timelines) if (t != null && t.val) return "Timeline playing";
            // only hands that are in use (an inactive hand control kept a stale position inside a box)
            if ((sc.leftHand != null && sc.leftHand.gameObject.activeInHierarchy && p.Box.Contains(sc.leftHand.position)) || (sc.rightHand != null && sc.rightHand.gameObject.activeInHierarchy && p.Box.Contains(sc.rightHand.position))) return "hand inside";
            foreach (var q in _persons) if (q != p && q.Atom != null && q.Atom.on && q.Core.Intersects(p.Core)) return "touching " + q.Atom.uid;
            return p.Plugin != null ? "runs " + p.Plugin : null;
        }

        // MVRPluginManager.plugins is protected in VaM (a List in 1.22; a Dictionary type kept SoftBodyLod from starting)
        private static readonly HarmonyLib.AccessTools.FieldRef<MVRPluginManager, List<MVRPlugin>> Plugins =
            HarmonyLib.AccessTools.FieldRefAccess<MVRPluginManager, List<MVRPlugin>>("plugins");

        /// <summary>The Person's running plugin scripts (its own plugin manager).</summary>
        public static IEnumerable<MVRScript> Scripts(Atom a)
        {
            var pm = a.GetStorableByID("PluginManager") as MVRPluginManager;
            var plugins = pm != null ? Plugins(pm) : null;
            if (plugins == null) yield break;
            foreach (var pl in plugins)
            {
                if (pl == null || pl.scriptControllers == null) continue;
                foreach (var sc in pl.scriptControllers) { var s = sc != null ? sc.script : null; if (s != null) yield return s; }
            }
        }

        private string InteractionPlugin(Atom a)
        {
            if (string.IsNullOrEmpty(InteractionScripts.Trim())) return null;
            foreach (var s in Scripts(a))
            {
                if (!s.enabled) continue;
                string n = s.GetType().Name + " " + (s.storeId ?? "");
                foreach (var w in InteractionScripts.Split(','))
                    if (w.Trim().Length > 0 && n.IndexOf(w.Trim(), System.StringComparison.OrdinalIgnoreCase) >= 0) return s.GetType().Name;
            }
            return null;
        }
    }
}
