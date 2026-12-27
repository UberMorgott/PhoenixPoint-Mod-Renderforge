using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using Base;
using Base.Assets;
using Base.Core;
using Base.Defs;
using Base.Levels;
using Base.Platforms;
using Base.Serialization;
using Base.Serialization.General;
using Base.Serialization.Streams;
using Base.Utils;
using HarmonyLib;
using PhoenixPoint.Common.Game;
using PhoenixPoint.Common.Levels.Params;
using PhoenixPoint.Common.Saves;
using PhoenixPoint.Common.UI;
using PhoenixPoint.Geoscape.Entities;
using PhoenixPoint.Geoscape.Events;
using PhoenixPoint.Geoscape.Levels;
using PhoenixPoint.Tactical.Levels;
using UnityEngine;

namespace Renderforge
{
    /// <summary>Verified safe loading-screen and save/load accelerators (gated on PerfFixes.BitLoadBoost):
    /// 1) TacticalNavLinkCreator EXIT rebuild skip (Playing->Loaded) + cached ProceduralNavLinks parent Transform,
    /// 2) GeoLevelController illustration roots retention across Tactical transitions (Hints, Research Icons, Site Encounters),
    /// 3) Application.backgroundLoadingPriority = ThreadPriority.High during Level.State.Loading (restored via Level.LoadCrt try/finally + SetState + Reset),
    /// 4) 2-entry full-byte-verified GZip decompression LRU cache for .zsav FileStream &amp; embedded MemoryStream reads,
    /// 5) Bulk byte[] binary serialization/deserialization fast-path (bit-for-bit [03, val] parity),
    /// 6) DefRepository single-pass AssureGuid2Def, O(1) order-preserving GetAllDefs cache &amp; HashSet IsRuntimeDef.</summary>
    internal static class PerfLoadBoost
    {
        private const int MaxGzipCacheEntries = 2;
        private const int MaxGzipCachedBytes = 64 * 1024 * 1024;
        private const int BulkChunkPairs = 4096;

        // ---- Stats reported via PerfFixes.GetStats()
        private static long _navExitSkips;
        private static long _navLinkFastCreates;
        private static long _geoRetains;
        private static long _geoRetainReuses;
        private static long _geoRetainedRoots;
        private static long _bgPriorityBoosts;
        private static long _gzipHits;
        private static long _gzipMisses;
        private static long _byteArrWrites;
        private static long _byteArrReads;
        private static long _byteArrBytes;
        private static long _defAllHits;
        private static long _defRuntimeHits;

        // =====================================================================
        // 1) TacticalNavLinkCreator — cached ProceduralNavLinks parent
        // =====================================================================
        private static Transform _cachedNavLinksParent;
        private static string _cachedNavLinksParentPath;

        internal static readonly MethodInfo NavLinkOnLevelStateChangedMethod = AccessTools.Method(
            typeof(TacticalNavLinkCreator),
            nameof(TacticalNavLinkCreator.OnLevelStateChanged),
            new[] { typeof(Level), typeof(Level.State), typeof(Level.State) });

        internal static readonly MethodInfo NavLinkCreateNavLinksMethod = AccessTools.Method(
            typeof(TacticalNavLinkCreator),
            "CreateNavLinks",
            new[] { typeof(Bounds), typeof(TacticalNavLinkCreator.NavLinksOfAgent) });

        internal static readonly MethodInfo UnityUtilFindOrCreateMethod = AccessTools.Method(
            typeof(UnityUtil),
            nameof(UnityUtil.FindOrCreate),
            new[] { typeof(string), typeof(bool) });

        internal static readonly MethodInfo FastFindOrCreateNavLinkMethod = AccessTools.Method(
            typeof(PerfLoadBoost),
            nameof(FastFindOrCreateNavLink),
            new[] { typeof(string), typeof(bool) });

        internal static bool HandleNavLinkStateChanged(Level.State prevState, Level.State state)
        {
            if (state == Level.State.Loading || state == Level.State.Unloading || state == Level.State.NotLoaded)
            {
                _cachedNavLinksParent = null;
                _cachedNavLinksParentPath = null;
            }
            if (!PerfFixes.IsOn(PerfFixes.BitLoadBoost))
                return true;
            if (state == Level.State.Loaded && prevState != Level.State.Loading)
            {
                _navExitSkips++;
                return false;
            }
            return true;
        }

