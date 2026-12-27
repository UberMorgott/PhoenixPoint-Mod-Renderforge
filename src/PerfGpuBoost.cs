using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using LlockhamIndustries.Decals;
using MaterialDecals;
using PhoenixPoint.Tactical.Levels.TacticalLevelLights;
using PhoenixPoint.Tactical.View;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.PostProcessing;

namespace Renderforge
{
    /// <summary>Verified zero-visual-loss GPU/FPS boosters (BitGpuBoost = 1 &lt;&lt; 15):
    /// 1) MaterialDecalsCamera.OnRenderImage -> Camera.onPreCull/onPreRender gated on SceneDecals.Count &gt; 0,
    /// 2) ScalableAO Deferred DepthNormals strip + PostProcessLayer.SetLegacyCameraFlags stale depth-flag cleanup,
    /// 3) GroundMarker UI point/spot light shadow disable (excludes LevelLight),
    /// 4) DynamicDecals main-camera frustum cull + useOcclusionCulling preservation,
    /// 5) SMAA intermediate RTs ARGBHalf -&gt; ARGB32.</summary>
    internal static class PerfGpuBoost
    {
        private struct SuppressedDecalCam
        {
            public MaterialDecalsCamera Mdc;
            public Camera Cam;
            public bool DepthNormalsAdded;
        }

        private struct SavedLightShadow
        {
            public Light Light;
            public LightShadows Original;
        }

        // ---- Stats reported in PerfFixes.GetStats()
        private static long _matDecalsSkipped;
        private static long _matDecalsActivePreRender;
        private static long _saoDepthNormalsStripped;
        private static long _staleDepthFlagsCleared;
        private static long _markerLightsStripped;
        private static long _decalPassCulled;
        private static long _decalPassKept;
        private static long _decalOccRestored;
        private static long _smaaArgb32Hits;

        // ---- 1) MaterialDecalsCamera reflection, shader IDs, scratch & state
        internal static readonly MethodInfo MaterialDecalsStartMethod =
            AccessTools.Method(typeof(MaterialDecalsCamera), "Start", Type.EmptyTypes);
        internal static readonly MethodInfo MaterialDecalsOnRenderImageMethod =
            AccessTools.Method(typeof(MaterialDecalsCamera), "OnRenderImage", new[] { typeof(RenderTexture), typeof(RenderTexture) });

        private static readonly AccessTools.FieldRef<HashSet<MaterialDecalComponent>> SceneDecalsRef =
            CreateStaticFieldRef<HashSet<MaterialDecalComponent>>(typeof(MaterialDecalComponent), "SceneDecals");
        private static readonly AccessTools.FieldRef<MaterialDecalsCamera, Camera> MdcCameraRef =
            CreateFieldRef<MaterialDecalsCamera, Camera>("_camera");
        private static readonly AccessTools.FieldRef<MaterialDecalsCamera, Matrix4x4> MdcMatrixRef =
            CreateFieldRef<MaterialDecalsCamera, Matrix4x4>("_cameraToWorldMatrix");

        internal static bool MaterialDecalsReady => SceneDecalsRef != null && MdcCameraRef != null;

        private static readonly int IdCamToWorld = Shader.PropertyToID("_CamToWorld");
        private static readonly int IdAmbientSky = Shader.PropertyToID("_AmbientColorSky");
        private static readonly int IdAmbientEquator = Shader.PropertyToID("_AmbientColorEquator");
        private static readonly int IdAmbientGround = Shader.PropertyToID("_AmbientColorGround");

        private static readonly Color[] AmbientColorsScratch = new Color[3];
        private static readonly Vector3[] AmbientDirs =
        {
            Vector3.up,
            Vector3.forward,
            Vector3.down
        };

        private static readonly List<SuppressedDecalCam> SuppressedDecalCams = new List<SuppressedDecalCam>(2);
        private static readonly Camera.CameraCallback PreCullCallback = OnCameraPreCull;
        private static readonly Camera.CameraCallback PreRenderCallback = OnCameraPreRender;
        private static bool _cameraHooksSubscribed;

