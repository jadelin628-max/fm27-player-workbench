// UI Toolkit tooltip & scrollable detail window. Uses only UIElements + FM's own fonts,
// so it works with custom skins and renders Chinese natively without IMGUI font issues.
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace FM27GrowthOverlay
{
    internal static class DetailOverlay
    {
        static VisualElement s_tip;
        static VisualElement s_win;
        static VisualElement s_winBody;
        static Label s_winTitle;
        static int s_winPerson;
        static bool s_open;
        internal static bool IsWindowOpen => s_open;
        static float s_nextEnsure;

        static Color Hex(string h) => ColorUtility.TryParseHtmlString(h, out var c) ? c : Color.white;

        static void FillBox(VisualElement el, string bgHex, float radius = 6f, float borderWidth = 1f, string borderHex = "#2D3B4E")
        {
            el.style.backgroundColor = new StyleColor(Hex(bgHex));
            el.style.borderTopLeftRadius = new StyleLength(radius);
            el.style.borderTopRightRadius = new StyleLength(radius);
            el.style.borderBottomLeftRadius = new StyleLength(radius);
            el.style.borderBottomRightRadius = new StyleLength(radius);
            if (borderWidth > 0f)
            {
                el.style.borderTopWidth = new StyleFloat(borderWidth);
                el.style.borderRightWidth = new StyleFloat(borderWidth);
                el.style.borderBottomWidth = new StyleFloat(borderWidth);
                el.style.borderLeftWidth = new StyleFloat(borderWidth);
                var bc = new StyleColor(Hex(borderHex));
                el.style.borderTopColor = bc;
                el.style.borderRightColor = bc;
                el.style.borderBottomColor = bc;
                el.style.borderLeftColor = bc;
            }
        }

        static void Pad(VisualElement el, float l, float t, float r, float b)
        {
            el.style.paddingLeft = new StyleLength(l);
            el.style.paddingTop = new StyleLength(t);
            el.style.paddingRight = new StyleLength(r);
            el.style.paddingBottom = new StyleLength(b);
        }

        static void Margin(VisualElement el, float l, float t, float r, float b)
        {
            el.style.marginLeft = new StyleLength(l);
            el.style.marginTop = new StyleLength(t);
            el.style.marginRight = new StyleLength(r);
            el.style.marginBottom = new StyleLength(b);
        }

        static Label MakeLabel(string text, string colorHex, int size, bool wrap = true)
        {
            var l = new Label(text) { name = "fm27-growth-text" };
            l.pickingMode = PickingMode.Ignore;
            UiFont.Apply(l, size);
            l.style.color = new StyleColor(Hex(colorHex));
            l.style.fontSize = new StyleLength(size);
            l.style.whiteSpace = new StyleEnum<WhiteSpace>(wrap ? WhiteSpace.Normal : WhiteSpace.NoWrap);
            l.style.marginTop = new StyleLength(0f);
            l.style.marginBottom = new StyleLength(4f);
            l.style.marginLeft = new StyleLength(0f);
            l.style.marginRight = new StyleLength(0f);
            l.style.paddingLeft = new StyleLength(0f);
            l.style.paddingRight = new StyleLength(0f);
            l.style.paddingTop = new StyleLength(1f);
            l.style.paddingBottom = new StyleLength(1f);
            l.style.flexShrink = new StyleFloat(0f);
            return l;
        }

        static void FillLines(VisualElement container, List<ReportLine> lines)
        {
            container.Clear();
            foreach (var line in lines)
            {
                bool isSection = line.ColorHex == "#60A5FA";
                var l = MakeLabel(line.Text, line.ColorHex, line.FontSize, true);
                if (isSection) Margin(l, 0f, 8f, 0f, 4f);
                container.Add(l);
            }
        }

        internal static void ShowTooltip(PlayerSnapshot snap, VisualElement near, string kindFocus)
        {
            try
            {
                HideTooltip();
                if (snap == null || near == null || near.panel == null) return;
                var root = near.panel.visualTree;
                if (root == null) return;

                s_tip = new VisualElement { name = "fm27-growth-tooltip", pickingMode = PickingMode.Ignore };
                FillBox(s_tip, "#111923F0", 6f, 1f, "#3B82F6");
                Pad(s_tip, 10f, 8f, 10f, 6f);
                s_tip.style.position = new StyleEnum<Position>(Position.Absolute);
                s_tip.style.width = new StyleLength(600f);
                s_tip.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Column);

                var lines = DetailReport.BuildTooltip(snap, kindFocus);
                // Cap tooltip size so it never fills the screen
                if (lines.Count > 13) lines = lines.GetRange(0, 13);
                foreach (var l in lines)
                    s_tip.Add(MakeLabel(l.Text, l.ColorHex, l.FontSize, true));

                root.Add(s_tip);
                UiFont.ApplyAllIn(s_tip);
                PlaceNear(s_tip, root, near.worldBound);
            }
            catch (Exception e)
            {
                Labels.ReportError("tooltip", e);
                HideTooltip();
            }
        }

        static void PlaceNear(VisualElement popup, VisualElement root, Rect anchorWorld)
        {
            var rb = root.worldBound;
            float rootW = root.layout.width > 1f ? root.layout.width : rb.width;
            float rootH = root.layout.height > 1f ? root.layout.height : rb.height;
            float dx = anchorWorld.xMin - rb.xMin;
            float dy = anchorWorld.yMax + 6f - rb.yMin;
            float estW = 600f;
            float estH = 380f;
            float x = Mathf.Max(8f, Mathf.Min(dx, Mathf.Max(8f, rootW - estW - 12f)));
            float y = Mathf.Max(8f, dy);
            if (rootH > 100f && y + estH > rootH - 8f)
            {
                // try above the anchor instead
                float above = (anchorWorld.yMin - rb.yMin) - estH - 8f;
                y = above > 8f ? above : Mathf.Max(8f, rootH - estH - 12f);
            }
            popup.style.left = new StyleLength(x);
            popup.style.top = new StyleLength(y);
        }

        internal static void HideTooltip()
        {
            try { s_tip?.RemoveFromHierarchy(); } catch { }
            s_tip = null;
        }

        internal static void OpenWindow(PlayerSnapshot snap, int personId)
        {
            try
            {
                HideTooltip();
                s_open = true;
                s_winPerson = personId;
                EnsureWindow(snap);
            }
            catch (Exception e) { Labels.ReportError("detail-open", e); }
        }

        internal static void ToggleWindowForCurrent()
        {
            try
            {
                if (s_open) { CloseWindow(); return; }
                int person = Labels.MostRelevantPerson();
                if (person != 0 && Memory.TryGetSnapshot(person, out var s))
                    OpenWindow(s, person);
                else
                    Plugin.L.LogInfo($"[detail] F10 pressed: person={person} snapshot unavailable ({Memory.LastMissReason}); open a player profile page and retry in a few seconds.");
            }
            catch (Exception e) { Labels.ReportError("detail-toggle", e); }
        }

        internal static void CloseWindow()
        {
            s_open = false;
            try { s_win?.RemoveFromHierarchy(); } catch { }
            s_win = null;
            s_winBody = null;
            s_winTitle = null;
        }

        static void RebuildBody(PlayerSnapshot s)
        {
            if (s_winBody == null) return;
            string who = string.IsNullOrEmpty(s.PlayerName) ? $"球员（内存记录）" : s.PlayerName;
            if (!string.IsNullOrEmpty(s.ClubName)) who += " · " + s.ClubName;
            if (s_winTitle != null)
                s_winTitle.text = $"成长与属性分公式详情 v{Plugin.Version} — {who}   (CA {s.Ca} / PA {s.Pa})";
            FillLines(s_winBody, DetailReport.BuildWindow(s));
            UiFont.ApplyAllIn(s_win);
        }

        static void EnsureWindow(PlayerSnapshot snap)
        {
            var root = Labels.FindLiveRoot();
            if (root == null) return;

            if (s_win == null || s_win.panel == null)
            {
                s_win?.RemoveFromHierarchy();
                s_win = new VisualElement { name = "fm27-growth-window", pickingMode = PickingMode.Position };
                FillBox(s_win, "#101722F5", 8f, 1.5f, "#3B82F6");
                Pad(s_win, 12f, 10f, 12f, 10f);
                s_win.style.position = new StyleEnum<Position>(Position.Absolute);
                s_win.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Column);
                s_win.style.overflow = new StyleEnum<Overflow>(Overflow.Hidden);

                // Header bar
                var bar = new VisualElement { pickingMode = PickingMode.Ignore };
                bar.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Row);
                bar.style.alignItems = new StyleEnum<Align>(Align.Center);
                bar.style.justifyContent = new StyleEnum<Justify>(Justify.SpaceBetween);
                bar.style.marginBottom = new StyleLength(6f);

                s_winTitle = MakeLabel("成长与属性分公式详情", "#60A5FA", 15, false);
                s_winTitle.style.flexGrow = new StyleFloat(1f);
                bar.Add(s_winTitle);

                var refreshBtn = MakeLabel("[ 刷新数据 ]", "#93C5FD", 13, false);
                refreshBtn.pickingMode = PickingMode.Position;
                Margin(refreshBtn, 8f, 0f, 8f, 0f);
                refreshBtn.RegisterCallback<ClickEvent>(new Action<ClickEvent>(evt =>
                {
                    evt.StopPropagation();
                    if (s_winPerson != 0 && Memory.TryGetSnapshot(s_winPerson, out var s2)) RebuildBody(s2);
                }));
                bar.Add(refreshBtn);

                var closeBtn = MakeLabel("[ 关闭 F10 ]", "#F87171", 13, false);
                closeBtn.pickingMode = PickingMode.Position;
                closeBtn.RegisterCallback<ClickEvent>(new Action<ClickEvent>(evt =>
                {
                    evt.StopPropagation();
                    CloseWindow();
                }));
                bar.Add(closeBtn);
                s_win.Add(bar);

                var scroll = new ScrollView(ScrollViewMode.Vertical) { name = "fm27-growth-scroll" };
                scroll.style.flexGrow = new StyleFloat(1f);
                scroll.style.flexShrink = new StyleFloat(1f);
                s_winBody = scroll.contentContainer;
                s_winBody.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Column);
                s_win.Add(scroll);

                s_win.style.width = new StyleLength(880f);
                s_win.style.height = new StyleLength(780f);
            }

            // (Re)attach as the last child of the live UI root so it renders above FM panels
            s_win.RemoveFromHierarchy();
            root.Add(s_win);

            float rootW = root.layout.width > 1f ? root.layout.width : root.worldBound.width;
            float rootH = root.layout.height > 1f ? root.layout.height : root.worldBound.height;
            if (rootW < 100f) rootW = 1920f;
            if (rootH < 100f) rootH = 1080f;
            float w = Mathf.Min(880f, rootW - 80f);
            float h = Mathf.Min(800f, rootH - 80f);
            s_win.style.width = new StyleLength(w);
            s_win.style.height = new StyleLength(h);
            s_win.style.left = new StyleLength(Mathf.Max(10f, (rootW - w) * 0.5f));
            s_win.style.top = new StyleLength(Mathf.Max(10f, (rootH - h) * 0.5f));

            if (snap == null && s_winPerson != 0) Memory.TryGetSnapshot(s_winPerson, out snap);
            if (snap != null) RebuildBody(snap);
        }

        internal static void Tick()
        {
            float now = Time.realtimeSinceStartup;
            if (now < s_nextEnsure) return;
            s_nextEnsure = now + 0.25f;
            if (!s_open) return;
            try
            {
                var liveRoot = Labels.FindLiveRoot();
                if (s_win == null || s_win.panel == null)
                {
                    Memory.TryGetSnapshot(s_winPerson, out var s);
                    if (s != null) EnsureWindow(s);
                }
                else if (liveRoot != null && s_win.panel.visualTree != liveRoot)
                {
                    Memory.TryGetSnapshot(s_winPerson, out var s);
                    EnsureWindow(s);
                }
                else if (s_win.parent != null && s_win.parent.childCount > 0 && s_win.parent[s_win.parent.childCount - 1] != s_win)
                {
                    // Keep on top of subsequently drawn FM popups
                    var parent = s_win.parent;
                    s_win.RemoveFromHierarchy();
                    parent.Add(s_win);
                }
            }
            catch (Exception e) { Labels.ReportError("detail-tick", e); }
        }
    }
}
