using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using Base.Core;
using Base.Entities.Statuses;
using Base.UI;
using HarmonyLib;
using I2.Loc;
using PhoenixPoint.Common.Entities;
using PhoenixPoint.Common.Entities.Items;
using PhoenixPoint.Common.View.ViewControllers.Inventory;
using PhoenixPoint.Geoscape;
using PhoenixPoint.Geoscape.Entities;
using PhoenixPoint.Geoscape.Levels;
using PhoenixPoint.Geoscape.View;
using PhoenixPoint.Geoscape.View.ViewControllers.Inventory;
using PhoenixPoint.Tactical.Entities;
using PhoenixPoint.Tactical.Levels;
using PhoenixPoint.Tactical.View;
using PhoenixPoint.Tactical.View.ViewControllers.Inventory;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace Renderforge
{
    /// <summary>Wave C UI &amp; Geoscape verified performance patches:
    /// #3 UIObjectTrackersController / HealthbarUIActorElement,
    /// #7 GeoSiteVisualsController recruit refresh cache + MaterialPropertyBlock reuse,
    /// #8 4x Tooltip FadeInCrt rootCanvas layout rebuild skip + UIInventoryList.CreateFilterData fast path,
    /// #10 I2.Loc.ResourceManager.MyOnLevelWasLoaded additive UnloadUnusedAssets skip,
    /// #11 MistRendererSystem.MistFrameUpdate paused settle gate (off by default in PerfFixes.DefaultMask).</summary>
    internal static class PerfUiGeo
    {
        // Shared empty list for StorageListFilterDef / null-filter CreateFilterData calls.
        internal static readonly List<ItemDef> EmptyItemDefs = new List<ItemDef>(0);

        private const int MistSettleFrames = 32;

        // Generation bumped on Reset() to invalidate per-instance ConditionalWeakTable caches cleanly.
        private static int _resetGen;

        // Hit counters (cumulative across session so load-time I2 skips remain visible after OnLevelStart).
        private static long _trackerDedupHits;
        private static long _trackerSortCalls;
        private static long _hbLateFastExits;
        private static long _hbLateBitwiseRuns;
        private static long _hbVisSkips;
        private static long _geoRefreshSkips;
        private static long _geoMpbReuses;
        private static long _tooltipRootSkips;
        private static long _invFilterFastHits;
        private static long _i2AdditiveSkips;
        private static long _mistPausedSkips;

        // #3 UIObjectTrackersController.LateUpdate reusable sort scratch buffers (main-thread only).
        private static readonly List<RectTransform> _rectScratch = new List<RectTransform>(32);
        private static float[] _sortKeys;
        private static UIObjectTrackerHolder[] _sortItems;

        // #3 HealthbarUIActorElement cached reflection & compiled delegates (avoids UnityEngine.AnimationModule ref).
        private sealed class HealthbarVisState
        {
            internal UnityEngine.Object LastAnim;
            internal bool LastHidden;
            internal bool LastInstantHide;
            internal int Gen;
            internal bool Valid;
        }

        private static readonly ConditionalWeakTable<HealthbarUIActorElement, HealthbarVisState> _hbVisTable =
            new ConditionalWeakTable<HealthbarUIActorElement, HealthbarVisState>();

        private static readonly Func<HealthbarUIActorElement, int> _hbGetDirtyFlags;
        private static readonly Action<HealthbarUIActorElement> _hbClearDirtyFlags;
        private static readonly Action<HealthbarUIActorElement, bool> _hbUpdateHealth;
        private static readonly Action<HealthbarUIActorElement> _hbUpdateArmor;
        private static readonly Action<HealthbarUIActorElement> _hbUpdateStatuses;
        private static readonly Action<HealthbarUIActorElement> _hbUpdateBodyParts;
        private static readonly Action<HealthbarUIActorElement, TacticalFaction> _hbUpdateActionPoints;
        private static readonly Action<HealthbarUIActorElement> _hbUpdateCorruption;

        private static readonly Func<HealthbarUIActorElement, UnityEngine.Object> _hbGetAnimator;
        private static readonly Func<HealthbarUIActorElement, StatusStat> _hbGetHealthStat;
        private static readonly Func<HealthbarUIActorElement, TacticalActorBase> _hbGetTacActorBase;
        private static readonly Action<UnityEngine.Object, int, bool> _animSetBool;
        private static readonly int _animHashHidden;
        private static readonly int _animHashInstantHide;
        private static readonly bool _hbLateFullReady;
        private static readonly bool _hbVisReady;

        // #7 GeoSiteVisualsController cached state + shared MaterialPropertyBlock.
        private static readonly int _colorShaderId = Shader.PropertyToID("_Color");
        private static MaterialPropertyBlock _sharedRecruitMpb;

        private sealed class RecruitIconState
        {
            internal GeoHaven Haven;
            internal MeshRenderer IconRenderer;
            internal Material LastMaterial;
            internal Color LastColor;
            internal bool LastCorrupted;
            internal bool Applied;
            internal int Gen;
        }

        private static readonly ConditionalWeakTable<GeoSiteVisualsController, RecruitIconState> _recruitIconStates =
            new ConditionalWeakTable<GeoSiteVisualsController, RecruitIconState>();

        // #10 I2.Loc.ResourceManager cached mResourcesCache getter.
        private static readonly Func<I2.Loc.ResourceManager, Dictionary<string, UnityEngine.Object>> _i2GetResourcesCache;

        // #11 MistRendererSystem per-instance settle window.
        private sealed class MistSettleState
        {
            internal int SettleFrames = MistSettleFrames;
            internal int Gen;
        }

        private static readonly ConditionalWeakTable<MistRendererSystem, MistSettleState> _mistStates =
            new ConditionalWeakTable<MistRendererSystem, MistSettleState>();

        static PerfUiGeo()
        {
            try
            {
                Type hbType = typeof(HealthbarUIActorElement);
                ParameterExpression pInst = Expression.Parameter(hbType, "inst");

                FieldInfo dirtyField = AccessTools.Field(hbType, "_dirtyFlags");
                if (dirtyField != null)
                {
                    _hbGetDirtyFlags = Expression.Lambda<Func<HealthbarUIActorElement, int>>(
                        Expression.Convert(Expression.Field(pInst, dirtyField), typeof(int)),
                        pInst).Compile();
                    _hbClearDirtyFlags = Expression.Lambda<Action<HealthbarUIActorElement>>(
                        Expression.Assign(
                            Expression.Field(pInst, dirtyField),
                            Expression.Convert(Expression.Constant(0), dirtyField.FieldType)),
                        pInst).Compile();
                }

                MethodInfo mHealth = AccessTools.Method(hbType, "UpdateHealth", new[] { typeof(bool) });
                MethodInfo mArmor = AccessTools.Method(hbType, "UpdateArmor", Type.EmptyTypes);
                MethodInfo mStatuses = AccessTools.Method(hbType, "UpdateStatuses", Type.EmptyTypes);
                MethodInfo mBodyParts = AccessTools.Method(hbType, "UpdateBodyParts", Type.EmptyTypes);
                MethodInfo mAp = AccessTools.Method(hbType, "UpdateActionPoints", new[] { typeof(TacticalFaction) });
                MethodInfo mCorruption = AccessTools.Method(hbType, "UpdateCorruption", Type.EmptyTypes);

                if (mHealth != null && mArmor != null && mStatuses != null
                    && mBodyParts != null && mAp != null && mCorruption != null
                    && _hbGetDirtyFlags != null && _hbClearDirtyFlags != null)
                {
                    ParameterExpression pBool = Expression.Parameter(typeof(bool), "show");
                    ParameterExpression pFac = Expression.Parameter(typeof(TacticalFaction), "fac");
                    _hbUpdateHealth = Expression.Lambda<Action<HealthbarUIActorElement, bool>>(
                        Expression.Call(pInst, mHealth, pBool), pInst, pBool).Compile();
                    _hbUpdateArmor = Expression.Lambda<Action<HealthbarUIActorElement>>(
                        Expression.Call(pInst, mArmor), pInst).Compile();
                    _hbUpdateStatuses = Expression.Lambda<Action<HealthbarUIActorElement>>(
                        Expression.Call(pInst, mStatuses), pInst).Compile();
                    _hbUpdateBodyParts = Expression.Lambda<Action<HealthbarUIActorElement>>(
                        Expression.Call(pInst, mBodyParts), pInst).Compile();
                    _hbUpdateActionPoints = Expression.Lambda<Action<HealthbarUIActorElement, TacticalFaction>>(
                        Expression.Call(pInst, mAp, pFac), pInst, pFac).Compile();
                    _hbUpdateCorruption = Expression.Lambda<Action<HealthbarUIActorElement>>(
                        Expression.Call(pInst, mCorruption), pInst).Compile();
                    _hbLateFullReady = true;
                }

                FieldInfo animField = AccessTools.Field(hbType, "_animator");
                FieldInfo healthField = AccessTools.Field(hbType, "_healthStat");
                FieldInfo actorField = AccessTools.Field(hbType, "_tacActorBase");
                if (animField != null && healthField != null && actorField != null)
                {
                    Type animType = animField.FieldType;
                    MethodInfo mHash = AccessTools.Method(animType, "StringToHash", new[] { typeof(string) });
                    MethodInfo mSetBool = AccessTools.Method(animType, "SetBool", new[] { typeof(int), typeof(bool) });
                    if (mHash != null && mSetBool != null)
                    {
                        _animHashHidden = (int)mHash.Invoke(null, new object[] { "Hidden" });
                        _animHashInstantHide = (int)mHash.Invoke(null, new object[] { "InstantHide" });

                        _hbGetAnimator = Expression.Lambda<Func<HealthbarUIActorElement, UnityEngine.Object>>(
                            Expression.Convert(Expression.Field(pInst, animField), typeof(UnityEngine.Object)),
                            pInst).Compile();
                        _hbGetHealthStat = Expression.Lambda<Func<HealthbarUIActorElement, StatusStat>>(
                            Expression.Field(pInst, healthField), pInst).Compile();
                        _hbGetTacActorBase = Expression.Lambda<Func<HealthbarUIActorElement, TacticalActorBase>>(
                            Expression.Field(pInst, actorField), pInst).Compile();

                        ParameterExpression pAnimObj = Expression.Parameter(typeof(UnityEngine.Object), "anim");
                        ParameterExpression pId = Expression.Parameter(typeof(int), "id");
                        ParameterExpression pVal = Expression.Parameter(typeof(bool), "val");
                        _animSetBool = Expression.Lambda<Action<UnityEngine.Object, int, bool>>(
                            Expression.Call(Expression.Convert(pAnimObj, animType), mSetBool, pId, pVal),
                            pAnimObj, pId, pVal).Compile();
                        _hbVisReady = true;
                    }
                }

                FieldInfo i2CacheField = AccessTools.Field(typeof(I2.Loc.ResourceManager), "mResourcesCache");
                if (i2CacheField != null && i2CacheField.FieldType == typeof(Dictionary<string, UnityEngine.Object>))
                {
                    ParameterExpression pRm = Expression.Parameter(typeof(I2.Loc.ResourceManager), "rm");
                    _i2GetResourcesCache = Expression.Lambda<Func<I2.Loc.ResourceManager, Dictionary<string, UnityEngine.Object>>>(
                        Expression.Field(pRm, i2CacheField), pRm).Compile();
                }
            }
            catch (Exception)
            {
                // Graceful fallback: unready flags keep vanilla execution intact.
            }
        }

        internal static void Reset()
        {
            unchecked { _resetGen++; }
            _rectScratch.Clear();
            if (_sortItems != null)
            {
                Array.Clear(_sortItems, 0, _sortItems.Length);
                _sortItems = null;
            }
            _sortKeys = null;
            _sharedRecruitMpb = null;
        }

        internal static void AppendStats(StringBuilder sb)
        {
            if (sb == null) return;
            sb.Append(" ui[dedup=").Append(_trackerDedupHits)
              .Append(",sort=").Append(_trackerSortCalls)
              .Append(",hbFast=").Append(_hbLateFastExits)
              .Append(",hbBits=").Append(_hbLateBitwiseRuns)
              .Append(",hbVis=").Append(_hbVisSkips)
              .Append("] geo[refSkip=").Append(_geoRefreshSkips)
              .Append(",mpb=").Append(_geoMpbReuses)
              .Append("] tipInv[rootSkip=").Append(_tooltipRootSkips)
              .Append(",fltFast=").Append(_invFilterFastHits)
              .Append("] i2[addSkip=").Append(_i2AdditiveSkips)
              .Append("] mist[pauseSkip=").Append(_mistPausedSkips)
              .Append(']');
        }

        // ------------------------------------------------------------------
        // #3 UIObjectTrackersController + HealthbarUIActorElement
        // ------------------------------------------------------------------

        internal static void CountTrackerDedup() => _trackerDedupHits++;

        internal static void SortTrackerHolders(List<UIObjectTrackerHolder> holders, UIObjectTrackersController ctrl)
        {
            if (holders == null || holders.Count <= 1 || ctrl == null) return;

            Vector2 refRes = ctrl.CanvasReferenceResolution;
            if (!PerfFixes.IsOn(PerfFixes.BitUiTrackers))
            {
                SortTrackerHoldersVanilla(holders, refRes);
                return;
            }

            _trackerSortCalls++;
            int count = holders.Count;
            if (_sortKeys == null || _sortKeys.Length < count)
            {
                int cap = Math.Max(count, 32);
                _sortKeys = new float[cap];
                _sortItems = new UIObjectTrackerHolder[cap];
            }

            for (int i = 0; i < count; i++)
            {
                UIObjectTrackerHolder holder = holders[i];
                _sortItems[i] = holder;
                _sortKeys[i] = ComputeGuiMinY((Component)holder, refRes);
            }

            Array.Sort(_sortKeys, _sortItems, 0, count);
            for (int i = 0; i < count; i++)
            {
                holders[i] = _sortItems[i];
            }
            Array.Clear(_sortItems, 0, count);
        }

        // Kept separate so Roslyn never hoists the closure display class to SortTrackerHolders's entry.
        private static void SortTrackerHoldersVanilla(List<UIObjectTrackerHolder> holders, Vector2 refRes)
        {
            holders.Sort((UIObjectTrackerHolder lhs, UIObjectTrackerHolder rhs) =>
                Base.UnityUtil.GetGuiScreenBounds((Component)lhs, refRes).min.y.CompareTo(
                    Base.UnityUtil.GetGuiScreenBounds((Component)rhs, refRes).min.y));
        }

        private static float ComputeGuiMinY(Component comp, Vector2 referenceResolution)
        {
            if (comp == null) return 0f;
            _rectScratch.Clear();
            try
            {
                comp.GetComponentsInChildren(false, _rectScratch);
                int n = _rectScratch.Count;
                if (n == 0) return 0f;

                // Exact vanilla UnityUtil.GetGuiScreenBounds (UnityUtil.cs:565-577) Bounds math without RectTransform[] alloc.
                Bounds result = default(Bounds);
                Vector2 sizeDelta = _rectScratch[0].sizeDelta;
                Vector3 min = (result.max = _rectScratch[0].position - new Vector3(sizeDelta.x / 2f, sizeDelta.y / 2f, 0f));
                result.min = min;
                for (int i = 0; i < n; i++)
                {
                    RectTransform rt = _rectScratch[i];
                    sizeDelta = rt.sizeDelta;
                    sizeDelta.x *= (float)Screen.width / referenceResolution.x;
                    sizeDelta.y *= (float)Screen.height / referenceResolution.y;
                    Vector3 half = new Vector3(sizeDelta.x / 2f, sizeDelta.y / 2f, 0f);
                    result.Encapsulate(rt.position - half);
                    result.Encapsulate(rt.position + half);
                }
                return result.min.y;
            }
            finally
            {
                _rectScratch.Clear();
            }
        }

        internal static bool HandleHealthbarLateUpdate(HealthbarUIActorElement inst)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitUiTrackers) || _hbGetDirtyFlags == null)
                return true;

            int flags = _hbGetDirtyFlags(inst);
            if (flags == 0)
            {
                _hbLateFastExits++;
                return false;
            }

            if (!_hbLateFullReady)
                return true;

            _hbLateBitwiseRuns++;
            if ((flags & 1) != 0) _hbUpdateHealth(inst, true);
            if ((flags & 2) != 0) _hbUpdateArmor(inst);
            if ((flags & 4) != 0) _hbUpdateStatuses(inst);
            if ((flags & 8) != 0) _hbUpdateBodyParts(inst);
            if ((flags & 0x10) != 0) _hbUpdateActionPoints(inst, null);
            if ((flags & 0x20) != 0) _hbUpdateCorruption(inst);
            _hbClearDirtyFlags(inst);
            return false;
        }

        internal static void InvalidateHealthbarVis(HealthbarUIActorElement inst)
        {
            if (inst == null) return;
            HealthbarVisState state;
            if (_hbVisTable.TryGetValue(inst, out state))
                state.Valid = false;
        }

        internal static bool HandleHealthbarUpdateVisible(HealthbarUIActorElement inst, bool visible)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitUiTrackers) || !_hbVisReady)
            {
                InvalidateHealthbarVis(inst);
                return true;
            }

            UnityEngine.Object anim = _hbGetAnimator(inst);
            if (anim == null || !inst.gameObject.activeInHierarchy)
            {
                // Vanilla is a no-op when inactive/no animator; invalidate so reactivation always writes fresh bools.
                InvalidateHealthbarVis(inst);
                return false;
            }

            if (inst.HideWhenHealthIsZero)
            {
                StatusStat health = _hbGetHealthStat(inst);
                float val = health != null ? health.Value.EndValue : 0f;
                visible = visible && val > 0f;
            }

            bool hidden = !visible;
            TacticalActorBase tacActor = _hbGetTacActorBase(inst);
            bool instantHide = tacActor != null && (!tacActor.InPlay || !tacActor.IsRevealedToViewer);

            HealthbarVisState state = _hbVisTable.GetOrCreateValue(inst);
            if (state.Valid && state.Gen == _resetGen && ReferenceEquals(state.LastAnim, anim)
                && state.LastHidden == hidden && state.LastInstantHide == instantHide)
            {
                _hbVisSkips++;
                return false;
            }

            _animSetBool(anim, _animHashHidden, hidden);
            _animSetBool(anim, _animHashInstantHide, instantHide);
            state.LastAnim = anim;
            state.LastHidden = hidden;
            state.LastInstantHide = instantHide;
            state.Gen = _resetGen;
            state.Valid = true;
            return false;
        }

        // ------------------------------------------------------------------
        // #7 GeoSiteVisualsController
        // ------------------------------------------------------------------

        internal static bool HandleRefreshRecruitIconMaterial(
            GeoSiteVisualsController ctrl,
            ref TimeUnit lastRefresh)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitGeoSiteVisuals))
            {
                RecruitIconState prev;
                if (ctrl != null && _recruitIconStates.TryGetValue(ctrl, out prev))
                    prev.Applied = false;
                return true;
            }

            GeoSite site = ctrl.Site;
            GeoLevelController geoLevel = site.GeoLevel;
            lastRefresh = geoLevel.Timing.Now;
            if (!ctrl.RecruitAvailableIcon.activeInHierarchy)
            {
                RecruitIconState inactive;
                if (_recruitIconStates.TryGetValue(ctrl, out inactive))
                    inactive.Applied = false;
                _geoRefreshSkips++;
                return false;
            }

            RecruitIconState state = _recruitIconStates.GetOrCreateValue(ctrl);
            if (state.Gen != _resetGen)
            {
                state.Gen = _resetGen;
                state.Applied = false;
                state.Haven = null;
                state.IconRenderer = null;
                state.LastMaterial = null;
            }

            if (state.Haven == null)
                state.Haven = site.GetComponent<GeoHaven>();
            if (state.Haven == null)
            {
                _geoRefreshSkips++;
                return false;
            }

            if (state.IconRenderer == null)
                state.IconRenderer = ctrl.RecruitAvailableIcon.GetComponent<MeshRenderer>();
            MeshRenderer renderer = state.IconRenderer;
            if (renderer == null)
                return false;

            bool corrupted = state.Haven.RecruitCorruption > 0;
            Color color = corrupted ? geoLevel.CorruptedHorizonsSettings.CorruptionColor : default(Color);
            Material mat = renderer.sharedMaterial;

            if (state.Applied
                && state.LastCorrupted == corrupted
                && ReferenceEquals(state.LastMaterial, mat)
                && (!corrupted || (state.LastColor.r == color.r && state.LastColor.g == color.g
                                   && state.LastColor.b == color.b && state.LastColor.a == color.a)))
            {
                _geoRefreshSkips++;
                return false;
            }

            MaterialPropertyBlock mpb = null;
            if (corrupted)
            {
                if (_sharedRecruitMpb == null)
                    _sharedRecruitMpb = new MaterialPropertyBlock();
                else
                    _sharedRecruitMpb.Clear();

                _sharedRecruitMpb.SetColor(_colorShaderId, color);
                mpb = _sharedRecruitMpb;
                _geoMpbReuses++;
            }
            renderer.SetPropertyBlock(mpb);
            state.Applied = true;
            state.LastCorrupted = corrupted;
            state.LastMaterial = mat;
            state.LastColor = color;
            return false;
        }

        // ------------------------------------------------------------------
        // #8 Tooltips & UIInventoryList.CreateFilterData
        // ------------------------------------------------------------------

        internal static void MaybeRebuildRootCanvas(RectTransform rt)
        {
            if (PerfFixes.IsOn(PerfFixes.BitTooltipsInventory))
            {
                _tooltipRootSkips++;
                return;
            }
            LayoutRebuilder.ForceRebuildLayoutImmediate(rt);
        }

        internal static void CountInventoryFilterFastPath() => _invFilterFastHits++;

        internal static MethodInfo FindEnumeratorMoveNext(Type declaringType, string methodName)
        {
            MethodInfo method = AccessTools.Method(declaringType, methodName);
            if (method != null)
            {
                var attr = (IteratorStateMachineAttribute)Attribute.GetCustomAttribute(
                    method, typeof(IteratorStateMachineAttribute));
                if (attr != null && attr.StateMachineType != null)
                {
                    MethodInfo moveNext = AccessTools.Method(attr.StateMachineType, "MoveNext");
                    if (moveNext != null) return moveNext;
                }
            }

            string prefix = "<" + methodName + ">d__";
            Type[] nested = declaringType.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public);
            for (int i = 0; i < nested.Length; i++)
            {
                if (nested[i].Name.StartsWith(prefix, StringComparison.Ordinal))
                {
                    MethodInfo moveNext = AccessTools.Method(nested[i], "MoveNext");
                    if (moveNext != null) return moveNext;
                }
            }
            return null;
        }

        // ------------------------------------------------------------------
        // #10 I2.Loc.ResourceManager
        // ------------------------------------------------------------------

        internal static bool HandleI2OnLevelWasLoaded(LoadSceneMode mode)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitI2Unload) || mode != LoadSceneMode.Additive || _i2GetResourcesCache == null)
                return true;

            // Match ResourceManager.CleanResourceCache (ResourceManager.cs:151-155), skipping only Resources.UnloadUnusedAssets().
            I2.Loc.ResourceManager inst = I2.Loc.ResourceManager.pInstance;
            _i2GetResourcesCache(inst)?.Clear();
            inst.CancelInvoke();
            _i2AdditiveSkips++;
            LocalizationManager.UpdateSources();
            return false;
        }

        // ------------------------------------------------------------------
        // #11 MistRendererSystem
        // ------------------------------------------------------------------

        internal static void ResetMistSettle(MistRendererSystem mist)
        {
            if (mist == null) return;
            MistSettleState state = _mistStates.GetOrCreateValue(mist);
            state.Gen = _resetGen;
            state.SettleFrames = MistSettleFrames;
        }

        internal static bool HandleMistFrameUpdate(
            MistRendererSystem mist,
            GeoLevelController level,
            List<Vector4> mistCoordsToAdd,
            List<MistRepeller> repellersToUpdate)
        {
            MistSettleState state = _mistStates.GetOrCreateValue(mist);
            if (state.Gen != _resetGen)
            {
                state.Gen = _resetGen;
                state.SettleFrames = MistSettleFrames;
            }

            bool paused = level != null && level.Timing != null && level.Timing.Paused;
            bool hasPending = (mistCoordsToAdd != null && mistCoordsToAdd.Count > 0)
                           || (repellersToUpdate != null && repellersToUpdate.Count > 0);
            if (!paused || hasPending)
            {
                state.SettleFrames = MistSettleFrames;
                return true;
            }

            // Decrement even while bit is off because vanilla blits still run and converge the RT.
            if (state.SettleFrames > 0)
            {
                state.SettleFrames--;
                return true;
            }

            if (!PerfFixes.IsOn(PerfFixes.BitMistPaused))
                return true;

            _mistPausedSkips++;
            return false;
        }
    }

    // ======================================================================
    // Harmony Patches — #3 UIObjectTrackersController / ActionBar / Healthbar
    // ======================================================================

    [HarmonyPatch(typeof(UIObjectTrackersController), "AddTracker")]
    internal static class UIObjectTrackersController_AddTracker_Patch
    {
        static bool Prefix(
            UIObjectTracker tracker,
            List<UIObjectTracker> ____objectTrackers,
            List<UIObjectTracker> ____objectTrackersOutsideTheRootModule)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitUiTrackers) || tracker == null)
                return true;

            if ((____objectTrackers != null && ____objectTrackers.Contains(tracker))
                || (____objectTrackersOutsideTheRootModule != null && ____objectTrackersOutsideTheRootModule.Contains(tracker)))
            {
                PerfUiGeo.CountTrackerDedup();
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(UIObjectTrackersController), "LateUpdate")]
    internal static class UIObjectTrackersController_LateUpdate_Patch
    {
        private static readonly MethodInfo ListSortMethod = AccessTools.Method(
            typeof(List<UIObjectTrackerHolder>),
            "Sort",
            new[] { typeof(Comparison<UIObjectTrackerHolder>) });

        private static readonly MethodInfo SortHelperMethod = AccessTools.Method(
            typeof(PerfUiGeo),
            nameof(PerfUiGeo.SortTrackerHolders),
            new[] { typeof(List<UIObjectTrackerHolder>), typeof(UIObjectTrackersController) });

        private static bool IsLdloc(OpCode op)
        {
            return op == OpCodes.Ldloc_0 || op == OpCodes.Ldloc_1 || op == OpCodes.Ldloc_2
                || op == OpCodes.Ldloc_3 || op == OpCodes.Ldloc_S || op == OpCodes.Ldloc;
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            if (ListSortMethod == null || SortHelperMethod == null)
                return codes;

            for (int i = 3; i < codes.Count; i++)
            {
                if (codes[i].opcode == OpCodes.Callvirt
                    && Equals(codes[i].operand, ListSortMethod)
                    && codes[i - 1].opcode == OpCodes.Newobj
                    && codes[i - 2].opcode == OpCodes.Ldftn
                    && IsLdloc(codes[i - 3].opcode))
                {
                    var loadThis = new CodeInstruction(OpCodes.Ldarg_0);
                    loadThis.labels.AddRange(codes[i - 3].labels);
                    loadThis.blocks.AddRange(codes[i - 3].blocks);

                    var callSort = new CodeInstruction(OpCodes.Call, SortHelperMethod);
                    codes.RemoveRange(i - 3, 4);
                    codes.Insert(i - 3, loadThis);
                    codes.Insert(i - 2, callSort);
                    break;
                }
            }
            return codes;
        }
    }

    [HarmonyPatch(typeof(HealthbarUIActorElement), "LateUpdate")]
    internal static class HealthbarUIActorElement_LateUpdate_Patch
    {
        static bool Prefix(HealthbarUIActorElement __instance)
        {
            return PerfUiGeo.HandleHealthbarLateUpdate(__instance);
        }
    }

    [HarmonyPatch(typeof(HealthbarUIActorElement), "OnEnable")]
    internal static class HealthbarUIActorElement_OnEnable_Patch
    {
        static void Postfix(HealthbarUIActorElement __instance)
        {
            PerfUiGeo.InvalidateHealthbarVis(__instance);
        }
    }

    [HarmonyPatch(typeof(HealthbarUIActorElement), "UpdateVisible")]
    internal static class HealthbarUIActorElement_UpdateVisible_Patch
    {
        static bool Prefix(HealthbarUIActorElement __instance, bool visible)
        {
            return PerfUiGeo.HandleHealthbarUpdateVisible(__instance, visible);
        }
    }

    // ======================================================================
    // Harmony Patches — #7 GeoSiteVisualsController
    // ======================================================================

    [HarmonyPatch(typeof(GeoSiteVisualsController), "RefreshRecruitIconMaterial")]
    internal static class GeoSiteVisualsController_RefreshRecruitIconMaterial_Patch
    {
        static bool Prefix(GeoSiteVisualsController __instance, ref TimeUnit ____lastRecruitIconMaterialRefresh)
        {
            return PerfUiGeo.HandleRefreshRecruitIconMaterial(__instance, ref ____lastRecruitIconMaterialRefresh);
        }
    }

    // ======================================================================
    // Harmony Patches — #8 4x Tooltip FadeInCrt + UIInventoryList.CreateFilterData
    // ======================================================================

    [HarmonyPatch]
    internal static class Tooltips_FadeInCrt_Patch
    {
        private static readonly MethodInfo ForceRebuildMethod = AccessTools.Method(
            typeof(LayoutRebuilder), nameof(LayoutRebuilder.ForceRebuildLayoutImmediate), new[] { typeof(RectTransform) });

        private static readonly MethodInfo MaybeRebuildMethod = AccessTools.Method(
            typeof(PerfUiGeo), nameof(PerfUiGeo.MaybeRebuildRootCanvas), new[] { typeof(RectTransform) });

        private static readonly Type[] TooltipTypes =
        {
            typeof(UIInventoryTooltip),
            typeof(UIMutationTooltip),
            typeof(UIGeoItemTooltip),
            typeof(UITacItemTooltip)
        };

        private static List<MethodBase> ResolveTargets()
        {
            var list = new List<MethodBase>(TooltipTypes.Length);
            for (int i = 0; i < TooltipTypes.Length; i++)
            {
                MethodInfo mn = PerfUiGeo.FindEnumeratorMoveNext(TooltipTypes[i], "FadeInCrt");
                if (mn != null) list.Add(mn);
            }
            return list;
        }

        static bool Prepare()
        {
            return ForceRebuildMethod != null && MaybeRebuildMethod != null && ResolveTargets().Count > 0;
        }

        static IEnumerable<MethodBase> TargetMethods()
        {
            return ResolveTargets();
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            if (ForceRebuildMethod == null || MaybeRebuildMethod == null)
                return codes;

            // Replace ONLY the first ForceRebuildLayoutImmediate (rootCanvas); keep the second (RootLayoutGroup).
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode == OpCodes.Call && Equals(codes[i].operand, ForceRebuildMethod))
                {
                    codes[i].operand = MaybeRebuildMethod;
                    break;
                }
            }
            return codes;
        }
    }

    [HarmonyPatch(typeof(UIInventoryList), "CreateFilterData")]
    internal static class UIInventoryList_CreateFilterData_Patch
    {
        static bool Prefix(
            UIInventoryList __instance,
            ItemDef addedItem,
            ICommonItem removedItem,
            ref FilterData __result)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitTooltipsInventory))
                return true;

            InventoryListFilterDef filter = __instance.InventoryListFilter;
            if (filter != null && filter.GetType() != typeof(StorageListFilterDef))
                return true;

            PerfUiGeo.CountInventoryFilterFastPath();
            FilterData data = new FilterData
            {
                AddedItem = addedItem,
                CurrentItems = PerfUiGeo.EmptyItemDefs,
                LostHands = __instance.ActorHasLostHand ? 1 : 0,
                CurrentStorageUsed = __instance.GetTotalUsedStorage()
            };
            if (removedItem != null)
                data.RemovedItem = removedItem.ItemDef;
            __result = data;
            return false;
        }
    }

    // ======================================================================
    // Harmony Patches — #10 I2.Loc.ResourceManager.MyOnLevelWasLoaded
    // ======================================================================

    [HarmonyPatch(typeof(I2.Loc.ResourceManager), "MyOnLevelWasLoaded")]
    internal static class I2ResourceManager_MyOnLevelWasLoaded_Patch
    {
        static bool Prefix(LoadSceneMode mode) => PerfUiGeo.HandleI2OnLevelWasLoaded(mode);
    }

    // ======================================================================
    // Harmony Patches — #11 MistRendererSystem paused settle gate
    // ======================================================================

    [HarmonyPatch(typeof(MistRendererSystem), "MistFrameUpdate")]
    internal static class MistRendererSystem_MistFrameUpdate_Patch
    {
        static bool Prefix(
            MistRendererSystem __instance,
            GeoLevelController ____level,
            List<Vector4> ____mistCoordsToAdd,
            List<MistRepeller> ____repellersToUpdate)
        {
            return PerfUiGeo.HandleMistFrameUpdate(__instance, ____level, ____mistCoordsToAdd, ____repellersToUpdate);
        }
    }

    // CheckForNewGenerators and RepellerFrameUpdate run BEFORE MistFrameUpdate in FrameUpdate and clear their queues,
    // so reset the settle counter before they consume pending mutations.
    [HarmonyPatch(typeof(MistRendererSystem), "CheckForNewGenerators")]
    internal static class MistRendererSystem_CheckForNewGenerators_Patch
    {
        static void Prefix(MistRendererSystem __instance, List<Vector4> ____mistCoordsToAdd)
        {
            if (____mistCoordsToAdd != null && ____mistCoordsToAdd.Count > 0)
                PerfUiGeo.ResetMistSettle(__instance);
        }
    }

    [HarmonyPatch(typeof(MistRendererSystem), "RepellerFrameUpdate")]
    internal static class MistRendererSystem_RepellerFrameUpdate_Patch
    {
        static void Prefix(MistRendererSystem __instance, List<MistRepeller> ____repellersToUpdate)
        {
            if (____repellersToUpdate != null && ____repellersToUpdate.Count > 0)
                PerfUiGeo.ResetMistSettle(__instance);
        }
    }

    [HarmonyPatch]
    internal static class MistRendererSystem_Mutations_Patch
    {
        private static readonly string[] MutationMethods =
        {
            "SetupInitialResources",
            "UpdateMist",
            "AddHours",
            "ActivateMistGenerator",
            "DeactivateMistGenerator",
            "RegisterMistRepeller",
            "UnregisterMistRepeller",
            "OnMistRepellerUpdated",
            "ProcessInstanceData"
        };

        private static List<MethodBase> ResolveTargets()
        {
            var list = new List<MethodBase>(MutationMethods.Length);
            Type t = typeof(MistRendererSystem);
            for (int i = 0; i < MutationMethods.Length; i++)
            {
                MethodInfo m = AccessTools.Method(t, MutationMethods[i]);
                if (m != null) list.Add(m);
            }
            return list;
        }

        static bool Prepare() => ResolveTargets().Count > 0;

        static IEnumerable<MethodBase> TargetMethods() => ResolveTargets();

        static void Prefix(MistRendererSystem __instance)
        {
            PerfUiGeo.ResetMistSettle(__instance);
        }
    }

    [HarmonyPatch]
    internal static class MistRendererSystem_ProcessInstanceData_MoveNext_Patch
    {
        private static readonly MethodInfo TargetMoveNext =
            PerfUiGeo.FindEnumeratorMoveNext(typeof(MistRendererSystem), "ProcessInstanceData");

        private static readonly Func<object, MistRendererSystem> OwnerGetter = ResolveOwnerGetter(TargetMoveNext?.DeclaringType);

        private static Func<object, MistRendererSystem> ResolveOwnerGetter(Type smType)
        {
            if (smType == null) return null;
            FieldInfo[] fields = smType.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < fields.Length; i++)
            {
                if (fields[i].FieldType == typeof(MistRendererSystem))
                {
                    ParameterExpression pObj = Expression.Parameter(typeof(object), "sm");
                    return Expression.Lambda<Func<object, MistRendererSystem>>(
                        Expression.Field(Expression.Convert(pObj, smType), fields[i]),
                        pObj).Compile();
                }
            }
            return null;
        }

        static bool Prepare() => TargetMoveNext != null && OwnerGetter != null;

        static MethodBase TargetMethod() => TargetMoveNext;

        static void Postfix(object __instance)
        {
            if (__instance == null || OwnerGetter == null) return;
            MistRendererSystem owner = OwnerGetter(__instance);
            if (owner != null)
                PerfUiGeo.ResetMistSettle(owner);
        }
    }
}