        // ---- 2) ScalableAO + PostProcessLayer.SetLegacyCameraFlags reflection & state
        private static readonly Type ScalableAOType =
            AccessTools.TypeByName("UnityEngine.Rendering.PostProcessing.ScalableAO");
        internal static readonly MethodInfo ScalableAOGetCameraFlagsMethod = ScalableAOType != null
            ? AccessTools.Method(ScalableAOType, "GetCameraFlags", Type.EmptyTypes) : null;
        internal static readonly MethodInfo SetLegacyCameraFlagsMethod =
            AccessTools.Method(typeof(PostProcessLayer), "SetLegacyCameraFlags", new[] { typeof(PostProcessRenderContext) });

        private static readonly AccessTools.FieldRef<PostProcessLayer, Dictionary<Type, PostProcessBundle>> LayerBundlesRef =
            CreateFieldRef<PostProcessLayer, Dictionary<Type, PostProcessBundle>>("m_Bundles");

        private static bool _stripSaoDepthNormals;

        // ---- 3) GroundMarker UI shadow-casting lights state & scratch
        internal static readonly MethodInfo GroundMarkerSetVisualMethod =
            AccessTools.Method(typeof(GroundMarker), nameof(GroundMarker.SetVisualObject), new[] { typeof(GameObject) });

        private static readonly HashSet<int> SeenMarkerObjects = new HashSet<int>();
        private static readonly List<SavedLightShadow> SavedMarkerLights = new List<SavedLightShadow>(16);
        private static readonly List<Light> LightScratch = new List<Light>(4);

        // ---- 4) DynamicDecals / CameraData reflection & scratch
        private static readonly Type CameraDataType =
            AccessTools.TypeByName("LlockhamIndustries.Decals.CameraData");
        internal static readonly MethodInfo CameraDataUpdateShaderReplacementMethod = CameraDataType != null
            ? AccessTools.Method(CameraDataType, "UpdateShaderReplacement", new[] { typeof(Camera), typeof(DynamicDecals) }) : null;
        internal static readonly MethodInfo CameraDataSetupReplacementCameraMethod = CameraDataType != null
            ? AccessTools.Method(CameraDataType, "SetupReplacementCamera", new[] { typeof(Camera), typeof(Camera) }) : null;

        private static readonly AccessTools.FieldRef<DynamicDecals, List<ProjectionData>> DynamicDecalsProjectionsRef =
            CreateFieldRef<DynamicDecals, List<ProjectionData>>("Projections");
        private static readonly Plane[] DecalFrustumPlanes = new Plane[6];

        // ---- 5) SMAA ARGBHalf -> ARGB32 reflection & shader IDs
        internal static readonly MethodInfo SmaaRenderMethod =
            AccessTools.Method(typeof(SubpixelMorphologicalAntialiasing), "Render", new[] { typeof(PostProcessRenderContext) });

        private static readonly int IdSmaaFlip = Shader.PropertyToID("_SMAA_Flip");
        private static readonly int IdSmaaFlop = Shader.PropertyToID("_SMAA_Flop");
        private static readonly int IdAreaTex = Shader.PropertyToID("_AreaTex");
        private static readonly int IdSearchTex = Shader.PropertyToID("_SearchTex");
        private static readonly int IdBlendTex = Shader.PropertyToID("_BlendTex");

        private static AccessTools.FieldRef<T, F> CreateFieldRef<T, F>(string fieldName)
        {
            try { return AccessTools.FieldRefAccess<T, F>(fieldName); }
            catch (Exception) { return null; }
        }

        private static AccessTools.FieldRef<F> CreateStaticFieldRef<F>(Type type, string fieldName)
        {
            FieldInfo fi = AccessTools.Field(type, fieldName);
            if (fi == null) return null;
            try { return AccessTools.StaticFieldRefAccess<F>(fi); }
            catch (Exception) { return null; }
        }

        // ------------------------------------------------------------------
        // Lifecycle & Stats
        // ------------------------------------------------------------------

