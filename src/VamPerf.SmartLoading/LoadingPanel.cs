using UnityEngine;
using UnityEngine.UI;

namespace VamPerf.SmartLoading
{
    /// <summary>
    /// The VR screen's picture ("the same artwork as a large floating screen"): the scene shot (or the
    /// thumbnail) filling a 16:9 card, a darker bottom, the title bottom-left (condensed system font: Unity cannot load the
    /// overlay's TTF at runtime) and the creator. Rendered once per load into a texture; the motion (Ken Burns, progress
    /// line) is done by the compositor's texture bounds from a background thread (VrLoadingEnvironment).
    /// </summary>
    internal sealed class ArtworkCard
    {
        public GameObject Root;
        private RawImage _art;
        private Text _title, _creator;

        public static ArtworkCard Build(Transform canvas, int width, int height, int layer)
        {
            var c = new ArtworkCard();
            c.Root = new GameObject("VamPerfArtworkCard", typeof(RectTransform)) { layer = layer };
            var rt = (RectTransform)c.Root.transform; rt.SetParent(canvas, false); rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one; rt.offsetMin = rt.offsetMax = Vector2.zero;
            c._art = Fill(c.Root.transform, "Art", layer).AddComponent<RawImage>();
            var shade = Fill(c.Root.transform, "Shade", layer).AddComponent<Image>(); shade.color = new Color(0f, 0f, 0f, 0.18f);
            var bottom = Fill(c.Root.transform, "Bottom", layer); var br = (RectTransform)bottom.transform; br.anchorMax = new Vector2(1f, 0.45f);
            var grad = new Texture2D(1, 64, TextureFormat.RGBA32, false) { hideFlags = HideFlags.DontSave, wrapMode = TextureWrapMode.Clamp };
            for (int y = 0; y < 64; y++) { float a = 1f - y / 63f; grad.SetPixel(0, y, new Color(0f, 0f, 0f, 0.72f * a * a)); }
            grad.Apply(false, true);
            bottom.AddComponent<RawImage>().texture = grad;
            Font font = null;
            foreach (var n in new[] { "Bahnschrift SemiBold Condensed", "Bahnschrift", "Arial Narrow", "Arial" }) { font = Font.CreateDynamicFontFromOSFont(n, 64); if (font != null) break; }
            c._title = Txt(c.Root.transform, "Title", layer, font, Mathf.RoundToInt(height * 0.11f), new Vector2(0.045f, 0.1f), new Vector2(0.9f, 0.28f));
            c._title.fontStyle = FontStyle.Bold;
            c._creator = Txt(c.Root.transform, "Creator", layer, font, Mathf.RoundToInt(height * 0.032f), new Vector2(0.048f, 0.04f), new Vector2(0.9f, 0.1f));
            c._creator.color = new Color(1f, 1f, 1f, 0.85f);
            return c;
        }

        public void Set(Texture art, string title, string creator)
        {
            _art.texture = art; _art.color = art != null ? Color.white : new Color(0.08f, 0.09f, 0.12f, 1f);
            if (art != null) { float a = (float)art.width / Mathf.Max(1, art.height), want = 16f / 9f; _art.uvRect = a > want ? new Rect((1f - want / a) / 2f, 0f, want / a, 1f) : new Rect(0f, (1f - a / want) / 2f, 1f, a / want); }
            _title.text = (title ?? "").ToUpperInvariant(); _creator.text = string.IsNullOrEmpty(creator) ? "" : "by " + creator;
        }

        private static GameObject Fill(Transform p, string name, int layer)
        {
            var go = new GameObject(name, typeof(RectTransform)) { layer = layer };
            var rt = (RectTransform)go.transform; rt.SetParent(p, false); rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one; rt.offsetMin = rt.offsetMax = Vector2.zero;
            return go;
        }

        private static Text Txt(Transform p, string name, int layer, Font f, int size, Vector2 min, Vector2 max)
        {
            var go = Fill(p, name, layer); var rt = (RectTransform)go.transform; rt.anchorMin = min; rt.anchorMax = max;
            var t = go.AddComponent<Text>(); t.font = f; t.fontSize = size; t.color = Color.white; t.alignment = TextAnchor.LowerLeft;
            t.horizontalOverflow = HorizontalWrapMode.Overflow; t.verticalOverflow = VerticalWrapMode.Overflow; t.raycastTarget = false;
            return t;
        }
    }

    /// <summary>
    /// SmartLoading's panel (v0.4): scene thumbnail, scene name, time + estimate (+ VamPerf Stability's phase), the five
    /// phases (packages, atoms, persons, textures, physics) as segments, missing packages, a plugin-permission line. Built
    /// in code with uGUI; one copy sits in VaM's own world-space loading canvas (monitor and headset), one on an offscreen
    /// canvas whose texture the SteamVR compositor shows while the app is faded out (VrLoadingEnvironment).
    /// </summary>
    internal sealed class LoadingPanel
    {
        private static readonly string[] Names = { "Packages", "Atoms", "Persons", "Textures", "Physics" };
        private static readonly Color Back = new Color(0.13f, 0.17f, 0.29f, 0.94f), Done = new Color(0.45f, 0.75f, 0.5f, 1f),
            Now = new Color(0.95f, 0.95f, 1f, 1f), Todo = new Color(1f, 1f, 1f, 0.18f), Warn = new Color(1f, 0.72f, 0.35f, 1f);
        public GameObject Root;
        private Text _name, _info, _trust;
        private RawImage _thumb;
        private readonly Image[] _fill = new Image[5];
        private readonly Text[] _labels = new Text[5];
        private float _w;