        internal static GameObject FastFindOrCreateNavLink(string path, bool canCreate)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitLoadBoost) || !canCreate || string.IsNullOrEmpty(path))
                return UnityUtil.FindOrCreate(path, canCreate);

            string navRoot = NavMeshMap.NavigableRootPath;
            if (string.IsNullOrEmpty(navRoot))
                return UnityUtil.FindOrCreate(path, canCreate);

            string parentPath = navRoot + "/ProceduralNavLinks";
            if (path.Length <= parentPath.Length + 1
                || path[parentPath.Length] != '/'
                || !path.StartsWith(parentPath, StringComparison.Ordinal))
            {
                return UnityUtil.FindOrCreate(path, canCreate);
            }

            string childName = path.Substring(parentPath.Length + 1);
            if (childName.IndexOf('/') >= 0)
                return UnityUtil.FindOrCreate(path, canCreate);

            if (_cachedNavLinksParent == null
                || !string.Equals(_cachedNavLinksParentPath, parentPath, StringComparison.Ordinal)
                || !_cachedNavLinksParent.gameObject.scene.IsValid()
                || !_cachedNavLinksParent.gameObject.scene.isLoaded)
            {
                GameObject parentGo = UnityUtil.FindOrCreate(parentPath, true);
                if (parentGo == null)
                    return UnityUtil.FindOrCreate(path, canCreate);
                _cachedNavLinksParent = parentGo.transform;
                _cachedNavLinksParentPath = parentPath;
            }

            GameObject go = new GameObject(childName);
            go.transform.SetParent(_cachedNavLinksParent, worldPositionStays: false);
            _navLinkFastCreates++;
            return go;
        }

        // =====================================================================
        // 2) GeoLevelController — Geo illustration roots retention
        // =====================================================================
        private static readonly AccessTools.FieldRef<AssetsReferencesLoader, HashSet<object>> _loaderOwnedRootsRef =
            CreateFieldRef<AssetsReferencesLoader, HashSet<object>>("_ownedRoots");

        // Accessed via reflection so Renderforge does not need a compile-time ref to Unity.Addressables.
        private static readonly FieldInfo _researchIconField =
            AccessTools.Field(typeof(ResearchViewElementDef), "ResearchIcon");

        internal static readonly MethodInfo GeoOnDestroyMethod = AccessTools.Method(
            typeof(GeoLevelController), "OnDestroy");

        internal static readonly MethodInfo GeoOnLevelLoadedMethod = AccessTools.Method(
            typeof(GeoLevelController), "OnLevelLoaded", new[] { typeof(Level) });

        internal static readonly MethodInfo GeoOnLevelStartMethod = AccessTools.Method(
            typeof(GeoLevelController), "OnLevelStart", new[] { typeof(Level) });

        internal static readonly MethodInfo GeoWarmStuffHereMethod = AccessTools.Method(
            typeof(GeoLevelController), nameof(GeoLevelController.WarmStuffHere));

        internal static readonly MethodInfo GeoPreloadMoveNextMethod =
            GetIteratorMoveNext(AccessTools.Method(typeof(GeoLevelController), "PreloadAssets", new[] { typeof(GeoscapeGameParams) }));

        internal static readonly MethodInfo SaveMgrOnReturnToMainMenuMethod = AccessTools.Method(
            typeof(PhoenixSaveManager), nameof(PhoenixSaveManager.OnReturnToMainMenu));

        internal static readonly MethodInfo SaveMgrOnGoingToMainMenuMethod = AccessTools.Method(
            typeof(PhoenixSaveManager), nameof(PhoenixSaveManager.OnGoingToMainMenu));

        internal static readonly MethodInfo SaveMgrDeleteCurrentGeoMethod = AccessTools.Method(
            typeof(PhoenixSaveManager), nameof(PhoenixSaveManager.DeleteCurrentGeoscapeRecord));

        private static AssetsReferencesLoader _retainedGeoLoader;
        private static bool _suppressGeoRetain;

        internal static bool GeoRetainReady => _loaderOwnedRootsRef != null;

        internal static void SuppressAndReleaseGeoRetain()
        {
            _suppressGeoRetain = true;
            ReleaseRetainedGeoLoader();
        }

        internal static void ReleaseRetainedGeoLoader()
        {
            AssetsReferencesLoader loader = _retainedGeoLoader;
            _retainedGeoLoader = null;
            if (loader == null)
                return;
            try
            {
                loader.Dispose();
            }
            catch (Exception)
            {
                // AssetsManager may already be torn down on application quit.
            }
        }

        internal static void HandleGeoOnDestroy(GeoLevelController geo)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitLoadBoost) || _suppressGeoRetain)
            {
                ReleaseRetainedGeoLoader();
                return;
            }
            if (geo == null || geo.AssetsLoader == null || _retainedGeoLoader != null)
                return;
            if (geo.AssetsLoader.IsLoading || geo.AssetsLoader.LoadedCount == 0)
                return;
            if (_loaderOwnedRootsRef == null)
                return;

            GameObject gameGo = GameUtl.Game();
            if (gameGo == null || gameGo.GetComponent<Game>() == null || GameUtl.GameComponent<AssetsManager>() == null)
                return;

            HashSet<object> owned = _loaderOwnedRootsRef(geo.AssetsLoader);
            if (owned == null || owned.Count == 0)
                return;

            List<object> roots = new List<object>(256);
            HashSet<object> seen = new HashSet<object>();

            GeoscapeTutorial tutorial = geo.GetComponent<GeoscapeTutorial>();
            if (tutorial != null && tutorial.TutorialStepsDef != null && tutorial.TutorialStepsDef.Hints != null)
            {
                List<GeoscapeTutorialStep> hints = tutorial.TutorialStepsDef.Hints;
                for (int i = 0; i < hints.Count; i++)
                {
                    object h = hints[i];
                    if (h != null && owned.Contains(h) && seen.Add(h))
                        roots.Add(h);
                }
            }

            PhoenixGame phoenixGame = GameUtl.GameComponent<PhoenixGame>();
            DefRepository repo = phoenixGame != null ? phoenixGame.Repo : null;
            if (repo != null)
            {
                if (_researchIconField != null)
                {
                    foreach (ResearchViewElementDef def in GetAllDefsCached<ResearchViewElementDef>(repo))
                    {
                        if (def == null) continue;
                        object icon = _researchIconField.GetValue(def);
                        if (icon != null && owned.Contains(icon) && seen.Add(icon))
                            roots.Add(icon);
                    }
                }
                foreach (SiteEncountersArtCollectionDef def in GetAllDefsCached<SiteEncountersArtCollectionDef>(repo))
                {
                    if (def != null && owned.Contains(def) && seen.Add(def))
                        roots.Add(def);
                }
            }

            if (roots.Count == 0)
                return;

            AssetsReferencesLoader loader = null;
            try
            {
                loader = new AssetsReferencesLoader();
                loader.StartLoadingRoots(roots, "Renderforge.GeoIllustrations");
                _retainedGeoLoader = loader;
                _geoRetains++;
                _geoRetainedRoots = roots.Count;
            }
            catch (Exception)
            {
                if (loader != null)
                {
                    try { loader.Dispose(); }
                    catch (Exception) { }
                }
            }
        }

        internal static void HandleGeoOnLevelLoaded()
        {
            _suppressGeoRetain = false;
            if (_retainedGeoLoader != null)
            {
                _geoRetainReuses++;
                ReleaseRetainedGeoLoader();
            }
        }

        // =====================================================================
        // 3) backgroundLoadingPriority boost during Level.State.Loading
        // =====================================================================
        internal static readonly MethodInfo LevelSetStateMethod = AccessTools.Method(
            typeof(Level), "SetState", new[] { typeof(Level.State) });

        internal static readonly MethodInfo LevelLoadCrtMethod = AccessTools.Method(
            typeof(Level), nameof(Level.LoadCrt), new[] { typeof(LevelSceneBinding) });

        private static readonly AccessTools.FieldRef<Level, bool> _levelInTransitionRef =
            CreateFieldRef<Level, bool>("_inStateTransition");

        private static bool _bgPriorityBoosted;
        private static UnityEngine.ThreadPriority _savedBgPriority;
        private static Level _bgBoostLevel;

        private static void RestoreBackgroundPriority()
        {
            if (!_bgPriorityBoosted)
                return;
            _bgPriorityBoosted = false;
            _bgBoostLevel = null;
            try
            {
                Application.backgroundLoadingPriority = _savedBgPriority;
            }
            catch (Exception) { }
        }

        internal static void HandleLevelSetStatePrefix(Level level, Level.State state)
        {
            if (level == null || level.CurrentState == state)
                return;
            if (_levelInTransitionRef != null && _levelInTransitionRef(level))
                return;

            // Release retained Geoscape illustrations when entering Menu or Game Summary.
            if (state == Level.State.Loading
                && (level.LevelParams is MenuLevelParams || level.LevelParams is GameSummaryParams))
            {
                _suppressGeoRetain = true;
                ReleaseRetainedGeoLoader();
            }

            if (!PerfFixes.IsOn(PerfFixes.BitLoadBoost))
            {
                RestoreBackgroundPriority();
                return;
            }

            if (state == Level.State.Loading)
            {
                if (!_bgPriorityBoosted)
                {
                    _savedBgPriority = Application.backgroundLoadingPriority;
                    _bgPriorityBoosted = true;
                }
                _bgBoostLevel = level;
                Application.backgroundLoadingPriority = UnityEngine.ThreadPriority.High;
                _bgPriorityBoosts++;
            }
            else if (state == Level.State.Playing
                || (level == _bgBoostLevel && state != Level.State.Loaded))
            {
                RestoreBackgroundPriority();
            }
        }

        internal static void HandleLevelSetStateFinalizer(Exception ex)
        {
            if (ex != null)
            {
                RestoreBackgroundPriority();
            }
        }

        internal static void HandleLevelLoadCrtPostfix(Level level, ref IEnumerator<NextUpdate> result)
        {
            if (result == null || !PerfFixes.IsOn(PerfFixes.BitLoadBoost))
                return;
            result = WrapLoadCrt(level, result);
        }

        private static IEnumerator<NextUpdate> WrapLoadCrt(Level level, IEnumerator<NextUpdate> inner)
        {
            try
            {
                while (inner.MoveNext())
                {
                    yield return inner.Current;
                }
            }
            finally
            {
                try
                {
                    inner.Dispose();
                }
                finally
                {
                    if (_bgBoostLevel == level)
                    {
                        RestoreBackgroundPriority();
                    }
                }
            }
        }

        // =====================================================================
        // 4) 2-entry GZip Decompression LRU Cache (exact compressed-byte verified)
        // =====================================================================
        private sealed class GzipCacheEntry
        {
            public bool IsFile;
            public string NormalizedPath;
            public string FileName;
            public byte[] CompressedData;
            public byte[] Data;
            public int Length;
        }

        private static readonly object _gzipLock = new object();
        private static readonly GzipCacheEntry[] _gzipLru = new GzipCacheEntry[MaxGzipCacheEntries];

        internal static readonly MethodInfo SerializerReadMethod = AccessTools.Method(
            typeof(Serializer),
            nameof(Serializer.Read),
            new[]
            {
                typeof(string),
                typeof(Stream),
                typeof(bool),
                typeof(Serializer.ProcessSectionsDelegate),
                typeof(ByRef<bool>)
            });

        internal static readonly MethodInfo SerializerWriteSectionsMethod = AccessTools.Method(
            typeof(Serializer),
            nameof(Serializer.Write),
            new[]
            {
                typeof(IList<IWriteSection>),
                typeof(string),
                typeof(Stream),
                typeof(bool),
                typeof(ByRef<bool>),
                typeof(TimeSlice)
            });

        internal static readonly MethodInfo PlatformDataWithRecordMethod = AccessTools.Method(
            typeof(PlatformData),
            nameof(PlatformData.WithRecord),
            new[]
            {
                typeof(string),
                typeof(PlatformData.OpenMode),
                typeof(Func<Stream, IEnumerator<NextUpdate>>),
                typeof(ByRef<bool>),
                typeof(bool)
            });

        internal static readonly MethodInfo PlatformDataDeleteRecordMethod = AccessTools.Method(
            typeof(PlatformData),
            nameof(PlatformData.DeleteRecord),
            new[] { typeof(string), typeof(ByRef<bool>) });

        internal static readonly MethodInfo PlatformDataMoveRecordMethod = AccessTools.Method(
            typeof(PlatformData),
            nameof(PlatformData.MoveRecord),
            new[] { typeof(string), typeof(string), typeof(ByRef<bool>) });

        private static bool IsZippedExtension(string ext)
        {
            return ext != null && ext.Length > 1 && (ext[1] == 'z' || ext[1] == 'Z');
        }

        private static string StripZipFlag(string ext)
        {
            return ext.Remove(1, 1);
        }

        private static string NormalizePath(string path)
        {
            return string.IsNullOrEmpty(path) ? string.Empty : path.Replace('\\', '/');
        }

        private static void PromoteLru(int index)
        {
            if (index <= 0)
                return;
            GzipCacheEntry hit = _gzipLru[index];
            for (int i = index; i > 0; i--)
                _gzipLru[i] = _gzipLru[i - 1];
            _gzipLru[0] = hit;
        }

        private static void InsertLru(GzipCacheEntry entry)
        {
            for (int i = MaxGzipCacheEntries - 1; i > 0; i--)
                _gzipLru[i] = _gzipLru[i - 1];
            _gzipLru[0] = entry;
        }

        internal static void EvictGzipByName(string pathOrName)
        {
            if (string.IsNullOrEmpty(pathOrName))
                return;
            string norm = NormalizePath(pathOrName);
            string fileName = Path.GetFileName(norm);
            lock (_gzipLock)
            {
                for (int i = 0; i < MaxGzipCacheEntries; i++)
                {
                    GzipCacheEntry e = _gzipLru[i];
                    if (e != null && e.IsFile
                        && (string.Equals(e.NormalizedPath, norm, StringComparison.OrdinalIgnoreCase)
                            || (!string.IsNullOrEmpty(fileName)
                                && string.Equals(e.FileName, fileName, StringComparison.OrdinalIgnoreCase))))
                    {
                        _gzipLru[i] = null;
                    }
                }
            }
        }

        internal static void EvictAllGzipFiles()
        {
            lock (_gzipLock)
            {
                for (int i = 0; i < MaxGzipCacheEntries; i++)
                {
                    if (_gzipLru[i] != null && _gzipLru[i].IsFile)
                        _gzipLru[i] = null;
                }
            }
        }

        internal static void EvictAllGzipMemory()
        {
            lock (_gzipLock)
            {
                for (int i = 0; i < MaxGzipCacheEntries; i++)
                {
                    if (_gzipLru[i] != null && !_gzipLru[i].IsFile)
                        _gzipLru[i] = null;
                }
            }
        }

        private static void ClearGzipCache()
        {
            lock (_gzipLock)
            {
                for (int i = 0; i < MaxGzipCacheEntries; i++)
                    _gzipLru[i] = null;
            }
        }

        private static unsafe bool BytesEqual(byte[] a, int aOff, byte[] b, int bOff, int len)
        {
            if (len == 0)
                return true;
            if (a == null || b == null || aOff < 0 || bOff < 0 || aOff + len > a.Length || bOff + len > b.Length)
                return false;

            fixed (byte* pa0 = &a[aOff])
            fixed (byte* pb0 = &b[bOff])
            {
                byte* pa = pa0;
                byte* pb = pb0;
                int i = 0;
                int limit8 = len & ~7;
                for (; i < limit8; i += 8)
                {
                    if (*(long*)(pa + i) != *(long*)(pb + i))
                        return false;
                }
                for (; i < len; i++)
                {
                    if (pa[i] != pb[i])
                        return false;
                }
                return true;
            }
        }

        private static bool TryDecompressGzip(byte[] compressed, int offset, int count, out byte[] data, out int length)
        {
            data = null;
            length = 0;
            int initCap = count > 0
                ? (int)Math.Min(Math.Max((long)count * 4L, 65536L), 4L * 1024L * 1024L)
                : 65536;
            try
            {
                MemoryStream dest = new MemoryStream(initCap);
                using (MemoryStream src = new MemoryStream(compressed, offset, count, writable: false))
                using (GZipStream gz = new GZipStream(src, CompressionMode.Decompress, leaveOpen: true))
                {
                    gz.CopyTo(dest, 65536);
                }
                if (dest.Length > int.MaxValue)
                    return false;
                data = dest.GetBuffer();
                length = (int)dest.Length;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static GzipCacheEntry TryLookupGzipLru(byte[] compressed, int offset, int count)
        {
            lock (_gzipLock)
            {
                for (int i = 0; i < MaxGzipCacheEntries; i++)
                {
                    GzipCacheEntry e = _gzipLru[i];
                    if (e != null && e.CompressedData != null
                        && e.CompressedData.Length == count
                        && BytesEqual(e.CompressedData, 0, compressed, offset, count))
                    {
                        PromoteLru(i);
                        return e;
                    }
                }
            }
            return null;
        }

        internal static void HandleSerializerReadPrefix(ref string formatExtension, ref Stream stream, ref bool disposeStream)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitLoadBoost))
                return;
            if (stream == null || !stream.CanSeek || stream.Position != 0L || !IsZippedExtension(formatExtension))
                return;

            FileStream fs = stream as FileStream;
            if (fs != null)
            {
                string normPath = NormalizePath(fs.Name);
                long fileSize;
                try { fileSize = fs.Length; }
                catch (Exception) { return; }
                if (fileSize < 18L || fileSize > MaxGzipCachedBytes)
                    return;

                int srcLen = (int)fileSize;
                byte[] raw = new byte[srcLen];
                try
                {
                    if (ReadExact(fs, raw, srcLen) != srcLen)
                    {
                        fs.Position = 0L;
                        return;
                    }
                }
                catch (Exception)
                {
                    try { fs.Position = 0L; }
                    catch (Exception) { }
                    return;
                }

                GzipCacheEntry hit = TryLookupGzipLru(raw, 0, srcLen);
                if (hit != null)
                {
                    _gzipHits++;
                    if (disposeStream)
                        stream.Dispose();
                    formatExtension = StripZipFlag(formatExtension);
                    stream = new MemoryStream(hit.Data, 0, hit.Length, writable: false);
                    disposeStream = true;
                    return;
                }

                byte[] decompressed;
                int decompressedLen;
                if (!TryDecompressGzip(raw, 0, srcLen, out decompressed, out decompressedLen))
                {
                    try { fs.Position = 0L; }
                    catch (Exception) { }
                    return;
                }

                _gzipMisses++;
                if (decompressedLen <= MaxGzipCachedBytes)
                {
                    GzipCacheEntry entry = new GzipCacheEntry
                    {
                        IsFile = true,
                        NormalizedPath = normPath,
                        FileName = Path.GetFileName(normPath),
                        CompressedData = raw,
                        Data = decompressed,
                        Length = decompressedLen
                    };
                    lock (_gzipLock) { InsertLru(entry); }
                }

                if (disposeStream)
                    stream.Dispose();
                formatExtension = StripZipFlag(formatExtension);
                stream = new MemoryStream(decompressed, 0, decompressedLen, writable: false);
                disposeStream = true;
                return;
            }

            MemoryStream ms = stream as MemoryStream;
            if (ms != null)
            {
                long len64 = ms.Length;
                if (len64 < 18L || len64 > MaxGzipCachedBytes)
                    return;

                int srcLen = (int)len64;
                byte[] srcBuf;
                int srcOff;
                bool ownsBuf;
                ArraySegment<byte> seg;
                if (ms.TryGetBuffer(out seg) && seg.Count == srcLen)
                {
                    srcBuf = seg.Array;
                    srcOff = seg.Offset;
                    ownsBuf = false;
                }
                else
                {
                    srcBuf = new byte[srcLen];
                    srcOff = 0;
                    ownsBuf = true;
                    int got = ReadExact(ms, srcBuf, srcLen);
                    ms.Position = 0L;
                    if (got != srcLen)
                        return;
                }

                GzipCacheEntry hit = TryLookupGzipLru(srcBuf, srcOff, srcLen);
                if (hit != null)
                {
                    _gzipHits++;
                    if (disposeStream)
                        stream.Dispose();
                    formatExtension = StripZipFlag(formatExtension);
                    stream = new MemoryStream(hit.Data, 0, hit.Length, writable: false);
                    disposeStream = true;
                    return;
                }

                byte[] decompressed;
                int decompressedLen;
                if (!TryDecompressGzip(srcBuf, srcOff, srcLen, out decompressed, out decompressedLen))
                {
                    try { ms.Position = 0L; }
                    catch (Exception) { }
                    return;
                }

                _gzipMisses++;
                if (decompressedLen <= MaxGzipCachedBytes)
                {
                    // Private copy prevents external in-place MemoryStream writes from mutating cached key bytes.
                    byte[] storedCompressed;
                    if (ownsBuf)
                    {
                        storedCompressed = srcBuf;
                    }
                    else
                    {
                        storedCompressed = new byte[srcLen];
                        Buffer.BlockCopy(srcBuf, srcOff, storedCompressed, 0, srcLen);
                    }
                    GzipCacheEntry entry = new GzipCacheEntry
                    {
                        IsFile = false,
                        CompressedData = storedCompressed,
                        Data = decompressed,
                        Length = decompressedLen
                    };
                    lock (_gzipLock) { InsertLru(entry); }
                }

                if (disposeStream)
                    stream.Dispose();
                formatExtension = StripZipFlag(formatExtension);
                stream = new MemoryStream(decompressed, 0, decompressedLen, writable: false);
                disposeStream = true;
            }
        }

        // =====================================================================
        // 5) Bulk byte[] Binary Serialization / Deserialization Fast-Path
        // =====================================================================
        private delegate bool ReadTypeAndCreateInstanceFn(
            ref object o,
            out SerializationType objType,
            SerializationReader reader,
            Type expectedType);

        internal static readonly MethodInfo WriteCollectionMethod = AccessTools.Method(
            typeof(SerializationType),
            "WriteCollection",
            new[] { typeof(SerializationType), typeof(object), typeof(SerializationWriter), typeof(bool) });

        internal static readonly MethodInfo ReadArrayMethod = AccessTools.Method(
            typeof(SerializationType),
            "ReadArray",
            new[] { typeof(SerializationType), typeof(object).MakeByRefType(), typeof(SerializationReader) });

        private static readonly Action<object, SerializationWriter, bool> _writeMembersFn =
            CreateMethodDelegate<Action<object, SerializationWriter, bool>>(
                AccessTools.Method(typeof(SerializationType), "WriteMembers",
                    new[] { typeof(object), typeof(SerializationWriter), typeof(bool) }));

        private static readonly ReadTypeAndCreateInstanceFn _readTypeAndCreateFn =
            CreateMethodDelegate<ReadTypeAndCreateInstanceFn>(
                AccessTools.Method(typeof(SerializationType), "ReadTypeAndCreateInstance",
                    new[] { typeof(object).MakeByRefType(), typeof(SerializationType).MakeByRefType(), typeof(SerializationReader), typeof(Type) }));

        private static readonly AccessTools.FieldRef<BinWriteStream, BinaryWriter> _binWriteWriterRef =
            CreateFieldRef<BinWriteStream, BinaryWriter>("_writer");

        private static readonly AccessTools.FieldRef<BinReadStream, BinaryReader> _binReadReaderRef =
            CreateFieldRef<BinReadStream, BinaryReader>("_reader");

        private static readonly AccessTools.FieldRef<SerializationType, List<SerializationType>> _callbackTypesRef =
            CreateFieldRef<SerializationType, List<SerializationType>>("_callbackTypes");

        private static readonly Type _binSectionDataType =
            typeof(BinReadStream).GetNestedType("SectionData", BindingFlags.NonPublic);

        private static readonly FieldInfo _sectionReadPosField =
            _binSectionDataType != null ? AccessTools.Field(_binSectionDataType, "ReadPos") : null;

        private static readonly FieldInfo _sectionEndPosField =
            _binSectionDataType != null ? AccessTools.Field(_binSectionDataType, "EndPos") : null;

        private static readonly MethodInfo _stockValidateSerializedObjectMethod = AccessTools.Method(
            typeof(SerializationComponent),
            "OnValidateSerializedObject",
            new[] { typeof(object), typeof(Type), typeof(MemberInfo) });

        private static Serializer.ValidateSerializedObjectHandler _verifiedStockValidator;

        private static readonly byte[] _bulkWriteScratch = new byte[BulkChunkPairs * 2];
        private static bool _inBulkWrite;

        private static readonly byte[] _bulkReadScratch = new byte[BulkChunkPairs * 2];
        private static bool _inBulkRead;

        internal static bool ByteArrayWriteReady =>
            WriteCollectionMethod != null && _writeMembersFn != null && _binWriteWriterRef != null;

        internal static bool ByteArrayReadReady =>
            ReadArrayMethod != null && _readTypeAndCreateFn != null && _binReadReaderRef != null
            && _binSectionDataType != null && _sectionReadPosField != null && _sectionEndPosField != null;

        private static bool HasAnyCallback(SerializationType st)
        {
            if (st.PreWriteCallback != null || st.PostReadCallback != null || st.ShouldSerializeMemberCallback != null)
                return true;
            if (_callbackTypesRef != null)
            {
                List<SerializationType> list = _callbackTypesRef(st);
                if (list != null && list.Count > 0)
                    return true;
            }
            return false;
        }

        private static bool IsStockOrNullValidator(Serializer.ValidateSerializedObjectHandler handler)
        {
            if (handler == null)
                return true;
            if (ReferenceEquals(handler, _verifiedStockValidator))
                return true;
            if (_stockValidateSerializedObjectMethod == null)
                return false;
            // Stock SerializationComponent.OnValidateSerializedObject only checks destroyed UnityEngine.Object
            // instances, which is a guaranteed no-op for byte elements; fall back to vanilla if any custom subscriber exists.
            if (handler.Method != _stockValidateSerializedObjectMethod || !(handler.Target is SerializationComponent))
                return false;
            Delegate[] invocationList = handler.GetInvocationList();
            if (invocationList == null || invocationList.Length != 1)
                return false;
            if (invocationList[0].Method != _stockValidateSerializedObjectMethod || !(invocationList[0].Target is SerializationComponent))
                return false;
            _verifiedStockValidator = handler;
            return true;
        }

        internal static bool HandleWriteCollectionPrefix(
            SerializationType serializationType,
            object o,
            SerializationWriter writer,
            bool insideCreateParam)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitLoadBoost))
                return true;
            if (!(o is byte[] bytes) || serializationType == null || writer == null)
                return true;
            if (serializationType.Type != typeof(byte[]) || serializationType.ElementType == null || serializationType.ElementType.Type != typeof(byte))
                return true;
            if (!serializationType.ElementType.IsBasic || !serializationType.ElementType.IsEmbedded)
                return true;
            if (writer.Serializer == null
                || !IsStockOrNullValidator(writer.Serializer.ValidateSerializedObject)
                || HasAnyCallback(serializationType.ElementType))
                return true;

            BinWriteStream binWrite = writer.WriteStream as BinWriteStream;
            if (binWrite == null)
                return true;
            BinaryWriter bw = _binWriteWriterRef(binWrite);
            if (bw == null)
                return true;

            binWrite.OpenSection(withIDs: true);
            SerializationType runtimeType = writer.Serializer.GetSerializationType(typeof(byte[]));
            binWrite.WriteKey(SerializationID.TypeKey);
            writer.WriteType(runtimeType);
            _writeMembersFn(bytes, writer, insideCreateParam);
            binWrite.WriteKey(SerializationID.CollectionValuesKey);
            binWrite.OpenSection(withIDs: false);

            int len = bytes.Length;
            if (len > 0)
            {
                bool useScratch = !_inBulkWrite;
                byte[] chunk = useScratch ? _bulkWriteScratch : new byte[BulkChunkPairs * 2];
                if (useScratch) _inBulkWrite = true;
                try
                {
                    int offset = 0;
                    const byte byteTag = (byte)BinStream.ValueType.Byte; // 0x03
                    while (offset < len)
                    {
                        int n = len - offset;
                        if (n > BulkChunkPairs) n = BulkChunkPairs;
                        int outIdx = 0;
                        for (int i = 0; i < n; i++)
                        {
                            chunk[outIdx++] = byteTag;
                            chunk[outIdx++] = bytes[offset + i];
                        }
                        bw.Write(chunk, 0, outIdx);
                        offset += n;
                    }
                }
                finally
                {
                    if (useScratch) _inBulkWrite = false;
                }
            }

            binWrite.CloseSection();
            binWrite.CloseSection();

            _byteArrWrites++;
            _byteArrBytes += len;
            return false;
        }

        internal static bool HandleReadArrayPrefix(
            SerializationType serializationType,
            ref object o,
            SerializationReader reader,
            ref bool __result)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitLoadBoost))
                return true;
            if (serializationType == null || serializationType.Type != typeof(byte[]) || reader == null)
                return true;
            BinReadStream binRead = reader.ReadStream as BinReadStream;
            if (binRead == null)
                return true;

            if (binRead.ReadEmpty())
            {
                o = null;
                __result = true;
                return false;
            }
            if (!binRead.OpenSection(withIDs: true))
            {
                __result = false;
                return false;
            }

            SerializationType objType;
            bool flag = _readTypeAndCreateFn(ref o, out objType, reader, serializationType.Type);
            if (flag && o != null)
            {
                SerializationType elementType = objType.ElementType;
                binRead.ReadKey(SerializationID.CollectionValuesKey);
                flag = binRead.OpenSection(withIDs: false);
                if (flag)
                {
                    byte[] bytes = o as byte[];
                    if (bytes != null && elementType != null && elementType.Type == typeof(byte)
                        && elementType.IsBasic && !HasAnyCallback(elementType))
                    {
                        ReadByteArrayBulk(bytes, elementType, reader, binRead);
                    }
                    else
                    {
                        Array array = (Array)o;
                        int[] indices = new int[array.Rank];
                        for (int i = 0; i < array.Length; i++)
                        {
                            object o2 = null;
                            if (!elementType.Read(ref o2, reader))
                                break;
                            array.SetValue(o2, indices);
                            for (int d = array.Rank - 1; d >= 0; d--)
                            {
                                if (indices[d] < array.GetUpperBound(d))
                                {
                                    indices[d]++;
                                    break;
                                }
                                indices[d] = 0;
                            }
                        }
                    }
                    flag &= binRead.CloseSection();
                }
            }

            __result = flag & binRead.CloseSection();
            return false;
        }

        private static void ReadByteArrayBulk(
            byte[] bytes,
            SerializationType elementType,
            SerializationReader reader,
            BinReadStream binRead)
        {
            int len = bytes.Length;
            if (len == 0)
            {
                _byteArrReads++;
                return;
            }

            ReadStream.Section sec = binRead.CurrentSection;
            BinaryReader br = _binReadReaderRef(binRead);
            if (sec == null || br == null || sec.GetType() != _binSectionDataType)
            {
                ReadByteArrayVanillaFallback(bytes, 0, elementType, reader);
                return;
            }

            long readPos = (long)_sectionReadPosField.GetValue(sec);
            long endPos = (long)_sectionEndPosField.GetValue(sec);
            if (readPos < 0L || readPos >= endPos)
            {
                ReadByteArrayVanillaFallback(bytes, 0, elementType, reader);
                return;
            }

            Stream baseStream = br.BaseStream;
            baseStream.Position = readPos;

            int i = 0;
            bool useScratch = !_inBulkRead;
            byte[] chunk = useScratch ? _bulkReadScratch : new byte[BulkChunkPairs * 2];
            if (useScratch) _inBulkRead = true;
            try
            {
                const byte byteTag = (byte)BinStream.ValueType.Byte; // 0x03
                while (i < len)
                {
                    long availBytes = endPos - readPos;
                    if (availBytes < 2L)
                        break;

                    int pairs = len - i;
                    long availPairs = availBytes >> 1;
                    if (pairs > availPairs) pairs = (int)availPairs;
                    if (pairs > BulkChunkPairs) pairs = BulkChunkPairs;

                    int needBytes = pairs << 1;
                    int got = ReadExact(baseStream, chunk, needBytes);
                    int gotPairs = got >> 1;
                    if (gotPairs <= 0)
                        break;

                    bool tagMismatch = false;
                    int p = 0;
                    for (int k = 0; k < gotPairs; k++, p += 2)
                    {
                        if (chunk[p] != byteTag)
                        {
                            readPos += (long)k * 2L;
                            tagMismatch = true;
                            break;
                        }
                        bytes[i++] = chunk[p + 1];
                    }

                    if (tagMismatch)
                        break;

                    readPos += (long)gotPairs * 2L;
                    if (got < needBytes)
                        break;
                }
            }
            finally
            {
                if (useScratch) _inBulkRead = false;
            }

            _sectionReadPosField.SetValue(sec, readPos);
            baseStream.Position = readPos;

            if (i < len)
                ReadByteArrayVanillaFallback(bytes, i, elementType, reader);

            _byteArrReads++;
            _byteArrBytes += len;
        }

        private static int ReadExact(Stream s, byte[] buf, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = s.Read(buf, total, count - total);
                if (n <= 0)
                    break;
                total += n;
            }
            return total;
        }

        private static void ReadByteArrayVanillaFallback(byte[] bytes, int startIdx, SerializationType elementType, SerializationReader reader)
        {
            for (int i = startIdx; i < bytes.Length; i++)
            {
                object o2 = null;
                if (!elementType.Read(ref o2, reader))
                    break;
                bytes[i] = (byte)o2;
            }
        }

        // =====================================================================
        // 6) DefRepository — Type-Bucket GetAllDefs Cache + HashSet IsRuntimeDef
        // =====================================================================
        private sealed class DefRepoCache
        {
            public int GuidCount = -1;
            public Dictionary<Type, List<BaseDef>> ExactBuckets;
            public Dictionary<Type, ReadOnlyCollection<BaseDef>> ExactViews;
            public Dictionary<Type, ReadOnlyCollection<BaseDef>> InheritedViews;
            public Dictionary<Type, object> TypedViews;

            public int RuntimeCount = -1;
            public HashSet<BaseDef> RuntimeSet;
        }

        private static ConditionalWeakTable<DefRepository, DefRepoCache> _defCaches =
            new ConditionalWeakTable<DefRepository, DefRepoCache>();

        private static readonly AccessTools.FieldRef<DefRepository, Dictionary<string, BaseDef>> _defGuid2DefRef =
            CreateFieldRef<DefRepository, Dictionary<string, BaseDef>>("_guid2Def");

        private static readonly AccessTools.FieldRef<DefRepository, MultiDictionary<Type, BaseDef>> _defRuntimeDefsRef =
            CreateFieldRef<DefRepository, MultiDictionary<Type, BaseDef>>("_runtimeDefs");

        private static readonly Action<DefRepository> _defAssureGuid2DefFn =
            CreateMethodDelegate<Action<DefRepository>>(AccessTools.Method(typeof(DefRepository), "AssureGuid2Def"));

        internal static readonly MethodInfo DefAssureGuid2DefMethod = AccessTools.Method(
            typeof(DefRepository), "AssureGuid2Def");

        internal static readonly MethodInfo DefGetAllDefsByTypeMethod = AccessTools.Method(
            typeof(DefRepository), nameof(DefRepository.GetAllDefs), new[] { typeof(Type), typeof(bool) });

        internal static readonly MethodInfo DefGetAllDefsGenericMethod = FindGenericGetAllDefsMethod();

        internal static readonly MethodInfo GetAllDefsCachedGenericMethod = AccessTools.Method(
            typeof(PerfLoadBoost), nameof(GetAllDefsCached));

        internal static readonly MethodInfo DefIsRuntimeDefMethod = AccessTools.Method(
            typeof(DefRepository), nameof(DefRepository.IsRuntimeDef), new[] { typeof(BaseDef) });

        internal static readonly MethodInfo DefCreateRuntimeDefMethod = AccessTools.Method(
            typeof(DefRepository), nameof(DefRepository.CreateRuntimeDef), new[] { typeof(BaseDef), typeof(Type), typeof(string) });

        internal static readonly MethodInfo DefCreateDefMethod = AccessTools.Method(
            typeof(DefRepository), nameof(DefRepository.CreateDef), new[] { typeof(string), typeof(BaseDef), typeof(Type) });

        internal static readonly MethodInfo DefDestroyRuntimeDefMethod = AccessTools.Method(
            typeof(DefRepository), nameof(DefRepository.DestroyRuntimeDef), new[] { typeof(BaseDef) });

        internal static readonly MethodInfo DefDestroyDefMethod = AccessTools.Method(
            typeof(DefRepository), nameof(DefRepository.DestroyDef), new[] { typeof(BaseDef) });

        internal static readonly MethodInfo DefClearRuntimeDefsMethod = AccessTools.Method(
            typeof(DefRepository), nameof(DefRepository.ClearRuntimeDefs), new[] { typeof(Type), typeof(bool) });

        internal static readonly MethodInfo DefClearAllRuntimeDefsMethod = AccessTools.Method(
            typeof(DefRepository), nameof(DefRepository.ClearAllRuntimeDefs), Type.EmptyTypes);

        internal static readonly MethodInfo GeoEventSystemOnLevelStartMethod = AccessTools.Method(
            typeof(GeoscapeEventSystem), nameof(GeoscapeEventSystem.OnLevelStart));

        internal static bool DefRepoReady =>
            _defGuid2DefRef != null && _defRuntimeDefsRef != null && _defAssureGuid2DefFn != null;

        private static readonly ReadOnlyCollection<BaseDef> EmptyBaseDefView =
            new ReadOnlyCollection<BaseDef>(Array.Empty<BaseDef>());

        private static MethodInfo FindGenericGetAllDefsMethod()
        {
            MethodInfo[] methods = typeof(DefRepository).GetMethods(BindingFlags.Public | BindingFlags.Instance);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.Name == nameof(DefRepository.GetAllDefs)
                    && m.IsGenericMethodDefinition
                    && m.GetParameters().Length == 0)
                {
                    return m;
                }
            }
            return null;
        }

        private static DefRepoCache GetDefCache(DefRepository repo)
        {
            return _defCaches.GetOrCreateValue(repo);
        }

        private static Dictionary<string, BaseDef> EnsureGuid2Def(DefRepository repo)
        {
            Dictionary<string, BaseDef> dict = _defGuid2DefRef(repo);
            if (dict == null)
            {
                _defAssureGuid2DefFn(repo);
                dict = _defGuid2DefRef(repo);
            }
            return dict;
        }

        private static DefRepoCache EnsureBuckets(DefRepository repo, out Dictionary<string, BaseDef> dict)
        {
            dict = EnsureGuid2Def(repo);
            if (dict == null)
                return null;

            DefRepoCache cache = GetDefCache(repo);
            if (cache.ExactBuckets != null && cache.GuidCount == dict.Count)
                return cache;

            var buckets = new Dictionary<Type, List<BaseDef>>(256);
            foreach (BaseDef def in dict.Values)
            {
                if (def == null) continue;
                Type t = def.GetType();
                List<BaseDef> list;
                if (!buckets.TryGetValue(t, out list))
                {
                    list = new List<BaseDef>(8);
                    buckets.Add(t, list);
                }
                list.Add(def);
            }

            cache.ExactBuckets = buckets;
            cache.ExactViews = new Dictionary<Type, ReadOnlyCollection<BaseDef>>(64);
            cache.InheritedViews = new Dictionary<Type, ReadOnlyCollection<BaseDef>>(64);
            cache.TypedViews = new Dictionary<Type, object>(64);
            cache.GuidCount = dict.Count;
            return cache;
        }

        internal static bool HandleAssureGuid2DefPrefix(DefRepository repo)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitLoadBoost) || _defGuid2DefRef == null || repo == null)
                return true;
            if (_defGuid2DefRef(repo) != null)
                return false;
            if (repo.DefRepositoryDef == null || repo.DefRepositoryDef.AllDefs == null)
                return true;

            List<BaseDef> allDefs = repo.DefRepositoryDef.AllDefs;
            Dictionary<string, BaseDef> dict = new Dictionary<string, BaseDef>(allDefs.Count);
            bool hasDuplicate = false;
            string firstDupGuid = null;
            BaseDef firstDupItem = null;
            for (int i = 0; i < allDefs.Count; i++)
            {
                BaseDef item = allDefs[i];
                if (item == null) continue;
                BaseDef existing;
                if (dict.TryGetValue(item.Guid, out existing))
                {
                    Debug.LogError("Duplicated def GUIDs: " + existing + " " + item, item);
                    if (!hasDuplicate)
                    {
                        hasDuplicate = true;
                        firstDupGuid = item.Guid;
                        firstDupItem = item;
                    }
                    dict[item.Guid] = item;
                }
                else
                {
                    dict.Add(item.Guid, item);
                }
            }
            if (hasDuplicate)
                dict.Add(firstDupGuid, firstDupItem); // Throws ArgumentException identically to vanilla ToDictionary.
            _defGuid2DefRef(repo) = dict;
            return false;
        }

        internal static bool HandleGetAllDefsByTypePrefix(
            DefRepository repo,
            Type type,
            bool inherited,
            ref IEnumerable<BaseDef> __result)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitLoadBoost) || !DefRepoReady || repo == null || type == null)
                return true;

            Dictionary<string, BaseDef> dict;
            DefRepoCache cache = EnsureBuckets(repo, out dict);
            if (cache == null)
                return true;

            if (!inherited)
            {
                ReadOnlyCollection<BaseDef> view;
                if (!cache.ExactViews.TryGetValue(type, out view))
                {
                    List<BaseDef> list;
                    view = cache.ExactBuckets.TryGetValue(type, out list) && list.Count > 0
                        ? new ReadOnlyCollection<BaseDef>(list.ToArray())
                        : EmptyBaseDefView;
                    cache.ExactViews[type] = view;
                }
                __result = view;
                _defAllHits++;
                return false;
            }

            ReadOnlyCollection<BaseDef> inheritedView;
            if (!cache.InheritedViews.TryGetValue(type, out inheritedView))
            {
                int total = 0;
                foreach (KeyValuePair<Type, List<BaseDef>> kv in cache.ExactBuckets)
                {
                    if (type.IsAssignableFrom(kv.Key))
                        total += kv.Value.Count;
                }
                if (total == 0)
                {
                    inheritedView = EmptyBaseDefView;
                }
                else
                {
                    // Scan _guid2Def.Values directly to preserve exact vanilla insertion order across subclasses.
                    BaseDef[] arr = new BaseDef[total];
                    int idx = 0;
                    foreach (BaseDef def in dict.Values)
                    {
                        if (type.IsInstanceOfType(def))
                            arr[idx++] = def;
                    }
                    inheritedView = new ReadOnlyCollection<BaseDef>(arr);
                }
                cache.InheritedViews[type] = inheritedView;
            }

            __result = inheritedView;
            _defAllHits++;
            return false;
        }

        public static IEnumerable<T> GetAllDefsCached<T>(DefRepository repo) where T : BaseDef
        {
            if (!PerfFixes.IsOn(PerfFixes.BitLoadBoost) || !DefRepoReady || repo == null)
                return repo.GetAllDefs<T>();

            Dictionary<string, BaseDef> dict;
            DefRepoCache cache = EnsureBuckets(repo, out dict);
            if (cache == null)
                return repo.GetAllDefs<T>();

            Type target = typeof(T);
            object boxed;
            if (cache.TypedViews.TryGetValue(target, out boxed))
            {
                _defAllHits++;
                return (ReadOnlyCollection<T>)boxed;
            }

            int total = 0;
            foreach (KeyValuePair<Type, List<BaseDef>> kv in cache.ExactBuckets)
            {
                if (target.IsAssignableFrom(kv.Key))
                    total += kv.Value.Count;
            }

            ReadOnlyCollection<T> view;
            if (total == 0)
            {
                view = new ReadOnlyCollection<T>(Array.Empty<T>());
            }
            else
            {
                // Scan _guid2Def.Values directly to preserve exact vanilla insertion order across subclasses.
                T[] arr = new T[total];
                int idx = 0;
                foreach (BaseDef def in dict.Values)
                {
                    if (def is T typed)
                        arr[idx++] = typed;
                }
                view = new ReadOnlyCollection<T>(arr);
            }

            cache.TypedViews[target] = view;
            _defAllHits++;
            return view;
        }

        internal static bool HandleIsRuntimeDefPrefix(DefRepository repo, BaseDef def, ref bool __result)
        {
            if (!PerfFixes.IsOn(PerfFixes.BitLoadBoost) || !DefRepoReady || repo == null || def == null)
                return true;

            MultiDictionary<Type, BaseDef> runtimeDefs = _defRuntimeDefsRef(repo);
            if (runtimeDefs == null)
                return true;

            if (runtimeDefs.Count == 0)
            {
                __result = false;
                _defRuntimeHits++;
                return false;
            }

            DefRepoCache cache = GetDefCache(repo);
            if (cache.RuntimeSet == null || cache.RuntimeCount != runtimeDefs.Count)
            {
                HashSet<BaseDef> set = new HashSet<BaseDef>();
                Dictionary<Type, List<BaseDef>> dict = runtimeDefs.GetListDictionary();
                if (dict != null)
                {
                    foreach (List<BaseDef> list in dict.Values)
                    {
                        for (int i = 0; i < list.Count; i++)
                            set.Add(list[i]);
                    }
                }
                cache.RuntimeSet = set;
                cache.RuntimeCount = runtimeDefs.Count;
            }

            __result = cache.RuntimeSet.Contains(def);
            _defRuntimeHits++;
            return false;
        }

        internal static void InvalidateDefBuckets(DefRepository repo)
        {
            if (repo == null) return;
            DefRepoCache cache;
            if (_defCaches.TryGetValue(repo, out cache))
            {
                cache.ExactBuckets = null;
                cache.GuidCount = -1;
                if (cache.ExactViews != null) cache.ExactViews.Clear();
                if (cache.InheritedViews != null) cache.InheritedViews.Clear();
                if (cache.TypedViews != null) cache.TypedViews.Clear();
            }
        }

        internal static void OnDefRuntimeAdded(DefRepository repo, BaseDef added)
        {
            if (repo == null) return;
            DefRepoCache cache;
            if (_defCaches.TryGetValue(repo, out cache))
            {
                cache.ExactBuckets = null;
                cache.GuidCount = -1;
                if (cache.ExactViews != null) cache.ExactViews.Clear();
                if (cache.InheritedViews != null) cache.InheritedViews.Clear();
                if (cache.TypedViews != null) cache.TypedViews.Clear();
                if (cache.RuntimeSet != null && added != null && _defRuntimeDefsRef != null)
                {
                    cache.RuntimeSet.Add(added);
                    MultiDictionary<Type, BaseDef> rd = _defRuntimeDefsRef(repo);
                    cache.RuntimeCount = rd != null ? rd.Count : -1;
                }
            }
        }

        internal static void OnDefRuntimeRemoved(DefRepository repo, BaseDef removed)
        {
            if (repo == null) return;
            DefRepoCache cache;
            if (_defCaches.TryGetValue(repo, out cache))
            {
                cache.ExactBuckets = null;
                cache.GuidCount = -1;
                if (cache.ExactViews != null) cache.ExactViews.Clear();
                if (cache.InheritedViews != null) cache.InheritedViews.Clear();
                if (cache.TypedViews != null) cache.TypedViews.Clear();
                if (cache.RuntimeSet != null && removed != null && _defRuntimeDefsRef != null)
                {
                    cache.RuntimeSet.Remove(removed);
                    MultiDictionary<Type, BaseDef> rd = _defRuntimeDefsRef(repo);
                    cache.RuntimeCount = rd != null ? rd.Count : -1;
                }
            }
        }

        internal static void OnDefRuntimeCleared(DefRepository repo, bool all)
        {
            if (repo == null) return;
            DefRepoCache cache;
            if (_defCaches.TryGetValue(repo, out cache))
            {
                cache.ExactBuckets = null;
                cache.GuidCount = -1;
                if (cache.ExactViews != null) cache.ExactViews.Clear();
                if (cache.InheritedViews != null) cache.InheritedViews.Clear();
                if (cache.TypedViews != null) cache.TypedViews.Clear();
                if (all && cache.RuntimeSet != null)
                {
                    cache.RuntimeSet.Clear();
                    cache.RuntimeCount = 0;
                }
                else
                {
                    cache.RuntimeSet = null;
                    cache.RuntimeCount = -1;
                }
            }
        }

        internal static IEnumerable<CodeInstruction> TranspileGetAllDefsCalls(IEnumerable<CodeInstruction> instructions)
        {
            if (DefGetAllDefsGenericMethod == null || GetAllDefsCachedGenericMethod == null)
                return instructions;

            List<CodeInstruction> list = new List<CodeInstruction>(instructions);
            for (int i = 0; i < list.Count; i++)
            {
                CodeInstruction ci = list[i];
                if (ci.opcode != OpCodes.Callvirt && ci.opcode != OpCodes.Call)
                    continue;
                MethodInfo mi = ci.operand as MethodInfo;
                if (mi == null || !mi.IsGenericMethod || mi.GetGenericMethodDefinition() != DefGetAllDefsGenericMethod)
                    continue;
                Type[] args = mi.GetGenericArguments();
                if (args == null || args.Length != 1)
                    continue;

                ci.opcode = OpCodes.Call;
                ci.operand = GetAllDefsCachedGenericMethod.MakeGenericMethod(args[0]);
            }
            return list;
        }

        // =====================================================================
        // Reset & Stats
        // =====================================================================
        internal static void OnSceneChange()
        {
            if (!PerfFixes.IsOn(PerfFixes.BitLoadBoost))
            {
                Reset();
                return;
            }

            // Keep _retainedGeoLoader and _suppressGeoRetain alive across direct Geo -> Tac -> Geo transitions;
            // they are released on Reset(), Menu/Summary transition, or after GeoLevelController.OnLevelLoaded reuses them.
            ResetTransient();
        }

        internal static void Reset()
        {
            ReleaseRetainedGeoLoader();
            _suppressGeoRetain = false;
            _verifiedStockValidator = null;
            ResetTransient();
        }

        private static void ResetTransient()
        {
            RestoreBackgroundPriority();
            ClearGzipCache();
            _defCaches = new ConditionalWeakTable<DefRepository, DefRepoCache>();
            _cachedNavLinksParent = null;
            _cachedNavLinksParentPath = null;
        }

        internal static void AppendStats(StringBuilder sb)
        {
            sb.Append(" navExit=").Append(_navExitSkips)
              .Append(" navLink=").Append(_navLinkFastCreates)
              .Append(" geoRet=").Append(_geoRetains).Append('/').Append(_geoRetainReuses).Append('(').Append(_geoRetainedRoots).Append(')')
              .Append(" bgPri=").Append(_bgPriorityBoosts)
              .Append(" gzLru=").Append(_gzipHits).Append('/').Append(_gzipMisses)
              .Append(" bArr=").Append(_byteArrWrites).Append('w').Append('/').Append(_byteArrReads).Append('r').Append('(').Append(_byteArrBytes >> 10).Append("KB)")
              .Append(" defIdx=").Append(_defAllHits).Append('/').Append(_defRuntimeHits);
        }

        // =====================================================================
        // Reflection helpers
        // =====================================================================
        private static AccessTools.FieldRef<T, F> CreateFieldRef<T, F>(string fieldName)
        {
            try { return AccessTools.FieldRefAccess<T, F>(fieldName); }
            catch (Exception) { return null; }
        }

        private static TDelegate CreateMethodDelegate<TDelegate>(MethodInfo mi) where TDelegate : Delegate
        {
            if (mi == null) return null;
            try { return AccessTools.MethodDelegate<TDelegate>(mi); }
            catch (Exception) { return null; }
        }

        private static MethodInfo GetIteratorMoveNext(MethodInfo iteratorMethod)
        {
            if (iteratorMethod == null) return null;
            IteratorStateMachineAttribute attr = iteratorMethod.GetCustomAttribute<IteratorStateMachineAttribute>();
            if (attr == null || attr.StateMachineType == null) return null;
            return AccessTools.Method(attr.StateMachineType, "MoveNext");
        }
    }

    // =========================================================================
    // Harmony Patches — 1) TacticalNavLinkCreator
    // =========================================================================

    [HarmonyPatch]
    internal static class TacticalNavLinkCreator_OnLevelStateChanged_Patch
    {
        static bool Prepare() => PerfLoadBoost.NavLinkOnLevelStateChangedMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.NavLinkOnLevelStateChangedMethod;

        static bool Prefix(Level.State prevState, Level.State state)
        {
            return PerfLoadBoost.HandleNavLinkStateChanged(prevState, state);
        }
    }

    [HarmonyPatch]
    internal static class TacticalNavLinkCreator_CreateNavLinks_Patch
    {
        static bool Prepare() =>
            PerfLoadBoost.NavLinkCreateNavLinksMethod != null
            && PerfLoadBoost.UnityUtilFindOrCreateMethod != null
            && PerfLoadBoost.FastFindOrCreateNavLinkMethod != null;

        static MethodBase TargetMethod() => PerfLoadBoost.NavLinkCreateNavLinksMethod;

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> list = new List<CodeInstruction>(instructions);
            int replaced = 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Calls(PerfLoadBoost.UnityUtilFindOrCreateMethod))
                {
                    list[i].opcode = OpCodes.Call;
                    list[i].operand = PerfLoadBoost.FastFindOrCreateNavLinkMethod;
                    replaced++;
                }
            }
            return replaced == 1 ? list : instructions;
        }
    }

    // =========================================================================
    // Harmony Patches — 2) GeoLevelController Illustrations Retention
    // =========================================================================

    [HarmonyPatch]
    internal static class GeoLevelController_OnDestroy_Patch
    {
        static bool Prepare() => PerfLoadBoost.GeoRetainReady && PerfLoadBoost.GeoOnDestroyMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.GeoOnDestroyMethod;

        static void Prefix(GeoLevelController __instance)
        {
            PerfLoadBoost.HandleGeoOnDestroy(__instance);
        }
    }

    [HarmonyPatch]
    internal static class GeoLevelController_OnLevelLoaded_Patch
    {
        static bool Prepare() => PerfLoadBoost.GeoRetainReady && PerfLoadBoost.GeoOnLevelLoadedMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.GeoOnLevelLoadedMethod;

        static void Postfix()
        {
            PerfLoadBoost.HandleGeoOnLevelLoaded();
        }
    }

    [HarmonyPatch]
    internal static class PhoenixSaveManager_OnReturnToMainMenu_Patch
    {
        static bool Prepare() => PerfLoadBoost.SaveMgrOnReturnToMainMenuMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.SaveMgrOnReturnToMainMenuMethod;

        static void Postfix()
        {
            PerfLoadBoost.SuppressAndReleaseGeoRetain();
        }
    }

    [HarmonyPatch]
    internal static class PhoenixSaveManager_OnGoingToMainMenu_Patch
    {
        static bool Prepare() => PerfLoadBoost.SaveMgrOnGoingToMainMenuMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.SaveMgrOnGoingToMainMenuMethod;

        static void Prefix()
        {
            PerfLoadBoost.SuppressAndReleaseGeoRetain();
        }
    }

    // =========================================================================
    // Harmony Patches — 3) backgroundLoadingPriority
    // =========================================================================

    [HarmonyPatch]
    internal static class Level_SetState_LoadBoost_Patch
    {
        static bool Prepare() => PerfLoadBoost.LevelSetStateMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.LevelSetStateMethod;

        static void Prefix(Level __instance, Level.State state)
        {
            PerfLoadBoost.HandleLevelSetStatePrefix(__instance, state);
        }

        static Exception Finalizer(Exception __exception)
        {
            PerfLoadBoost.HandleLevelSetStateFinalizer(__exception);
            return __exception;
        }
    }

    [HarmonyPatch]
    internal static class Level_LoadCrt_LoadBoost_Patch
    {
        static bool Prepare() => PerfLoadBoost.LevelLoadCrtMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.LevelLoadCrtMethod;

        static void Postfix(Level __instance, ref IEnumerator<NextUpdate> __result)
        {
            PerfLoadBoost.HandleLevelLoadCrtPostfix(__instance, ref __result);
        }
    }

    // =========================================================================
    // Harmony Patches — 4) 2-entry GZip Decompression LRU Cache
    // =========================================================================

    [HarmonyPatch]
    internal static class Serializer_Read_GzipLru_Patch
    {
        static bool Prepare() => PerfLoadBoost.SerializerReadMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.SerializerReadMethod;

        static void Prefix(ref string formatExtension, ref Stream stream, ref bool disposeStream)
        {
            PerfLoadBoost.HandleSerializerReadPrefix(ref formatExtension, ref stream, ref disposeStream);
        }
    }

    [HarmonyPatch]
    internal static class Serializer_Write_GzipLruEvict_Patch
    {
        static bool Prepare() => PerfLoadBoost.SerializerWriteSectionsMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.SerializerWriteSectionsMethod;

        static void Prefix(Stream stream)
        {
            FileStream fs = stream as FileStream;
            if (fs != null)
                PerfLoadBoost.EvictGzipByName(fs.Name);
            else if (stream != null)
                PerfLoadBoost.EvictAllGzipFiles();
        }
    }

    [HarmonyPatch]
    internal static class PlatformData_WithRecord_GzipLruEvict_Patch
    {
        static bool Prepare() => PerfLoadBoost.PlatformDataWithRecordMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.PlatformDataWithRecordMethod;

        static void Prefix(string recordName, PlatformData.OpenMode mode)
        {
            if ((mode & PlatformData.OpenMode.Write) != 0)
                PerfLoadBoost.EvictGzipByName(recordName);
        }
    }

    [HarmonyPatch]
    internal static class PlatformData_DeleteRecord_GzipLruEvict_Patch
    {
        static bool Prepare() => PerfLoadBoost.PlatformDataDeleteRecordMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.PlatformDataDeleteRecordMethod;

        static void Prefix(string name)
        {
            PerfLoadBoost.EvictGzipByName(name);
        }
    }

    [HarmonyPatch]
    internal static class PlatformData_MoveRecord_GzipLruEvict_Patch
    {
        static bool Prepare() => PerfLoadBoost.PlatformDataMoveRecordMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.PlatformDataMoveRecordMethod;

        static void Prefix(string srcName, string dstName)
        {
            PerfLoadBoost.EvictGzipByName(srcName);
            PerfLoadBoost.EvictGzipByName(dstName);
        }
    }

    [HarmonyPatch]
    internal static class PhoenixSaveManager_DeleteCurrentGeoscapeRecord_Patch
    {
        static bool Prepare() => PerfLoadBoost.SaveMgrDeleteCurrentGeoMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.SaveMgrDeleteCurrentGeoMethod;

        static void Postfix()
        {
            PerfLoadBoost.EvictAllGzipMemory();
        }
    }

    // =========================================================================
    // Harmony Patches — 5) Bulk byte[] Binary Serialization Fast-Path
    // =========================================================================

    [HarmonyPatch]
    internal static class SerializationType_WriteCollection_ByteArray_Patch
    {
        static bool Prepare() => PerfLoadBoost.ByteArrayWriteReady;
        static MethodBase TargetMethod() => PerfLoadBoost.WriteCollectionMethod;

        static bool Prefix(SerializationType __0, object __1, SerializationWriter __2, bool __3)
        {
            return PerfLoadBoost.HandleWriteCollectionPrefix(__0, __1, __2, __3);
        }
    }

    [HarmonyPatch]
    internal static class SerializationType_ReadArray_ByteArray_Patch
    {
        static bool Prepare() => PerfLoadBoost.ByteArrayReadReady;
        static MethodBase TargetMethod() => PerfLoadBoost.ReadArrayMethod;

        static bool Prefix(SerializationType __0, ref object __1, SerializationReader __2, ref bool __result)
        {
            return PerfLoadBoost.HandleReadArrayPrefix(__0, ref __1, __2, ref __result);
        }
    }

    // =========================================================================
    // Harmony Patches — 6) DefRepository Cache & HashSet IsRuntimeDef
    // =========================================================================

    [HarmonyPatch]
    internal static class DefRepository_AssureGuid2Def_Patch
    {
        static bool Prepare() => PerfLoadBoost.DefRepoReady && PerfLoadBoost.DefAssureGuid2DefMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.DefAssureGuid2DefMethod;

        static bool Prefix(DefRepository __instance)
        {
            return PerfLoadBoost.HandleAssureGuid2DefPrefix(__instance);
        }
    }

    [HarmonyPatch]
    internal static class DefRepository_GetAllDefsByType_Patch
    {
        static bool Prepare() => PerfLoadBoost.DefRepoReady && PerfLoadBoost.DefGetAllDefsByTypeMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.DefGetAllDefsByTypeMethod;

        static bool Prefix(DefRepository __instance, Type type, bool inherited, ref IEnumerable<BaseDef> __result)
        {
            return PerfLoadBoost.HandleGetAllDefsByTypePrefix(__instance, type, inherited, ref __result);
        }
    }

    [HarmonyPatch]
    internal static class DefRepository_IsRuntimeDef_Patch
    {
        static bool Prepare() => PerfLoadBoost.DefRepoReady && PerfLoadBoost.DefIsRuntimeDefMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.DefIsRuntimeDefMethod;

        static bool Prefix(DefRepository __instance, BaseDef def, ref bool __result)
        {
            return PerfLoadBoost.HandleIsRuntimeDefPrefix(__instance, def, ref __result);
        }
    }

    [HarmonyPatch]
    internal static class DefRepository_CreateRuntimeDef_Patch
    {
        static bool Prepare() => PerfLoadBoost.DefCreateRuntimeDefMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.DefCreateRuntimeDefMethod;

        static void Postfix(DefRepository __instance, BaseDef __result)
        {
            PerfLoadBoost.OnDefRuntimeAdded(__instance, __result);
        }
    }

    [HarmonyPatch]
    internal static class DefRepository_CreateDef_Patch
    {
        static bool Prepare() => PerfLoadBoost.DefCreateDefMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.DefCreateDefMethod;

        static void Postfix(DefRepository __instance)
        {
            PerfLoadBoost.InvalidateDefBuckets(__instance);
        }
    }

    [HarmonyPatch]
    internal static class DefRepository_DestroyRuntimeDef_Patch
    {
        static bool Prepare() => PerfLoadBoost.DefDestroyRuntimeDefMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.DefDestroyRuntimeDefMethod;

        static void Postfix(DefRepository __instance, BaseDef instance)
        {
            PerfLoadBoost.OnDefRuntimeRemoved(__instance, instance);
        }
    }

    [HarmonyPatch]
    internal static class DefRepository_DestroyDef_Patch
    {
        static bool Prepare() => PerfLoadBoost.DefDestroyDefMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.DefDestroyDefMethod;

        static void Postfix(DefRepository __instance, BaseDef instance)
        {
            PerfLoadBoost.OnDefRuntimeRemoved(__instance, instance);
        }
    }

    [HarmonyPatch]
    internal static class DefRepository_ClearRuntimeDefs_Patch
    {
        static bool Prepare() => PerfLoadBoost.DefClearRuntimeDefsMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.DefClearRuntimeDefsMethod;

        static void Postfix(DefRepository __instance)
        {
            PerfLoadBoost.OnDefRuntimeCleared(__instance, all: false);
        }
    }

    [HarmonyPatch]
    internal static class DefRepository_ClearAllRuntimeDefs_Patch
    {
        static bool Prepare() => PerfLoadBoost.DefClearAllRuntimeDefsMethod != null;
        static MethodBase TargetMethod() => PerfLoadBoost.DefClearAllRuntimeDefsMethod;

        static void Postfix(DefRepository __instance)
        {
            PerfLoadBoost.OnDefRuntimeCleared(__instance, all: true);
        }
    }

    // Hot non-generic loading-path callers of open-generic DefRepository.GetAllDefs<T>()
    // (routed via transpiler to PerfLoadBoost.GetAllDefsCached<T> to avoid Mono gshared generic detours).

    [HarmonyPatch]
    internal static class GeoLevelController_OnLevelStart_DefCache_Patch
    {
        static bool Prepare() =>
            PerfLoadBoost.DefRepoReady
            && PerfLoadBoost.GeoOnLevelStartMethod != null
            && PerfLoadBoost.DefGetAllDefsGenericMethod != null
            && PerfLoadBoost.GetAllDefsCachedGenericMethod != null;

        static MethodBase TargetMethod() => PerfLoadBoost.GeoOnLevelStartMethod;

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            return PerfLoadBoost.TranspileGetAllDefsCalls(instructions);
        }
    }

    [HarmonyPatch]
    internal static class GeoLevelController_WarmStuffHere_DefCache_Patch
    {
        static bool Prepare() =>
            PerfLoadBoost.DefRepoReady
            && PerfLoadBoost.GeoWarmStuffHereMethod != null
            && PerfLoadBoost.DefGetAllDefsGenericMethod != null
            && PerfLoadBoost.GetAllDefsCachedGenericMethod != null;

        static MethodBase TargetMethod() => PerfLoadBoost.GeoWarmStuffHereMethod;

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            return PerfLoadBoost.TranspileGetAllDefsCalls(instructions);
        }
    }

    [HarmonyPatch]
    internal static class GeoLevelController_PreloadAssets_DefCache_Patch
    {
        static bool Prepare() =>
            PerfLoadBoost.DefRepoReady
            && PerfLoadBoost.GeoPreloadMoveNextMethod != null
            && PerfLoadBoost.DefGetAllDefsGenericMethod != null
            && PerfLoadBoost.GetAllDefsCachedGenericMethod != null;

        static MethodBase TargetMethod() => PerfLoadBoost.GeoPreloadMoveNextMethod;

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            return PerfLoadBoost.TranspileGetAllDefsCalls(instructions);
        }
    }

    [HarmonyPatch]
    internal static class GeoscapeEventSystem_OnLevelStart_DefCache_Patch
    {
        static bool Prepare() =>
            PerfLoadBoost.DefRepoReady
            && PerfLoadBoost.GeoEventSystemOnLevelStartMethod != null
            && PerfLoadBoost.DefGetAllDefsGenericMethod != null
            && PerfLoadBoost.GetAllDefsCachedGenericMethod != null;

        static MethodBase TargetMethod() => PerfLoadBoost.GeoEventSystemOnLevelStartMethod;

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            return PerfLoadBoost.TranspileGetAllDefsCalls(instructions);
        }
    }
}