        internal static void Reset()
        {
            _stripSaoDepthNormals = false;
            LightScratch.Clear();

            if (!PerfFixes.IsOn(PerfFixes.BitGpuBoost))
            {
                RestoreMaterialDecalsCameras();
                RestoreMarkerLightShadows();
                return;
            }

            // Prune destroyed cameras while keeping active suppressed MaterialDecalsCamera entries intact.
            for (int i = SuppressedDecalCams.Count - 1; i >= 0; i--)
            {
                SuppressedDecalCam entry = SuppressedDecalCams[i];
                if (!entry.Mdc || !entry.Cam)
                {
                    SuppressedDecalCams.RemoveAt(i);
                }
                else if (entry.Mdc.enabled)
                {
                    entry.Mdc.enabled = false;
                }
            }
            if (SuppressedDecalCams.Count == 0)
            {
                UnsubscribeCameraHooks();
            }

            // Prune destroyed marker lights; clear seen-ID set so old scene IDs do not accumulate.
            for (int i = SavedMarkerLights.Count - 1; i >= 0; i--)
            {
                Light light = SavedMarkerLights[i].Light;
                if (!light)
                    SavedMarkerLights.RemoveAt(i);
                else if (light.shadows != LightShadows.None)
                    light.shadows = LightShadows.None;
            }
            SeenMarkerObjects.Clear();
        }

        internal static void AppendStats(StringBuilder sb)
        {
            if (sb == null) return;
            sb.Append(" | gpu: matDecSkip=").Append(_matDecalsSkipped)
              .Append(" matDecPre=").Append(_matDecalsActivePreRender)
              .Append(" saoDnStrip=").Append(_saoDepthNormalsStripped)
              .Append(" dtmClean=").Append(_staleDepthFlagsCleared)
              .Append(" mkrLight=").Append(_markerLightsStripped)
              .Append(" dynDecCull=").Append(_decalPassCulled)
              .Append(" dynDecKeep=").Append(_decalPassKept)
              .Append(" dynDecOcc=").Append(_decalOccRestored)
              .Append(" smaa32=").Append(_smaaArgb32Hits);
        }

        // ------------------------------------------------------------------
        // 1) MaterialDecalsCamera.OnRenderImage -> onPreCull / onPreRender
        // ------------------------------------------------------------------

        private static bool HasActiveMaterialDecals()
        {
            if (SceneDecalsRef == null) return false;
            HashSet<MaterialDecalComponent> decals = SceneDecalsRef();
            return decals != null && decals.Count > 0;
        }

        private static bool UsesClassicDynamicDecals()
        {
            if (!DynamicDecals.Initialized) return false;
            DynamicDecals sys = DynamicDecals.System;
            return sys != null && sys.Settings != null && sys.Settings.Replacement == ShaderReplacementType.Mobile;
        }

        private static int FindSuppressedDecalCamIndex(Camera cam)
        {
            for (int i = SuppressedDecalCams.Count - 1; i >= 0; i--)
            {
                SuppressedDecalCam entry = SuppressedDecalCams[i];
                if (!entry.Mdc || !entry.Cam)
                {
                    SuppressedDecalCams.RemoveAt(i);
                    continue;
                }
                if (ReferenceEquals(entry.Cam, cam))
                    return i;
            }
            if (SuppressedDecalCams.Count == 0)
                UnsubscribeCameraHooks();
            return -1;
        }

        private static void SubscribeCameraHooks()
        {
            if (_cameraHooksSubscribed) return;
            Camera.onPreCull += PreCullCallback;
            Camera.onPreRender += PreRenderCallback;
            _cameraHooksSubscribed = true;
        }

        private static void UnsubscribeCameraHooks()
        {
            if (!_cameraHooksSubscribed) return;
            Camera.onPreCull -= PreCullCallback;
            Camera.onPreRender -= PreRenderCallback;
            _cameraHooksSubscribed = false;
        }

        private static void RestoreMaterialDecalsCameras()
        {
            UnsubscribeCameraHooks();
            for (int i = 0; i < SuppressedDecalCams.Count; i++)
            {
                MaterialDecalsCamera mdc = SuppressedDecalCams[i].Mdc;
                if (mdc) mdc.enabled = true;
            }
            SuppressedDecalCams.Clear();
        }

