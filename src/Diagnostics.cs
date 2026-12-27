namespace Renderforge
{
    /// <summary>Runtime-only development levers. They deliberately are not ModConfig fields: every game
    /// launch starts from the single production-tested path, while PPCLI can still change them temporarily
    /// during controlled diagnostics.</summary>
    public static class Diagnostics
    {
        internal static DebugView View { get; set; }
        internal static bool MvJittered { get; set; }
        internal static bool D3D12SrgbViews { get; set; }
        internal static bool D3D12ColorDesc { get; set; }
        internal static bool D3D12HalfColor { get; set; }
        internal static int JitterReportSignX { get; set; }
        internal static int JitterReportSignY { get; set; }
        internal static float JitterScale { get; set; }
        internal static bool JitterReportSwapXY { get; set; }
        internal static bool JitterConstEnabled { get; set; }
        internal static float JitterConstX { get; set; }
        internal static float JitterConstY { get; set; }
        internal static bool ForceReset { get; set; }
        /// <summary>Dlss_SetBiasMaskMode: 0 = no bias-current-colour mask bound, 1 = all-zero, 2 = all-one (D3D11 NGX only).</summary>
        internal static int BiasMaskMode { get; set; }
        /// <summary>GeoMarkerOverlay on/off (A-B lever for the geoscape marker ghosting; production = on).</summary>
        internal static bool MarkerOverlay { get; set; }
        /// <summary>GeoMarkerOverlay takes the aircraft too (A-B lever; production = on).</summary>
        internal static bool MarkerCraft { get; set; }
        /// <summary>GeoMarkerOverlay camera pose: -1 = by API (production: the previous frame's pose on D3D12, where the
        /// upscaled picture is one frame behind the scene), 0 = this frame's, 1 = the previous frame's.</summary>
        internal static int MarkerPoseDelay { get; set; }
        /// <summary>GeoMarkerOverlay lighting of the marker layer (A-B lever, bits; production = 7): 1 = the lights of Default
        /// light it, 2 = the directional ones per pixel while the present camera renders, 4 = with their shadows.</summary>
        internal static int MarkerLights { get; set; }
        /// <summary>MotionVectorFilter on/off (A-B lever for the geoscape softness; production = on).</summary>
        internal static bool MvFilter { get; set; }
        /// <summary>Depth copy source (A-B lever): 0 = by rendering path (production), 1 = force BuiltinRenderTextureType.Depth,
        /// 2 = force ResolvedDepth.</summary>
        internal static int DepthSource { get; set; }
        /// <summary>Report the jitter of the previous (1) or the next (-1) frame instead of this one's (frame-pairing A-B lever).</summary>
        internal static int JitterReportDelay { get; set; }
        /// <summary>Per-fix bitmask for surgical A/B attribution of PerfFixes (default = PerfFixes.DefaultMask).</summary>
        internal static int PerfMask { get; set; }
        /// <summary>Frame-spike telemetry threshold in ms (0 = off in normal play). Set via PPCLI/reflection for live spike attribution.</summary>
        public static float SpikeThresholdMs { get; set; }

        private static int _spikeLastGc0, _spikeLastGc1, _spikeLastGc2;
        private static int _spikeLastFrame = -1;
        private static int _mipSweepFrame = -1;
        private static float _mipSweepTotalMs;
        private static int _mipSweepCount;
        private static int _decalReplaceFrame = -1;
        private static float _decalReplaceTotalMs;
        private static float _decalReplaceMaxMs;
        private static int _decalReplaceCount;
        private static int _decalWarmupHits;
        private static string _decalSlowestCam;

        internal static void RecordMipSweep(float ms)
        {
            int frame = UnityEngine.Time.frameCount;
            if (_mipSweepFrame != frame)
            {
                _mipSweepFrame = frame;
                _mipSweepTotalMs = 0f;
                _mipSweepCount = 0;
            }
            _mipSweepTotalMs += ms;
            _mipSweepCount++;
        }

        internal static void RecordDecalReplace(float ms, bool wasWarmup, string camName = null)
        {
            int frame = UnityEngine.Time.frameCount;
            if (_decalReplaceFrame != frame)
            {
                _decalReplaceFrame = frame;
                _decalReplaceTotalMs = 0f;
                _decalReplaceMaxMs = 0f;
                _decalReplaceCount = 0;
                _decalWarmupHits = 0;
                _decalSlowestCam = null;
            }
            _decalReplaceTotalMs += ms;
            _decalReplaceCount++;
            if (wasWarmup) _decalWarmupHits++;
            if (ms >= _decalReplaceMaxMs)
            {
                _decalReplaceMaxMs = ms;
                _decalSlowestCam = camName;
            }
        }

        private static void ClearSpikeEvents()
        {
            _mipSweepFrame = -1;
            _mipSweepTotalMs = 0f;
            _mipSweepCount = 0;
            _decalReplaceFrame = -1;
            _decalReplaceTotalMs = 0f;
            _decalReplaceMaxMs = 0f;
            _decalReplaceCount = 0;
            _decalWarmupHits = 0;
            _decalSlowestCam = null;
        }

        internal static void CheckSpike(float dt)
        {
            int frame = UnityEngine.Time.frameCount;
            int g0 = System.GC.CollectionCount(0);
            int g1 = System.GC.CollectionCount(1);
            int g2 = System.GC.CollectionCount(2);
            if (_spikeLastFrame < 0)
            {
                _spikeLastGc0 = g0;
                _spikeLastGc1 = g1;
                _spikeLastGc2 = g2;
                _spikeLastFrame = frame;
                return;
            }
            float dtMs = dt * 1000f;
            if (dtMs >= SpikeThresholdMs)
            {
                int d0 = g0 - _spikeLastGc0;
                int d1 = g1 - _spikeLastGc1;
                int d2 = g2 - _spikeLastGc2;
                bool hasMip = _mipSweepFrame == frame || _mipSweepFrame == frame - 1;
                float mipMs = hasMip ? _mipSweepTotalMs : 0f;
                int mipN = hasMip ? _mipSweepCount : 0;
                bool hasDec = _decalReplaceFrame == frame || _decalReplaceFrame == frame - 1;
                float decTotalMs = hasDec ? _decalReplaceTotalMs : 0f;
                float decMaxMs = hasDec ? _decalReplaceMaxMs : 0f;
                int decN = hasDec ? _decalReplaceCount : 0;
                int warmN = hasDec ? _decalWarmupHits : 0;
                string decCam = hasDec && !string.IsNullOrEmpty(_decalSlowestCam) ? _decalSlowestCam : "-";
                UnityEngine.Camera main = UnityEngine.Camera.main;
                string dtm = main ? main.depthTextureMode.ToString() : "none";
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                RenderforgeMod.Instance?.Logger.LogInfo(
                    "[Spike] frame=" + frame
                    + " dt=" + dtMs.ToString("F2", ci) + "ms"
                    + " gc=" + d0 + "/" + d1 + "/" + d2
                    + " mipSw=" + mipMs.ToString("F2", ci) + "ms(n=" + mipN + ")"
                    + " decRep=" + decTotalMs.ToString("F2", ci) + "ms(max=" + decMaxMs.ToString("F2", ci)
                    + ",n=" + decN + ",warm=" + warmN + ",cam=" + decCam + ")"
                    + " dtm=" + dtm);
            }
            _spikeLastGc0 = g0;
            _spikeLastGc1 = g1;
            _spikeLastGc2 = g2;
            _spikeLastFrame = frame;
        }

        /// <summary>PPCLI setter: {"op":"invoke","type":"Renderforge.Diagnostics","assembly":"Renderforge","member":"SetSpikeThreshold","args":[30.0]}.</summary>
        public static string SetSpikeThreshold(float ms)
        {
            SpikeThresholdMs = ms > 0f ? ms : 0f;
            _spikeLastFrame = -1;
            ClearSpikeEvents();
            return "spikeThresholdMs=" + SpikeThresholdMs.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        }

        // Frame-time sampler (PPCLI FrameStats): the driver's Update records Time.unscaledDeltaTime while Sampling.
        internal static bool Sampling;
        private static readonly float[] frameTimes = new float[16384];
        private static int frameTimeCount;
        private static float sampleStart, sampleEnd;

        internal static void SampleFrame(float dt)
        {
            if (frameTimeCount >= frameTimes.Length) { Sampling = false; return; }
            frameTimes[frameTimeCount++] = dt;
            if (frameTimeCount == frameTimes.Length) { sampleEnd = UnityEngine.Time.realtimeSinceStartup; Sampling = false; }
        }

        /// <summary>start = true: clear and record; false: stop and report base-frame count, fps and frame-time percentiles (ms).</summary>
        internal static string FrameStats(bool start)
        {
            if (start) { frameTimeCount = 0; sampleStart = sampleEnd = UnityEngine.Time.realtimeSinceStartup; Sampling = true; return "sampling"; }
            float end = Sampling ? UnityEngine.Time.realtimeSinceStartup : sampleEnd;
            Sampling = false;
            int n = frameTimeCount;
            if (n == 0) return "frames=0";
            float span = end - sampleStart;
            var s = new float[n];
            System.Array.Copy(frameTimes, s, n);
            System.Array.Sort(s);
            System.Func<float, string> ms = v => (v * 1000f).ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
            return "frames=" + n + " fps=" + (n / UnityEngine.Mathf.Max(span, 1e-3f)).ToString("F1", System.Globalization.CultureInfo.InvariantCulture)
                 + " p50=" + ms(s[n / 2]) + " p99=" + ms(s[System.Math.Min(n - 1, n * 99 / 100)]) + " max=" + ms(s[n - 1]);
        }

        internal static void Reset()
        {
            Sampling = false;
            MvFilter = true;
            DepthSource = 0;
            JitterReportDelay = 0;
            BiasMaskMode = 0;
            MarkerOverlay = true;
            MarkerCraft = true;
            MarkerPoseDelay = -1;
            MarkerLights = 7;
            View = DebugView.None;
            MvJittered = false;
            D3D12SrgbViews = false;
            D3D12ColorDesc = false;
            D3D12HalfColor = true;
            JitterReportSignX = 1;
            JitterReportSignY = 1;
            JitterScale = 1f;
            JitterReportSwapXY = false;
            JitterConstEnabled = false;
            JitterConstX = 0f;
            JitterConstY = 0f;
            ForceReset = false;
            PerfMask = PerfFixes.DefaultMask;
            SpikeThresholdMs = 0f;
            _spikeLastFrame = -1;
            ClearSpikeEvents();
        }
    }
}
