// UI Toolkit tooltip & detail window. Deliberately does NOT use Unity's ScrollView:
// FM27's custom UI Toolkit build throws a fatal NullReferenceException inside
// ScrollView.ReadSingleLineHeight() on mouse wheel, which closes the game via FM's native error dialog.
// Instead we use a plain clipped viewport + manual offset + wheel handler (fully stopped & caught)
// plus explicit page buttons. Every callback catches all exceptions so nothing escapes to FM's event loop.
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
        static VisualElement s_viewport;
        static Label s_winTitle;
        static Label s_pageLabel;
        static int s_winPerson;
        static int s_winLoadedPerson;
        static bool s_open;
        static float s_scrollY;
        static float s_estBodyH;
        static float s_tipHideAt;
        static float s_nextTick;
        internal static bool IsWindowOpen => s_open;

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
            var l = new Label(text) { name = "fm27-growth-text", pickingMode = PickingMode.Ignore };
            l.style.fontSize = new StyleLength(size);
            l.style.color = new StyleColor(Hex(colorHex));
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
            UiFont.Apply(l, size);
            return l;
        }

        static Label MakeButton(string text, string bgHex, string hoverBgHex, string fgHex, Action onClick)
        {
            var l = new Label(text) { name = "fm27-growth-btn", pickingMode = PickingMode.Position };
            l.style.fontSize = new StyleLength(12);
            l.style.color = new StyleColor(Hex(fgHex));
            l.style.whiteSpace = new StyleEnum<WhiteSpace>(WhiteSpace.NoWrap);
            l.style.flexShrink = new StyleFloat(0f);
            l.style.unityTextAlign = new StyleEnum<TextAnchor>(TextAnchor.MiddleLeft);
            Pad(l, 10f, 4f, 10f, 4f);
            Margin(l, 6f, 0f, 0f, 0f);
            FillBox(l, bgHex, 4f, 1f, "#475569");
            UiFont.Apply(l, 12f);
            l.style.color = new StyleColor(Hex(fgHex));

            l.RegisterCallback<PointerDownEvent>(new Action<PointerDownEvent>(evt =>
            {
                try
                {
                    if (evt.button != 0) return;
                    evt.StopPropagation();
                    evt.PreventDefault();
                    onClick?.Invoke();
                }
                catch (Exception e) { Labels.ReportError("win-btn", e); }
            }), TrickleDown.TrickleDown);

            l.RegisterCallback<MouseEnterEvent>(new Action<MouseEnterEvent>(_ =>
            {
                try { l.style.backgroundColor = new StyleColor(Hex(hoverBgHex)); } catch { }
            }));
            l.RegisterCallback<MouseLeaveEvent>(new Action<MouseLeaveEvent>(_ =>
            {
                try { l.style.backgroundColor = new StyleColor(Hex(bgHex)); } catch { }
            }));
            return l;
        }

        static void FillLines(VisualElement container, List<ReportLine> lines)
        {
            container.Clear();
            float est = 0f;
            foreach (var line in lines)
            {
                bool isSection = line.ColorHex == "#60A5FA" && line.FontSize >= 14;
                var l = MakeLabel(line.Text, line.ColorHex, line.FontSize, true);
                if (isSection) Margin(l, 0f, 10f, 0f, 4f);
                container.Add(l);
                est += line.FontSize * 1.55f + 7f + (isSection ? 10f : 0f);
            }
            s_estBodyH = est;
        }

        // ---- Tooltip (hover summary; stays up briefly after mouse leaves the label) ----
        internal static void OnLabelHover(PlayerSnapshot snap, VisualElement labelEl, string kindFocus)
        {
            s_tipHideAt = 0f;
            ShowTooltip(snap, labelEl, kindFocus);
        }

        internal static void OnLabelUnhover()
        {
            // Grace period so the tooltip does not vanish while the cursor moves toward it.
            if (s_tip != null) s_tipHideAt = Time.realtimeSinceStartup + 2.0f;
        }

        internal static void ShowTooltip(PlayerSnapshot snap, VisualElement near, string kindFocus)
        {
            try
            {
                HideTooltip();
                if (snap == null || near == null || near.panel == null) return;
                Labels.EnrichSnapshot(snap);
                var root = near.panel.visualTree;
                if (root == null) return;

                s_tip = new VisualElement { name = "fm27-growth-tooltip", pickingMode = PickingMode.Ignore };
                FillBox(s_tip, "#111923FA", 6f, 1f, "#3B82F6");
                Pad(s_tip, 12f, 9f, 12f, 8f);
                s_tip.style.position = new StyleEnum<Position>(Position.Absolute);
                s_tip.style.width = new StyleLength(560f);
                s_tip.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Column);

                var lines = DetailReport.BuildTooltip(snap, kindFocus);
                if (lines.Count > 14) lines = lines.GetRange(0, 14);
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
            float estW = 560f;
            float estH = 340f;
            float x = Mathf.Max(8f, Mathf.Min(dx, Mathf.Max(8f, rootW - estW - 12f)));
            float y = Mathf.Max(8f, dy);
            if (rootH > 100f && y + estH > rootH - 8f)
            {
                float above = (anchorWorld.yMin - rb.yMin) - estH - 8f;
                y = above > 8f ? above : Mathf.Max(8f, rootH - estH - 12f);
            }
            popup.style.left = new StyleLength(x);
            popup.style.top = new StyleLength(y);
        }

        internal static void HideTooltip()
        {
            s_tipHideAt = 0f;
            try { s_tip?.RemoveFromHierarchy(); } catch { }
            s_tip = null;
        }

        // ---- Detail window ----
        internal static void OpenWindow(PlayerSnapshot snap, int personId)
        {
            OpenForPerson(personId, snap);
        }

        internal static void OpenForPerson(int personId, PlayerSnapshot snap = null)
        {
            try
            {
                HideTooltip();
                bool samePlayer = s_open && s_winPerson == personId;
                s_open = true;
                s_winPerson = personId;
                if (!samePlayer)
                {
                    s_scrollY = 0f;
                    s_winLoadedPerson = 0;
                    EnsureWindow(snap);
                }
                else if (snap != null)
                {
                    RebuildBody(snap);
                }
                try { s_win?.BringToFront(); } catch { }
            }
            catch (Exception e) { Labels.ReportError("detail-open", e); }
        }

        internal static void ToggleWindowForCurrent()
        {
            try
            {
                if (s_open) { CloseWindow(); return; }
                int person = Labels.MostRelevantPerson();
                if (person != 0) OpenForPerson(person);
                else Plugin.L.LogInfo("[detail] F10 pressed: no player found on this screen yet (open a player's profile page).");
            }
            catch (Exception e) { Labels.ReportError("detail-toggle", e); }
        }

        internal static void CloseWindow()
        {
            s_open = false;
            s_winLoadedPerson = 0;
            try { s_win?.RemoveFromHierarchy(); } catch { }
            s_win = null;
            s_winBody = null;
            s_winTitle = null;
            s_pageLabel = null;
            s_viewport = null;
        }

        static void RebuildBody(PlayerSnapshot s)
        {
            if (s_winBody == null) return;
            Labels.EnrichSnapshot(s);
            s_winLoadedPerson = s_winPerson;
            string who = string.IsNullOrEmpty(s.PlayerName) ? "该球员" : s.PlayerName;
            if (!string.IsNullOrEmpty(s.ClubName)) who += "（" + s.ClubName + "）";
            if (s_winTitle != null)
                s_winTitle.text = $"球员成长与属性详解 — {who}   CA {s.Ca} · PA {s.Pa}";
            FillLines(s_winBody, DetailReport.BuildWindow(s));
            UiFont.ApplyAllIn(s_win);
            ApplyScroll(s_scrollY);
        }

        static void ApplyScroll(float newY)
        {
            float viewH = 600f, bodyH = s_estBodyH;
            try
            {
                if (s_viewport != null)
                {
                    float h = s_viewport.worldBound.height;
                    if (h < 10f) h = s_viewport.layout.height;
                    if (h >= 10f) viewH = h;
                }
                if (s_winBody != null)
                {
                    float bh = s_winBody.worldBound.height;
                    if (bh > 10f) bodyH = bh;
                }
            }
            catch { }
            float maxY = Mathf.Max(0f, bodyH - viewH + 10f);
            s_scrollY = Mathf.Max(0f, Mathf.Min(newY, maxY));
            if (s_winBody != null)
                s_winBody.style.top = new StyleLength(-s_scrollY);
            if (s_pageLabel != null)
            {
                float step = Mathf.Max(1f, ViewStep());
                int totalPages = Mathf.Max(1, Mathf.CeilToInt(bodyH / step));
                int curPage = Mathf.Min(totalPages, Mathf.FloorToInt(s_scrollY / step) + 1);
                s_pageLabel.text = $"第 {curPage}/{totalPages} 页";
            }
        }

        static void EnsureWindow(PlayerSnapshot snap)
        {
            var root = Labels.FindLiveRoot();
            if (root == null) return;

            if (s_win == null || s_win.panel == null)
            {
                s_win?.RemoveFromHierarchy();
                s_win = new VisualElement { name = "fm27-growth-window", pickingMode = PickingMode.Position };
                FillBox(s_win, "#101722FE", 8f, 1.5f, "#3B82F6");
                Pad(s_win, 14f, 10f, 14f, 10f);
                s_win.style.position = new StyleEnum<Position>(Position.Absolute);
                s_win.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Column);
                s_win.style.overflow = new StyleEnum<Overflow>(Overflow.Hidden);

                // Prevent clicks inside the window from reaching FM screens underneath (bubble phase only).
                s_win.RegisterCallback<PointerDownEvent>(new Action<PointerDownEvent>(evt =>
                {
                    try { evt.StopPropagation(); } catch { }
                }));

                // Manual mouse wheel scrolling (no ScrollView involved) + hard stop so FM never sees wheel here.
                s_win.RegisterCallback<WheelEvent>(new Action<WheelEvent>(evt =>
                {
                    try
                    {
                        ApplyScroll(s_scrollY + evt.delta.y * 28f);
                        evt.StopPropagation();
                        evt.PreventDefault();
                    }
                    catch (Exception e) { Labels.ReportError("win-wheel", e); }
                }));

                var bar = new VisualElement { pickingMode = PickingMode.Position };
                bar.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Row);
                bar.style.alignItems = new StyleEnum<Align>(Align.Center);
                bar.style.justifyContent = new StyleEnum<Justify>(Justify.SpaceBetween);
                bar.style.marginBottom = new StyleLength(6f);
                bar.style.flexShrink = new StyleFloat(0f);

                s_winTitle = MakeLabel("球员成长与属性详解", "#93C5FD", 14, false);
                s_winTitle.style.flexGrow = new StyleFloat(1f);
                s_winTitle.style.flexShrink = new StyleFloat(1f);
                s_winTitle.style.whiteSpace = new StyleEnum<WhiteSpace>(WhiteSpace.NoWrap);
                s_winTitle.style.overflow = new StyleEnum<Overflow>(Overflow.Hidden);
                bar.Add(s_winTitle);

                s_pageLabel = MakeLabel("", "#94A3B8", 11, false);
                s_pageLabel.style.marginRight = new StyleLength(4f);
                bar.Add(s_pageLabel);

                var btns = new VisualElement { pickingMode = PickingMode.Position };
                btns.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Row);
                btns.style.flexShrink = new StyleFloat(0f);
                btns.Add(MakeButton("刷新", "#1E293B", "#334155", "#93C5FD", () =>
                {
                    if (s_winPerson != 0 && Memory.TryGetSnapshot(s_winPerson, out var s2)) RebuildBody(s2);
                }));
                btns.Add(MakeButton("上一页", "#1E293B", "#334155", "#E2E8F0", () => ApplyScroll(s_scrollY - ViewStep())));
                btns.Add(MakeButton("下一页", "#1E293B", "#334155", "#E2E8F0", () => ApplyScroll(s_scrollY + ViewStep())));
                btns.Add(MakeButton("关闭 (Esc/F10)", "#7F1D1D", "#991B1B", "#FEE2E2", CloseWindow));
                bar.Add(btns);
                s_win.Add(bar);

                s_viewport = new VisualElement { name = "fm27-growth-viewport", pickingMode = PickingMode.Position };
                s_viewport.style.flexGrow = new StyleFloat(1f);
                s_viewport.style.flexShrink = new StyleFloat(1f);
                s_viewport.style.minHeight = new StyleLength(200f);
                s_viewport.style.overflow = new StyleEnum<Overflow>(Overflow.Hidden);
                s_viewport.style.position = new StyleEnum<Position>(Position.Relative);
                s_winBody = new VisualElement { name = "fm27-growth-content", pickingMode = PickingMode.Ignore };
                s_winBody.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Column);
                // Absolute + flexShrink=0 so Yoga never squashes content to viewport height;
                // left/right keep text wrapping at the viewport width.
                s_winBody.style.position = new StyleEnum<Position>(Position.Absolute);
                s_winBody.style.flexShrink = new StyleFloat(0f);
                s_winBody.style.flexGrow = new StyleFloat(0f);
                s_winBody.style.left = new StyleLength(0f);
                s_winBody.style.right = new StyleLength(0f);
                s_winBody.style.top = new StyleLength(0f);
                s_viewport.Add(s_winBody);
                s_win.Add(s_viewport);

                var foot = MakeLabel("提示：鼠标滚轮或点右上角「上一页 / 下一页」翻页；按 Esc 或 F10 关闭窗口。", "#94A3B8", 11, false);
                Margin(foot, 0f, 6f, 0f, 0f);
                s_win.Add(foot);
            }

            if (s_win.panel == null) root.Add(s_win);
            else if (s_win.panel.visualTree != root)
            {
                s_win.RemoveFromHierarchy();
                root.Add(s_win);
            }

            float rootW = root.layout.width > 1f ? root.layout.width : root.worldBound.width;
            float rootH = root.layout.height > 1f ? root.layout.height : root.worldBound.height;
            if (rootW < 100f) rootW = 1920f;
            if (rootH < 100f) rootH = 1080f;
            float w = Mathf.Min(860f, rootW - 80f);
            float h = Mathf.Min(780f, rootH - 80f);
            s_win.style.width = new StyleLength(w);
            s_win.style.height = new StyleLength(h);
            s_win.style.left = new StyleLength(Mathf.Max(10f, (rootW - w) * 0.5f));
            s_win.style.top = new StyleLength(Mathf.Max(10f, (rootH - h) * 0.5f));

            if (snap == null && s_winPerson != 0) Memory.TryGetSnapshot(s_winPerson, out snap);
            if (snap != null) RebuildBody(snap);
            else if (s_winBody != null)
            {
                s_winLoadedPerson = 0;
                FillLines(s_winBody, new List<ReportLine>
                {
                    new ReportLine("正在读取该球员的游戏内数据……读取成功后会自动显示在这里。", "#FBBF24", 14),
                    ReportLine.Muted("若几秒后仍未显示，请先点进该球员的「个人资料」主页再按 F10。"),
                });
            }
        }

        static float ViewStep()
        {
            try
            {
                float h = s_viewport != null ? s_viewport.worldBound.height : 0f;
                if (h > 100f) return h * 0.85f;
            }
            catch { }
            return 520f;
        }

        internal static void Tick()
        {
            float now = Time.realtimeSinceStartup;
            if (s_tip != null && s_tipHideAt > 0f && now >= s_tipHideAt)
                HideTooltip();

            if (now < s_nextTick) return;
            s_nextTick = now + 0.25f;
            if (!s_open) return;
            try
            {
                var liveRoot = Labels.FindLiveRoot();
                if (s_win == null || s_win.panel == null || (liveRoot != null && s_win.panel.visualTree != liveRoot))
                {
                    Memory.TryGetSnapshot(s_winPerson, out var s0);
                    EnsureWindow(s0);
                    return;
                }
                if (s_winLoadedPerson != s_winPerson && s_winPerson != 0 && Memory.TryGetSnapshot(s_winPerson, out var s))
                    RebuildBody(s);
            }
            catch (Exception e) { Labels.ReportError("detail-tick", e); }
        }
    }
}
