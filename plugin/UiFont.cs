// Resolves a font that is actually rendering text in FM27 (CJK-capable FontAsset / Font)
// and applies it inline to injected Labels. FM27's default TextElement font is not set for
// runtime-created Labels unless unityFontDefinition / unityFont comes from USS or donor labels.
using System;
using UnityEngine;
using UnityEngine.TextCore.Text;
using UnityEngine.UIElements;

namespace FM27GrowthOverlay
{
    internal static class UiFont
    {
        static FontDefinition s_def;
        static Font s_font;
        static FontAsset s_asset;
        static float s_letterSpacing;
        static bool s_ready;
        static bool s_loggedOk;
        static bool s_loggedFallback;
        static string s_lastError;

        internal static bool IsReady
        {
            get { try { return s_ready && (s_asset != null || s_def.font != null || s_font != null); } catch { s_ready = false; return false; } }
        }

        internal static void Apply(Label l, float? fontSize = null)
        {
            if (l == null) return;
            try
            {
                if (!IsReady) Resolve(l);
                ApplyCore(l, fontSize);
            }
            catch (Exception e)
            {
                var msg = e.Message;
                if (msg != s_lastError)
                {
                    s_lastError = msg;
                    Plugin.L.LogWarning("[ui-font] apply failed: " + msg);
                }
                s_ready = false;
            }
        }

        static void ApplyCore(Label l, float? fontSize)
        {
            if (IsReady)
            {
                if (s_asset != null)
                {
                    l.style.unityFontDefinition = new StyleFontDefinition(s_asset);
                    if (s_def.font != null) l.style.unityFont = new StyleFont(s_def.font);
                }
                else if (s_def.font != null)
                {
                    l.style.unityFontDefinition = new StyleFontDefinition(s_def);
                    l.style.unityFont = new StyleFont(s_def.font);
                }
                else if (s_font != null)
                {
                    l.style.unityFont = new StyleFont(s_font);
                }
                if (s_letterSpacing != 0f) l.style.letterSpacing = new StyleLength(s_letterSpacing);
            }
            if (fontSize.HasValue && fontSize.Value > 0.5f)
                l.style.fontSize = new StyleLength(fontSize.Value);
        }

        // Re-apply cached font (keeping each label's own font size) to every text label inside root.
        internal static void ApplyAllIn(VisualElement root)
        {
            if (root == null) return;
            try
            {
                WalkApply(root, 0);
            }
            catch (Exception e)
            {
                var msg = e.Message;
                if (msg != s_lastError) { s_lastError = msg; Plugin.L.LogWarning("[ui-font] walk apply failed: " + msg); }
            }
        }

        static void WalkApply(VisualElement el, int depth)
        {
            if (el == null || depth > 64) return;
            var lbl = el.TryCast<Label>();
            if (lbl != null && lbl.name == "fm27-growth-text")
                Apply(lbl, null);
            int n = 0;
            try { n = el.childCount; } catch { return; }
            for (int i = 0; i < n; i++) WalkApply(el[i], depth + 1);
        }

        static void Resolve(Label hint)
        {
            // 1. Prefer a donor Label from the same panel as the hint label.
            VisualElement root = null;
            try { if (hint != null && hint.panel != null) root = hint.panel.visualTree; } catch { }
            if (root == null) root = Labels.FindLiveRoot();

            if (TryHarvestDonor(root)) return;
            if (TryHarvestDonor(Labels.FindLiveRoot())) return;

            // 2. Fallback: any loaded FontAsset (TextCore SDF) or legacy Font in memory.
            try
            {
                var assets = Resources.FindObjectsOfTypeAll<FontAsset>();
                if (assets != null)
                {
                    for (int i = 0; i < assets.Length; i++)
                    {
                        var a = assets[i];
                        if (a == null) continue;
                        string n = a.name ?? "";
                        if (n.IndexOf("emoji", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            n.IndexOf("icon", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        s_asset = a;
                        s_ready = true;
                        if (!s_loggedFallback)
                        {
                            s_loggedFallback = true;
                            Plugin.L.LogInfo($"[ui-font] using loaded FontAsset fallback '{n}'");
                        }
                        return;
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("[ui-font] FontAsset fallback search failed: " + e.Message);
            }

            try
            {
                var fonts = Resources.FindObjectsOfTypeAll<Font>();
                if (fonts != null)
                {
                    for (int i = 0; i < fonts.Length; i++)
                    {
                        var f = fonts[i];
                        if (f == null) continue;
                        s_font = f;
                        s_ready = true;
                        if (!s_loggedFallback)
                        {
                            s_loggedFallback = true;
                            Plugin.L.LogInfo($"[ui-font] using loaded Font fallback '{f.name}'");
                        }
                        return;
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("[ui-font] Font fallback search failed: " + e.Message);
            }
        }

        static bool TryHarvestDonor(VisualElement root)
        {
            if (root == null) return false;
            Label bestCjk = null, bestAny = null;
            FindDonor(root, 0, ref bestCjk, ref bestAny);
            var donor = bestCjk ?? bestAny;
            if (donor == null) return false;

            try
            {
                var rs = donor.resolvedStyle;
                var fd = rs.unityFontDefinition;
                var fa = fd.fontAsset;
                var fnt = fd.font != null ? fd.font : rs.unityFont;
                if (fa == null && fnt == null) return false;

                s_def = fd;
                s_font = fnt;
                s_asset = fa;
                float ls = rs.letterSpacing;
                s_letterSpacing = (ls > -50f && ls < 100f) ? ls : 0f;
                s_ready = true;

                if (!s_loggedOk)
                {
                    s_loggedOk = true;
                    string snippet = donor.text ?? "";
                    if (snippet.Length > 20) snippet = snippet.Substring(0, 20);
                    Plugin.L.LogInfo($"[ui-font] font bound from donor text='{snippet}' fontAsset={(fa != null ? fa.name : "null")} font={(fnt != null ? fnt.name : "null")} size={rs.fontSize:0.0}");
                }
                return true;
            }
            catch (Exception e)
            {
                if (!s_loggedFallback)
                {
                    s_loggedFallback = true;
                    Plugin.L.LogWarning("[ui-font] donor read failed: " + e.Message);
                }
                return false;
            }
        }

        static void FindDonor(VisualElement el, int depth, ref Label bestCjk, ref Label bestAny)
        {
            if (el == null || depth > 40 || bestCjk != null) return;
            try
            {
                var lbl = el.TryCast<Label>();
                if (lbl != null)
                {
                    string nm = lbl.name ?? "";
                    if (!nm.StartsWith("fm27-growth", StringComparison.Ordinal))
                    {
                        string txt = lbl.text;
                        if (!string.IsNullOrWhiteSpace(txt))
                        {
                            bool hasCjk = false;
                            for (int i = 0; i < txt.Length; i++)
                            {
                                char c = txt[i];
                                if (c >= '一' && c <= '鿿') { hasCjk = true; break; }
                            }
                            // Skip pure numeric/ability badges: prefer labels with real words.
                            if (txt.Length >= 2 && lbl.resolvedStyle.fontSize >= 9f && lbl.resolvedStyle.display == DisplayStyle.Flex)
                            {
                                if (hasCjk && bestCjk == null) bestCjk = lbl;
                                else if (bestAny == null) bestAny = lbl;
                            }
                        }
                    }
                }
            }
            catch { }

            if (bestCjk != null) return;
            int n = 0;
            try { n = el.childCount; } catch { return; }
            for (int i = 0; i < n && bestCjk == null; i++) FindDonor(el[i], depth + 1, ref bestCjk, ref bestAny);
        }
    }
}
