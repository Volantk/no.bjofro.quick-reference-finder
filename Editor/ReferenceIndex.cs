using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace Bears
{
    /// <summary>
    /// 16-byte allocation-free key representing a 32-character lowercase hexadecimal Unity asset GUID.
    /// </summary>
    internal readonly struct GuidKey : IEquatable<GuidKey>
    {
        public readonly ulong Hi;
        public readonly ulong Lo;

        public GuidKey(ulong hi, ulong lo)
        {
            Hi = hi;
            Lo = lo;
        }

        public bool Equals(GuidKey other) => Hi == other.Hi && Lo == other.Lo;
        public override bool Equals(object obj) => obj is GuidKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                return ((int)Hi ^ (int)(Hi >> 32)) * 397 ^ ((int)Lo ^ (int)(Lo >> 32));
            }
        }

        public static bool TryParse(string text, out GuidKey key)
        {
            if (text == null || text.Length != 32)
            {
                key = default;
                return false;
            }

            ulong hi = 0;
            for (int i = 0; i < 16; i++)
            {
                int nibble = HexNibbleLower(text[i]);
                if (nibble < 0)
                {
                    key = default;
                    return false;
                }
                hi = (hi << 4) | (uint)nibble;
            }

            ulong lo = 0;
            for (int i = 16; i < 32; i++)
            {
                int nibble = HexNibbleLower(text[i]);
                if (nibble < 0)
                {
                    key = default;
                    return false;
                }
                lo = (lo << 4) | (uint)nibble;
            }

            key = new GuidKey(hi, lo);
            return true;
        }

        public static bool TryParseBytes(byte[] buffer, int offset, out GuidKey key)
        {
            ulong hi = 0;
            for (int i = 0; i < 16; i++)
            {
                int nibble = HexNibbleLowerByte(buffer[offset + i]);
                if (nibble < 0)
                {
                    key = default;
                    return false;
                }
                hi = (hi << 4) | (uint)nibble;
            }

            ulong lo = 0;
            for (int i = 16; i < 32; i++)
            {
                int nibble = HexNibbleLowerByte(buffer[offset + i]);
                if (nibble < 0)
                {
                    key = default;
                    return false;
                }
                lo = (lo << 4) | (uint)nibble;
            }

            key = new GuidKey(hi, lo);
            return true;
        }

        internal static int HexNibbleLower(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            return -1;
        }

        internal static int HexNibbleLowerByte(byte b)
        {
            if (b >= (byte)'0' && b <= (byte)'9') return b - (byte)'0';
            if (b >= (byte)'a' && b <= (byte)'f') return b - (byte)'a' + 10;
            return -1;
        }
    }

    /// <summary>
    /// Persistent, incrementally maintained inverted GUID reference index stored in Library/QuickReferenceFinder.idx.
    /// Turns asset/GUID and ModelImporter material lookups from full-disk scans into sub-millisecond dictionary queries.
    /// </summary>
    [InitializeOnLoad]
    internal static class ReferenceIndex
    {
        private const uint CacheMagic = 0x31465251; // "QRF1"
        private const int CacheVersion = 2;
        private const int BufferSize = 256 * 1024;
        private const int MaxWorkerThreads = 24;

        private static readonly bool[] IsLowerHexTable = BuildLowerHexTable();
        private static readonly HashSet<string> ModelExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".fbx", ".obj", ".dae", ".3ds", ".dxf", ".blend", ".glb", ".gltf", ".mb", ".ma", ".max", ".c4d",
        };

        private sealed class FileRecord
        {
            public int FileId;
            public string RelativePath;
            public long LastWriteUtcTicks;
            public GuidKey[] Guids;
        }

        private sealed class ModelDepRecord
        {
            public Hash128 DependencyHash;
            public GuidKey[] MaterialGuids;
        }

        private static readonly object StateLock = new object();
        private static readonly object SaveIoLock = new object();

        private static bool _loaded;
        private static bool _needsDiskReconcile = true;
        private static bool _modelsLoaded;
        private static bool _modelsDirty = true;
        private static volatile bool _cacheDirty;
        private static bool _saveScheduled;
        private static string _cachedProjectDir;
        private static string _cacheFilePath;

        private static readonly List<string> IdToPath = new List<string>(24576);
        private static readonly Dictionary<string, FileRecord> FilesByPath = new Dictionary<string, FileRecord>(24576, StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<GuidKey, List<int>> ReverseIndex = new Dictionary<GuidKey, List<int>>(16384);

        private static readonly Dictionary<string, ModelDepRecord> ModelDepsByPath = new Dictionary<string, ModelDepRecord>(2048, StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<GuidKey, HashSet<string>> MaterialToModels = new Dictionary<GuidKey, HashSet<string>>(1024);

        static ReferenceIndex()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
                return;

            AssemblyReloadEvents.beforeAssemblyReload += FlushSaveIfDirty;
            EditorApplication.quitting += FlushSaveIfDirty;
            EditorApplication.focusChanged += OnFocusChanged;
        }

        private static void OnFocusChanged(bool hasFocus)
        {
            // When returning to Unity from an external editor or git client, reconcile file mtimes on next search.
            if (hasFocus)
            {
                _needsDiskReconcile = true;
                _modelsDirty = true;
            }
        }

        private static bool[] BuildLowerHexTable()
        {
            var table = new bool[256];
            for (int c = '0'; c <= '9'; c++) table[c] = true;
            for (int c = 'a'; c <= 'f'; c++) table[c] = true;
            return table;
        }

        /// <summary>
        /// Gets the total number of indexed files currently in memory (0 if not yet loaded).
        /// </summary>
        internal static int IndexedFileCount
        {
            get
            {
                lock (StateLock)
                    return FilesByPath.Count;
            }
        }

        /// <summary>
        /// Clears both in-memory and on-disk caches so the next search performs a clean rebuild.
        /// </summary>
        internal static void Invalidate()
        {
            lock (StateLock)
            {
                ClearInMemoryState();
                _loaded = false;
                _needsDiskReconcile = true;
                _modelsLoaded = false;
                _modelsDirty = true;
                _cacheDirty = false;
            }

            string cachePath = GetCacheFilePath();
            try
            {
                if (!string.IsNullOrEmpty(cachePath) && File.Exists(cachePath))
                    File.Delete(cachePath);
            }
            catch (Exception)
            {
                // Non-fatal
            }
        }

        /// <summary>
        /// True when the index is already loaded in memory and reconciled with disk, so GUID queries can run
        /// synchronously in sub-millisecond time without spawning background work.
        /// </summary>
        internal static bool IsReadyForImmediateQuery => _loaded && !_needsDiskReconcile;

        /// <summary>
        /// Loads the disk cache if needed and reconciles modified/added/deleted files with disk.
        /// Safe to call from a background thread (uses no Unity APIs); follow with FinishReconcileOnMainThread().
        /// </summary>
        internal static void ReconcileOnWorker(
            string[] searchRoots,
            string normalizedProjectDir,
            CancellationToken ct,
            Action<int, int> onProgress = null)
        {
            _cachedProjectDir = normalizedProjectDir;
            _cacheFilePath = Path.Combine(normalizedProjectDir, "Library", "QuickReferenceFinder.idx");

            if (!_loaded)
            {
                LoadCacheFromDisk(_cacheFilePath);
                _loaded = true;
                _needsDiskReconcile = true;
            }

            if (!_needsDiskReconcile)
                return;

            ReconcileWithDisk(searchRoots, normalizedProjectDir, ct, onProgress);
            _needsDiskReconcile = false;
        }

        /// <summary>
        /// Triggers a background disk cache save if reconciliation modified the index.
        /// Must be called on the main thread.
        /// </summary>
        internal static void FinishReconcileOnMainThread()
        {
            if (_cacheDirty)
                SaveCacheInBackground();
        }

        /// <summary>
        /// Queries the inverted index for all project-relative file paths referencing the given GUID.
        /// Call EnsureUpToDate before querying.
        /// </summary>
        internal static List<string> QueryRelativePaths(GuidKey targetGuid)
        {
            var matches = new List<string>();
            lock (StateLock)
            {
                if (!ReverseIndex.TryGetValue(targetGuid, out List<int> fileIds) || fileIds.Count == 0)
                    return matches;

                for (int i = 0; i < fileIds.Count; i++)
                {
                    string relPath = IdToPath[fileIds[i]];
                    if (relPath != null)
                        matches.Add(relPath);
                }
            }
            return matches;
        }

        /// <summary>
        /// Returns model asset paths referencing the given material GUID via Unity's ModelImporter
        /// dependency graph, using a per-model AssetDependencyHash cache persisted in the index file.
        /// Must be called on the main thread.
        /// </summary>
        internal static List<string> QueryModelImporterReferences(
            GuidKey materialGuid,
            Action<int, int> onProgress = null,
            Func<bool> isCanceled = null)
        {
            EnsureModelDepsUpToDate(onProgress, isCanceled);

            var result = new List<string>();
            lock (StateLock)
            {
                if (MaterialToModels.TryGetValue(materialGuid, out HashSet<string> models))
                    result.AddRange(models);
            }
            return result;
        }

        /// <summary>
        /// Incrementally updates index entries when Unity imports, moves, or deletes assets.
        /// </summary>
        internal static void OnAssetsChanged(
            string[] importedAssets,
            string[] deletedAssets,
            string[] movedAssets,
            string[] movedFromAssetPaths)
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
                return;

            bool anyModelOrMaterial = HasModelOrMaterialPath(importedAssets)
                || HasModelOrMaterialPath(deletedAssets)
                || HasModelOrMaterialPath(movedAssets)
                || HasModelOrMaterialPath(movedFromAssetPaths);

            if (anyModelOrMaterial)
                _modelsDirty = true;

            if (!_loaded)
                return;

            string projectDir = _cachedProjectDir;
            if (string.IsNullOrEmpty(projectDir))
            {
                ReferenceFileScanner.GetSearchRoots(out projectDir);
                _cachedProjectDir = projectDir;
            }

            byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            var guidSet = new HashSet<GuidKey>();
            bool changed = false;

            try
            {
                lock (StateLock)
                {
                    if (deletedAssets != null)
                    {
                        for (int i = 0; i < deletedAssets.Length; i++)
                        {
                            changed |= RemoveFileLocked(deletedAssets[i]);
                            changed |= RemoveFileLocked(deletedAssets[i] + ".meta");
                        }
                    }

                    if (movedFromAssetPaths != null)
                    {
                        for (int i = 0; i < movedFromAssetPaths.Length; i++)
                        {
                            changed |= RemoveFileLocked(movedFromAssetPaths[i]);
                            changed |= RemoveFileLocked(movedFromAssetPaths[i] + ".meta");
                        }
                    }

                    if (importedAssets != null)
                    {
                        for (int i = 0; i < importedAssets.Length; i++)
                        {
                            changed |= UpdateSingleAssetPathLocked(importedAssets[i], projectDir, buffer, guidSet);
                            changed |= UpdateSingleAssetPathLocked(importedAssets[i] + ".meta", projectDir, buffer, guidSet);
                        }
                    }

                    if (movedAssets != null)
                    {
                        for (int i = 0; i < movedAssets.Length; i++)
                        {
                            changed |= UpdateSingleAssetPathLocked(movedAssets[i], projectDir, buffer, guidSet);
                            changed |= UpdateSingleAssetPathLocked(movedAssets[i] + ".meta", projectDir, buffer, guidSet);
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            if (changed)
            {
                _cacheDirty = true;
                ScheduleSave();
            }
        }

        private static bool HasModelOrMaterialPath(string[] paths)
        {
            if (paths == null)
                return false;

            for (int i = 0; i < paths.Length; i++)
            {
                string ext = Path.GetExtension(paths[i]);
                if (string.IsNullOrEmpty(ext))
                    continue;
                if (string.Equals(ext, ".mat", StringComparison.OrdinalIgnoreCase) || ModelExtensions.Contains(ext))
                    return true;
            }
            return false;
        }

        private static bool UpdateSingleAssetPathLocked(
            string relPath,
            string projectDir,
            byte[] buffer,
            HashSet<GuidKey> guidSet)
        {
            if (string.IsNullOrEmpty(relPath) || !ReferenceFileScanner.IsSearchableExtension(relPath))
                return false;

            string fullPath = Path.Combine(projectDir, relPath);
            if (!File.Exists(fullPath))
                return RemoveFileLocked(relPath);

            try
            {
                long ticks = File.GetLastWriteTimeUtc(fullPath).Ticks;

                if (FilesByPath.TryGetValue(relPath, out FileRecord existing)
                    && existing.LastWriteUtcTicks == ticks)
                {
                    return false;
                }

                guidSet.Clear();
                ExtractGuidsFromFile(fullPath, buffer, guidSet);
                GuidKey[] guids = CopyGuidSet(guidSet);
                UpsertFileLocked(relPath, ticks, guids);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void ReconcileWithDisk(
            string[] searchRoots,
            string normalizedProjectDir,
            CancellationToken ct,
            Action<int, int> onProgress)
        {
            // Snapshot existing timestamps so worker threads can check mtime lock-free with a single stat per file.
            Dictionary<string, long> existingTicks;
            lock (StateLock)
            {
                existingTicks = new Dictionary<string, long>(FilesByPath.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var kv in FilesByPath)
                    existingTicks[kv.Key] = kv.Value.LastWriteUtcTicks;
            }

            var seenPaths = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            var updates = new ConcurrentBag<(string relPath, long ticks, GuidKey[] guids)>();

            int workerCount = Math.Min(MaxWorkerThreads, Math.Max(4, Environment.ProcessorCount));
            var queue = new BlockingCollection<string[]>(512);
            int discovered = 0;
            int completed = 0;

            var workers = new Thread[workerCount];
            for (int w = 0; w < workerCount; w++)
            {
                workers[w] = new Thread(() =>
                {
                    byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
                    var guidSet = new HashSet<GuidKey>();
                    try
                    {
                        foreach (string[] batch in queue.GetConsumingEnumerable(ct))
                        {
                            for (int i = 0; i < batch.Length; i++)
                            {
                                string fullPath = batch[i];
                                if (fullPath == null)
                                    break;
                                if (ct.IsCancellationRequested)
                                    return;

                                string relPath = ToRelativePath(fullPath, normalizedProjectDir);
                                seenPaths.TryAdd(relPath, 0);

                                try
                                {
                                    long ticks = File.GetLastWriteTimeUtc(fullPath).Ticks;

                                    if (existingTicks.TryGetValue(relPath, out long prevTicks)
                                        && prevTicks == ticks)
                                    {
                                        continue;
                                    }

                                    guidSet.Clear();
                                    ExtractGuidsFromFile(fullPath, buffer, guidSet);
                                    updates.Add((relPath, ticks, CopyGuidSet(guidSet)));
                                }
                                catch (Exception)
                                {
                                    // Skip files that disappeared or cannot be read
                                }
                            }

                            int doneNow = Interlocked.Add(ref completed, batch.Length);
                            onProgress?.Invoke(doneNow, Volatile.Read(ref discovered));
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // Clean cancel
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }
                })
                {
                    IsBackground = true,
                    Name = "QRF-IndexWorker",
                };
                workers[w].Start();
            }

            try
            {
                const int BatchSize = 32;
                var currentBatch = new string[BatchSize];
                int batchIndex = 0;

                ReferenceFileScanner.EnumerateSearchablePaths(searchRoots, path =>
                {
                    currentBatch[batchIndex++] = path;
                    if (batchIndex == BatchSize)
                    {
                        Interlocked.Add(ref discovered, BatchSize);
                        queue.Add(currentBatch, ct);
                        currentBatch = new string[BatchSize];
                        batchIndex = 0;
                    }
                }, ct);

                if (batchIndex > 0)
                {
                    var tail = new string[batchIndex];
                    Array.Copy(currentBatch, tail, batchIndex);
                    Interlocked.Add(ref discovered, batchIndex);
                    queue.Add(tail, ct);
                }
            }
            catch (OperationCanceledException)
            {
                // Workers observe ct and exit
            }
            finally
            {
                queue.CompleteAdding();
                for (int w = 0; w < workerCount; w++)
                    workers[w].Join();
                queue.Dispose();
            }

            ct.ThrowIfCancellationRequested();

            bool anyChange = false;
            lock (StateLock)
            {
                // Apply new/modified files
                foreach (var u in updates)
                {
                    UpsertFileLocked(u.relPath, u.ticks, u.guids);
                    anyChange = true;
                }

                // Prune deleted files
                List<string> toRemove = null;
                foreach (string existingPath in FilesByPath.Keys)
                {
                    if (!seenPaths.ContainsKey(existingPath))
                    {
                        if (toRemove == null)
                            toRemove = new List<string>();
                        toRemove.Add(existingPath);
                    }
                }

                if (toRemove != null)
                {
                    for (int i = 0; i < toRemove.Count; i++)
                        RemoveFileLocked(toRemove[i]);
                    anyChange = true;
                }
            }

            if (anyChange)
                _cacheDirty = true;
        }

        private static void EnsureModelDepsUpToDate(Action<int, int> onProgress, Func<bool> isCanceled)
        {
            if (!_loaded)
            {
                ReferenceFileScanner.GetSearchRoots(out string normalizedProjectDir);
                _cachedProjectDir = normalizedProjectDir;
                _cacheFilePath = Path.Combine(normalizedProjectDir, "Library", "QuickReferenceFinder.idx");
                LoadCacheFromDisk(_cacheFilePath);
                _loaded = true;
                _needsDiskReconcile = true;
            }

            if (_modelsLoaded && !_modelsDirty)
                return;

            string[] modelGuids = AssetDatabase.FindAssets("t:Model");
            var seenModels = new HashSet<string>(modelGuids.Length, StringComparer.OrdinalIgnoreCase);
            bool anyChange = false;

            lock (StateLock)
            {
                for (int i = 0; i < modelGuids.Length; i++)
                {
                    if (isCanceled != null && isCanceled())
                        return;

                    onProgress?.Invoke(i, modelGuids.Length);

                    string modelPath = AssetDatabase.GUIDToAssetPath(modelGuids[i]);
                    if (string.IsNullOrEmpty(modelPath))
                        continue;

                    seenModels.Add(modelPath);

                    Hash128 depHash = AssetDatabase.GetAssetDependencyHash(modelPath);
                    if (ModelDepsByPath.TryGetValue(modelPath, out ModelDepRecord existing)
                        && existing.DependencyHash == depHash)
                    {
                        continue;
                    }

                    string[] deps = AssetDatabase.GetDependencies(modelPath, false);
                    var matGuids = new List<GuidKey>();
                    for (int d = 0; d < deps.Length; d++)
                    {
                        string dep = deps[d];
                        if (!dep.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
                            continue;

                        string matGuidStr = AssetDatabase.AssetPathToGUID(dep);
                        if (GuidKey.TryParse(matGuidStr, out GuidKey matKey))
                            matGuids.Add(matKey);
                    }

                    UpdateModelDepsLocked(modelPath, depHash, matGuids.Count > 0 ? matGuids.ToArray() : Array.Empty<GuidKey>());
                    anyChange = true;
                }

                // Prune deleted models
                List<string> staleModels = null;
                foreach (string cachedModel in ModelDepsByPath.Keys)
                {
                    if (!seenModels.Contains(cachedModel))
                    {
                        if (staleModels == null)
                            staleModels = new List<string>();
                        staleModels.Add(cachedModel);
                    }
                }

                if (staleModels != null)
                {
                    for (int i = 0; i < staleModels.Count; i++)
                        RemoveModelDepsLocked(staleModels[i]);
                    anyChange = true;
                }
            }

            _modelsLoaded = true;
            _modelsDirty = false;

            if (anyChange)
            {
                _cacheDirty = true;
                ScheduleSave();
            }
        }

        private static void UpsertFileLocked(string relPath, long ticks, GuidKey[] guids)
        {
            if (FilesByPath.TryGetValue(relPath, out FileRecord existing))
            {
                // Remove old reverse edges
                GuidKey[] oldGuids = existing.Guids;
                for (int i = 0; i < oldGuids.Length; i++)
                {
                    if (ReverseIndex.TryGetValue(oldGuids[i], out List<int> list))
                        list.Remove(existing.FileId);
                }

                existing.LastWriteUtcTicks = ticks;
                existing.Guids = guids;

                AddReverseEdgesLocked(existing.FileId, guids);
                return;
            }

            InsertNewFileLocked(relPath, ticks, guids);
        }

        private static void InsertNewFileLocked(string relPath, long ticks, GuidKey[] guids)
        {
            int fileId = IdToPath.Count;
            IdToPath.Add(relPath);
            var rec = new FileRecord
            {
                FileId = fileId,
                RelativePath = relPath,
                LastWriteUtcTicks = ticks,
                Guids = guids,
            };
            FilesByPath[relPath] = rec;
            AddReverseEdgesLocked(fileId, guids);
        }

        private static bool RemoveFileLocked(string relPath)
        {
            if (!FilesByPath.TryGetValue(relPath, out FileRecord existing))
                return false;

            GuidKey[] oldGuids = existing.Guids;
            for (int i = 0; i < oldGuids.Length; i++)
            {
                if (ReverseIndex.TryGetValue(oldGuids[i], out List<int> list))
                    list.Remove(existing.FileId);
            }

            IdToPath[existing.FileId] = null;
            FilesByPath.Remove(relPath);
            return true;
        }

        private static void AddReverseEdgesLocked(int fileId, GuidKey[] guids)
        {
            for (int i = 0; i < guids.Length; i++)
            {
                GuidKey g = guids[i];
                if (!ReverseIndex.TryGetValue(g, out List<int> list))
                {
                    list = new List<int>(2);
                    ReverseIndex[g] = list;
                }
                list.Add(fileId);
            }
        }

        private static void UpdateModelDepsLocked(string modelPath, Hash128 depHash, GuidKey[] matGuids)
        {
            if (ModelDepsByPath.TryGetValue(modelPath, out ModelDepRecord existing))
            {
                for (int i = 0; i < existing.MaterialGuids.Length; i++)
                {
                    if (MaterialToModels.TryGetValue(existing.MaterialGuids[i], out HashSet<string> set))
                        set.Remove(modelPath);
                }
            }

            ModelDepsByPath[modelPath] = new ModelDepRecord
            {
                DependencyHash = depHash,
                MaterialGuids = matGuids,
            };

            for (int i = 0; i < matGuids.Length; i++)
            {
                GuidKey g = matGuids[i];
                if (!MaterialToModels.TryGetValue(g, out HashSet<string> set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    MaterialToModels[g] = set;
                }
                set.Add(modelPath);
            }
        }

        private static void RemoveModelDepsLocked(string modelPath)
        {
            if (!ModelDepsByPath.TryGetValue(modelPath, out ModelDepRecord existing))
                return;

            for (int i = 0; i < existing.MaterialGuids.Length; i++)
            {
                if (MaterialToModels.TryGetValue(existing.MaterialGuids[i], out HashSet<string> set))
                    set.Remove(modelPath);
            }

            ModelDepsByPath.Remove(modelPath);
        }

        private static void ClearInMemoryState()
        {
            IdToPath.Clear();
            FilesByPath.Clear();
            ReverseIndex.Clear();
            ModelDepsByPath.Clear();
            MaterialToModels.Clear();
        }

        /// <summary>
        /// Extracts all standalone 32-character lowercase hexadecimal tokens from a file using a 32-byte
        /// stride-skipping byte scanner. Skips binary .asset files and hex blob bodies of Texture2DArray/Texture3D/Mesh.
        /// For .meta files, skips the file's own leading "guid:" declaration to keep the index compact.
        /// </summary>
        private static void ExtractGuidsFromFile(string filePath, byte[] buffer, HashSet<GuidKey> output)
        {
            int capacity = buffer.Length;
            bool isAsset = filePath.EndsWith(".asset", StringComparison.OrdinalIgnoreCase);
            bool isMeta = !isAsset && filePath.EndsWith(".meta", StringComparison.OrdinalIgnoreCase);

            using (var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                4096,
                FileOptions.SequentialScan))
            {
                int validLen = ReferenceFileScanner.ReadFull(fs, buffer, 0, capacity);
                if (validLen < 32)
                    return;

                if (isAsset && validLen == capacity)
                {
                    if (ReferenceFileScanner.IsBinaryOrBlobAssetHeader(buffer, validLen, out _))
                        return;
                }

                // For .meta files, find the end of the file's own "guid: <32hex>" header line so we skip it.
                int startOffset = 0;
                if (isMeta)
                    startOffset = FindMetaOwnGuidEndOffset(buffer, validLen);

                // Track hex runs that span 256 KB chunk boundaries so long hex blobs never split into false 32-char tokens.
                bool inContinuationHexRun = false;
                bool isFirstChunk = true;

                while (true)
                {
                    bool hasMore = validLen == capacity;
                    int scanStart = isFirstChunk ? startOffset : 0;
                    isFirstChunk = false;

                    int carryStart = validLen;
                    if (hasMore)
                    {
                        // Find the last non-hex byte within the last 64 bytes so we never split a 32-hex token.
                        int searchFrom = Math.Max(scanStart, validLen - 64);
                        int lastNonHex = -1;
                        for (int k = validLen - 1; k >= searchFrom; k--)
                        {
                            if (!IsLowerHexTable[buffer[k]])
                            {
                                lastNonHex = k;
                                break;
                            }
                        }

                        if (lastNonHex >= 0)
                        {
                            // Scan up to lastNonHex inclusive; carry trailing hex bytes after it into next chunk.
                            ScanChunkForGuids(buffer, scanStart, lastNonHex + 1, inContinuationHexRun, output);
                            inContinuationHexRun = false;
                            carryStart = lastNonHex + 1;
                        }
                        else
                        {
                            // Entire last 64 bytes are hex (part of a long hex blob) — scan before them and mark continuation.
                            ScanChunkForGuids(buffer, scanStart, searchFrom, inContinuationHexRun, output);
                            inContinuationHexRun = true;
                            carryStart = validLen;
                        }
                    }
                    else
                    {
                        ScanChunkForGuids(buffer, scanStart, validLen, inContinuationHexRun, output);
                        return;
                    }

                    int carryLen = validLen - carryStart;
                    if (carryLen > 0)
                        Buffer.BlockCopy(buffer, carryStart, buffer, 0, carryLen);

                    int more = ReferenceFileScanner.ReadFull(fs, buffer, carryLen, capacity - carryLen);
                    if (more <= 0)
                    {
                        if (carryLen == 32 && !inContinuationHexRun && GuidKey.TryParseBytes(buffer, 0, out GuidKey tailKey))
                            output.Add(tailKey);
                        return;
                    }

                    validLen = carryLen + more;
                }
            }
        }

        /// <summary>
        /// Locates the byte immediately after a .meta file's own "guid: <32hex>" header so self-references aren't indexed.
        /// </summary>
        private static int FindMetaOwnGuidEndOffset(byte[] buffer, int length)
        {
            int limit = Math.Min(length, 128) - 38;
            for (int i = 0; i <= limit; i++)
            {
                if (buffer[i] == (byte)'g' && buffer[i + 1] == (byte)'u' &&
                    buffer[i + 2] == (byte)'i' && buffer[i + 3] == (byte)'d' &&
                    buffer[i + 4] == (byte)':' && buffer[i + 5] == (byte)' ')
                {
                    return i + 6 + 32;
                }
            }
            return 0;
        }

        /// <summary>
        /// Scans buffer[start..end) for standalone 32-char lowercase hex runs using a 32-byte stride skip.
        /// </summary>
        private static void ScanChunkForGuids(
            byte[] buffer,
            int start,
            int end,
            bool skipLeadingHex,
            HashSet<GuidKey> output)
        {
            bool[] isHex = IsLowerHexTable;
            int pos = start;

            if (skipLeadingHex)
            {
                while (pos < end && isHex[buffer[pos]])
                    pos++;
            }

            while (pos + 31 < end)
            {
                // If the 32nd byte of the candidate window is not hex, no 32-hex run can cover it — skip 32 bytes.
                if (!isHex[buffer[pos + 31]])
                {
                    pos += 32;
                    continue;
                }

                // Expand backward to find the true start of this hex run.
                int runStart = pos + 30;
                while (runStart >= pos && isHex[buffer[runStart]])
                    runStart--;
                runStart++;

                // If run started right at pos and there's a preceding hex char, this run started earlier (already handled).
                if (runStart == pos && pos > start && isHex[buffer[pos - 1]])
                {
                    int skipEnd = pos + 32;
                    while (skipEnd < end && isHex[buffer[skipEnd]])
                        skipEnd++;
                    pos = skipEnd + 1;
                    continue;
                }

                // Expand forward to find the true end of this hex run.
                int runEnd = pos + 32;
                while (runEnd < end && isHex[buffer[runEnd]])
                    runEnd++;

                if (runEnd - runStart == 32 && GuidKey.TryParseBytes(buffer, runStart, out GuidKey key))
                    output.Add(key);

                pos = runEnd + 1;
            }
        }

        private static GuidKey[] CopyGuidSet(HashSet<GuidKey> set)
        {
            if (set.Count == 0)
                return Array.Empty<GuidKey>();

            var arr = new GuidKey[set.Count];
            int idx = 0;
            foreach (GuidKey g in set)
                arr[idx++] = g;
            return arr;
        }

        private static string ToRelativePath(string fullPath, string normalizedProjectDir)
        {
            string normalized = fullPath.Replace("\\", "/");
            if (normalized.StartsWith(normalizedProjectDir, StringComparison.OrdinalIgnoreCase))
                return normalized.Substring(normalizedProjectDir.Length);
            return normalized;
        }

        private static string GetCacheFilePath()
        {
            if (!string.IsNullOrEmpty(_cacheFilePath))
                return _cacheFilePath;

            ReferenceFileScanner.GetSearchRoots(out string normalizedProjectDir);
            _cachedProjectDir = normalizedProjectDir;
            _cacheFilePath = Path.Combine(normalizedProjectDir, "Library", "QuickReferenceFinder.idx");
            return _cacheFilePath;
        }

        private static void ScheduleSave()
        {
            if (_saveScheduled)
                return;

            _saveScheduled = true;
            EditorApplication.delayCall += () =>
            {
                _saveScheduled = false;
                SaveCacheInBackground();
            };
        }

        private static void SaveCacheInBackground()
        {
            if (!_cacheDirty || string.IsNullOrEmpty(_cacheFilePath))
                return;

            string path = _cacheFilePath;
            _cacheDirty = false;
            System.Threading.Tasks.Task.Run(() => SaveCacheToDisk(path));
        }

        private static void FlushSaveIfDirty()
        {
            if (!_cacheDirty || string.IsNullOrEmpty(_cacheFilePath))
                return;

            _cacheDirty = false;
            SaveCacheToDisk(_cacheFilePath);
        }

        private static void LoadCacheFromDisk(string cachePath)
        {
            if (string.IsNullOrEmpty(cachePath) || !File.Exists(cachePath))
                return;

            try
            {
                lock (SaveIoLock)
                using (var fs = new FileStream(cachePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
                using (var reader = new BinaryReader(fs))
                {
                    uint magic = reader.ReadUInt32();
                    int version = reader.ReadInt32();
                    if (magic != CacheMagic || version != CacheVersion)
                        return;

                    int fileCount = reader.ReadInt32();
                    lock (StateLock)
                    {
                        ClearInMemoryState();
                        if (IdToPath.Capacity < fileCount)
                            IdToPath.Capacity = fileCount;

                        for (int i = 0; i < fileCount; i++)
                        {
                            string relPath = reader.ReadString();
                            long ticks = reader.ReadInt64();
                            int guidCount = reader.ReadInt32();
                            GuidKey[] guids = guidCount > 0 ? new GuidKey[guidCount] : Array.Empty<GuidKey>();
                            for (int g = 0; g < guidCount; g++)
                            {
                                ulong hi = reader.ReadUInt64();
                                ulong lo = reader.ReadUInt64();
                                guids[g] = new GuidKey(hi, lo);
                            }

                            InsertNewFileLocked(relPath, ticks, guids);
                        }

                        int modelCount = reader.ReadInt32();
                        for (int i = 0; i < modelCount; i++)
                        {
                            string modelPath = reader.ReadString();
                            string hashStr = reader.ReadString();
                            Hash128 depHash = Hash128.Parse(hashStr);
                            int matCount = reader.ReadInt32();
                            GuidKey[] matGuids = matCount > 0 ? new GuidKey[matCount] : Array.Empty<GuidKey>();
                            for (int m = 0; m < matCount; m++)
                            {
                                ulong hi = reader.ReadUInt64();
                                ulong lo = reader.ReadUInt64();
                                matGuids[m] = new GuidKey(hi, lo);
                            }

                            UpdateModelDepsLocked(modelPath, depHash, matGuids);
                        }
                    }

                    _modelsLoaded = ModelDepsByPath.Count > 0;
                    _modelsDirty = true;
                }
            }
            catch (Exception)
            {
                // Corrupt or incompatible cache — silently rebuild on reconcile
                lock (StateLock)
                    ClearInMemoryState();
            }
        }

        private static void SaveCacheToDisk(string cachePath)
        {
            try
            {
                lock (SaveIoLock)
                {
                    string dir = Path.GetDirectoryName(cachePath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        Directory.CreateDirectory(dir);

                    string tempPath = cachePath + ".tmp";
                    using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                    using (var writer = new BinaryWriter(fs))
                    {
                        writer.Write(CacheMagic);
                        writer.Write(CacheVersion);

                        lock (StateLock)
                        {
                            writer.Write(FilesByPath.Count);
                            foreach (FileRecord rec in FilesByPath.Values)
                            {
                                writer.Write(rec.RelativePath);
                                writer.Write(rec.LastWriteUtcTicks);
                                writer.Write(rec.Guids.Length);
                                for (int g = 0; g < rec.Guids.Length; g++)
                                {
                                    writer.Write(rec.Guids[g].Hi);
                                    writer.Write(rec.Guids[g].Lo);
                                }
                            }

                            writer.Write(ModelDepsByPath.Count);
                            foreach (var kv in ModelDepsByPath)
                            {
                                writer.Write(kv.Key);
                                writer.Write(kv.Value.DependencyHash.ToString());
                                GuidKey[] mats = kv.Value.MaterialGuids;
                                writer.Write(mats.Length);
                                for (int m = 0; m < mats.Length; m++)
                                {
                                    writer.Write(mats[m].Hi);
                                    writer.Write(mats[m].Lo);
                                }
                            }
                        }
                    }

                    if (File.Exists(cachePath))
                        File.Delete(cachePath);
                    File.Move(tempPath, cachePath);
                }
            }
            catch (Exception)
            {
                // Non-fatal; index remains usable in memory
            }
        }
    }

    /// <summary>
    /// Keeps ReferenceIndex incrementally up to date when Unity imports, moves, or deletes assets.
    /// </summary>
    internal sealed class ReferenceIndexPostprocessor : AssetPostprocessor
    {
        private static void OnPostprocessAllAssets(
            string[] importedAssets,
            string[] deletedAssets,
            string[] movedAssets,
            string[] movedFromAssetPaths)
        {
            ReferenceIndex.OnAssetsChanged(importedAssets, deletedAssets, movedAssets, movedFromAssetPaths);
        }
    }
}
