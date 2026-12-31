// UI injection adapted from fm27-ability-numbers (MIT License, Copyright (c) da3gal)
// — see LICENSE-ability-numbers-MIT.txt.
// Hooks only queue work while FM walks its element/binding trees; the queue is drained in Driver.Update/LateUpdate.
using System;
using System.Collections.Generic;
using FM.UI;
using HarmonyLib;
using Il2CppInterop.Runtime;
using SI.Bindable;
using SI.Bindable.Reference.Core;
using SI.Core;
using SI.Interop;
using SI.UI;
using UnityEngine;
using UnityEngine.UIElements;

namespace FM27GrowthOverlay
{
    [HarmonyPatch(typeof(FMStarRatingTemp))]
    static class StarPatches
    {
        [HarmonyPostfix, HarmonyPatch(nameof(FMStarRatingTemp.BindToData))]
        static void BindToData(FMStarRatingTemp __instance) => Labels.Mark(__instance, true, true, false, true);

        [HarmonyPostfix, HarmonyPatch(nameof(FMStarRatingTemp.UnbindFromData))]
        static void UnbindFromData(FMStarRatingTemp __instance) => Labels.Mark(__instance, true, false, false, false);

        [HarmonyPostfix, HarmonyPatch(nameof(FMStarRatingTemp.OnMinBindingValueChanged))]
        static void OnMin(FMStarRatingTemp __instance) => Labels.Mark(__instance, true, true, true, false);

        [HarmonyPostfix, HarmonyPatch(nameof(FMStarRatingTemp.OnMaxBindingValueChanged))]
        static void OnMax(FMStarRatingTemp __instance) => Labels.Mark(__instance, true, true, true, false);
    }

    [HarmonyPatch(typeof(BindingExpect))]
    static class ExpectPatches
    {
        [HarmonyPostfix, HarmonyPatch(nameof(BindingExpect.BindToData))]
        static void BindToData(BindingExpect __instance) => Labels.Mark(__instance, false, true, false, true);

        [HarmonyPostfix, HarmonyPatch(nameof(BindingExpect.UnbindFromData))]
        static void UnbindFromData(BindingExpect __instance) => Labels.Mark(__instance, false, false, false, false);
    }

    [HarmonyPatch(typeof(StreamedListView), nameof(StreamedListView.OnRebindItemInternal))]
    static class RebindPatch
    {
        [HarmonyPostfix]
        static void Postfix(VisualElement element) => Labels.MarkRow(element);
    }

    internal static class Labels
    {
        const uint PersonUID = 1145176065u;   // FM.UI.PersonReference.UID
        const uint RecordField = 0x64726566u; // "dref": DB table in the top byte, record id below
        const float ReaskEvery = 5f;
        const string StarCellPath = "starrating.minvalue", HeaderPath = "objectID";

        enum Mode { Stars, Header }

        sealed class Tracker
        {
            public VisualElement Source;
            public string Path;
            public Mode Mode;
            public VisualElement Anchor;
            public AbilityKind Kind;
            public int Person;
            public bool HasScope;
            public Bindings.Key ScopeKey;
            public Label Label;
            public string Text;
            public string ColorHex;
            public bool Inline;
        }

        struct Pending { public VisualElement Element; public bool IsStar, Bound, Reask, Rebind; }

        static readonly Dictionary<IntPtr, Tracker> s_trackers = new();
        static readonly Dictionary<IntPtr, Tracker> s_byLabel = new();
        static readonly HashSet<string> s_unclassified = new();
        static readonly HashSet<int> s_loggedMiss = new();
        static int s_lastPerson;
        static float s_nextDiag = 50f;
        static readonly Dictionary<ulong, IntPtr> s_scopeOwners = new();
        static readonly Dictionary<IntPtr, Pending> s_pending = new();
        static readonly Dictionary<IntPtr, VisualElement> s_pendingRows = new();
        static readonly List<string> s_names = new();
        static Bindings.ValueChangedCallback s_scopeCallback;
        static int s_seenReady, s_errorsLogged, s_windowErrors, s_debugLines;
        static long s_windowStart;
        static float s_nextReask, s_nextPrune;
        static bool s_cleanupPending, s_loggedFirstAttach, s_loggedDiag;
        static float s_firstTrackerAt;

