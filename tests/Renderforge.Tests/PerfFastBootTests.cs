using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace Renderforge.Tests
{
    public class PerfFastBootTests : IDisposable
    {
        private readonly string _tempDir;

        public PerfFastBootTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "RenderforgeFastBootTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, true);
            }
            catch (Exception) { }
        }

        private static SaveMetaCacheEntry SampleEntry(
            string key = "steam/76561198/save1.zsav",
            long fileLen = 1234567,
            long mtimeTicks = 638900000000000000L,
            int saveVer = 12,
            ulong contentHash = 0x1122334455667788UL)
        {
            return new SaveMetaCacheEntry
            {
                Key = key,
                FileLength = fileLen,
                LastWriteUtcTicks = mtimeTicks,
                SavegameVersion = saveVer,
                ContentHash = contentHash,
                Name = "SaveSlot1",
                SaveCreatedBinary = new DateTime(2026, 9, 15, 14, 30, 0, DateTimeKind.Local).ToBinary(),
                BuildRevisionNumber = 75336,
                LevelDefGuid = "11111111-2222-3333-4444-555555555555",
                LevelScenePaths = new[] { "Assets/Scenes/Geoscape.unity", "Assets/Scenes/GeoUI.unity" },
                GameIdGuid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                GameStartedIndex = 7,
                IngameTimeBinary = new DateTime(2047, 3, 12, 8, 15, 0, DateTimeKind.Unspecified).ToBinary(),
                UserSetName = "Campaign Day 42",
                SaveType = 0, // ManualSave
                DifficultyDefGuid = "66666666-7777-8888-9999-000000000000",
                IsTacticalSave = false,
                EnabledDlcGuids = new[] { "dlc-1-guid", "dlc-2-guid" },
                PlayTimeTicks = TimeSpan.FromHours(14.5).Ticks,
                ModIds = new[] { "com.morgott.Renderforge", "TFTV" },
                ModVersions = new[] { "1.6.5", "1.0.0" },
            };
        }

        [Fact]
        public void RoundTripPreservesAllFieldsAndKeyNormalization()
        {
            const ulong envFp = 0xAABBCCDDEEFF0011UL;
            string cachePath = Path.Combine(_tempDir, "RenderforgeCache", "save-meta-v1.bin");
            var store = new SaveMetaCacheStore();
            string key = SaveMetaCacheStore.BuildKey(@"C:\Users\Test\Steam\12345\", "SaveSlot1.zsav");
            Assert.Equal("c:/users/test/steam/12345/saveslot1.zsav", key);

            SaveMetaCacheEntry src = SampleEntry(key: key);
            Assert.True(store.Put(src));
            Assert.True(store.IsDirty);
            Assert.True(store.TrySaveToFile(cachePath, envFp));
            Assert.False(store.IsDirty);
            Assert.True(File.Exists(cachePath));

            var reloaded = new SaveMetaCacheStore();
            Assert.True(reloaded.TryLoadFromFile(cachePath, envFp));
            Assert.Equal(1, reloaded.Count);

            SaveMetaCacheEntry hit;
            Assert.True(reloaded.TryGet(key.ToUpperInvariant(), src.FileLength, src.LastWriteUtcTicks, src.SavegameVersion, src.ContentHash, out hit));
            Assert.Equal(src.ContentHash, hit.ContentHash);
            Assert.Equal(src.Name, hit.Name);
            Assert.Equal(src.SaveCreatedBinary, hit.SaveCreatedBinary);
            Assert.Equal(src.BuildRevisionNumber, hit.BuildRevisionNumber);
            Assert.Equal(src.LevelDefGuid, hit.LevelDefGuid);
            Assert.Equal(src.LevelScenePaths, hit.LevelScenePaths);
            Assert.Equal(src.GameIdGuid, hit.GameIdGuid);
            Assert.Equal(src.GameStartedIndex, hit.GameStartedIndex);
            Assert.Equal(src.IngameTimeBinary, hit.IngameTimeBinary);
            Assert.Equal(src.UserSetName, hit.UserSetName);
            Assert.Equal(src.SaveType, hit.SaveType);
            Assert.Equal(src.DifficultyDefGuid, hit.DifficultyDefGuid);
            Assert.Equal(src.IsTacticalSave, hit.IsTacticalSave);
            Assert.Equal(src.EnabledDlcGuids, hit.EnabledDlcGuids);
            Assert.Equal(src.PlayTimeTicks, hit.PlayTimeTicks);
            Assert.Equal(src.ModIds, hit.ModIds);
            Assert.Equal(src.ModVersions, hit.ModVersions);
        }

        [Fact]
        public void InvalidationRejectsSizeMtimeVersionContentHashAndEnvFingerprintChanges()
        {
            var store = new SaveMetaCacheStore();
            SaveMetaCacheEntry e = SampleEntry();
            Assert.True(store.Put(e));

            SaveMetaCacheEntry hit;
            Assert.True(store.TryGet(e.Key, e.FileLength, e.LastWriteUtcTicks, e.SavegameVersion, e.ContentHash, out hit));
            Assert.False(store.TryGet(e.Key, e.FileLength + 1, e.LastWriteUtcTicks, e.SavegameVersion, e.ContentHash, out hit));
            Assert.False(store.TryGet(e.Key, e.FileLength, e.LastWriteUtcTicks + 1, e.SavegameVersion, e.ContentHash, out hit));
            Assert.False(store.TryGet(e.Key, e.FileLength, e.LastWriteUtcTicks, e.SavegameVersion + 1, e.ContentHash, out hit));
            Assert.False(store.TryGet(e.Key, e.FileLength, e.LastWriteUtcTicks, e.SavegameVersion, e.ContentHash ^ 1UL, out hit));
            Assert.False(store.TryGet("other/save.zsav", e.FileLength, e.LastWriteUtcTicks, e.SavegameVersion, e.ContentHash, out hit));

            string cachePath = Path.Combine(_tempDir, "env-fp.bin");
            Assert.True(store.TrySaveToFile(cachePath, envFingerprint: 0x1234UL));
            var mismatch = new SaveMetaCacheStore();
            Assert.False(mismatch.TryLoadFromFile(cachePath, expectedEnvFingerprint: 0x5678UL));
            Assert.Equal(0, mismatch.Count);

            Assert.True(store.Remove(e.Key));
            Assert.False(store.TryGet(e.Key, e.FileLength, e.LastWriteUtcTicks, e.SavegameVersion, e.ContentHash, out hit));
        }

        [Fact]
        public void CorruptedMagicVersionChecksumAndTruncationRecoverSilently()
        {
            const ulong envFp = 0xCAFEBABE12345678UL;
            byte[] valid = SaveMetaCacheStore.Serialize(new[] { SampleEntry() }, envFp);
            Assert.NotNull(valid);

            List<SaveMetaCacheEntry> parsed;
            ulong parsedFp;
            Assert.True(SaveMetaCacheStore.TryDeserialize(valid, out parsed, out parsedFp));
            Assert.Single(parsed);
            Assert.Equal(envFp, parsedFp);

            // Bad magic
            byte[] badMagic = (byte[])valid.Clone();
            badMagic[0] ^= 0xFF;
            Assert.False(SaveMetaCacheStore.TryDeserialize(badMagic, out parsed, out parsedFp));

            // Bad format version
            byte[] badVersion = (byte[])valid.Clone();
            badVersion[4] = 99;
            Assert.False(SaveMetaCacheStore.TryDeserialize(badVersion, out parsed, out parsedFp));

            // Single-bit flip in envFingerprint rejected by FNV-1a checksum
            byte[] flippedFp = (byte[])valid.Clone();
            flippedFp[SaveMetaCacheStore.ChecksumOffset] ^= 0x01;
            Assert.False(SaveMetaCacheStore.TryDeserialize(flippedFp, out parsed, out parsedFp));

            // Single-bit flip in payload rejected by FNV-1a checksum
            byte[] flipped = (byte[])valid.Clone();
            flipped[SaveMetaCacheStore.HeaderBytes + 5] ^= 0x01;
            Assert.False(SaveMetaCacheStore.TryDeserialize(flipped, out parsed, out parsedFp));

            // Truncated payload
            byte[] truncated = new byte[valid.Length - 10];
            Array.Copy(valid, truncated, truncated.Length);
            Assert.False(SaveMetaCacheStore.TryDeserialize(truncated, out parsed, out parsedFp));

            // Trailing garbage bytes
            byte[] trailing = new byte[valid.Length + 4];
            Array.Copy(valid, trailing, valid.Length);
            Assert.False(SaveMetaCacheStore.TryDeserialize(trailing, out parsed, out parsedFp));

            // File-level recovery never throws and leaves store empty
            string badPath = Path.Combine(_tempDir, "corrupt.bin");
            File.WriteAllBytes(badPath, flipped);
            var store = new SaveMetaCacheStore();
            Assert.True(store.Put(SampleEntry()));
            Assert.False(store.TryLoadFromFile(badPath, envFp));
            Assert.Equal(0, store.Count);
        }

        [Fact]
        public void AtomicOverwriteLeavesNoTempFilesAndPreservesLatestData()
        {
            string cachePath = Path.Combine(_tempDir, "save-meta-v1.bin");
            var store = new SaveMetaCacheStore();
            Assert.True(store.Put(SampleEntry(key: "p/save1.zsav", fileLen: 100)));
            Assert.True(store.TrySaveToFile(cachePath));

            // Second write atomically replaces existing file
            Assert.True(store.Put(SampleEntry(key: "p/save2.zsav", fileLen: 200)));
            Assert.True(store.TrySaveToFile(cachePath));

            // No leftover .tmp files in directory
            string[] tmps = Directory.GetFiles(_tempDir, "*.tmp");
            Assert.Empty(tmps);

            // Non-dirty save is skipped cleanly
            Assert.False(store.TrySaveToFile(cachePath, onlyIfDirty: true));

            var reloaded = new SaveMetaCacheStore();
            Assert.True(reloaded.TryLoadFromFile(cachePath));
            Assert.Equal(2, reloaded.Count);
            SaveMetaCacheEntry hit;
            Assert.True(reloaded.TryGet("p/save2.zsav", 200, 638900000000000000L, 12, 0x1122334455667788UL, out hit));
        }

        [Fact]
        public void CacheBoundsEvictOldestEntriesWhenOverMaxEntries()
        {
            var store = new SaveMetaCacheStore();
            int total = SaveMetaCacheStore.MaxEntries + 5;
            for (int i = 0; i < total; i++)
                Assert.True(store.Put(SampleEntry(key: "p/save_" + i + ".zsav", mtimeTicks: 1000L + i)));

            Assert.Equal(SaveMetaCacheStore.MaxEntries, store.Count);
            SaveMetaCacheEntry hit;
            // Oldest 5 entries (0..4) were evicted; newest survive.
            Assert.False(store.TryGet("p/save_0.zsav", 1234567, 1000L, 12, 0x1122334455667788UL, out hit));
            Assert.True(store.TryGet("p/save_" + (total - 1) + ".zsav", 1234567, 1000L + total - 1, 12, 0x1122334455667788UL, out hit));
        }

        [Fact]
        public void BoundaryEntriesRoundTripAtMaxAndRejectMaxPlusOneWithoutCorruptingStore()
        {
            string cachePath = Path.Combine(_tempDir, "bounds.bin");
            var store = new SaveMetaCacheStore();

            static string[] MakeArr(int n, string prefix)
            {
                var a = new string[n];
                for (int i = 0; i < n; i++) a[i] = prefix + i;
                return a;
            }

            // Exact maximums round-trip cleanly without truncation
            SaveMetaCacheEntry maxEntry = SampleEntry(key: "p/max.zsav");
            maxEntry.Name = new string('N', SaveMetaCacheStore.MaxStringChars);
            maxEntry.UserSetName = new string('U', SaveMetaCacheStore.MaxStringChars);
            maxEntry.LevelScenePaths = MakeArr(SaveMetaCacheStore.MaxScenesPerSave, "s");
            maxEntry.EnabledDlcGuids = MakeArr(SaveMetaCacheStore.MaxDlcPerSave, "d");
            maxEntry.ModIds = MakeArr(SaveMetaCacheStore.MaxModsPerSave, "m");
            maxEntry.ModVersions = MakeArr(SaveMetaCacheStore.MaxModsPerSave, "v");

            Assert.True(store.Put(maxEntry));
            Assert.True(store.TrySaveToFile(cachePath));
            Assert.False(store.IsDirty);

            var reloadedMax = new SaveMetaCacheStore();
            Assert.True(reloadedMax.TryLoadFromFile(cachePath));
            Assert.True(reloadedMax.TryGet(maxEntry.Key, maxEntry.FileLength, maxEntry.LastWriteUtcTicks, maxEntry.SavegameVersion, maxEntry.ContentHash, out SaveMetaCacheEntry got));
            Assert.Equal(SaveMetaCacheStore.MaxStringChars, got.Name.Length);
            Assert.Equal(SaveMetaCacheStore.MaxScenesPerSave, got.LevelScenePaths.Length);
            Assert.Equal(SaveMetaCacheStore.MaxDlcPerSave, got.EnabledDlcGuids.Length);
            Assert.Equal(SaveMetaCacheStore.MaxModsPerSave, got.ModIds.Length);
            Assert.Equal(SaveMetaCacheStore.MaxModsPerSave, got.ModVersions.Length);

            // Max+1 and unequal mod arrays are rejected BEFORE insertion and never mark store dirty
            SaveMetaCacheEntry overName = SampleEntry(key: "p/over_name.zsav");
            overName.Name = new string('A', SaveMetaCacheStore.MaxStringChars + 1);
            Assert.False(store.Put(overName));
            Assert.Null(SaveMetaCacheStore.Serialize(new[] { overName }));

            SaveMetaCacheEntry overKey = SampleEntry(key: new string('k', SaveMetaCacheStore.MaxStringChars + 1));
            Assert.False(store.Put(overKey));

            SaveMetaCacheEntry overScenes = SampleEntry(key: "p/over_scenes.zsav");
            overScenes.LevelScenePaths = MakeArr(SaveMetaCacheStore.MaxScenesPerSave + 1, "s");
            Assert.False(store.Put(overScenes));
            Assert.Null(SaveMetaCacheStore.Serialize(new[] { overScenes }));

            SaveMetaCacheEntry overDlcs = SampleEntry(key: "p/over_dlcs.zsav");
            overDlcs.EnabledDlcGuids = MakeArr(SaveMetaCacheStore.MaxDlcPerSave + 1, "d");
            Assert.False(store.Put(overDlcs));

            SaveMetaCacheEntry overMods = SampleEntry(key: "p/over_mods.zsav");
            overMods.ModIds = MakeArr(SaveMetaCacheStore.MaxModsPerSave + 1, "m");
            overMods.ModVersions = MakeArr(SaveMetaCacheStore.MaxModsPerSave + 1, "v");
            Assert.False(store.Put(overMods));

            SaveMetaCacheEntry mismatchMods = SampleEntry(key: "p/mismatch_mods.zsav");
            mismatchMods.ModIds = new[] { "m1", "m2" };
            mismatchMods.ModVersions = new[] { "1.0" };
            Assert.False(store.Put(mismatchMods));
            Assert.Null(SaveMetaCacheStore.Serialize(new[] { mismatchMods }));

            SaveMetaCacheEntry overSceneElem = SampleEntry(key: "p/over_scene_elem.zsav");
            overSceneElem.LevelScenePaths = new[] { new string('x', SaveMetaCacheStore.MaxStringChars + 1) };
            Assert.False(store.Put(overSceneElem));

            // Store still holds only the valid maxEntry, stays clean, and reloads cleanly
            Assert.Equal(1, store.Count);
            Assert.False(store.IsDirty);
            Assert.True(store.TrySaveToFile(cachePath, onlyIfDirty: false));
            var reloadedAfter = new SaveMetaCacheStore();
            Assert.True(reloadedAfter.TryLoadFromFile(cachePath));
            Assert.Equal(1, reloadedAfter.Count);
        }

        [Fact]
        public void FailedReplacePreservesExistingCacheFileAndRetainsDirtyState()
        {
            string cachePath = Path.Combine(_tempDir, "locked.bin");
            var store = new SaveMetaCacheStore();
            SaveMetaCacheEntry first = SampleEntry(key: "p/first.zsav", fileLen: 100);
            Assert.True(store.Put(first));
            Assert.True(store.TrySaveToFile(cachePath));
            Assert.False(store.IsDirty);

            SaveMetaCacheEntry second = SampleEntry(key: "p/second.zsav", fileLen: 200);
            Assert.True(store.Put(second));
            Assert.True(store.IsDirty);

            // Lock destination exclusively so File.Replace fails; existing cache MUST survive untouched.
            using (var blocker = new FileStream(cachePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.False(store.TrySaveToFile(cachePath));
                Assert.True(store.IsDirty);
                Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));
            }

            // Original valid cache on disk is intact with first entry
            Assert.True(File.Exists(cachePath));
            var afterFail = new SaveMetaCacheStore();
            Assert.True(afterFail.TryLoadFromFile(cachePath));
            Assert.Equal(1, afterFail.Count);
            Assert.True(afterFail.TryGet(first.Key, first.FileLength, first.LastWriteUtcTicks, first.SavegameVersion, first.ContentHash, out _));

            // Retry after unlock succeeds and clears dirty flag
            Assert.True(store.TrySaveToFile(cachePath));
            Assert.False(store.IsDirty);
            var afterRetry = new SaveMetaCacheStore();
            Assert.True(afterRetry.TryLoadFromFile(cachePath));
            Assert.Equal(2, afterRetry.Count);
        }
    }
}
