// Resolves a font that is actually rendering text in FM27 (CJK-capable FontAsset / Font)
// and applies it inline to injected Labels. FM27's default TextElement font is not set for
// runtime-created Labels unless unityFontDefinition / unityFont comes from USS or donor labels.
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.TextCore.Text;
using UnityEngine.UIElements;

namespace FM27GrowthOverlay
{
    internal static class UiFont
    {
        static Font s_font;
        static FontAsset s_asset;
        static bool s_loggedOk;
        static bool s_loggedFallback;
        static string s_lastError;

        internal static bool IsReady
        {
            get
            {
                try
                {
                    if (s_asset != null && s_asset.Pointer != IntPtr.Zero) return true;
                    if (s_font != null && s_font.Pointer != IntPtr.Zero) return true;
                }
                catch { }
                return false;
            }
        }

        internal static void Apply(Label l, float? fontSize = null)
        {
            if (l == null) return;
            try
            {
                if (!IsReady) Resolve(l);
                if (IsReady) ApplyFont(l);
                if (fontSize.HasValue && fontSize.Value > 0.5f)
                    l.style.fontSize = new StyleLength(fontSize.Value);
            }
            catch (Exception e)
            {
                var msg = e.Message;
                if (msg != s_lastError)
                {
                    s_lastError = msg;
                    Plugin.L.LogWarning("[ui-font] apply failed: " + msg);
                }
                // Drop broken cached font so the next call re-resolves from a live donor instead of looping on it.
                s_asset = null;
                s_font = null;
            }
        }

        static void ApplyFont(Label l)
        {
            if (s_asset != null)
            {
                l.style.unityFontDefinition = new StyleFontDefinition(s_asset);
                if (s_font != null) l.style.unityFont = new StyleFont(s_font);
            }
            else if (s_font != null)
            {
                l.style.unityFont = new StyleFont(s_font);
            }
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
            VisualElement root = null;
            try { if (hint != null && hint.panel != null) root = hint.panel.visualTree; } catch { }
            if (root == null) root = Labels.FindLiveRoot();

            if (TryHarvestDonor(root)) return;
            if (TryHarvestDonor(Labels.FindLiveRoot())) return;

            // Fallback: a named, working FontAsset already loaded in memory (skip unnamed/icon/emoji assets).
            try
            {
                var assets = Resources.FindObjectsOfTypeAll<FontAsset>();
                var candidates = new List<FontAsset>();
                if (assets != null)
                {
                    foreach (var a in assets)
                    {
                        try
                        {
                            if (a == null || a.Pointer == IntPtr.Zero) continue;
                            string n = a.name ?? "";
                            if (n.Length == 0) continue; // unnamed font assets threw NRE in StyleFontDefinition
                            if (n.IndexOf("emoji", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                n.IndexOf("icon", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                            candidates.Add(a);
                        }
                        catch { }
                    }
                }
                // Prefer SDF / regular UI fonts before specialized display variants.
                candidates.Sort((x, y) => FontScore(y.name).CompareTo(FontScore(x.name)));
                foreach (var a in candidates)
                {
                    if (ValidateAsset(a))
                    {
                        s_asset = a;
                        s_font = null;
                        if (!s_loggedFallback)
                        {
                            s_loggedFallback = true;
                            Plugin.L.LogInfo($"[ui-font] using validated FontAsset fallback '{a.name}'");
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
                    foreach (var f in fonts)
                    {
                        try
                        {
                            if (f == null || f.Pointer == IntPtr.Zero || string.IsNullOrEmpty(f.name)) continue;
                            s_font = f;
                            s_asset = null;
                                if (!s_loggedFallback)
                            {
                                s_loggedFallback = true;
                                Plugin.L.LogInfo($"[ui-font] using Font fallback '{f.name}'");
                            }
                            return;
                        }
                        catch { s_font = null; }
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("[ui-font] Font fallback search failed: " + e.Message);
            }
        }

        static int FontScore(string n)
        {
            if (string.IsNullOrEmpty(n)) return 0;
            if (n.IndexOf("ABCSocial", StringComparison.OrdinalIgnoreCase) >= 0) return 100;
            if (n.IndexOf("SDF", StringComparison.OrdinalIgnoreCase) >= 0) return 80;
            if (n.IndexOf("Noto", StringComparison.OrdinalIgnoreCase) >= 0) return 60;
            return 10;
        }

        static bool ValidateAsset(FontAsset a)
        {
            Label probe = null;
            try
            {
                probe = new Label("Aa学院0");
                probe.style.unityFontDefinition = new StyleFontDefinition(a);
                probe.text = "Aa学院0";
                return true;
            }
            catch { return false; }
            finally
            {
                try { probe?.RemoveFromHierarchy(); } catch { }
            }
        }

        static bool TryHarvestDonor(VisualElement root)
        {
            if (root == null) return false;
            Label bestCjk = null, bestAny = null;
            FindDonor(root, 0, ref bestCjk, ref bestAny);
            foreach (var donor in new[] { bestCjk, bestAny })
            {
                if (donor == null) continue;
                try
                {
                    var rs = donor.resolvedStyle;
                    var fd = rs.unityFontDefinition;
                    var fa = fd.fontAsset;
                    var fnt = fd.font != null ? fd.font : rs.unityFont;
                    if (fa == null || fa.Pointer == IntPtr.Zero)
                    {
                        if (fnt == null || fnt.Pointer == IntPtr.Zero) continue;
                        fa = null;
                    }
                    // Validate assignment on this label directly before caching.
                    s_asset = fa;
                    s_font = fnt;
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
                    s_asset = null; s_font = null;
                    if (!s_loggedFallback)
                    {
                        s_loggedFallback = true;
                        Plugin.L.LogWarning("[ui-font] donor read failed: " + e.Message);
                    }
                }
            }
            return false;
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
                    if (!nm.StartsWith("fm27-", StringComparison.Ordinal))
                    {
                        string txt = lbl.text;
                        if (!string.IsNullOrWhiteSpace(txt) && txt.Length >= 2)
                        {
                            var rs = lbl.resolvedStyle;
                            var fa = rs.unityFontDefinition.fontAsset;
                            bool hasFont = (fa != null && fa.Pointer != IntPtr.Zero) ||
                                           (rs.unityFont != null && rs.unityFont.Pointer != IntPtr.Zero);
                            if (hasFont && rs.fontSize >= 8f)
                            {
                                bool hasCjk = false;
                                for (int i = 0; i < txt.Length; i++)
                                {
                                    char c = txt[i];
                                    if (c >= '一' && c <= '鿿') { hasCjk = true; break; }
                                }
                                if (hasCjk && bestCjk == null) bestCjk = lbl;
                                else if (!hasCjk && bestAny == null) bestAny = lbl;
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