        internal static bool Disabled;
        internal static bool DriverAlive;
        internal static bool SeenBind;

        static bool Active => DriverAlive && !Disabled;
        static Settings S => Plugin.S;
        internal static Bindings Bindings => SeenBind ? GameSubsystems.GetOptional<Bindings>() : null;

        internal static void Guard(string what, Action action)
        {
            try { action(); }
            catch (Exception e) { ReportError(what, e); }
        }

        internal static void ReportError(string what, Exception e)
        {
            if (s_errorsLogged++ < 10) Plugin.L.LogError($"[{what}] {e}");
            long now = Environment.TickCount64;
            if (now - s_windowStart > 60_000) { s_windowStart = now; s_windowErrors = 0; }
            if (++s_windowErrors >= 20 && !Disabled)
            {
                Disabled = true;
                s_cleanupPending = true;
                Plugin.L.LogError("FM27 Growth Overlay turned itself off after 20 errors in a minute. The game itself is unaffected. Check BepInEx/LogOutput.log.");
            }
        }

        internal static void CleanupIfDisabled()
        {
            if (!s_cleanupPending) return;
            s_cleanupPending = false;
            foreach (var t in s_trackers.Values) { try { t.Label?.RemoveFromHierarchy(); UnbindScope(t); } catch { } }
            s_trackers.Clear();
            s_byLabel.Clear();
            s_pending.Clear();
            s_pendingRows.Clear();
        }

        internal static void Enable()
        {
            Disabled = false;
            s_windowErrors = 0;
            s_errorsLogged = 0;
            Plugin.L.LogInfo("FM27 Growth Overlay re-enabled.");
        }

        internal static void Mark(VisualElement e, bool isStar, bool bound, bool reask, bool rebind)
        {
            if (!Active) return;
            try
            {
                SeenBind = true;
                var p = e.Pointer;
                if (s_pending.TryGetValue(p, out var old))
                {
                    rebind |= old.Rebind;
                    if (bound && old.Bound) reask |= old.Reask;
                }
                s_pending[p] = new Pending { Element = e, IsStar = isStar, Bound = bound, Reask = reask, Rebind = rebind };
            }
            catch (Exception ex) { ReportError("mark", ex); }
        }

        internal static void MarkRow(VisualElement row)
        {
            if (!Active || row == null || s_trackers.Count == 0) return;
            try { s_pendingRows[row.Pointer] = row; }
            catch (Exception e) { ReportError("mark-row", e); }
        }

        internal static void ProcessPending()
        {
            if (!Active) return;
            if (s_pendingRows.Count > 0)
            {
                var rows = new HashSet<IntPtr>(s_pendingRows.Keys);
                s_pendingRows.Clear();
                foreach (var t in s_trackers.Values)
                    if (HasAncestor(t.Anchor, rows)) Requeue(t, rebind: true);
            }
            if (s_pending.Count == 0) return;
            var work = new List<Pending>(s_pending.Values);
            s_pending.Clear();
            foreach (var w in work) Guard("refresh", () => Process(w));
        }

        static void Requeue(Tracker t, bool rebind = false)
        {
            var p = t.Source.Pointer;
            if (s_pending.TryGetValue(p, out var old)) { if (rebind && old.Bound) { old.Rebind = true; s_pending[p] = old; } return; }
            s_pending[p] = new Pending { Element = t.Source, IsStar = t.Source.TryCast<FMStarRatingTemp>() != null, Bound = true, Reask = true, Rebind = rebind };
        }

