using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Base;
using Base.AI;
using Base.AI.Defs;
using Base.Core;
using Base.Entities;
using Base.Levels;
using Base.Levels.Nav;
using Base.Levels.Nav.Tiled;
using Base.Utils;
using Base.Utils.Maths;
using HarmonyLib;
using PhoenixPoint.Common.Entities;
using PhoenixPoint.Common.Utils;
using PhoenixPoint.Tactical.AI;
using PhoenixPoint.Tactical.AI.Considerations;
using PhoenixPoint.Tactical.AI.TargetGenerators;
using PhoenixPoint.Tactical.Entities;
using PhoenixPoint.Tactical.Entities.Abilities;
using PhoenixPoint.Tactical.Entities.Equipments;
using PhoenixPoint.Tactical.Entities.Statuses;
using PhoenixPoint.Tactical.Entities.Weapons;
using PhoenixPoint.Tactical.Levels;
using PhoenixPoint.Tactical.Levels.Destruction;
using PhoenixPoint.Tactical.View;
using UnityEngine;

namespace Renderforge
{
    /// <summary>100%-deterministic AI-turn and combat-spike accelerators (gated on PerfFixes.BitAiBoost):
    /// 1. TacticalFactionVision.CheckVisibleLine + public 7-arg CheckVisibleLineBetweenActors: conservative range cull before cover/TargetDummy IK.
    /// 2. TiledNav.CalculatePath (Dst.IsNaN() flood): root-to-leaf memoized backtrace + GraphNode.RemoveLinkTarget zero-boxing loop.
    /// 3. AIFaction.EvaluateTargets: MonoMod-safe outer Prefix pre-resolving considerations &amp; curves via AnimationCurve.length (zero Keyframe[] allocs).
    /// 4. AIActorMovementZoneTargetGenerator.FillTargets: hoist stable DiscardEverySecondPosition sort + lazy zero-alloc HasCoversAround outside runsCount loop.
    /// 5. AISafePathConsideration.Evaluate + IsVisibleAlongPath: skip already-seeing enemies + same-frame enemy list reuse (no per-tile ToList).
    /// 6. DestructableBase.GetCollidersBounds + SupportStruct.Tick: reused List&lt;Collider&gt;, OverlapBoxNonAlloc, per-Tick bounds cache invalidated on destroy.</summary>
    internal static class PerfAiBoost
    {
        // ---------------------------------------------------------------------
        // Stats (verified live via PerfStatus)
        // ---------------------------------------------------------------------
        private static int _visionLineCulled;
        private static int _visionActorCulled;
        private static int _floodMemoRuns;
        private static int _floodMemoHits;
        private static int _removeLinkHits;
        private static int _evalTargetsRuns;
        private static int _evalCurvesSaved;
        private static int _moveZoneRuns;
        private static int _moveZoneCoverHits;
        private static int _safePathRuns;
        private static int _safePathEnemySkipped;
        private static int _supportTicks;
        private static int _supportBoundsHits;
        private static int _colliderBoundsHits;

        internal static void Reset()
        {
            // #2 TiledNav flood memo scratch is [ThreadStatic] and always cleared in finally; never mutate cross-thread.

            // #3 AIFaction.EvaluateTargets scratch (keep compiled delegates bound so live coroutines never NRE).
            _evalScratchTable = new ConditionalWeakTable<AIFaction, EvalScratch>();

            // #4 AIActorMovementZoneTargetGenerator pooled lists
            _moveTargetPool.Clear();

            // #5 AISafePathConsideration reusable enemy scratch
            _safePathEnemiesScratch.Clear();

            // #6 DestructableBase + SupportStruct scratch & cache
            _colliderScratch.Clear();
            _inCollidersBounds = false;
            Array.Clear(_supportOverlapBuf, 0, _supportOverlapBuf.Length);
            _supportTransformSet.Clear();
            _supportActorsScratch.Clear();
            _supportNonDbColliders.Clear();
            _supportNodeCache.Clear();
            _inSupportTick = false;
        }

        internal static void AppendStats(StringBuilder sb)
        {
            sb.Append(" visCull=").Append(_visionLineCulled).Append('/').Append(_visionActorCulled)
              .Append(" flood=").Append(_floodMemoRuns).Append('/').Append(_floodMemoHits)
              .Append(" rmLink=").Append(_removeLinkHits)
              .Append(" aiEval=").Append(_evalTargetsRuns).Append('/').Append(_evalCurvesSaved)
              .Append(" mvZone=").Append(_moveZoneRuns).Append('/').Append(_moveZoneCoverHits)
              .Append(" safePath=").Append(_safePathRuns).Append('/').Append(_safePathEnemySkipped)
              .Append(" sup=").Append(_supportTicks).Append('/').Append(_supportBoundsHits).Append('/').Append(_colliderBoundsHits);
        }

        private static AccessTools.FieldRef<TObj, TField> CreateFieldRef<TObj, TField>(string fieldName)
        {
            FieldInfo fi = AccessTools.Field(typeof(TObj), fieldName);
            if (fi == null)
                return null;
            try { return AccessTools.FieldRefAccess<TObj, TField>(fi); }
            catch (Exception) { return null; }
        }

        private static AccessTools.FieldRef<TField> CreateStaticFieldRef<TField>(Type type, string fieldName)
        {
            FieldInfo fi = AccessTools.Field(type, fieldName);
            if (fi == null)
                return null;
            try { return AccessTools.StaticFieldRefAccess<TField>(fi); }
            catch (Exception) { return null; }
        }

        // =====================================================================
        // #1 TacticalFactionVision.CheckVisibleLine + CheckVisibleLineBetweenActors (public 7-arg)
        // =====================================================================
        private const float VisionCullEps = 0.05f;