        private static void SuppressMaterialDecalsCamera(MaterialDecalsCamera mdc, bool depthNormalsAdded)
        {
            if (!mdc || !MaterialDecalsReady) return;
            Camera cam = MdcCameraRef(mdc);
            if (!cam) cam = mdc.GetComponent<Camera>();
            if (!cam) return;

            bool found = false;
            for (int i = SuppressedDecalCams.Count - 1; i >= 0; i--)
            {
                SuppressedDecalCam entry = SuppressedDecalCams[i];
                if (!entry.Mdc || !entry.Cam)
                {
                    SuppressedDecalCams.RemoveAt(i);
                    continue;
                }
                if (ReferenceEquals(entry.Mdc, mdc))
                {
                    if (!ReferenceEquals(entry.Cam, cam) || (depthNormalsAdded && !entry.DepthNormalsAdded))
                    {
                        entry.Cam = cam;
                        if (depthNormalsAdded) entry.DepthNormalsAdded = true;
                        SuppressedDecalCams[i] = entry;
                    }
                    found = true;
                }
            }
            if (!found)
            {
                SuppressedDecalCams.Add(new SuppressedDecalCam
                {
                    Mdc = mdc,
                    Cam = cam,
                    DepthNormalsAdded = depthNormalsAdded
                });
            }

            // Disabling the MonoBehaviour removes it from Unity's OnRenderImage chain (eliminates intermediate RT + Blit).
            mdc.enabled = false;
            SubscribeCameraHooks();
        }