        static void Process(Pending w)
        {
            var e = w.Element;
            if (!w.Bound || e.WasCollected) { Release(e.Pointer); return; }
            if (s_trackers.TryGetValue(e.Pointer, out var known))
            {
                if (w.Rebind) { UnbindScope(known); known.Text = null; }
                Refresh(known, w.Reask || w.Rebind);
                return;
            }

            Tracker t;
            if (w.IsStar)
            {
                var star = e.TryCast<FMStarRatingTemp>();
                if (star == null || InStarCell(star)) return;
                var path = star.MinBinding;
                if (path == null || !path.IsValid()) path = star.MaxBinding;
                if (path == null || !path.IsValid()) return;
                t = new Tracker { Source = star, Path = path.Path, Mode = Mode.Stars, Anchor = star };
            }
            else
            {
                var expect = e.TryCast<BindingExpect>();
                if (expect == null) return;
                var param = InterestingParameter(expect);
                if (param == StarCellPath)
                {
                    var sw = SwitchChild(expect);
                    if (sw == null) return;
                    t = new Tracker { Source = expect, Path = StarCellPath, Mode = Mode.Stars, Anchor = sw, Inline = true };
                }
                else if (param == HeaderPath) t = new Tracker { Source = expect, Path = HeaderPath, Mode = Mode.Header, Anchor = expect.parent ?? expect };
                else return;
            }
            Refresh(t, true);
        }

        static string InterestingParameter(BindingExpect e)
        {
            var ps = e.Parameters;
            if (ps == null) return null;
            for (int i = 0, n = ps.Count; i < n && i < 4; i++)
            {
                var name = ps[i]?.name;
                if (name == "starrating") return StarCellPath;
                if (name == "objectID" && n == 1) return HeaderPath;
            }
            return null;
        }

        static bool InStarCell(FMStarRatingTemp star)
        {
            var p = star.parent;
            for (int i = 0; i < 3 && p != null; i++, p = p.parent)
            {
                var e = p.TryCast<BindingExpect>();
                if (e != null) return InterestingParameter(e) == StarCellPath;
            }
            return false;
        }

        static VisualElement SwitchChild(BindingExpect e)
        {
            for (int i = 0, n = e.childCount; i < n; i++)
            {
                var c = e[i];
                if (c?.TryCast<SwitchElement>() != null) return c;
            }
            return null;
        }

        static bool HasAncestor(VisualElement e, HashSet<IntPtr> set)
        {
            var p = e?.parent;
            for (int i = 0; i < 32 && p != null; i++, p = p.parent)
                if (set.Contains(p.Pointer)) return true;
            return false;
        }

        static void Refresh(Tracker t, bool reask)
        {
            var b = Bindings;
            if (b == null) return;
            bool isNew = !s_trackers.ContainsKey(t.Source.Pointer);
            if (!t.HasScope) BindScope(t);
            bool resolved = Resolve(b, t, out var kind, out var person);
            if (!resolved && t.HasScope)
            {
                UnbindScope(t);
                BindScope(t);
                resolved = Resolve(b, t, out kind, out person);
            }
            if (!resolved)
            {
                if (isNew) UnbindScope(t); else Release(t.Source.Pointer);
                return;
            }
            if (isNew) s_trackers[t.Source.Pointer] = t;

            bool same = t.Kind == kind && t.Person == person && t.Text != null;
            t.Kind = kind;
            t.Person = person;
            s_lastPerson = person;
            if (!same || reask)
            {
                t.ColorHex = null;
                if (Memory.TryGetSnapshot(person, out var snap))
                {
                    if (t.Mode == Mode.Header)
                    {
                        t.Text = Logic.FormatHeader(snap.Ca, snap.Pa, snap.Tier, snap.Score, snap.Growth, S.ShowScore.Value, snap.TransferValue);
                        t.ColorHex = snap.Growth != null ? Logic.GradeColorHex(snap.Growth.Grade) : null;
                    }
                    else if (kind == AbilityKind.Current)
                    {
                        t.Text = Logic.FormatCaStar(snap.Ca, snap.Tier);
                    }
                    else
                    {
                        t.Text = Logic.FormatPaStar(snap.Growth, snap.Tier);
                        t.ColorHex = snap.Growth != null ? Logic.GradeColorHex(snap.Growth.Grade) : null;
                    }
                    if (s_loggedMiss.Remove(person))
                        Plugin.L.LogInfo($"[track-ok] recovered person={person} text='{t.Text}' ({Memory.Status})");
                }
                else
                {
                    t.Text = null;
                    if (s_loggedMiss.Count < 40 && s_loggedMiss.Add(person))
                        Plugin.L.LogInfo($"[track-miss] person={person} mode={t.Mode} kind={kind} reason={Memory.LastMissReason}");
                }
            }
            EnsureLabel(t);
            Apply(t);

            if (S.Debug.Value && !same && s_debugLines++ < 300)
                Plugin.L.LogInfo($"track {t.Mode} {kind} person={person} text='{t.Text}' path={SafePath(b, t.ScopeKey)}");
        }