        internal static bool CheckVisibleLinePrefix(
            TacticalActorBase fromActor,
            Vector3 fromActorPos,
            Vector3 dst,
            float basePerceptionRange,
            float rangeMultiplier,
            bool peek,
            ref bool __result)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitAiBoost))
                return true;
            // Only cull when peek + covers would actually run cover OverlapBox queries;
            // non-peek / non-cover actors already go straight to CastVisibilityLineCheck.
            if (!peek || fromActor == null)
                return true;
            TacticalPerception tp = fromActor.TacticalPerceptionBase as TacticalPerception;
            if (tp == null || !tp.UsesCovers)
                return true;

            float baseRange = basePerceptionRange;
            if (fromActor.IsFromViewerFaction)
            {
                baseRange = Mathf.Max(baseRange, TacticalNavigationComponent.ExtendRangeWithNavAgentRadius(1.45f, fromActor));
            }
            float effectiveRange = (fromActor is TacticalActor ta)
                ? ta.CharacterStats.GetPerception()
                : tp.TacticalPerceptionBaseDef.PerceptionRange;
            effectiveRange *= rangeMultiplier;
            effectiveRange = Mathf.Max(effectiveRange, baseRange);
            if (float.IsNaN(effectiveRange) || float.IsInfinity(effectiveRange))
                return true;

            Vector3 visionPointAt = tp.GetVisionPointAt(fromActorPos);
            float distSq = (dst - visionPointAt).sqrMagnitude;
            if (float.IsNaN(distSq))
                return true;

            if (effectiveRange < 0f)
            {
                __result = false;
                _visionLineCulled++;
                return false;
            }

            // Every CastVisibilityLineCheck origin is visionPointAt +/- u * VisionPeekDistance (|u| <= 1).
            float maxReach = effectiveRange + Mathf.Abs(tp.TacticalPerceptionDef.VisionPeekDistance) + VisionCullEps;
            if (distSq > maxReach * maxReach)
            {
                __result = false;
                _visionLineCulled++;
                return false;
            }
            return true;
        }

        internal static bool CheckVisibleLineBetweenActorsPrefix(
            TacticalActorBase fromActor,
            Vector3 fromActorPos,
            TacticalActorBase toActor,
            bool checkAllPoints,
            Vector3? otherPos,
            float rangeMultiplier,
            ref bool __result)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitAiBoost))
                return true;
            if (fromActor == null || toActor == null || fromActor == toActor || !fromActor.InPlay || !toActor.InPlay)
                return true;

            TacticalPerceptionBase fromPercep = fromActor.TacticalPerceptionBase;
            TacticalPerceptionBase toPercep = toActor.TacticalPerceptionBase;
            if (fromPercep == null || toPercep == null || toActor.TacticalLevel == null || toActor.TacticalLevel.LightsManager == null)
                return true;

            // Public 7-arg overload always passes basePerceptionRange = 0f -> CalculateMinPerceptionRange(toActor, 0f) == 0f.
            float nightVision = TacticalFactionVision.GetNightVisionValue(fromActor);
            float mult = rangeMultiplier * TacticalFactionVision.GetSizeAndStealthVisibilityMultiplier(toActor);
            mult *= Mathf.Max(toActor.TacticalLevel.LightsManager.GetIlluminationFactorFor(toActor), nightVision);

            float baseRange = 0f;
            if (fromActor.IsFromViewerFaction)
            {
                baseRange = Mathf.Max(0f, TacticalNavigationComponent.ExtendRangeWithNavAgentRadius(1.45f, fromActor));
            }
            float effectiveRange = (fromActor is TacticalActor fromTa)
                ? fromTa.CharacterStats.GetPerception()
                : fromPercep.TacticalPerceptionBaseDef.PerceptionRange;
            effectiveRange *= mult;
            effectiveRange = Mathf.Max(effectiveRange, baseRange);
            if (float.IsNaN(effectiveRange) || float.IsInfinity(effectiveRange))
                return true;

            Vector3 visionPointAt = fromPercep.GetVisionPointAt(fromActorPos);
            Vector3 dst = otherPos.HasValue ? toPercep.GetVisionPointAt(otherPos.Value) : toActor.VisionPoint;
            float distSq = (dst - visionPointAt).sqrMagnitude;
            if (float.IsNaN(distSq))
                return true;

            if (effectiveRange < 0f)
            {
                __result = false;
                _visionActorCulled++;
                return false;
            }

            TacticalPerception fromTp = fromPercep as TacticalPerception;
            float peekDist = (fromTp != null && fromTp.UsesCovers)
                ? Mathf.Abs(fromTp.TacticalPerceptionDef.VisionPeekDistance)
                : 0f;

            float aimMargin = 0f;
            if (checkAllPoints && toActor is TacticalActor)
            {
                // Generous conservative sphere around target vision point covering all idle/pose aim points (human..Scylla).
                Capsule cap = toPercep.GetCapsuleLocal();
                float toHeight = Mathf.Max(Mathf.Max(cap.p0.y, cap.p1.y) + cap.r, toPercep.VisionHeight);
                NavMeshNavigationComponent nav = toPercep.Navigation;
                float navRadius = (nav != null && nav.AgentNavSettings.AgentRadius > cap.r)
                    ? nav.AgentNavSettings.AgentRadius
                    : cap.r;
                aimMargin = toHeight + navRadius * 2f + 2.5f;
            }

            float maxReach = effectiveRange + peekDist + aimMargin + VisionCullEps;
            if (distSq > maxReach * maxReach)
            {
                __result = false;
                _visionActorCulled++;
                return false;
            }
            return true;
        }

        // =====================================================================
        // #2 TiledNav.CalculatePath (Dijkstra flood memo) + GraphNode.RemoveLinkTarget
        // =====================================================================
        private struct FloodMemo
        {
            public float Dist;
            public int Steps;
            public bool Valid;
        }

        private static bool _tiledNavInitDone;
        private static bool _tiledNavReady;
        private static Func<TiledNav, NodePathSourceData, NodePath> _tiledNavGetNodePath;
        private static readonly Pathfinder<GraphNode>.FloodConditionCallback _floodCondDelegate = FloodCondCallback;
        // [ThreadStatic] because MoveAbility runs TiledNav.CalculatePath on background Task.Factory.StartNew threads.
        [ThreadStatic] private static Dictionary<GraphNode, FloodMemo> _floodMemo;
        [ThreadStatic] private static List<GraphNode> _floodWalkScratch;
        [ThreadStatic] private static float _floodMaxLenSq;
        [ThreadStatic] private static bool _inFloodMemo;

        internal static bool InitTiledNavBridge()
        {
            if (_tiledNavInitDone)
                return _tiledNavReady;
            _tiledNavInitDone = true;

            MethodInfo miGetNodePath = AccessTools.Method(typeof(TiledNav), "GetNodePath", new[] { typeof(NodePathSourceData) });
            if (miGetNodePath != null)
            {
                try
                {
                    _tiledNavGetNodePath = (Func<TiledNav, NodePathSourceData, NodePath>)Delegate.CreateDelegate(
                        typeof(Func<TiledNav, NodePathSourceData, NodePath>), miGetNodePath);
                }
                catch (Exception)
                {
                    _tiledNavGetNodePath = null;
                }
            }
            _tiledNavReady = _tiledNavGetNodePath != null;
            return _tiledNavReady;
        }

        private static bool FloodCondCallback(GraphNode origin, GraphNode current, float distanceToStart)
        {
            return (origin.Center.SetY(0f) - current.Center.SetY(0f)).sqrMagnitude <= _floodMaxLenSq;
        }

        internal static bool TiledNavCalculatePathPrefix(TiledNav __instance, NavMeshPathRequest request)
        {
            // Only accelerate Dst.IsNaN() Dijkstra flood branch; leave A* / single-goal paths vanilla.
            if (!PerfFixes.IsOn(PerfFixes.BitAiBoost) || _inFloodMemo || request == null || !request.Dst.IsNaN() || _tiledNavGetNodePath == null)
                return true;
            if (__instance.IsUpdatingNavMesh())
                return true;

            NodeGraphBuilder nodeBuilder = __instance.GetNodeBuilder(request.NavAreas);
            if (nodeBuilder == null)
                return true;

            NodeGraph nodeGraph = nodeBuilder.NodeGraph;
            NodeAreas areas = new NodeAreas(request.NavAreas.GetBitMask());
            TiledNavObstacle tiledNavObstacle = request.Obstacle as TiledNavObstacle;
            NodeObstacle obstacleToIgnore = tiledNavObstacle != null ? tiledNavObstacle.NodeObstacle : null;
            float maxDistance = request.MaxPathLength * request.NavCostFactorFuncs.MaxCostFactorFunc(request.NavAreas);
            NodePathSourceData sourceData = new NodePathSourceData();
            sourceData.Set(nodeGraph, request.Src, areas, obstacleToIgnore, maxDistance, request.NavCostFactorFuncs);

            NodePath nodePath = _tiledNavGetNodePath(__instance, sourceData);
            request.Status = PathStatus.Invalid;
            if (nodePath == null)
            {
                request.SetContents(null);
                return false;
            }

            Dictionary<GraphNode, FloodMemo> floodMemo = _floodMemo;
            if (floodMemo == null)
            {
                floodMemo = new Dictionary<GraphNode, FloodMemo>(2048);
                _floodMemo = floodMemo;
            }
            List<GraphNode> walkScratch = _floodWalkScratch;
            if (walkScratch == null)
            {
                walkScratch = new List<GraphNode>(128);
                _floodWalkScratch = walkScratch;
            }

            _inFloodMemo = true;
            float prevMaxLenSq = _floodMaxLenSq;
            int localMemoHits = 0;
            try
            {
                _floodMaxLenSq = request.MaxPathLength * request.MaxPathLength;
                nodePath.FloodWhileConditionIsMet(_floodCondDelegate);

                List<FloodedPoint> floodedPoints = request.FloodedPoints;
                floodedPoints.Clear();

                Dictionary<GraphNode, Pathfinder<GraphNode>.NodeInfo> visited = nodePath.GetVisitedNodeInfos_Dijkstra();
                if (floodedPoints.Capacity < visited.Count)
                    floodedPoints.Capacity = visited.Count;

                GraphNode origin = nodePath.SourceData.Origin;
                NodeAreas srcAreas = nodePath.SourceData.Areas;
                NodeObstacle srcObstacle = nodePath.SourceData.ObstacleToIgnore;

                floodMemo.Clear();
                floodMemo[origin] = new FloodMemo { Dist = 0f, Steps = 1, Valid = true };
                Interlocked.Increment(ref _floodMemoRuns);

                foreach (KeyValuePair<GraphNode, Pathfinder<GraphNode>.NodeInfo> kv in visited)
                {
                    GraphNode key = kv.Key;
                    if (floodMemo.TryGetValue(key, out FloodMemo existing))
                    {
                        localMemoHits++;
                        if (existing.Valid)
                        {
                            floodedPoints.Add(new FloodedPoint
                            {
                                Point = key.Center,
                                DistanceToStart = existing.Dist
                            });
                        }
                        continue;
                    }

                    walkScratch.Clear();
                    Pathfinder<GraphNode>.NodeInfo cur = kv.Value;
                    float baseDist = 0f;
                    int baseSteps = 0;
                    bool valid = false;
                    bool cycleOverflow = false;

                    while (true)
                    {
                        GraphNode node = cur.Node;
                        if (floodMemo.TryGetValue(node, out FloodMemo ancestor))
                        {
                            localMemoHits++;
                            if (ancestor.Valid)
                            {
                                if (walkScratch.Count + ancestor.Steps > 4096)
                                {
                                    cycleOverflow = true;
                                }
                                else
                                {
                                    baseDist = ancestor.Dist;
                                    baseSteps = ancestor.Steps;
                                    valid = true;
                                    walkScratch.Add(node);
                                }
                            }
                            break;
                        }

                        walkScratch.Add(node);
                        if (walkScratch.Count > 4096)
                        {
                            cycleOverflow = true;
                            break;
                        }

                        if (node.Equals(origin))
                        {
                            baseDist = 0f;
                            baseSteps = 1;
                            valid = true;
                            break;
                        }

                        cur = cur.CameFromNodeInfo;
                        if (cur == null)
                        {
                            valid = false;
                            break;
                        }
                    }

                    if (cycleOverflow)
                    {
                        // Delegate to vanilla BacktracePath so it throws the exact vanilla diagnostic InvalidOperationException.
                        List<Pathfinder<GraphNode>.PathElement> errPath = new List<Pathfinder<GraphNode>.PathElement>(64);
                        nodePath.BacktracePath(key, errPath, true);
                        continue;
                    }

                    int walkCount = walkScratch.Count;
                    if (!valid)
                    {
                        for (int k = 0; k < walkCount; k++)
                        {
                            floodMemo[walkScratch[k]] = new FloodMemo { Dist = 0f, Steps = 0, Valid = false };
                        }
                        continue;
                    }

                    // Sum left-to-right from origin/memoized ancestor to leaf using exact GetDistance (NOT NodeInfo.DistanceToStart).
                    float dist = baseDist;
                    int steps = baseSteps;
                    for (int k = walkCount - 2; k >= 0; k--)
                    {
                        GraphNode prev = walkScratch[k + 1];
                        GraphNode curr = walkScratch[k];
                        float edgeDist = prev.GetDistance(curr, srcAreas, GraphNode.AreasType.Effective, srcObstacle);
                        dist = dist + edgeDist;
                        steps++;
                        floodMemo[curr] = new FloodMemo { Dist = dist, Steps = steps, Valid = true };
                    }

                    floodedPoints.Add(new FloodedPoint
                    {
                        Point = key.Center,
                        DistanceToStart = dist
                    });
                }

                // ReleaseNodePath(nodePath) — placed after loop to match vanilla (not called if cycle check throws).
                nodePath.RefCount--;
                return false;
            }
            finally
            {
                if (localMemoHits > 0)
                    Interlocked.Add(ref _floodMemoHits, localMemoHits);
                _floodMaxLenSq = prevMaxLenSq;
                floodMemo.Clear();
                walkScratch.Clear();
                _inFloodMemo = false;
            }
        }

        internal static bool GraphNodeRemoveLinkTargetPrefix(GraphNode __instance, NodeLink link, GraphNode node)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitAiBoost))
                return true;

            List<GraphNode.LinkTarget> links = __instance.Links;
            int count = links.Count;
            for (int i = 0; i < count; i++)
            {
                GraphNode.LinkTarget lt = links[i];
                if (ReferenceEquals(lt.Link, link) && ReferenceEquals(lt.Node, node))
                {
                    links.RemoveAt(i);
                    break;
                }
            }
            _removeLinkHits++;
            return false;
        }

        // =====================================================================
        // #3 AIFaction.EvaluateTargets (MonoMod-safe outer Prefix, zero MoveNext transpile)
        // =====================================================================
        private sealed class EvalScratch
        {
            public AIConsideration[] Considerations = new AIConsideration[8];
            public AnimationCurve[] Curves = new AnimationCurve[8];

            public void EnsureCapacity(int count)
            {
                if (Considerations.Length < count)
                {
                    Considerations = new AIConsideration[count];
                    Curves = new AnimationCurve[count];
                }
            }

            public void ClearUsed(int count)
            {
                if (count > 0)
                {
                    Array.Clear(Considerations, 0, count);
                    Array.Clear(Curves, 0, count);
                }
            }
        }

        private static bool _aiEvalInitDone;
        private static bool _aiEvalReady;
        private static AccessTools.FieldRef<AIFaction, LazyCache<AITargetGeneratorDef, AITargetGenerator>> _aiTargetGenCacheRef;
        private static AccessTools.FieldRef<AIFaction, LazyCache<AIConsiderationDef, AIConsideration>> _aiConsCacheRef;
        private static AccessTools.FieldRef<AIFaction, LazyCache<AIConsiderationCombinerDef, AIConsiderationCombiner>> _aiCombinerCacheRef;
        private static AccessTools.FieldRef<AIFaction, LazyCache<AIScoredTarget>> _aiScoredCacheRef;
        private static AccessTools.FieldRef<AIFaction, List<AIScoredTarget>> _aiCurEvalTargetsRef;
        private static AccessTools.FieldRef<AIFaction, List<AIScoredTarget>> _aiCurEvalScoredRef;
        private static AnimationCurve _aiDefaultCurve;
        private static MethodInfo _miGetActionScore;
        private static MethodInfo _miFilterTargets;
        private static Func<AIFaction, AIAction, IAIActor, object, float> _aiGetActionScore;
        private static Func<AIFaction, IList<AIScoredTarget>, float, float, float, int, List<AIScoredTarget>> _aiFilterTargets;
        private static ConditionalWeakTable<AIFaction, EvalScratch> _evalScratchTable = new ConditionalWeakTable<AIFaction, EvalScratch>();
        private static readonly ConditionalWeakTable<AIFaction, EvalScratch>.CreateValueCallback _createEvalScratch = CreateEvalScratch;

        private static EvalScratch CreateEvalScratch(AIFaction key) => new EvalScratch();

        internal static bool InitAiEvalBridge()
        {
            if (_aiEvalInitDone)
                return _aiEvalReady;
            _aiEvalInitDone = true;

            _aiTargetGenCacheRef = CreateFieldRef<AIFaction, LazyCache<AITargetGeneratorDef, AITargetGenerator>>("_targetGeneratorsCache");
            _aiConsCacheRef = CreateFieldRef<AIFaction, LazyCache<AIConsiderationDef, AIConsideration>>("_considerationsCache");
            _aiCombinerCacheRef = CreateFieldRef<AIFaction, LazyCache<AIConsiderationCombinerDef, AIConsiderationCombiner>>("_considerationCombinersCache");
            _aiScoredCacheRef = CreateFieldRef<AIFaction, LazyCache<AIScoredTarget>>("_scoredTargetsCache");
            _aiCurEvalTargetsRef = CreateFieldRef<AIFaction, List<AIScoredTarget>>("_currentEvalTargets");
            _aiCurEvalScoredRef = CreateFieldRef<AIFaction, List<AIScoredTarget>>("_currentEvalScoredTargets");
            _aiDefaultCurve = AccessTools.Field(typeof(AIFaction), "DefaultConsiderationCurve")?.GetValue(null) as AnimationCurve;
            _miGetActionScore = AccessTools.Method(typeof(AIFaction), "GetActionScore", new[] { typeof(AIAction), typeof(IAIActor), typeof(object) });
            _miFilterTargets = AccessTools.Method(typeof(AIFaction), "FilterTargets", new[] { typeof(IList<AIScoredTarget>), typeof(float), typeof(float), typeof(float), typeof(int) });

            _aiEvalReady = _aiTargetGenCacheRef != null
                && _aiConsCacheRef != null
                && _aiCombinerCacheRef != null
                && _aiScoredCacheRef != null
                && _aiCurEvalTargetsRef != null
                && _aiCurEvalScoredRef != null
                && _aiDefaultCurve != null
                && _miGetActionScore != null
                && _miFilterTargets != null;
            return _aiEvalReady;
        }

        private static bool EnsureAiEvalDelegates()
        {
            // Bound lazily after startup so Harmony detours (e.g. TFTV AIMovesPatches.FilterTargetsPatch) are in place.
            if (_aiGetActionScore == null && _miGetActionScore != null)
            {
                try
                {
                    _aiGetActionScore = (Func<AIFaction, AIAction, IAIActor, object, float>)Delegate.CreateDelegate(
                        typeof(Func<AIFaction, AIAction, IAIActor, object, float>), _miGetActionScore);
                }
                catch (Exception)
                {
                    _aiGetActionScore = null;
                }
            }
            if (_aiFilterTargets == null && _miFilterTargets != null)
            {
                try
                {
                    _aiFilterTargets = (Func<AIFaction, IList<AIScoredTarget>, float, float, float, int, List<AIScoredTarget>>)Delegate.CreateDelegate(
                        typeof(Func<AIFaction, IList<AIScoredTarget>, float, float, float, int, List<AIScoredTarget>>), _miFilterTargets);
                }
                catch (Exception)
                {
                    _aiFilterTargets = null;
                }
            }
            return _aiGetActionScore != null && _aiFilterTargets != null;
        }

        internal static bool AiFactionEvaluateTargetsPrefix(
            AIFaction __instance,
            AIAction action,
            IAIActor actor,
            object context,
            IList<AIScoredTarget> actionTargets,
            AIFaction.TargetEvaluatedHandler onTargetEvaluated,
            ref IEnumerator<NextUpdate> __result)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitAiBoost) || !_aiEvalReady || !EnsureAiEvalDelegates())
                return true;

            Func<AIFaction, AIAction, IAIActor, object, float> getActionScore = _aiGetActionScore;
            Func<AIFaction, IList<AIScoredTarget>, float, float, float, int, List<AIScoredTarget>> filterTargets = _aiFilterTargets;
            if (getActionScore == null || filterTargets == null)
                return true;

            _evalTargetsRuns++;
            __result = FastEvaluateTargets(__instance, action, actor, context, actionTargets, onTargetEvaluated, getActionScore, filterTargets);
            return false;
        }

        private static IEnumerator<NextUpdate> FastEvaluateTargets(
            AIFaction faction,
            AIAction action,
            IAIActor actor,
            object context,
            IList<AIScoredTarget> actionTargets,
            AIFaction.TargetEvaluatedHandler onTargetEvaluated,
            Func<AIFaction, AIAction, IAIActor, object, float> getActionScore,
            Func<AIFaction, IList<AIScoredTarget>, float, float, float, int, List<AIScoredTarget>> filterTargets)
        {
            float actionScore = getActionScore(faction, action, actor, context);
            if (actionScore < 0.0001f)
            {
                yield break;
            }

            LazyCache<AITargetGeneratorDef, AITargetGenerator> targetGenCache = _aiTargetGenCacheRef(faction);
            LazyCache<AIConsiderationDef, AIConsideration> consCache = _aiConsCacheRef(faction);
            LazyCache<AIConsiderationCombinerDef, AIConsiderationCombiner> combinerCache = _aiCombinerCacheRef(faction);
            LazyCache<AIScoredTarget> scoredCache = _aiScoredCacheRef(faction);
            List<AIScoredTarget> curTargets = _aiCurEvalTargetsRef(faction);
            List<AIScoredTarget> curScored = _aiCurEvalScoredRef(faction);
            AnimationCurve defaultCurve = _aiDefaultCurve;
            EvalScratch scratch = _evalScratchTable.GetValue(faction, _createEvalScratch);

            curScored.Clear();
            AITargetGenerator prevGenerator = null;
            AITargetEvaluation[] evaluations = action.ActionDef.Evaluations;
            int evalCount = evaluations.Length;
            int resolvedCount = 0;

            try
            {
                for (int ei = 0; ei < evalCount; ei++)
                {
                    AITargetEvaluation eval = evaluations[ei];
                    if (faction.TimeOff)
                    {
                        yield return faction.TimeYield();
                        faction.TimeRestart();
                    }

                    curTargets.Clear();
                    AITargetGenerator targetGenerator = targetGenCache.Get(eval.TargetGeneratorDef);
                    yield return TimingScheduler.CurrentScheduler.CurrentUpdateable.Timing.Call(
                        targetGenerator.FillTargets(faction, actor, context, prevGenerator, curScored, curTargets));

                    if (faction.TimeOff)
                    {
                        yield return faction.TimeYield();
                        faction.TimeRestart();
                    }

                    if (curTargets.Count == 0 && eval.FallbackTargetGeneratorDef != null)
                    {
                        targetGenerator = targetGenCache.Get(eval.FallbackTargetGeneratorDef);
                        yield return TimingScheduler.CurrentScheduler.CurrentUpdateable.Timing.Call(
                            targetGenerator.FillTargets(faction, actor, context, prevGenerator, curScored, curTargets));
                    }

                    if (faction.TimeOff)
                    {
                        yield return faction.TimeYield();
                        faction.TimeRestart();
                    }

                    prevGenerator = targetGenerator;
                    curScored.Clear();
                    AIConsiderationCombiner consCombiner = combinerCache.Get(action.ActionDef.ConsiderationCombinerDef);
                    AIAdjustedConsideration[] considerations = eval.Considerations;
                    int consCount = considerations.Length;

                    scratch.EnsureCapacity(consCount);
                    resolvedCount = consCount;
                    AIConsideration[] consArr = scratch.Considerations;
                    AnimationCurve[] curveArr = scratch.Curves;

                    for (int ci = 0; ci < consCount; ci++)
                    {
                        AIConsideration cons = consCache.Get(considerations[ci].Consideration);
                        consArr[ci] = cons;
                        cons.OnBeforeEvaluation(actor, curTargets);
                    }

                    // Resolve curves once per eval via zero-alloc AnimationCurve.length (< 2 uses DefaultConsiderationCurve).
                    for (int ci = 0; ci < consCount; ci++)
                    {
                        AnimationCurve curve = considerations[ci].ScoreCurve;
                        curveArr[ci] = (curve.length < 2) ? defaultCurve : curve;
                    }

                    int targetCount = curTargets.Count;
                    for (int ti = 0; ti < targetCount; ti++)
                    {
                        if (faction.TimeOff)
                        {
                            yield return faction.TimeYield();
                            faction.TimeRestart();
                        }

                        AIScoredTarget evalTarget = curTargets[ti];
                        IAITarget target = evalTarget.Target;
                        consCombiner.Reset();

                        for (int ci = 0; ci < consCount; ci++)
                        {
                            float rawScore = consArr[ci].Evaluate(actor, target, context);
                            if (float.IsNaN(rawScore) || rawScore < 0f || rawScore > 1f)
                            {
                                throw new InvalidOperationException(
                                    "Consideration " + considerations[ci].Consideration + " returned out of range score " + rawScore + " for actor " + actor + " target " + target);
                            }
                            float score = curveArr[ci].Evaluate(rawScore);
                            _evalCurvesSaved++;
                            consCombiner.AddScore(score);
                            if (consCombiner.CanEarlyExit())
                            {
                                break;
                            }
                        }

                        float combinedScore = consCombiner.GetCombinedScore();
                        if (onTargetEvaluated != null)
                            onTargetEvaluated(target, combinedScore);

                        if (combinedScore >= 0.0001f)
                        {
                            AIScoredTarget scored = scoredCache.New();
                            scored.Actor = actor;
                            scored.Action = action;
                            scored.Target = target;
                            scored.Score = evalTarget.Score * combinedScore;
                            curScored.Add(scored);
                        }

                        if (faction.TimeOff)
                        {
                            yield return faction.TimeYield();
                            faction.TimeRestart();
                        }
                    }

                    for (int ci = 0; ci < consCount; ci++)
                    {
                        consArr[ci].OnAfterEvaluation(actor, curTargets);
                    }

                    scratch.ClearUsed(resolvedCount);
                    resolvedCount = 0;

                    List<AIScoredTarget> filtered = filterTargets(
                        faction, curScored, eval.TopScoresToConsiderPerc, eval.MinNumberOfTargetsPerc, eval.MaxNumberOfTargetsPerc, eval.MinNumberOfTargets);
                    if (filtered != null)
                    {
                        curScored.Clear();
                        curScored.AddRange(filtered);
                    }
                }
            }
            finally
            {
                if (resolvedCount > 0)
                    scratch.ClearUsed(resolvedCount);
            }

            int finalCount = curScored.Count;
            for (int i = 0; i < finalCount; i++)
            {
                AIScoredTarget st = curScored[i];
                st.Score *= actionScore;
                actionTargets.Add(st);
            }
        }

        // =====================================================================
        // #4 AIActorMovementZoneTargetGenerator.FillTargets
        // =====================================================================
        private struct IndexedMoveTarget
        {
            public MoveAbilityTargetData Data;
            public int OrigIndex;
            public byte CoverState; // 0 = unknown, 1 = no cover, 2 = has cover
        }

        private sealed class IndexedMoveTargetComparer : IComparer<IndexedMoveTarget>
        {
            public int Compare(IndexedMoveTarget a, IndexedMoveTarget b)
            {
                int cmp = a.Data.Position.x.CompareTo(b.Data.Position.x);
                if (cmp != 0)
                    return cmp;
                cmp = a.Data.Position.z.CompareTo(b.Data.Position.z);
                if (cmp != 0)
                    return cmp;
                return a.OrigIndex.CompareTo(b.OrigIndex);
            }
        }

        private static readonly IndexedMoveTargetComparer _moveTargetComparer = new IndexedMoveTargetComparer();
        private static readonly List<List<IndexedMoveTarget>> _moveTargetPool = new List<List<IndexedMoveTarget>>(4);
        private static readonly AccessTools.FieldRef<AIActorMovementZoneTargetGenerator, IgnoredAbilityDisabledStatesFilter> _moveGenFilterRef =
            CreateFieldRef<AIActorMovementZoneTargetGenerator, IgnoredAbilityDisabledStatesFilter>("_ignoredDisabledStatesFilter");

        private static List<IndexedMoveTarget> RentMoveTargetList()
        {
            int last = _moveTargetPool.Count - 1;
            if (last >= 0)
            {
                List<IndexedMoveTarget> list = _moveTargetPool[last];
                _moveTargetPool.RemoveAt(last);
                return list;
            }
            return new List<IndexedMoveTarget>(256);
        }

        private static void ReturnMoveTargetList(List<IndexedMoveTarget> list)
        {
            list.Clear();
            if (_moveTargetPool.Count < 4)
                _moveTargetPool.Add(list);
        }

        private static bool FastHasCoversAround(TacticalActor actor, Vector3 pos)
        {
            TacticalMap map = actor.Map;
            float height = actor.TacticalPerception.Height;
            List<Vector3> dirs = TacticalMap.OrthogonalGridDirections;
            int dirCount = dirs.Count;
            for (int i = 0; i < dirCount; i++)
            {
                if (map.GetCoverInfoInDirection(pos, dirs[i], height).CoverType != CoverType.None)
                    return true;
            }
            return false;
        }

        private static float GetMinNormalizedZoneRange(TacticalActor actor)
        {
            float maxFrac = -1f;
            foreach (Equipment equipment in actor.Equipments.Equipments)
            {
                if (equipment.FractApToUse > maxFrac)
                    maxFrac = equipment.FractApToUse;
            }
            return 1f - maxFrac;
        }

        internal static bool MoveZoneFillTargetsPrefix(
            AIActorMovementZoneTargetGenerator __instance,
            AIFaction faction,
            IAIActor actor,
            object context,
            AITargetGenerator prevGen,
            IList<AIScoredTarget> prevGenTargets,
            IList<AIScoredTarget> targets,
            ref IEnumerator<NextUpdate> __result)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitAiBoost) || _moveGenFilterRef == null)
                return true;

            _moveZoneRuns++;
            __result = FastMoveZoneFillTargets(__instance, faction, actor, prevGen, prevGenTargets, targets);
            return false;
        }

        private static IEnumerator<NextUpdate> FastMoveZoneFillTargets(
            AIActorMovementZoneTargetGenerator gen,
            AIFaction faction,
            IAIActor actor,
            AITargetGenerator prevGen,
            IList<AIScoredTarget> prevGenTargets,
            IList<AIScoredTarget> targets)
        {
            AIActorMovementZoneTargetGeneratorDef def = gen.Def;
            TacticalActor tacActor = (TacticalActor)actor;
            IMoveAbility moveAbility;
            if (def.MoveAbilityDef != null)
            {
                TacticalAbility abilityWithDef = tacActor.GetAbilityWithDef<TacticalAbility>(def.MoveAbilityDef);
                if (abilityWithDef == null)
                    throw new InvalidOperationException(tacActor.name + " doesn't have " + def.MoveAbilityDef.name);
                moveAbility = abilityWithDef as IMoveAbility;
                if (moveAbility == null)
                    throw new InvalidOperationException(def.MoveAbilityDef.name + " is not an IMoveAbility");
            }
            else
            {
                moveAbility = tacActor.GetAbility<MoveAbility>();
            }

            if (!moveAbility.IsEnabled(_moveGenFilterRef(gen)))
                yield break;

            int runsCount = (prevGen == null) ? 1 : prevGenTargets.Count;
            IEnumerable<MoveAbilityTargetData> targetsData = null;
            if (prevGen != null)
            {
                float minWeaponCost = tacActor.MaxActionPoints;
                bool hasWeapon = false;
                for (int i = 0; i < runsCount; i++)
                {
                    AIScoredTarget scored = prevGenTargets[i];
                    if (scored != null && scored.Target != null)
                    {
                        TacAITarget tacPrev = scored.Target as TacAITarget;
                        Weapon weapon = tacPrev != null ? tacPrev.Equipment as Weapon : null;
                        if (weapon != null)
                        {
                            hasWeapon = true;
                            float predCost = weapon.DefaultShootAbility.PredictionActionPointCost;
                            if (predCost < minWeaponCost)
                                minWeaponCost = predCost;
                        }
                    }
                }
                if (!hasWeapon)
                {
                    targetsData = moveAbility.GetTargetsData();
                }
                else
                {
                    float remainingMove = tacActor.MaxMoveRange - minWeaponCost;
                    if (!(remainingMove >= 0f))
                        yield break;
                    float pathBudget = remainingMove - ((TacticalAbility)moveAbility).PredictionActionPointCost;
                    if (pathBudget >= 0f)
                    {
                        TacticalPathRequest aiPathRequest = tacActor.TacticalLevel.GetAiPathRequest(tacActor, pathBudget);
                        targetsData = moveAbility.GetTargetsData(aiPathRequest);
                    }
                }
            }
            else
            {
                targetsData = moveAbility.GetTargetsData();
            }

            float normalizedZoneRange = moveAbility.GetNormalizedZoneRange(def.ZoneRange);
            float maxMoveAndActRange = (!def.PositionsWithCoverOnly || !Utl.LesserThan(normalizedZoneRange, 1f, 0.01f))
                ? (moveAbility.MaxActionPointCost * normalizedZoneRange)
                : (moveAbility.MaxActionPointCost * GetMinNormalizedZoneRange(tacActor));

            if (runsCount <= 0)
                yield break;

            List<IndexedMoveTarget> materialized = RentMoveTargetList();
            try
            {
                if (targetsData != null)
                {
                    List<MoveAbilityTargetData> tdList = targetsData as List<MoveAbilityTargetData>;
                    if (tdList != null)
                    {
                        int tdCount = tdList.Count;
                        if (materialized.Capacity < tdCount)
                            materialized.Capacity = tdCount;
                        for (int k = 0; k < tdCount; k++)
                        {
                            materialized.Add(new IndexedMoveTarget { Data = tdList[k], OrigIndex = k, CoverState = 0 });
                        }
                    }
                    else
                    {
                        int idx = 0;
                        foreach (MoveAbilityTargetData td in targetsData)
                        {
                            materialized.Add(new IndexedMoveTarget { Data = td, OrigIndex = idx++, CoverState = 0 });
                        }
                    }
                }

                // Hoist DiscardEverySecondPosition sort ONCE outside runsCount (stable via OrigIndex tie-break -> identical to LINQ OrderBy/ThenBy).
                if (def.DiscardEverySecondPosition && materialized.Count > 0)
                {
                    if (materialized.Count > 1)
                        materialized.Sort(_moveTargetComparer);

                    // Keep only even indices (0, 2, 4, ...) in-place, matching vanilla count % 2 != 0 skip.
                    int writeIdx = 0;
                    int total = materialized.Count;
                    for (int k = 0; k < total; k += 2)
                    {
                        materialized[writeIdx++] = materialized[k];
                    }
                    if (writeIdx < total)
                        materialized.RemoveRange(writeIdx, total - writeIdx);
                }

                float moveAbilityCost = ((TacticalAbility)moveAbility).PredictionActionPointCost;
                bool hasMinDistance = def.MinValidMovementDistance > 0f;
                bool usePathDist = def.UsePathDistance;
                float minValidDist = def.MinValidMovementDistance;
                bool coverOnly = def.PositionsWithCoverOnly;
                bool includeSelf = def.IncludeSelfActorPosition;
                byte selfCoverState = 0; // 0 = unknown, 1 = no cover, 2 = has cover

                int matCount = materialized.Count;
                for (int i2 = 0; i2 < runsCount; i2++)
                {
                    AIScoredTarget prevScoredTarget = (prevGen != null) ? prevGenTargets[i2] : null;
                    if (prevScoredTarget != null && prevScoredTarget.Target != null)
                    {
                        Weapon weapon2 = ((TacAITarget)prevScoredTarget.Target).Equipment as Weapon;
                        if (weapon2 != null)
                        {
                            maxMoveAndActRange = tacActor.GetMaxMoveAndActRange(
                                weapon2.DefaultShootAbility, moveAbility, IgnoredAbilityDisabledStatesFilter.IgnoreNoValidTargetsAndEquipmentNotSelected);
                        }
                    }

                    Vector3 actorPos = tacActor.Pos;
                    for (int ti = 0; ti < matCount; ti++)
                    {
                        if (faction.TimeOff)
                        {
                            yield return faction.TimeYield();
                            faction.TimeRestart();
                            actorPos = tacActor.Pos;
                        }

                        IndexedMoveTarget entry = materialized[ti];
                        MoveAbilityTargetData target = entry.Data;
                        float effLen = moveAbilityCost > 0f ? moveAbilityCost : target.PathLength;
                        if (Utl.GreaterThan(effLen, maxMoveAndActRange, 0.01f))
                            continue;

                        if (hasMinDistance)
                        {
                            bool tooClose = usePathDist
                                ? Utl.GreaterThan(minValidDist, effLen)
                                : Utl.GreaterThan(minValidDist, (target.Position - actorPos).magnitude);
                            if (tooClose)
                                continue;
                        }

                        if (coverOnly)
                        {
                            byte cs = entry.CoverState;
                            if (cs == 0)
                            {
                                cs = FastHasCoversAround(tacActor, target.Position) ? (byte)2 : (byte)1;
                                entry.CoverState = cs;
                                materialized[ti] = entry;
                            }
                            else
                            {
                                _moveZoneCoverHits++;
                            }
                            if (cs != 2)
                                continue;
                        }

                        TacAITarget tacAITarget = new TacAITarget
                        {
                            Pos = target.Position,
                            PathLength = target.PathLength,
                            MoveAbility = moveAbility
                        };
                        AIScoredTarget item;
                        if (prevScoredTarget != null)
                        {
                            tacAITarget.MergeWith(prevScoredTarget.Target);
                            item = new AIScoredTarget
                            {
                                Target = tacAITarget,
                                Score = prevScoredTarget.Score
                            };
                        }
                        else
                        {
                            item = new AIScoredTarget
                            {
                                Target = tacAITarget,
                                Score = 1f
                            };
                        }
                        targets.Add(item);
                    }

                    if (includeSelf)
                    {
                        bool selfOk = true;
                        if (coverOnly)
                        {
                            if (selfCoverState == 0)
                                selfCoverState = FastHasCoversAround(tacActor, tacActor.Pos) ? (byte)2 : (byte)1;
                            else
                                _moveZoneCoverHits++;
                            selfOk = selfCoverState == 2;
                        }
                        if (selfOk)
                        {
                            TacAITarget tacAITarget2 = new TacAITarget
                            {
                                Pos = tacActor.Pos,
                                PathLength = 0f,
                                MoveAbility = moveAbility
                            };
                            AIScoredTarget item2;
                            if (prevScoredTarget != null)
                            {
                                tacAITarget2.MergeWith(prevScoredTarget.Target);
                                item2 = new AIScoredTarget
                                {
                                    Target = tacAITarget2,
                                    Score = prevScoredTarget.Score
                                };
                            }
                            else
                            {
                                item2 = new AIScoredTarget
                                {
                                    Target = tacAITarget2,
                                    Score = 1f
                                };
                            }
                            targets.Add(item2);
                        }
                    }
                }
            }
            finally
            {
                ReturnMoveTargetList(materialized);
            }
        }

        // =====================================================================
        // #5 AISafePathConsideration.Evaluate + IsVisibleAlongPath
        // =====================================================================
        private static readonly AccessTools.FieldRef<AISafePathConsideration, HashSet<TacticalActor>> _safePathSeenRef =
            CreateFieldRef<AISafePathConsideration, HashSet<TacticalActor>>("_enemiesThatCanSeeTheTarget");
        private static readonly List<TacticalActor> _safePathEnemiesScratch = new List<TacticalActor>(32);

        internal static bool SafePathEvaluatePrefix(
            AISafePathConsideration __instance,
            IAIActor actor,
            IAITarget target,
            ref float __result)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitAiBoost) || _safePathSeenRef == null)
                return true;

            TacticalActor tacticalActor = (TacticalActor)actor;
            TacAITarget tacAITarget = (TacAITarget)target;
            TacticalPathRequest aiPathRequest = tacticalActor.TacticalLevel.GetAiPathRequest(tacticalActor, tacticalActor.AIActor.MaxPathLength);
            aiPathRequest.Src = tacticalActor.Pos;
            aiPathRequest.Dst = tacAITarget.Pos;
            aiPathRequest.Calculate();
            if (aiPathRequest.Status != PathStatus.Complete)
            {
                __result = 0f;
                return false;
            }

            AISafePathConsiderationDef def = __instance.Def;
            ActorType enemyMask = tacticalActor.AIActor.GetEnemyMask(def.EnemyMask);
            _safePathEnemiesScratch.Clear();
            try
            {
                foreach (TacticalActorBase e in tacticalActor.TacticalFaction.AIBlackboard.GetEnemies(enemyMask))
                {
                    TacticalActor ta = e as TacticalActor;
                    if (ta != null)
                        _safePathEnemiesScratch.Add(ta);
                }

                HashSet<TacticalActor> seen = _safePathSeenRef(__instance);
                if (FastIsVisibleAlongPath(aiPathRequest, tacticalActor, _safePathEnemiesScratch, seen))
                {
                    int clamped = seen.Count.ClampHigh(def.MaxEnemies);
                    float score = 1f - (float)clamped / (float)def.MaxEnemies;
                    if (score < 0.0001f)
                    {
                        __result = score;
                        return false;
                    }
                    if (def.CheckOverwatch)
                    {
                        float owDmg = 0f;
                        foreach (TacticalActor item in seen)
                        {
                            if (item.Status.GetStatus<OverwatchStatus>() != null)
                            {
                                Weapon selectedWeapon = item.Equipments.SelectedWeapon;
                                if (selectedWeapon != null)
                                    owDmg += selectedWeapon.GetMaxDamage(tacticalActor, AttackType.Overwatch);
                            }
                        }
                        if (owDmg > 0f)
                        {
                            float health = tacticalActor.Health.Value;
                            float clampedDmg = owDmg.ClampHigh(health);
                            score *= 1f - clampedDmg / health;
                        }
                    }
                    __result = score;
                    return false;
                }

                __result = 1f;
                return false;
            }
            finally
            {
                _safePathEnemiesScratch.Clear();
            }
        }

        internal static bool SafePathIsVisibleAlongPathPrefix(
            PathRequest pathRequest,
            TacticalActor targetActor,
            List<TacticalActor> enemies,
            HashSet<TacticalActor> enemiesThatCanSeeTheTarget,
            ref bool __result)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitAiBoost))
                return true;

            __result = FastIsVisibleAlongPath(pathRequest, targetActor, enemies, enemiesThatCanSeeTheTarget);
            return false;
        }

        private static bool FastIsVisibleAlongPath(
            PathRequest pathRequest,
            TacticalActor targetActor,
            List<TacticalActor> enemies,
            HashSet<TacticalActor> enemiesThatCanSeeTheTarget)
        {
            _safePathRuns++;
            enemiesThatCanSeeTheTarget.Clear();
            int enemyCount = enemies.Count;
            if (enemyCount == 0)
                return false;

            List<PathNode> path = pathRequest.Path;
            int pathCount = path.Count;
            if (pathCount == 0)
                return false;

            float pathLength = path[pathCount - 1].CumulativeDistance;
            for (float distance = 0f; distance < pathLength; distance += 1f)
            {
                Vector3 pt = pathRequest.PointAtDistance(distance);
                if (CheckEnemiesAtPoint(enemies, enemyCount, targetActor, pt, enemiesThatCanSeeTheTarget))
                    return true;
            }

            Vector3 lastPt = path[pathCount - 1].Position;
            if (CheckEnemiesAtPoint(enemies, enemyCount, targetActor, lastPt, enemiesThatCanSeeTheTarget))
                return true;

            return enemiesThatCanSeeTheTarget.Count > 0;
        }

        private static bool CheckEnemiesAtPoint(
            List<TacticalActor> enemies,
            int enemyCount,
            TacticalActor targetActor,
            Vector3 point,
            HashSet<TacticalActor> enemiesThatCanSeeTheTarget)
        {
            for (int i = 0; i < enemyCount; i++)
            {
                TacticalActor enemy = enemies[i];
                if (enemiesThatCanSeeTheTarget.Contains(enemy))
                {
                    _safePathEnemySkipped++;
                    continue;
                }
                if (TacticalFactionVision.CheckVisibleLineBetweenActors(enemy, enemy.Pos, targetActor, false, point))
                {
                    enemiesThatCanSeeTheTarget.Add(enemy);
                    if (enemiesThatCanSeeTheTarget.Count == enemyCount)
                        return true;
                }
            }
            return false;
        }

        // =====================================================================
        // #6 DestructableBase.GetCollidersBounds + SupportStruct.Tick
        // =====================================================================
        private struct SupportNodeInfo
        {
            public DestructableBase Db;
            public bool HasDb;
            public Bounds Bounds;
            public bool HasBounds;
            public bool CanSupport;
            public bool HasCanSupport;
        }

        private static readonly List<Collider> _colliderScratch = new List<Collider>(32);
        private static bool _inCollidersBounds;

        private static bool _supportInitDone;
        private static bool _supportReady;
        private static AccessTools.FieldRef<List<Bounds>> _supDamagedRef;
        private static AccessTools.FieldRef<List<Transform>> _supTestedRef;
        private static AccessTools.FieldRef<List<Transform>> _supUnvisitedRef;
        private static AccessTools.FieldRef<HashSet<Transform>> _supMarkedRef;
        private static AccessTools.FieldRef<int> _supNumStepsRef;
        private static readonly AccessTools.FieldRef<BaseMap, List<ActorComponent>> _baseMapActorsRef =
            CreateFieldRef<BaseMap, List<ActorComponent>>("_actors");

        private static Collider[] _supportOverlapBuf = new Collider[256];
        private static readonly HashSet<Transform> _supportTransformSet = new HashSet<Transform>();
        private static readonly List<TacticalActorBase> _supportActorsScratch = new List<TacticalActorBase>(64);
        private static readonly List<Collider> _supportNonDbColliders = new List<Collider>(32);
        private static readonly Dictionary<Transform, SupportNodeInfo> _supportNodeCache = new Dictionary<Transform, SupportNodeInfo>(256);
        private static bool _inSupportTick;

        internal static bool InitSupportStructBridge()
        {
            if (_supportInitDone)
                return _supportReady;
            _supportInitDone = true;

            Type t = typeof(SupportStruct);
            _supDamagedRef = CreateStaticFieldRef<List<Bounds>>(t, "_damaged");
            _supTestedRef = CreateStaticFieldRef<List<Transform>>(t, "_testedForSupport");
            _supUnvisitedRef = CreateStaticFieldRef<List<Transform>>(t, "_unvisited");
            _supMarkedRef = CreateStaticFieldRef<HashSet<Transform>>(t, "_marked");
            _supNumStepsRef = CreateStaticFieldRef<int>(t, "_numQuerySteps");

            _supportReady = _supDamagedRef != null
                && _supTestedRef != null
                && _supUnvisitedRef != null
                && _supMarkedRef != null
                && _supNumStepsRef != null;
            return _supportReady;
        }

        internal static bool DestructableGetCollidersBoundsPrefix(
            DestructableBase __instance,
            ref Bounds bounds,
            ref bool __result)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitAiBoost) || _inCollidersBounds)
                return true;

            _inCollidersBounds = true;
            try
            {
                _colliderScratch.Clear();
                __instance.GetComponentsInChildren<Collider>(false, _colliderScratch);
                int excludeLayer = UnityLayers.SeeThroughPass.Index;
                bool found = false;
                Bounds acc = default(Bounds);
                int count = _colliderScratch.Count;
                for (int i = 0; i < count; i++)
                {
                    Collider c = _colliderScratch[i];
                    if (c.gameObject.layer != excludeLayer)
                    {
                        if (!found)
                        {
                            acc = c.bounds;
                            found = true;
                        }
                        else
                        {
                            acc.Encapsulate(c.bounds);
                        }
                    }
                }
                bounds = acc;
                __result = found;
                _colliderBoundsHits++;
                return false;
            }
            finally
            {
                _colliderScratch.Clear();
                _inCollidersBounds = false;
            }
        }

        private static int OverlapBoxAutoGrow(Vector3 center, Vector3 extents)
        {
            while (true)
            {
                int count = Physics.OverlapBoxNonAlloc(center, extents, _supportOverlapBuf, Quaternion.identity, UnityLayers.BlockingAll, QueryTriggerInteraction.Ignore);
                if (count < _supportOverlapBuf.Length)
                    return count;
                _supportOverlapBuf = new Collider[_supportOverlapBuf.Length * 2];
            }
        }

        private static SupportNodeInfo GetSupportNodeInfo(Transform t)
        {
            if (!_supportNodeCache.TryGetValue(t, out SupportNodeInfo info))
            {
                info.Db = t.GetComponent<DestructableBase>();
                info.HasDb = true;
                _supportNodeCache[t] = info;
            }
            else
            {
                _supportBoundsHits++;
            }
            return info;
        }

        private static Bounds GetSupportBounds(Transform t)
        {
            SupportNodeInfo info = GetSupportNodeInfo(t);
            if (!info.HasBounds)
            {
                if ((bool)info.Db)
                {
                    info.Bounds = info.Db.GetBounds();
                }
                else
                {
                    _supportNonDbColliders.Clear();
                    t.GetComponentsInChildren<Collider>(false, _supportNonDbColliders);
                    int count = _supportNonDbColliders.Count;
                    if (count > 0)
                    {
                        Bounds acc = _supportNonDbColliders[0].bounds;
                        for (int i = 1; i < count; i++)
                            acc.Encapsulate(_supportNonDbColliders[i].bounds);
                        info.Bounds = acc;
                    }
                    else
                    {
                        info.Bounds = default(Bounds);
                    }
                    _supportNonDbColliders.Clear();
                }
                info.HasBounds = true;
                _supportNodeCache[t] = info;
            }
            return info.Bounds;
        }

        private static bool SupportCanSupportNeighbours(Transform t)
        {
            SupportNodeInfo info = GetSupportNodeInfo(t);
            if (!info.HasCanSupport)
            {
                info.CanSupport = !(bool)info.Db || info.Db.CanSupportNeighbours();
                info.HasCanSupport = true;
                _supportNodeCache[t] = info;
            }
            return info.CanSupport;
        }

        private static bool SupportIsGrounded(Transform t)
        {
            SupportNodeInfo info = GetSupportNodeInfo(t);
            if (!(bool)info.Db)
                return true;
            // DestructableBase.IsGrounded() is non-virtual: return GetBounds().min.y < 0.15f.
            return GetSupportBounds(t).min.y < 0.15f;
        }

        private static bool SupportIsInRange(Bounds neighbourBounds, Bounds testedBounds)
        {
            Vector3 d = neighbourBounds.center - testedBounds.center;
            d.y = 0f;
            return d.sqrMagnitude < 16.81f;
        }

        private static void SupportResetQuery(List<Transform> tested, List<Transform> unvisited, HashSet<Transform> marked)
        {
            marked.Clear();
            unvisited.Clear();
            tested.RemoveAt(0);
            _supNumStepsRef() = 0;
        }

        internal static bool SupportStructTickPrefix()
        {
            if (!PerfFixes.IsOn(PerfFixes.BitAiBoost) || !_supportReady || _inSupportTick)
                return true;
            if (SupportStruct.SkipQueries)
                return false;

            List<Bounds> damaged = _supDamagedRef();
            List<Transform> tested = _supTestedRef();
            if (damaged.Count == 0 && tested.Count == 0)
                return false;

            List<Transform> unvisited = _supUnvisitedRef();
            HashSet<Transform> marked = _supMarkedRef();

            _inSupportTick = true;
            _supportTicks++;
            try
            {
                // UpdateDamagedList(16) — exact same batch size & reverse iteration order.
                if (damaged.Count > 0)
                {
                    int minIdx = Mathf.Max(0, damaged.Count - 16);
                    for (int i = damaged.Count - 1; i >= minIdx; i--)
                    {
                        Bounds b = damaged[i];
                        b.min -= Vector3.one * 0.2f;
                        b.max += Vector3.one * 0.2f;
                        int hitCount = OverlapBoxAutoGrow(b.center, b.extents);
                        _supportTransformSet.Clear();
                        for (int c = 0; c < hitCount; c++)
                        {
                            if (DestructableBase.GetFromCollider(_supportOverlapBuf[c], out DestructableBase db))
                                _supportTransformSet.Add(db.transform);
                        }
                        if (_supportTransformSet.Count > 0)
                        {
                            foreach (Transform tr in _supportTransformSet)
                            {
                                if (!tested.Contains(tr))
                                    tested.Add(tr);
                            }
                            _supportTransformSet.Clear();
                        }
                        damaged.RemoveAt(i);
                    }

                    TacticalMap map = GameUtl.CurrentLevel().GetComponent<TacticalLevelController>().Map;
                    _supportActorsScratch.Clear();
                    if (_baseMapActorsRef != null)
                    {
                        List<ActorComponent> allActors = _baseMapActorsRef(map);
                        int allCount = allActors.Count;
                        for (int a = 0; a < allCount; a++)
                        {
                            TacticalActorBase tab = allActors[a] as TacticalActorBase;
                            if (tab != null)
                                _supportActorsScratch.Add(tab);
                        }
                    }
                    else
                    {
                        foreach (TacticalActorBase tab in map.GetActors<TacticalActorBase>())
                            _supportActorsScratch.Add(tab);
                    }
                    for (int a = _supportActorsScratch.Count - 1; a >= 0; a--)
                    {
                        _supportActorsScratch[a].OnSupportStructChanged();
                    }
                    _supportActorsScratch.Clear();
                }

                // UpdateCurrentSupportQuery(1000) — exact same 1000-step budget.
                for (int step = 0; step < 1000; step++)
                {
                    if (tested.Count == 0)
                        break;

                    Transform root;
                    while (true)
                    {
                        root = tested[0];
                        if (root.gameObject.activeInHierarchy && !SupportIsGrounded(root))
                            break;
                        SupportResetQuery(tested, unvisited, marked);
                        if (tested.Count == 0)
                        {
                            root = null;
                            break;
                        }
                    }
                    if (root == null)
                        break;

                    if (unvisited.Count == 0)
                    {
                        marked.Add(root);
                        unvisited.Add(root);
                    }

                    Bounds rootBounds = GetSupportBounds(root);
                    Transform current = unvisited[0];
                    bool groundedFound = false;
                    if (current.gameObject.activeInHierarchy)
                    {
                        Bounds curBounds = GetSupportBounds(current);
                        int hitCount = OverlapBoxAutoGrow(curBounds.center, curBounds.extents);
                        _supportTransformSet.Clear();
                        for (int c = 0; c < hitCount; c++)
                        {
                            if (MapObstructions.GetValidRenderer(_supportOverlapBuf[c], out Renderer r))
                                _supportTransformSet.Add(r.transform);
                        }
                        foreach (Transform neighbour in _supportTransformSet)
                        {
                            if (!marked.Contains(neighbour) && SupportIsInRange(GetSupportBounds(neighbour), rootBounds) && SupportCanSupportNeighbours(neighbour))
                            {
                                if (SupportIsGrounded(neighbour))
                                {
                                    SupportResetQuery(tested, unvisited, marked);
                                    groundedFound = true;
                                    break;
                                }
                                marked.Add(neighbour);
                                unvisited.Add(neighbour);
                            }
                        }
                        _supportTransformSet.Clear();
                    }

                    if (!groundedFound)
                    {
                        unvisited.RemoveAt(0);
                        if (unvisited.Count == 0)
                        {
                            try
                            {
                                Breakable breakable = root.GetComponent<Breakable>();
                                if ((bool)breakable)
                                {
                                    breakable.ApplyDamage(rootBounds.center, 0.5f, 100f);
                                }
                                else
                                {
                                    Destructable destructable = root.GetComponent<Destructable>();
                                    if ((bool)destructable)
                                        destructable.FullDestroy();
                                }
                            }
                            finally
                            {
                                // Destruction mutates colliders/bounds/active flags: invalidate per-Tick bounds cache immediately.
                                _supportNodeCache.Clear();
                            }
                            SupportResetQuery(tested, unvisited, marked);
                        }
                    }

                    _supNumStepsRef()++;
                }

                return false;
            }
            finally
            {
                _supportTransformSet.Clear();
                _supportActorsScratch.Clear();
                _supportNonDbColliders.Clear();
                _supportNodeCache.Clear();
                _inSupportTick = false;
            }
        }
    }

    // =========================================================================
    // Harmony patch entries (auto-discovered via PatchAll; each gracefully no-ops)
    // =========================================================================

    [HarmonyPatch(
        typeof(TacticalFactionVision),
        nameof(TacticalFactionVision.CheckVisibleLine),
        new[] { typeof(TacticalActorBase), typeof(Vector3), typeof(Vector3), typeof(float), typeof(float), typeof(bool), typeof(PhysicsCast) })]
    internal static class PerfAiBoost_TacticalFactionVision_CheckVisibleLine_Patch
    {
        static bool Prepare() => AccessTools.Method(
            typeof(TacticalFactionVision),
            nameof(TacticalFactionVision.CheckVisibleLine),
            new[] { typeof(TacticalActorBase), typeof(Vector3), typeof(Vector3), typeof(float), typeof(float), typeof(bool), typeof(PhysicsCast) }) != null;

        static bool Prefix(
            TacticalActorBase fromActor,
            Vector3 fromActorPos,
            Vector3 dst,
            float basePerceptionRange,
            float rangeMultiplier,
            bool peek,
            ref bool __result) =>
            PerfAiBoost.CheckVisibleLinePrefix(fromActor, fromActorPos, dst, basePerceptionRange, rangeMultiplier, peek, ref __result);
    }

    [HarmonyPatch(
        typeof(TacticalFactionVision),
        nameof(TacticalFactionVision.CheckVisibleLineBetweenActors),
        new[] { typeof(TacticalActorBase), typeof(Vector3), typeof(TacticalActorBase), typeof(bool), typeof(Vector3?), typeof(float), typeof(PhysicsCast) })]
    internal static class PerfAiBoost_TacticalFactionVision_CheckVisibleLineBetweenActors_Patch
    {
        static bool Prepare() => AccessTools.Method(
            typeof(TacticalFactionVision),
            nameof(TacticalFactionVision.CheckVisibleLineBetweenActors),
            new[] { typeof(TacticalActorBase), typeof(Vector3), typeof(TacticalActorBase), typeof(bool), typeof(Vector3?), typeof(float), typeof(PhysicsCast) }) != null;

        static bool Prefix(
            TacticalActorBase fromActor,
            Vector3 fromActorPos,
            TacticalActorBase toActor,
            bool checkAllPoints,
            Vector3? otherPos,
            float rangeMultiplier,
            ref bool __result) =>
            PerfAiBoost.CheckVisibleLineBetweenActorsPrefix(fromActor, fromActorPos, toActor, checkAllPoints, otherPos, rangeMultiplier, ref __result);
    }

    [HarmonyPatch(typeof(TiledNav), nameof(TiledNav.CalculatePath), new[] { typeof(NavMeshPathRequest) })]
    internal static class PerfAiBoost_TiledNav_CalculatePath_Patch
    {
        static bool Prepare() => PerfAiBoost.InitTiledNavBridge();
        static bool Prefix(TiledNav __instance, NavMeshPathRequest request) => PerfAiBoost.TiledNavCalculatePathPrefix(__instance, request);
    }

    [HarmonyPatch(typeof(GraphNode), nameof(GraphNode.RemoveLinkTarget), new[] { typeof(NodeLink), typeof(GraphNode) })]
    internal static class PerfAiBoost_GraphNode_RemoveLinkTarget_Patch
    {
        static bool Prepare() => AccessTools.Method(typeof(GraphNode), nameof(GraphNode.RemoveLinkTarget), new[] { typeof(NodeLink), typeof(GraphNode) }) != null;
        static bool Prefix(GraphNode __instance, NodeLink link, GraphNode node) => PerfAiBoost.GraphNodeRemoveLinkTargetPrefix(__instance, link, node);
    }

    [HarmonyPatch(
        typeof(AIFaction),
        nameof(AIFaction.EvaluateTargets),
        new[] { typeof(AIAction), typeof(IAIActor), typeof(object), typeof(IList<AIScoredTarget>), typeof(AIFaction.TargetEvaluatedHandler) })]
    internal static class PerfAiBoost_AIFaction_EvaluateTargets_Patch
    {
        static bool Prepare() => PerfAiBoost.InitAiEvalBridge();

        static bool Prefix(
            AIFaction __instance,
            AIAction action,
            IAIActor actor,
            object context,
            IList<AIScoredTarget> actionTargets,
            AIFaction.TargetEvaluatedHandler onTargetEvaluated,
            ref IEnumerator<NextUpdate> __result) =>
            PerfAiBoost.AiFactionEvaluateTargetsPrefix(__instance, action, actor, context, actionTargets, onTargetEvaluated, ref __result);
    }

    [HarmonyPatch(typeof(AIActorMovementZoneTargetGenerator), nameof(AIActorMovementZoneTargetGenerator.FillTargets))]
    internal static class PerfAiBoost_AIActorMovementZoneTargetGenerator_FillTargets_Patch
    {
        static bool Prepare() => AccessTools.Method(typeof(AIActorMovementZoneTargetGenerator), nameof(AIActorMovementZoneTargetGenerator.FillTargets)) != null;

        static bool Prefix(
            AIActorMovementZoneTargetGenerator __instance,
            AIFaction faction,
            IAIActor actor,
            object context,
            AITargetGenerator prevGen,
            IList<AIScoredTarget> prevGenTargets,
            IList<AIScoredTarget> targets,
            ref IEnumerator<NextUpdate> __result) =>
            PerfAiBoost.MoveZoneFillTargetsPrefix(__instance, faction, actor, context, prevGen, prevGenTargets, targets, ref __result);
    }

    [HarmonyPatch(typeof(AISafePathConsideration), nameof(AISafePathConsideration.Evaluate), new[] { typeof(IAIActor), typeof(IAITarget), typeof(object) })]
    internal static class PerfAiBoost_AISafePathConsideration_Evaluate_Patch
    {
        static bool Prepare() => AccessTools.Method(typeof(AISafePathConsideration), nameof(AISafePathConsideration.Evaluate), new[] { typeof(IAIActor), typeof(IAITarget), typeof(object) }) != null;

        static bool Prefix(AISafePathConsideration __instance, IAIActor actor, IAITarget target, ref float __result) =>
            PerfAiBoost.SafePathEvaluatePrefix(__instance, actor, target, ref __result);
    }

    [HarmonyPatch(
        typeof(AISafePathConsideration),
        "IsVisibleAlongPath",
        new[] { typeof(PathRequest), typeof(TacticalActor), typeof(List<TacticalActor>), typeof(HashSet<TacticalActor>) })]
    internal static class PerfAiBoost_AISafePathConsideration_IsVisibleAlongPath_Patch
    {
        static bool Prepare() => AccessTools.Method(
            typeof(AISafePathConsideration),
            "IsVisibleAlongPath",
            new[] { typeof(PathRequest), typeof(TacticalActor), typeof(List<TacticalActor>), typeof(HashSet<TacticalActor>) }) != null;

        static bool Prefix(
            PathRequest pathRequest,
            TacticalActor targetActor,
            List<TacticalActor> enemies,
            HashSet<TacticalActor> enemiesThatCanSeeTheTarget,
            ref bool __result) =>
            PerfAiBoost.SafePathIsVisibleAlongPathPrefix(pathRequest, targetActor, enemies, enemiesThatCanSeeTheTarget, ref __result);
    }

    [HarmonyPatch(
        typeof(DestructableBase),
        "GetCollidersBounds",
        new[] { typeof(Bounds) },
        new[] { ArgumentType.Out })]
    internal static class PerfAiBoost_DestructableBase_GetCollidersBounds_Patch
    {
        static bool Prepare() => AccessTools.Method(typeof(DestructableBase), "GetCollidersBounds", new[] { typeof(Bounds).MakeByRefType() }) != null;

        static bool Prefix(DestructableBase __instance, ref Bounds bounds, ref bool __result) =>
            PerfAiBoost.DestructableGetCollidersBoundsPrefix(__instance, ref bounds, ref __result);
    }

    [HarmonyPatch(typeof(SupportStruct), nameof(SupportStruct.Tick))]
    internal static class PerfAiBoost_SupportStruct_Tick_Patch
    {
        static bool Prepare() => PerfAiBoost.InitSupportStructBridge();
        static bool Prefix() => PerfAiBoost.SupportStructTickPrefix();
    }
}
