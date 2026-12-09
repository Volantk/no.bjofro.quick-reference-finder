using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;

namespace Bears
{
    /// <summary>
    /// Fast, pure-C# parallel file scanner for Unity serialized assets and metadata.
    /// Uses dedicated worker threads (avoiding Mono ThreadPool ramp-up), pipelined directory enumeration,
    /// Boyer-Moore-Horspool byte search (far faster than Mono's scalar Span.IndexOf), and binary/blob asset skipping.
    /// </summary>
    internal static class ReferenceFileScanner
    {
        internal static readonly string[] SearchExtensions =
        {
            "prefab", "unity", "mat", "asset", "shader", "cginc", "compute", "meta",
            "vfx", "vfxoperator",
            "shadergraph", "shadersubgraph", "hlsl",
            "controller", "anim", "overrideController",
            "lighting", "playable", "signal",
            "brush", "terrainlayer", "spriteatlas",
        };

        private static readonly HashSet<string> SearchExtensionSet = BuildExtensionSet();

        private const int BufferSize = 256 * 1024;
        private const int HeaderScanBytes = 1024;
        private const int MaxWorkerThreads = 24;

        private static readonly byte[] YamlMagic = Encoding.ASCII.GetBytes("%YAML");
        private static readonly byte[][] BlobRootHeaders =
        {
            Encoding.ASCII.GetBytes("\nTexture2DArray:\n"),
            Encoding.ASCII.GetBytes("\nTexture2DArray:\r"),
            Encoding.ASCII.GetBytes("\nTexture3D:\n"),
            Encoding.ASCII.GetBytes("\nTexture3D:\r"),
            Encoding.ASCII.GetBytes("\nMesh:\n"),
            Encoding.ASCII.GetBytes("\nMesh:\r"),
        };