        static bool Resolve(Bindings b, Tracker t, out AbilityKind kind, out int person)
        {
            kind = AbilityKind.None;
            person = 0;
            if (!t.HasScope) return false;
            return Resolve(b, t.ScopeKey, t.Mode == Mode.Stars, out kind, out person, t.Path);
        }

        static void BindScope(Tracker t)
        {
            s_scopeCallback ??= DelegateSupport.ConvertDelegate<Bindings.ValueChangedCallback>(
                new Action<Bindings.Key, TypedValue>(OnScopeChanged));
            var path = new BindingPath(t.Path);
            var key = BindingUtils.BindWithinScopeIfValid(t.Source, ref path, t.Source, s_scopeCallback);
            if (!key.IsValid()) return;
            t.ScopeKey = key;
            t.HasScope = true;
            s_scopeOwners[key.m_key] = t.Source.Pointer;
        }

        static void UnbindScope(Tracker t)
        {
            if (!t.HasScope) return;
            t.HasScope = false;
            var key = t.ScopeKey;
            s_scopeOwners.Remove(key.m_key);
            BindingUtils.UnbindIfValid(ref key, s_scopeCallback);
        }

        static void OnScopeChanged(Bindings.Key key, TypedValue value)
        {
            if (!Active) return;
            try { if (s_scopeOwners.TryGetValue(key.m_key, out var p) && s_trackers.TryGetValue(p, out var t)) Requeue(t); }
            catch (Exception e) { ReportError("scope", e); }
        }

        static bool Resolve(Bindings b, Bindings.Key key, bool needKind, out AbilityKind kind, out int person, string tPath = null)
        {
            kind = AbilityKind.None;
            person = 0;
            s_names.Clear();
            if (!b.TryGetNode(ref key, out var node)) return false;
            for (int i = 0; i < 64 && node != null; i++)
            {
                var r = AsPerson(node.Value);
                if (r != null)
                {
                    if (needKind)
                    {
                        kind = Logic.Classify(s_names);
                        string dbg = null;
                        if (kind == AbilityKind.None)
                        {
                            // Fallbacks for skins that bind stars to short custom node names: check full debug path & bound path
                            dbg = SafePath(b, key);
                            var extra = new List<string>(s_names) { dbg, tPath };
                            kind = Logic.Classify(extra);
                        }
                        if (kind == AbilityKind.None)
                        {
                            string sig = SafePath(b, key) + "|" + string.Join(">", s_names);
                            if (s_unclassified.Add(sig) && s_unclassified.Count <= 40)
                                Plugin.L.LogInfo($"[ui-classify] unclassified star scope path='{SafePath(b, key)}' tPath='{tPath}' nodes=[{string.Join(", ", s_names)}]");
                            return false;
                        }
                    }
                    person = PersonId(r);
                    return person != 0;
                }
                s_names.Add(node.Name);
                var alias = node.Alias;
                if (!alias.IsValid()) node = node.Parent;
                else if (!b.TryGetNode(ref alias, out node)) return false;
            }
            return false;
        }