        internal static void HandleMaterialDecalsStartPostfix(MaterialDecalsCamera mdc)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitGpuBoost)) return;
            SuppressMaterialDecalsCamera(mdc, depthNormalsAdded: false);
        }

        internal static bool HandleMaterialDecalsOnRenderImagePrefix(MaterialDecalsCamera mdc)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitGpuBoost)) return true;
            // Suppress for all subsequent frames, but let this single transition frame finish its Blit so it never flashes black.
            SuppressMaterialDecalsCamera(mdc, depthNormalsAdded: true);
            return true;
        }

        private static void OnCameraPreCull(Camera cam)
        {
            if (SuppressedDecalCams.Count == 0 || !cam) return;
            if (!PerfFixes.IsOn(PerfFixes.BitGpuBoost))
            {
                RestoreMaterialDecalsCameras();
                return;
            }

            for (int i = SuppressedDecalCams.Count - 1; i >= 0; i--)
            {
                SuppressedDecalCam entry = SuppressedDecalCams[i];
                if (!entry.Mdc || !entry.Cam)
                {
                    SuppressedDecalCams.RemoveAt(i);
                    continue;
                }
                if (!ReferenceEquals(entry.Cam, cam)) continue;
                if (!entry.Mdc.gameObject.activeInHierarchy) continue;

                HashSet<MaterialDecalComponent> decals = SceneDecalsRef();
                if (decals == null || decals.Count == 0)
                {
                    _matDecalsSkipped++;
                    return;
                }

                cam.depthTextureMode |= DepthTextureMode.DepthNormals;
                if (!entry.DepthNormalsAdded)
                {
                    entry.DepthNormalsAdded = true;
                    SuppressedDecalCams[i] = entry;
                }
                if (entry.Mdc.enableCameraIntersectionMesh)
                {
                    foreach (MaterialDecalComponent decal in decals)
                    {
                        if (decal != null)
                            decal.CheckCameraIntersecting(cam);
                    }
                }
                return;
            }
            if (SuppressedDecalCams.Count == 0) UnsubscribeCameraHooks();
        }

        private static void OnCameraPreRender(Camera cam)
        {
            if (SuppressedDecalCams.Count == 0 || !cam || !PerfFixes.IsOn(PerfFixes.BitGpuBoost)) return;

            for (int i = SuppressedDecalCams.Count - 1; i >= 0; i--)
            {
                SuppressedDecalCam entry = SuppressedDecalCams[i];
                if (!entry.Mdc || !entry.Cam)
                {
                    SuppressedDecalCams.RemoveAt(i);
                    continue;
                }
                if (!ReferenceEquals(entry.Cam, cam)) continue;
                if (!entry.Mdc.gameObject.activeInHierarchy) continue;

                HashSet<MaterialDecalComponent> decals = SceneDecalsRef();
                if (decals == null || decals.Count == 0) return;

                cam.depthTextureMode |= DepthTextureMode.DepthNormals;
                if (!entry.DepthNormalsAdded)
                {
                    entry.DepthNormalsAdded = true;
                    SuppressedDecalCams[i] = entry;
                }
                Matrix4x4 camToWorld = cam.cameraToWorldMatrix;
                if (MdcMatrixRef != null) MdcMatrixRef(entry.Mdc) = camToWorld;
                Shader.SetGlobalMatrix(IdCamToWorld, camToWorld);

                // Reuse PerfGcEngine's zero-GC ambient buffer when BitGcEngine is active; fall back to local scratch otherwise.
                Color[] ambient = null;
                if (!PerfGcEngine.HandleGetAmbientColors(ref ambient) && ambient != null && ambient.Length >= 3)
                {
                    Shader.SetGlobalColor(IdAmbientSky, ambient[0]);
                    Shader.SetGlobalColor(IdAmbientEquator, ambient[1]);
                    Shader.SetGlobalColor(IdAmbientGround, ambient[2]);
                }
                else if (TrySampleAmbientColors(AmbientColorsScratch))
                {
                    Shader.SetGlobalColor(IdAmbientSky, AmbientColorsScratch[0]);
                    Shader.SetGlobalColor(IdAmbientEquator, AmbientColorsScratch[1]);
                    Shader.SetGlobalColor(IdAmbientGround, AmbientColorsScratch[2]);
                }

                _matDecalsActivePreRender++;
                return;
            }
            if (SuppressedDecalCams.Count == 0) UnsubscribeCameraHooks();
        }

        private static bool TrySampleAmbientColors(Color[] dst)
        {
            switch (RenderSettings.ambientMode)
            {
                case AmbientMode.Trilight:
                    dst[0] = RenderSettings.ambientSkyColor;
                    dst[1] = RenderSettings.ambientEquatorColor;
                    dst[2] = RenderSettings.ambientGroundColor;
                    return true;
                case AmbientMode.Flat:
                    Color sky = RenderSettings.ambientSkyColor;
                    dst[0] = sky;
                    dst[1] = sky;
                    dst[2] = sky;
                    return true;
                case AmbientMode.Skybox:
                    RenderSettings.ambientProbe.Evaluate(AmbientDirs, dst);
                    return true;
                default:
                    return false;
            }
        }

        // ------------------------------------------------------------------
        // 2) ScalableAO Deferred DepthNormals strip + SetLegacyCameraFlags cleanup
        // ------------------------------------------------------------------

        internal static void HandleSetLegacyCameraFlagsPrefix(
            PostProcessLayer layer,
            PostProcessRenderContext context,
            out bool stripSao)
        {
            _stripSaoDepthNormals = false;
            stripSao = false;
            if (!PerfFixes.IsOn(PerfFixes.BitGpuBoost) || layer == null || context == null || context.camera == null)
                return;

            Camera cam = context.camera;
            // Deferred HDR AmbientOnly SAO uses Passes 1 & 3 (_CameraGBufferTexture2 + _CameraDepthTexture), never DepthNormals.
            if (cam.actualRenderingPath == RenderingPath.DeferredShading && cam.allowHDR && LayerBundlesRef != null)
            {
                Dictionary<Type, PostProcessBundle> bundles = LayerBundlesRef(layer);
                PostProcessBundle aoBundle;
                if (bundles != null && bundles.TryGetValue(typeof(AmbientOcclusion), out aoBundle) && aoBundle != null)
                {
                    AmbientOcclusion ao = aoBundle.settings as AmbientOcclusion;
                    if (ao != null && ao.ambientOnly.value)
                    {
                        _stripSaoDepthNormals = true;
                        stripSao = true;
                    }
                }
            }
        }

        internal static void HandleScalableAOGetCameraFlagsPostfix(ref DepthTextureMode result)
        {
            if (_stripSaoDepthNormals && PerfFixes.IsOn(PerfFixes.BitGpuBoost) && (result & DepthTextureMode.DepthNormals) != 0)
            {
                result &= ~DepthTextureMode.DepthNormals;
                _saoDepthNormalsStripped++;
            }
        }

        internal static void HandleSetLegacyCameraFlagsPostfix(
            PostProcessLayer layer,
            PostProcessRenderContext context,
            bool stripSao)
        {
            _stripSaoDepthNormals = false;
            if (!PerfFixes.IsOn(PerfFixes.BitGpuBoost) || layer == null || context == null)
                return;

            Camera cam = context.camera;
            if (cam == null) return;

            int suppressedIndex = FindSuppressedDecalCamIndex(cam);
            bool suppressedMdcForThisCamera = suppressedIndex >= 0 && SuppressedDecalCams[suppressedIndex].DepthNormalsAdded;
            if (!stripSao && !suppressedMdcForThisCamera)
                return;

            // Only strip DepthNormals on Deferred cameras when no PostProcess effect, active MaterialDecals,
            // or Mobile/Classic DynamicDecals needs it; never disturb other camera flags or third-party consumers.
            if (cam.actualRenderingPath != RenderingPath.DeferredShading)
                return;
            if ((layer.cameraDepthFlags & DepthTextureMode.DepthNormals) != 0)
                return;
            if (HasActiveMaterialDecals() || UsesClassicDynamicDecals())
                return;

            if ((cam.depthTextureMode & DepthTextureMode.DepthNormals) != 0)
            {
                cam.depthTextureMode &= ~DepthTextureMode.DepthNormals;
                _staleDepthFlagsCleared++;
            }

            if (suppressedMdcForThisCamera)
            {
                SuppressedDecalCam entry = SuppressedDecalCams[suppressedIndex];
                entry.DepthNormalsAdded = false;
                SuppressedDecalCams[suppressedIndex] = entry;
            }
        }

        // ------------------------------------------------------------------
        // 3) GroundMarker UI point/spot light shadow disable
        // ------------------------------------------------------------------

        private static void RestoreMarkerLightShadows()
        {
            for (int i = 0; i < SavedMarkerLights.Count; i++)
            {
                SavedLightShadow entry = SavedMarkerLights[i];
                if (entry.Light) entry.Light.shadows = entry.Original;
            }
            SavedMarkerLights.Clear();
            SeenMarkerObjects.Clear();
        }

        internal static void HandleGroundMarkerSetVisualPostfix(GameObject instance)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitGpuBoost))
            {
                if (SavedMarkerLights.Count > 0) RestoreMarkerLightShadows();
                return;
            }
            if (!instance) return;
            if (!SeenMarkerObjects.Add(instance.GetInstanceID())) return;
            if (instance.GetComponent<LevelLight>() != null) return;

            LightScratch.Clear();
            try
            {
                instance.GetComponentsInChildren(true, LightScratch);
                int count = LightScratch.Count;
                for (int i = 0; i < count; i++)
                {
                    Light light = LightScratch[i];
                    if (!light) continue;
                    if (light.type != LightType.Point && light.type != LightType.Spot) continue;
                    if (light.shadows == LightShadows.None) continue;
                    if (light.GetComponent<LevelLight>() != null || light.GetComponentInParent<LevelLight>() != null) continue;

                    SavedMarkerLights.Add(new SavedLightShadow { Light = light, Original = light.shadows });
                    light.shadows = LightShadows.None;
                    _markerLightsStripped++;
                }
            }
            finally
            {
                LightScratch.Clear();
            }
        }

        // ------------------------------------------------------------------
        // 4) DynamicDecals main-cam frustum cull + useOcclusionCulling
        // ------------------------------------------------------------------

        internal static bool HandleCameraDataUpdateShaderReplacement(Camera source, DynamicDecals sys)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitGpuBoost) || !source || sys == null || DynamicDecalsProjectionsRef == null)
                return true;
            if (!sys.ShaderReplacement || source.stereoEnabled)
                return true;

            List<ProjectionData> projections = DynamicDecalsProjectionsRef(sys);
            if (projections == null || projections.Count == 0)
                return true;

            GeometryUtility.CalculateFrustumPlanes(source, DecalFrustumPlanes);
            int cullingMask = source.cullingMask;

            int groupCount = projections.Count;
            for (int i = 0; i < groupCount; i++)
            {
                ProjectionData group = projections[i];
                if (group == null) continue;
                List<ProjectionRenderer> instances = group.instances;
                if (instances == null) continue;

                int instCount = instances.Count;
                for (int j = 0; j < instCount; j++)
                {
                    ProjectionRenderer pr = instances[j];
                    if (!pr) continue;
                    MeshRenderer mr = pr.Renderer;
                    if (!mr || !mr.enabled || !mr.gameObject.activeInHierarchy) continue;
                    if ((cullingMask & (1 << mr.gameObject.layer)) == 0) continue;

                    Bounds bounds = mr.bounds;
                    bounds.Expand(0.05f);
                    if (GeometryUtility.TestPlanesAABB(DecalFrustumPlanes, bounds))
                    {
                        _decalPassKept++;
                        return true;
                    }
                }
            }

            _decalPassCulled++;
            return false;
        }

        internal static void HandleSetupReplacementCameraPostfix(Camera source, Camera target)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitGpuBoost) || !source || !target) return;
            if (!source.stereoEnabled && source.useOcclusionCulling)
            {
                target.useOcclusionCulling = true;
                _decalOccRestored++;
            }
        }

        // ------------------------------------------------------------------
        // 5) SMAA intermediate RTs ARGBHalf -> ARGB32
        // ------------------------------------------------------------------

        internal static bool HandleSmaaRender(SubpixelMorphologicalAntialiasing inst, PostProcessRenderContext context)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitGpuBoost) || inst == null || context == null)
                return true;
            if (context.sourceFormat == RenderTextureFormat.ARGB32)
                return true;

            PropertySheet propertySheet = context.propertySheets.Get(context.resources.shaders.subpixelMorphologicalAntialiasing);
            propertySheet.properties.SetTexture(IdAreaTex, context.resources.smaaLuts.area);
            propertySheet.properties.SetTexture(IdSearchTex, context.resources.smaaLuts.search);
            CommandBuffer command = context.command;
            bool allowDynRes = context.camera.allowDynamicResolution;
            int quality = (int)inst.quality;

            command.BeginSample("SubpixelMorphologicalAntialiasing");
            command.GetTemporaryRT(
                IdSmaaFlip, context.width, context.height, 0, FilterMode.Bilinear,
                RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear, 1,
                false, RenderTextureMemoryless.None, allowDynRes);
            command.GetTemporaryRT(
                IdSmaaFlop, context.width, context.height, 0, FilterMode.Bilinear,
                RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear, 1,
                false, RenderTextureMemoryless.None, allowDynRes);
            command.BlitFullscreenTriangle(context.source, IdSmaaFlip, propertySheet, quality, true);
            command.BlitFullscreenTriangle(IdSmaaFlip, IdSmaaFlop, propertySheet, 3 + quality);
            command.SetGlobalTexture(IdBlendTex, IdSmaaFlop);
            command.BlitFullscreenTriangle(context.source, context.destination, propertySheet, 6);
            command.ReleaseTemporaryRT(IdSmaaFlip);
            command.ReleaseTemporaryRT(IdSmaaFlop);
            command.EndSample("SubpixelMorphologicalAntialiasing");

            _smaaArgb32Hits++;
            return false;
        }
    }

    // ======================================================================
    // Harmony Patches — 1) MaterialDecalsCamera
    // ======================================================================

    [HarmonyPatch]
    internal static class MaterialDecalsCamera_Start_GpuBoost_Patch
    {
        static bool Prepare() => PerfGpuBoost.MaterialDecalsReady && PerfGpuBoost.MaterialDecalsStartMethod != null;
        static MethodBase TargetMethod() => PerfGpuBoost.MaterialDecalsStartMethod;

        static void Postfix(MaterialDecalsCamera __instance)
            => PerfGpuBoost.HandleMaterialDecalsStartPostfix(__instance);
    }

    [HarmonyPatch]
    internal static class MaterialDecalsCamera_OnRenderImage_GpuBoost_Patch
    {
        static bool Prepare() => PerfGpuBoost.MaterialDecalsReady && PerfGpuBoost.MaterialDecalsOnRenderImageMethod != null;
        static MethodBase TargetMethod() => PerfGpuBoost.MaterialDecalsOnRenderImageMethod;

        static bool Prefix(MaterialDecalsCamera __instance)
            => PerfGpuBoost.HandleMaterialDecalsOnRenderImagePrefix(__instance);
    }

    // ======================================================================
    // Harmony Patches — 2) ScalableAO + PostProcessLayer.SetLegacyCameraFlags
    // ======================================================================

    [HarmonyPatch]
    internal static class ScalableAO_GetCameraFlags_GpuBoost_Patch
    {
        static bool Prepare() => PerfGpuBoost.ScalableAOGetCameraFlagsMethod != null;
        static MethodBase TargetMethod() => PerfGpuBoost.ScalableAOGetCameraFlagsMethod;

        static void Postfix(ref DepthTextureMode __result)
            => PerfGpuBoost.HandleScalableAOGetCameraFlagsPostfix(ref __result);
    }

    [HarmonyPatch]
    internal static class PostProcessLayer_SetLegacyCameraFlags_GpuBoost_Patch
    {
        static bool Prepare() => PerfGpuBoost.SetLegacyCameraFlagsMethod != null;
        static MethodBase TargetMethod() => PerfGpuBoost.SetLegacyCameraFlagsMethod;

        static void Prefix(PostProcessLayer __instance, PostProcessRenderContext __0, out bool __state)
            => PerfGpuBoost.HandleSetLegacyCameraFlagsPrefix(__instance, __0, out __state);

        static void Postfix(PostProcessLayer __instance, PostProcessRenderContext __0, bool __state)
            => PerfGpuBoost.HandleSetLegacyCameraFlagsPostfix(__instance, __0, __state);
    }

    // ======================================================================
    // Harmony Patches — 3) GroundMarker UI Lights
    // ======================================================================

    [HarmonyPatch]
    internal static class GroundMarker_SetVisualObject_GpuBoost_Patch
    {
        static bool Prepare() => PerfGpuBoost.GroundMarkerSetVisualMethod != null;
        static MethodBase TargetMethod() => PerfGpuBoost.GroundMarkerSetVisualMethod;

        static void Postfix(GameObject __0)
            => PerfGpuBoost.HandleGroundMarkerSetVisualPostfix(__0);
    }

    // ======================================================================
    // Harmony Patches — 4) DynamicDecals / CameraData
    // ======================================================================

    [HarmonyPatch]
    internal static class CameraData_UpdateShaderReplacement_GpuBoost_Patch
    {
        static bool Prepare() => PerfGpuBoost.CameraDataUpdateShaderReplacementMethod != null;
        static MethodBase TargetMethod() => PerfGpuBoost.CameraDataUpdateShaderReplacementMethod;

        static bool Prefix(Camera __0, DynamicDecals __1)
            => PerfGpuBoost.HandleCameraDataUpdateShaderReplacement(__0, __1);
    }

    [HarmonyPatch]
    internal static class CameraData_SetupReplacementCamera_GpuBoost_Patch
    {
        static bool Prepare() => PerfGpuBoost.CameraDataSetupReplacementCameraMethod != null;
        static MethodBase TargetMethod() => PerfGpuBoost.CameraDataSetupReplacementCameraMethod;

        static void Postfix(Camera __0, Camera __1)
            => PerfGpuBoost.HandleSetupReplacementCameraPostfix(__0, __1);
    }

    // ======================================================================
    // Harmony Patches — 5) SMAA ARGBHalf -> ARGB32
    // ======================================================================

    [HarmonyPatch]
    internal static class SubpixelMorphologicalAntialiasing_Render_GpuBoost_Patch
    {
        static bool Prepare() => PerfGpuBoost.SmaaRenderMethod != null;
        static MethodBase TargetMethod() => PerfGpuBoost.SmaaRenderMethod;

        static bool Prefix(SubpixelMorphologicalAntialiasing __instance, PostProcessRenderContext __0)
            => PerfGpuBoost.HandleSmaaRender(__instance, __0);
    }
}