        private static HashSet<string> BuildExtensionSet()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < SearchExtensions.Length; i++)
                set.Add("." + SearchExtensions[i]);
            return set;
        }

        /// <summary>
        /// Returns the project directories to search and the normalized project root prefix (with trailing slash).
        /// Must be called on the main thread (reads Application.dataPath).
        /// </summary>
        internal static string[] GetSearchRoots(out string normalizedProjectDir)
        {
            string projectDir = Application.dataPath.Substring(0, Application.dataPath.Length - "Assets".Length);
            normalizedProjectDir = projectDir.Replace("\\", "/");
            if (!normalizedProjectDir.EndsWith("/"))
                normalizedProjectDir += "/";

            return new[]
            {
                Path.Combine(projectDir, "Assets"),
                Path.Combine(projectDir, "Packages"),
                Path.Combine(projectDir, "ProjectSettings"),
            };
        }

        /// <summary>
        /// Returns true if the given file path has a searchable Unity extension.
        /// </summary>
        internal static bool IsSearchableExtension(string path)
        {
            string ext = Path.GetExtension(path);
            return !string.IsNullOrEmpty(ext) && SearchExtensionSet.Contains(ext);
        }

        /// <summary>
        /// Enumerates searchable file paths across roots, skipping dot-prefixed hidden directories (e.g. .git).
        /// Uses Directory.EnumerateFiles/Directories to avoid per-file stat calls in Mono.
        /// </summary>
        internal static void EnumerateSearchablePaths(
            string[] searchRoots,
            Action<string> onFile,
            CancellationToken ct = default)
        {
            var pendingDirs = new Stack<string>(128);
            for (int i = searchRoots.Length - 1; i >= 0; i--)
            {
                if (Directory.Exists(searchRoots[i]))
                    pendingDirs.Push(searchRoots[i]);
            }

            while (pendingDirs.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                string dir = pendingDirs.Pop();

                try
                {
                    foreach (string file in Directory.EnumerateFiles(dir))
                    {
                        if (IsSearchableExtension(file))
                            onFile(file);
                    }
                }
                catch (Exception)
                {
                    // Ignore unreadable directories
                }

                try
                {
                    foreach (string subDir in Directory.EnumerateDirectories(dir))
                    {
                        string name = Path.GetFileName(subDir);
                        if (name.Length > 0 && name[0] == '.')
                            continue;
                        pendingDirs.Push(subDir);
                    }
                }
                catch (Exception)
                {
                    // Ignore unreadable subdirectories
                }
            }
        }

        /// <summary>
        /// Searches all files under searchRoots for one or more literal UTF-8 strings in a single parallel pass.
        /// Pipelines directory enumeration into dedicated worker threads so traversal overlaps with file I/O.
        /// </summary>
        internal static List<string>[] SearchFiles(
            string[] searchRoots,
            string[] needles,
            CancellationToken ct,
            Action<int, int> onProgress = null)
        {
            var results = new List<string>[needles.Length];
            for (int i = 0; i < needles.Length; i++)
                results[i] = new List<string>();

            if (needles.Length == 0)
                return results;

            var patterns = new BmhPattern[needles.Length];
            int maxNeedleLen = 0;
            for (int i = 0; i < needles.Length; i++)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(needles[i]);
                if (bytes.Length == 0)
                    return results;
                patterns[i] = new BmhPattern(bytes);
                if (bytes.Length > maxNeedleLen)
                    maxNeedleLen = bytes.Length;
            }

            var bags = new ConcurrentBag<string>[needles.Length];
            for (int i = 0; i < needles.Length; i++)
                bags[i] = new ConcurrentBag<string>();

            int workerCount = Math.Min(MaxWorkerThreads, Math.Max(4, Environment.ProcessorCount));
            int chunkSize = Math.Max(BufferSize, maxNeedleLen * 2);

            // Batch paths in arrays of 32 to minimize queue contention between enumerator and workers.
            var queue = new BlockingCollection<string[]>(512);
            int discovered = 0;
            int completed = 0;

            var workers = new Thread[workerCount];
            for (int w = 0; w < workerCount; w++)
            {
                workers[w] = new Thread(() =>
                {
                    byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
                    bool[] matched = new bool[patterns.Length];
                    try
                    {
                        foreach (string[] batch in queue.GetConsumingEnumerable(ct))
                        {
                            for (int i = 0; i < batch.Length; i++)
                            {
                                string path = batch[i];
                                if (path == null)
                                    break;
                                if (ct.IsCancellationRequested)
                                    return;

                                ScanFileForPatterns(path, patterns, maxNeedleLen, buffer, matched, bags);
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
                    Name = "QRF-ScanWorker",
                };
                workers[w].Start();
            }

            try
            {
                const int BatchSize = 32;
                var currentBatch = new string[BatchSize];
                int batchIndex = 0;

                EnumerateSearchablePaths(searchRoots, path =>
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

            for (int i = 0; i < needles.Length; i++)
                results[i].AddRange(bags[i]);

            return results;
        }

        /// <summary>
        /// Checks whether a large .asset header indicates a non-YAML binary file or a single-object hex blob
        /// (Texture2DArray, Texture3D, Mesh).
        /// </summary>
        internal static bool IsBinaryOrBlobAssetHeader(byte[] buffer, int length, out bool isBinary)
        {
            if (length < YamlMagic.Length ||
                buffer[0] != YamlMagic[0] || buffer[1] != YamlMagic[1] ||
                buffer[2] != YamlMagic[2] || buffer[3] != YamlMagic[3] ||
                buffer[4] != YamlMagic[4])
            {
                isBinary = true;
                return true;
            }

            isBinary = false;
            int peekLen = Math.Min(length, 512);
            for (int i = 0; i < BlobRootHeaders.Length; i++)
            {
                if (IndexOfSimple(buffer, peekLen, BlobRootHeaders[i]) >= 0)
                    return true;
            }

            return false;
        }

        private static int IndexOfSimple(byte[] haystack, int haystackLen, byte[] needle)
        {
            int nLen = needle.Length;
            int limit = haystackLen - nLen;
            byte first = needle[0];

            for (int i = 0; i <= limit; i++)
            {
                if (haystack[i] != first)
                    continue;

                int j = 1;
                while (j < nLen && haystack[i + j] == needle[j])
                    j++;
                if (j == nLen)
                    return i;
            }

            return -1;
        }

        private static void ScanFileForPatterns(
            string filePath,
            BmhPattern[] patterns,
            int maxNeedleLen,
            byte[] buffer,
            bool[] matched,
            ConcurrentBag<string>[] bags)
        {
            int patternCount = patterns.Length;
            Array.Clear(matched, 0, patternCount);
            int remaining = patternCount;

            int capacity = buffer.Length;
            int overlap = maxNeedleLen - 1;
            bool isAsset = filePath.EndsWith(".asset", StringComparison.OrdinalIgnoreCase);

            try
            {
                using (var fs = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    4096,
                    FileOptions.SequentialScan))
                {
                    int validLen = ReadFull(fs, buffer, 0, capacity);
                    if (validLen <= 0)
                        return;

                    // When an .asset file fills the 256 KB buffer, peek its header to skip binary assets
                    // and hundreds of MB of hex pixel/vertex data in Texture2DArray / Texture3D / Mesh assets.
                    if (isAsset && validLen == capacity)
                    {
                        if (IsBinaryOrBlobAssetHeader(buffer, validLen, out bool isBinary))
                        {
                            if (isBinary)
                                return;

                            int headerLen = Math.Min(validLen, HeaderScanBytes);
                            MatchBuffer(buffer, headerLen, filePath, patterns, matched, ref remaining, bags);
                            return;
                        }
                    }

                    while (true)
                    {
                        MatchBuffer(buffer, validLen, filePath, patterns, matched, ref remaining, bags);

                        if (remaining == 0 || validLen < capacity)
                            return;

                        if (overlap > 0)
                            Buffer.BlockCopy(buffer, validLen - overlap, buffer, 0, overlap);

                        int more = ReadFull(fs, buffer, overlap, capacity - overlap);
                        if (more <= 0)
                            return;

                        validLen = overlap + more;
                    }
                }
            }
            catch (Exception e)
            {
                if (!(e is FileNotFoundException || e is DirectoryNotFoundException))
                    Debug.LogWarning($"QuickReferenceFinder: Could not search file {filePath} ({e.Message})");
            }
        }

        private static void MatchBuffer(
            byte[] buffer,
            int length,
            string filePath,
            BmhPattern[] patterns,
            bool[] matched,
            ref int remaining,
            ConcurrentBag<string>[] bags)
        {
            for (int i = 0; i < patterns.Length; i++)
            {
                if (matched[i])
                    continue;

                if (patterns[i].ContainsIn(buffer, length))
                {
                    matched[i] = true;
                    bags[i].Add(filePath);
                    remaining--;
                    if (remaining == 0)
                        return;
                }
            }
        }

        internal static int ReadFull(FileStream fs, byte[] buffer, int offset, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = fs.Read(buffer, offset + total, count - total);
                if (n <= 0)
                    break;
                total += n;
            }
            return total;
        }

        /// <summary>
        /// Precomputed Boyer-Moore-Horspool pattern table. Runs ~90x faster than Mono's scalar Span.IndexOf.
        /// </summary>
        internal sealed class BmhPattern
        {
            private readonly byte[] _needle;
            private readonly int[] _shift;
            private readonly int _lastIndex;
            private readonly byte _lastByte;

            public BmhPattern(byte[] needle)
            {
                _needle = needle;
                int len = needle.Length;
                _lastIndex = len - 1;
                _lastByte = needle[_lastIndex];

                _shift = new int[256];
                for (int i = 0; i < 256; i++)
                    _shift[i] = len;
                for (int i = 0; i < _lastIndex; i++)
                    _shift[needle[i]] = _lastIndex - i;
            }

            public bool ContainsIn(byte[] haystack, int haystackLength)
            {
                byte[] needle = _needle;
                int lastIndex = _lastIndex;
                int limit = haystackLength - needle.Length;
                if (limit < 0)
                    return false;

                int[] shift = _shift;
                byte lastByte = _lastByte;
                int pos = 0;

                while (pos <= limit)
                {
                    byte c = haystack[pos + lastIndex];
                    if (c == lastByte)
                    {
                        int j = lastIndex - 1;
                        while (j >= 0 && haystack[pos + j] == needle[j])
                            j--;
                        if (j < 0)
                            return true;
                    }
                    pos += shift[c];
                }

                return false;
            }
        }
    }
}