        static InteropReference AsPerson(TypedValue value)
        {
            if (value == null || value.IsNull) return null;
            var r = value.Get()?.TryCast<InteropReference>();
            return r != null && r.ID.ID == PersonUID ? r : null;
        }

        static int PersonId(InteropReference r) => r.TryGetProperty(RecordField, out var id) ? id & 0xFFFFFF : 0;

        internal static void Release(IntPtr sourcePtr)
        {
            if (!s_trackers.Remove(sourcePtr, out var t)) return;
            if (t.Label != null) { s_byLabel.Remove(t.Label.Pointer); t.Label.RemoveFromHierarchy(); }
            UnbindScope(t);
        }

        static void EnsureLabel(Tracker t)
        {
            string placement = t.Mode == Mode.Header ? "Flow" : S.Placement.Value;
            bool flow = placement == "Flow";
            VisualElement anchor = t.Anchor;
            if (flow)
                while (anchor.parent != null && anchor.parent.TryCast<SwitchElement>() != null) anchor = anchor.parent;
            var host = flow ? anchor.parent : anchor;
            if (host == null) return;
            if (flow && host.TryCast<IOwnsChildren>() != null) return;

            t.Label ??= CreateLabel(t.Mode);
            var l = t.Label;
            if (l.parent != null && l.parent.Pointer == host.Pointer && (!flow || host.IndexOf(l) == host.IndexOf(anchor) + 1)) return;

            l.RemoveFromHierarchy();
            if (flow) host.Insert(host.IndexOf(anchor) + 1, l); else host.Add(l);
            Place(l, placement, t.Mode);
            UiFont.Apply(l, t.Mode == Mode.Header ? 13f : 12f);
            if (flow)
            {
                // Narrow fixed-height star columns otherwise wrap the text or clip it past the cell edge.
                host.style.overflow = new StyleEnum<Overflow>(Overflow.Visible);
                host.style.flexWrap = new StyleEnum<Wrap>(Wrap.NoWrap);
            }
            if (flow && t.Inline)
            {
                host.style.flexDirection = new StyleEnum<FlexDirection>(FlexDirection.Row);
                host.style.alignItems = new StyleEnum<Align>(Align.Center);
            }
        }