        /// <param name="width">panel width in the parent's units; height = 0.42 x width</param>
        public static LoadingPanel Build(Transform parent, Font font, int fontSize, float width, int layer)
        {
            var p = new LoadingPanel { _w = width };
            float h = width * 0.42f, m = width * 0.025f, th = h - 2f * m;
            p.Root = Rect(parent, "VamPerfLoadingPanel", layer, Vector2.zero, new Vector2(width, h));
            p.Root.AddComponent<Image>().color = Back;
            var thumbGo = Rect(p.Root.transform, "Thumbnail", layer, new Vector2(-width / 2f + m + th / 2f, 0f), new Vector2(th, th));
            p._thumb = thumbGo.AddComponent<RawImage>(); p._thumb.color = new Color(1f, 1f, 1f, 0.08f);
            float x0 = -width / 2f + 2f * m + th, cw = width / 2f - m - x0; // right column: from x0 to the right margin
            float cx = x0 + cw / 2f;
            p._name = Label(p.Root.transform, "Name", layer, font, Mathf.RoundToInt(fontSize * 1.25f), FontStyle.Bold, new Vector2(cx, h / 2f - m - fontSize * 0.8f), new Vector2(cw, fontSize * 1.6f));
            p._info = Label(p.Root.transform, "Info", layer, font, Mathf.RoundToInt(fontSize * 0.8f), FontStyle.Normal, new Vector2(cx, h / 2f - m - fontSize * 2.7f), new Vector2(cw, fontSize * 2.2f));
            float sw = cw / 5f, by = -h / 2f + m + fontSize * 2.6f;
            for (int i = 0; i < 5; i++)
            {
                float sx = x0 + sw * (i + 0.5f);
                p._labels[i] = Label(p.Root.transform, "Phase" + i, layer, font, Mathf.RoundToInt(fontSize * 0.7f), FontStyle.Normal, new Vector2(sx, by + fontSize * 0.75f), new Vector2(sw, fontSize));
                p._labels[i].text = Names[i]; p._labels[i].alignment = TextAnchor.MiddleCenter;
                var bar = Rect(p.Root.transform, "Bar" + i, layer, new Vector2(sx, by), new Vector2(sw * 0.92f, fontSize * 0.35f));
                bar.AddComponent<Image>().color = Todo;
                var fill = Rect(bar.transform, "Fill", layer, Vector2.zero, Vector2.zero);
                var fr = (RectTransform)fill.transform; fr.anchorMin = Vector2.zero; fr.anchorMax = new Vector2(0f, 1f); fr.pivot = new Vector2(0f, 0.5f); fr.offsetMin = Vector2.zero; fr.offsetMax = Vector2.zero;
                p._fill[i] = fill.AddComponent<Image>(); p._fill[i].color = Now;
            }
            p._trust = Label(p.Root.transform, "Trust", layer, font, Mathf.RoundToInt(fontSize * 0.75f), FontStyle.Bold, new Vector2(cx, -h / 2f + m + fontSize * 0.7f), new Vector2(cw, fontSize * 1.3f));
            p._trust.color = Warn;
            return p;
        }

        public void SetThumb(Texture t)
        {
            if (_thumb == null) return;
            _thumb.texture = t;
            _thumb.color = t != null ? Color.white : new Color(1f, 1f, 1f, 0.08f);
        }

        /// <summary>progress: of the current phase (0..1); trust: the plugin-permission line ("" = hidden).</summary>
        public void Set(string name, string info, LoadPhase phase, float progress, bool ready, string trust)
        {
            if (Root == null) return;
            if (_name.text != name) _name.text = name;
            if (_info.text != info) _info.text = info;
            if (_trust.text != trust) _trust.text = trust;
            for (int i = 0; i < 5; i++)
            {
                bool done = ready || i < (int)phase, cur = !ready && i == (int)phase;
                float f = done ? 1f : cur ? Mathf.Clamp01(progress) : 0f;
                var fr = (RectTransform)_fill[i].transform;
                if (fr.anchorMax.x != f) fr.anchorMax = new Vector2(f, 1f);
                _fill[i].color = done ? Done : Now;
                _labels[i].color = done ? Done : cur ? Now : new Color(1f, 1f, 1f, 0.45f);
            }
        }

        public float Height { get { return _w * 0.42f; } }

        private static GameObject Rect(Transform parent, string name, int layer, Vector2 pos, Vector2 size)
        {
            var go = new GameObject(name, typeof(RectTransform)) { layer = layer };
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, false);
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = size; rt.anchoredPosition = pos;
            return go;
        }

        private static Text Label(Transform parent, string name, int layer, Font font, int size, FontStyle style, Vector2 pos, Vector2 box)
        {
            var t = Rect(parent, name, layer, pos, box).AddComponent<Text>();
            t.font = font; t.fontSize = Mathf.Max(6, size); t.fontStyle = style; t.color = Color.white; t.alignment = TextAnchor.UpperLeft;
            t.horizontalOverflow = HorizontalWrapMode.Wrap; t.verticalOverflow = VerticalWrapMode.Truncate; t.raycastTarget = false;
            return t;
        }
    }
}