        static Label CreateLabel(Mode mode)
        {
            var l = new Label { name = mode == Mode.Header ? "fm27-growth-header" : "fm27-growth-label" };
            l.pickingMode = PickingMode.Position;
            foreach (var c in Logic.SplitClasses(mode == Mode.Header ? S.HeaderClasses.Value : S.LabelClasses.Value)) l.AddToClassList(c);
            l.style.flexShrink = new StyleFloat(0f);
            l.style.whiteSpace = new StyleEnum<WhiteSpace>(WhiteSpace.NoWrap);
            l.style.unityTextAlign = new StyleEnum<TextAnchor>(TextAnchor.MiddleLeft);
            l.style.paddingLeft = new StyleLength(5f);
            l.style.paddingRight = new StyleLength(5f);
            l.style.paddingTop = new StyleLength(1f);
            l.style.paddingBottom = new StyleLength(1f);
            l.style.borderTopLeftRadius = new StyleLength(3f);
            l.style.borderTopRightRadius = new StyleLength(3f);
            l.style.borderBottomLeftRadius = new StyleLength(3f);
            l.style.borderBottomRightRadius = new StyleLength(3f);
            l.style.backgroundColor = new StyleColor(new Color(0.10f, 0.17f, 0.28f, 0.88f));
            l.style.color = new StyleColor(new Color(0.94f, 0.97f, 1f, 1f));
            UiFont.Apply(l, mode == Mode.Header ? 13f : 12f);
            l.style.display = new StyleEnum<DisplayStyle>(DisplayStyle.None);

            s_byLabel[l.Pointer] = null; // placeholder so key exists; filled on attach in Apply
            l.RegisterCallback<MouseEnterEvent>(new Action<MouseEnterEvent>(evt =>
            {
                try
                {
                    if (!S.HoverTooltip.Value) return;
                    if (s_byLabel.TryGetValue(l.Pointer, out var t) && t != null && Memory.TryGetSnapshot(t.Person, out var s))
                    {
                        EnrichSnapshot(s);
                        DetailOverlay.OnLabelHover(s, l, t.Mode == Mode.Header ? "header" : (t.Kind == AbilityKind.Current ? "ca" : "pa"));
                    }
                }
                catch (Exception e) { ReportError("label-hover", e); }
            }));
            l.RegisterCallback<MouseLeaveEvent>(new Action<MouseLeaveEvent>(_ =>
            {
                try { DetailOverlay.OnLabelUnhover(); } catch (Exception e) { ReportError("label-leave", e); }
            }));
            // Handle left-click on PointerDown in capture phase: FM list rows rebuild on PointerDown and would
            // otherwise destroy this label before ClickEvent ever fires (or navigate away).
            l.RegisterCallback<PointerDownEvent>(new Action<PointerDownEvent>(evt =>
            {
                if (evt.button != 0) return;
                try
                {
                    if (s_byLabel.TryGetValue(l.Pointer, out var t) && t != null && t.Person != 0)
                    {
                        evt.StopPropagation();
                        evt.PreventDefault();
                        DetailOverlay.OpenForPerson(t.Person);
                    }
                }
                catch (Exception e) { ReportError("label-pdown", e); }
            }), TrickleDown.TrickleDown);
            l.RegisterCallback<ClickEvent>(new Action<ClickEvent>(evt =>
            {
                try
                {
                    if (s_byLabel.TryGetValue(l.Pointer, out var t) && t != null && t.Person != 0)
                    {
                        DetailOverlay.OpenForPerson(t.Person);
                        evt.StopPropagation();
                    }
                }
                catch (Exception e) { ReportError("label-click", e); }
            }));
            return l;
        }

        static void Place(Label l, string placement, Mode mode)
        {
            var s = l.style;
            if (placement == "Flow")
            {
                s.position = new StyleEnum<Position>(Position.Relative);
                s.marginLeft = new StyleLength(mode == Mode.Header ? 8f : 4f);
                s.marginTop = new StyleLength(0f);
                return;
            }
            s.position = new StyleEnum<Position>(Position.Absolute);
            if (placement == "Right")
            {
                s.left = new StyleLength(Length.Percent(100f));
                s.top = new StyleLength(0f);
                s.marginLeft = new StyleLength(4f);
            }
            else
            {
                s.left = new StyleLength(0f);
                s.top = new StyleLength(Length.Percent(100f));
                s.marginLeft = new StyleLength(0f);
            }
        }

        static void Apply(Tracker t)
        {
            if (t.Label == null) return;
            s_byLabel[t.Label.Pointer] = t;
            bool show = !Disabled && S.Visible.Value && t.Text != null &&
                        (t.Mode == Mode.Header || (t.Kind == AbilityKind.Current ? S.ShowCurrentAbility.Value : S.ShowPotentialAbility.Value));
            if (show)
            {
                t.Label.text = t.Text;
                UiFont.Apply(t.Label, t.Mode == Mode.Header ? 13f : 12f);
                if (S.ColorByGrade.Value && t.ColorHex != null && ColorUtility.TryParseHtmlString(t.ColorHex, out var col))
                {
                    col.a = 1f;
                    t.Label.style.color = new StyleColor(col);
                }
                else
                    t.Label.style.color = new StyleColor(new Color(0.94f, 0.97f, 1f, 1f));
            }
            t.Label.style.display = new StyleEnum<DisplayStyle>(show ? DisplayStyle.Flex : DisplayStyle.None);
        }

        internal static void ApplyAll()
        {
            foreach (var t in s_trackers.Values) Apply(t);
        }

        internal static void ReapplyAll()
        {
            DetailOverlay.HideTooltip();
            foreach (var t in s_trackers.Values)
            {
                if (t.Label != null) s_byLabel.Remove(t.Label.Pointer);
                t.Label?.RemoveFromHierarchy();
                t.Label = null;
                t.Text = null;
                Requeue(t);
            }
        }

        internal static VisualElement FindLiveRoot()
        {
            foreach (var t in s_trackers.Values)
                if (t.Label?.panel != null && t.Label.panel.visualTree != null)
                    return t.Label.panel.visualTree;
            return null;
        }

        internal static int MostRelevantPerson()
        {
            foreach (var t in s_trackers.Values)
                if (t.Mode == Mode.Header && t.Label?.panel != null && t.Person != 0) return t.Person;
            foreach (var t in s_trackers.Values)
                if (t.Label?.panel != null && t.Person != 0) return t.Person;
            return s_lastPerson; // fallback: last player resolved from bindings even if label not yet attached
        }

        internal static void SlowTick(float now)
        {
            // Periodic structural summary by ability kind (helps verify CA labels specifically with custom skins)
            if (!s_loggedDiag && s_trackers.Count >= 1)
            {
                if (s_firstTrackerAt <= 0f) s_firstTrackerAt = now;
                else if (now - s_firstTrackerAt >= 12f)
                {
                    s_loggedDiag = true;
                    int ca = 0, caAtt = 0, pa = 0, paAtt = 0, hd = 0, hdAtt = 0;
                    var samplePaths = new List<string>();
                    foreach (var t in s_trackers.Values)
                    {
                        bool att = t.Label?.panel != null && t.Label.text.Length > 0;
                        if (t.Mode == Mode.Header) { hd++; if (att) hdAtt++; }
                        else if (t.Kind == AbilityKind.Current) { ca++; if (att) caAtt++; }
                        else if (t.Kind == AbilityKind.Potential) { pa++; if (att) paAtt++; }
                        if (samplePaths.Count < 8) samplePaths.Add($"{t.Mode}/{t.Kind}:text={(t.Text != null ? "y" : "n")}");
                    }
                    Plugin.L.LogInfo($"[ui-diag] CA={ca}(vis={caAtt}) PA={pa}(vis={paAtt}) Header={hd}(vis={hdAtt}) unclassifiedFails={s_unclassified.Count} | {string.Join("; ", samplePaths)}");
                }
            }
            if (!s_loggedFirstAttach && !Disabled && S.Visible.Value)
            {
                int att = 0;
                foreach (var t in s_trackers.Values) if (t.Label?.panel != null && t.Text != null) att++;
                if (att > 0)
                {
                    s_loggedFirstAttach = true;
                    Plugin.L.LogInfo($"[ui] Labels attached and visible on screen ({att}). {StatusSummary()}");
                }
            }
            if (now >= s_nextReask || s_seenReady != Memory.Ready)
            {
                s_seenReady = Memory.Ready;
                s_nextReask = now + ReaskEvery;
                foreach (var t in s_trackers.Values)
                    if (t.Label?.panel != null || t.Text == null) Requeue(t);
            }
            if (now >= s_nextDiag)
            {
                s_nextDiag = now + 45f;
                if (!Disabled && s_trackers.Count > 0)
                {
                    int ca = 0, caOk = 0, pa = 0, paOk = 0, hd = 0, hdOk = 0;
                    foreach (var t in s_trackers.Values)
                    {
                        bool ok = t.Text != null;
                        if (t.Mode == Mode.Header) { hd++; if (ok) hdOk++; }
                        else if (t.Kind == AbilityKind.Current) { ca++; if (ok) caOk++; }
                        else if (t.Kind == AbilityKind.Potential) { pa++; if (ok) paOk++; }
                    }
                    Plugin.L.LogInfo($"[ui-diag] text-ready CA={caOk}/{ca} PA={paOk}/{pa} Header={hdOk}/{hd} | {Memory.Status}");
                }
            }
            if (now >= s_nextPrune)
            {
                s_nextPrune = now + 10f;
                var dead = new List<IntPtr>();
                foreach (var (ptr, t) in s_trackers)
                    if (t.Source.WasCollected || t.Anchor.WasCollected) dead.Add(ptr);
                foreach (var ptr in dead) Release(ptr);
            }
        }

        internal static string StatusSummary()
        {
            int attached = 0;
            foreach (var t in s_trackers.Values) if (t.Label?.panel != null) attached++;
            return $"trackers={s_trackers.Count} attached={attached} disabled={Disabled} visible={S.Visible.Value} | {Memory.Status} | cache: {Memory.CacheNote}";
        }

        static string SafePath(Bindings b, Bindings.Key key)
        {
            try { return b?.GetPathDebug(ref key); } catch { return "?"; }
        }

        // Cache of player names read directly from the game's own on-screen labels (localized, no app cache needed).
        static readonly Dictionary<int, (string name, float at)> s_uiNames = new();

        internal static void EnrichSnapshot(PlayerSnapshot s)
        {
            if (s == null || s.PersonId == 0) return;
            try
            {
                if (s_uiNames.TryGetValue(s.PersonId, out var kv))
                {
                    if (Time.realtimeSinceStartup - kv.at < 120f && !string.IsNullOrEmpty(kv.name))
                    {
                        s.PlayerName = kv.name;
                        return;
                    }
                    s_uiNames.Remove(s.PersonId);
                }
            }
            catch { }

            foreach (var t in s_trackers.Values)
            {
                if (t.Person != s.PersonId || t.Anchor == null || t.Anchor.WasCollected) continue;
                if (TryFindUiPlayerName(t, out string name))
                {
                    s.PlayerName = name;
                    if (s_uiNames.Count > 2000) s_uiNames.Clear();
                    s_uiNames[s.PersonId] = (name, Time.realtimeSinceStartup);
                }
                break;
            }
        }

        static bool TryFindUiPlayerName(Tracker t, out string best)
        {
            best = "";
            float bestSize = 0f;
            var anc = t.Anchor;
            for (int up = 0; up < 5 && anc != null; up++, anc = anc.parent)
            {
                try { ScanNameLabels(anc, 0, ref best, ref bestSize); } catch { }
                if (bestSize >= 18f) break; // found a prominent name title, good enough
            }
            return !string.IsNullOrEmpty(best);
        }

        static void ScanNameLabels(VisualElement el, int depth, ref string best, ref float bestSize)
        {
            if (el == null || depth > 6) return;
            var lbl = el.TryCast<Label>();
            if (lbl != null)
            {
                string nm = lbl.name ?? "";
                if (!nm.StartsWith("fm27-", StringComparison.Ordinal))
                {
                    string txt = lbl.text;
                    if (IsLikelyNameText(txt))
                    {
                        float fs = 0f;
                        try { fs = lbl.resolvedStyle.fontSize; } catch { }
                        if (fs > bestSize) { bestSize = fs; best = txt.Trim(); }
                    }
                }
            }
            int n = 0;
            try { n = el.childCount; } catch { return; }
            for (int i = 0; i < n && bestSize < 18f; i++) ScanNameLabels(el[i], depth + 1, ref best, ref bestSize);
        }

        static bool IsLikelyNameText(string t)
        {
            if (string.IsNullOrWhiteSpace(t)) return false;
            t = t.Trim();
            if (t.Length < 2 || t.Length > 32) return false;
            if (t.Contains("ID") || t.Contains("档") || t.Contains("顶") || t.Contains("CA") || t.Contains("PA")) return false;
            if (t.Contains("€") || t.Contains("£") || t.Contains("%") || t.Contains("周") || t.Contains("年")) return false;
            bool hasAlphaOrCjk = false;
            foreach (char c in t)
            {
                if (char.IsLetter(c)) { hasAlphaOrCjk = true; continue; }
                if (char.IsDigit(c) || char.IsWhiteSpace(c) || c == '·' || c == '-' || c == '\'' || c == '.') continue;
                return false; // contains symbols/punctuation typical of stat badges
            }
            return hasAlphaOrCjk;
        }
    }
}
