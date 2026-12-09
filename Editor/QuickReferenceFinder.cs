using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace Bears
{
    public class QuickReferenceFinder : EditorWindow
    {
        private const int MaxResults = 500;
        private const long ProgressBarIntervalMs = 50;

        [Serializable]
        public class SearchResults
        {
            public DateTime SearchTime = DateTime.Now;
            public string SearchText;
            public Object TargetObject;
            public List<Object> Assets = new List<Object>();
            public List<string> NonAssetPaths = new List<string>();

            [NonSerialized] private Dictionary<string, List<ReferenceMatchDetail>> _detailsByPath;
            [NonSerialized] private Dictionary<string, List<ReferenceDetailTreeNode>> _treesByPath;
            [NonSerialized] private Dictionary<string, List<VisibleDetailRow>> _visibleRowsByPath;
            [NonSerialized] private Dictionary<string, int> _orphanedCountsByPath;
            [NonSerialized] private HashSet<string> _expandedPaths;
            [NonSerialized] internal bool IsEnriching;

            internal int EnrichedCount => _detailsByPath?.Count ?? 0;

            /// <summary>
            /// Stores details produced asynchronously by Pass 2 enrichment, avoiding re-parsing on expand.
            /// </summary>
            internal void SetPreparsedDetails(string assetPath, List<ReferenceMatchDetail> details)
            {
                if (string.IsNullOrEmpty(assetPath) || details == null)
                    return;

                if (_detailsByPath == null)
                    _detailsByPath = new Dictionary<string, List<ReferenceMatchDetail>>(StringComparer.OrdinalIgnoreCase);

                _detailsByPath[assetPath] = details;
                RecordOrphanedCount(assetPath, details);

                // Invalidate derived tree/flat caches if they existed
                _treesByPath?.Remove(assetPath);
                _visibleRowsByPath?.Remove(assetPath);
            }

            private void RecordOrphanedCount(string assetPath, List<ReferenceMatchDetail> details)
            {
                int orphaned = 0;
                for (int i = 0; i < details.Count; i++)
                {
                    if (details[i].Kind == ReferenceDetailKind.OrphanedPrefabOverride)
                        orphaned++;
                }

                if (_orphanedCountsByPath == null)
                    _orphanedCountsByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                _orphanedCountsByPath[assetPath] = orphaned;
            }

            internal int GetOrphanedCount(string assetPath)
            {
                if (_orphanedCountsByPath != null && !string.IsNullOrEmpty(assetPath)
                    && _orphanedCountsByPath.TryGetValue(assetPath, out int count))
                {
                    return count;
                }
                return 0;
            }

            /// <summary>
            /// Lazily parses and caches granular reference details for the specified asset within this search.
            /// </summary>
            public List<ReferenceMatchDetail> GetDetails(Object asset)
            {
                if (asset == null)
                    return null;
                string assetPath = AssetDatabase.GetAssetPath(asset);
                return GetDetailsForPath(assetPath);
            }

            internal List<ReferenceMatchDetail> GetDetailsForPath(string assetPath)
            {
                if (string.IsNullOrEmpty(assetPath))
                    return null;

                if (_detailsByPath == null)
                    _detailsByPath = new Dictionary<string, List<ReferenceMatchDetail>>(StringComparer.OrdinalIgnoreCase);

                if (!_detailsByPath.TryGetValue(assetPath, out List<ReferenceMatchDetail> details))
                {
                    details = ReferenceDetailParser.ParseAssetDetails(assetPath, SearchText);
                    _detailsByPath[assetPath] = details;
                    RecordOrphanedCount(assetPath, details);
                }

                return details;
            }

            internal List<ReferenceDetailTreeNode> GetHierarchyTreeForPath(string assetPath)
            {
                if (string.IsNullOrEmpty(assetPath))
                    return null;

                if (_treesByPath == null)
                    _treesByPath = new Dictionary<string, List<ReferenceDetailTreeNode>>(StringComparer.OrdinalIgnoreCase);

                if (!_treesByPath.TryGetValue(assetPath, out List<ReferenceDetailTreeNode> tree))
                {
                    List<ReferenceMatchDetail> details = GetDetailsForPath(assetPath);
                    tree = ReferenceDetailParser.BuildHierarchyTree(assetPath, details);
                    _treesByPath[assetPath] = tree;
                }

                return tree;
            }

            internal List<VisibleDetailRow> GetVisibleRowsForPath(string assetPath)
            {
                if (string.IsNullOrEmpty(assetPath))
                    return null;

                if (_visibleRowsByPath == null)
                    _visibleRowsByPath = new Dictionary<string, List<VisibleDetailRow>>(StringComparer.OrdinalIgnoreCase);

                if (!_visibleRowsByPath.TryGetValue(assetPath, out List<VisibleDetailRow> rows))
                {
                    rows = new List<VisibleDetailRow>();
                    List<ReferenceDetailTreeNode> tree = GetHierarchyTreeForPath(assetPath);
                    if (tree != null && tree.Count > 0)
                        ReferenceDetailParser.FlattenHierarchyTree(tree, rows);
                    else
                        ReferenceDetailParser.FlattenFlatDetails(GetDetailsForPath(assetPath), rows);

                    _visibleRowsByPath[assetPath] = rows;
                }

                return rows;
            }

            internal void InvalidateVisibleRows(string assetPath)
            {
                if (_visibleRowsByPath != null && !string.IsNullOrEmpty(assetPath))
                    _visibleRowsByPath.Remove(assetPath);
            }

            internal bool TryGetCachedDetails(string assetPath, out List<ReferenceMatchDetail> details)
            {
                if (_detailsByPath != null && !string.IsNullOrEmpty(assetPath))
                    return _detailsByPath.TryGetValue(assetPath, out details);
                details = null;
                return false;
            }

            internal bool IsExpanded(string assetPath)
            {
                return _expandedPaths != null && _expandedPaths.Contains(assetPath);
            }

            internal void SetExpanded(string assetPath, bool expanded)
            {
                if (string.IsNullOrEmpty(assetPath))
                    return;

                if (_expandedPaths == null)
                    _expandedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                if (expanded)
                    _expandedPaths.Add(assetPath);
                else
                    _expandedPaths.Remove(assetPath);
            }

            internal bool AnyExpanded => _expandedPaths != null && _expandedPaths.Count > 0;

            internal void CollapseAll()
            {
                _expandedPaths?.Clear();
            }
        }

        /// <summary>
        /// Parses granular in-asset reference sites (GameObjects, components, properties, lines)
        /// where the specified asset references searchText.
        /// </summary>
        public static List<ReferenceMatchDetail> GetReferenceDetails(Object asset, string searchText)
        {
            if (asset == null || !AssetDatabase.Contains(asset))
                return new List<ReferenceMatchDetail>();
            string assetPath = AssetDatabase.GetAssetPath(asset);
            return ReferenceDetailParser.ParseAssetDetails(assetPath, searchText);
        }

        [MenuItem("Tools/Quick Reference Finder")]
        public static void ShowWindow()
        {
            // if existing window, return it
            // if new window, create it with specific dimensions
            GetWindow();
        }

        private static QuickReferenceFinder GetWindow()
        {
            QuickReferenceFinder window = GetWindow<QuickReferenceFinder>("Quick Reference Finder");
            window.minSize = new Vector2(600, 600);
            window.Show();
            return window;
        }

        /// <summary>
        /// Opens or focuses the Quick Reference Finder window and runs a reference search for the given asset.
        /// </summary>
        internal static void SearchAssetInWindow(Object asset)
        {
            if (asset == null || !AssetDatabase.Contains(asset))
                return;

            QuickReferenceFinder window = GetWindow();
            window.searchTargetObject = asset;
            window.AddAndDisplayResults(FindReferencesToAsset(asset));
        }

        /// <summary>
        /// Finds all references to the specified asset in the project.
        /// </summary>
        /// <param name="asset">The asset to search for</param>
        /// <returns>SearchResults containing all found references</returns>
        public static SearchResults FindReferencesToAsset(Object asset)
        {
            if (asset == null || !AssetDatabase.Contains(asset))
            {
                Debug.LogError("Invalid asset provided for search!");
                return new SearchResults();
            }

            string selectedPath = AssetDatabase.GetAssetPath(asset);
            string selectedGuid = AssetDatabase.AssetPathToGUID(selectedPath);

            SearchResults results = FindReferencesToString(selectedGuid);

            // Supplementary: find model assets that resolve to this material
            // through the ModelImporter's name-based material search.
            // These references have no GUID on disk and are invisible to text search.
            if (asset is Material && GuidKey.TryParse(selectedGuid, out GuidKey matGuidKey))
            {
                AppendCachedModelImporterReferences(matGuidKey, results);
            }

            return results;
        }

        /// <summary>
        /// Finds references to multiple asset GUIDs in one pass (using the inverted GUID index when available),
        /// including cached ModelImporter material references for any target that resolves to a Material.
        /// </summary>
        public static List<SearchResults> FindReferencesToAssetGuids(IReadOnlyList<string> assetGuids)
        {
            var allResults = new List<SearchResults>();
            if (assetGuids == null || assetGuids.Count == 0)
                return allResults;

            var validGuids = new List<string>(assetGuids.Count);
            var parsedKeys = new List<GuidKey>(assetGuids.Count);
            bool allValidGuidKeys = true;

            for (int i = 0; i < assetGuids.Count; i++)
            {
                string guid = assetGuids[i];
                if (string.IsNullOrWhiteSpace(guid) || guid.Length < 3)
                    continue;

                validGuids.Add(guid);
                if (GuidKey.TryParse(guid, out GuidKey key))
                    parsedKeys.Add(key);
                else
                    allValidGuidKeys = false;
            }

            if (validGuids.Count == 0)
                return allResults;

            var stopwatch = Stopwatch.StartNew();
            string[] searchRoots = ReferenceFileScanner.GetSearchRoots(out string normalizedProjectDir);

            List<string>[] matchedBatches;
            bool canceled;

            if (allValidGuidKeys)
            {
                if (!EnsureIndexUpToDate(searchRoots, normalizedProjectDir))
                {
                    Debug.Log("Reference search canceled by user.");
                    return allResults;
                }

                matchedBatches = new List<string>[parsedKeys.Count];
                for (int i = 0; i < parsedKeys.Count; i++)
                    matchedBatches[i] = ReferenceIndex.QueryRelativePaths(parsedKeys[i]);
            }
            else
            {
                matchedBatches = RunParallelFileScan(searchRoots, validGuids.ToArray(), out canceled);
                if (canceled)
                {
                    Debug.Log("Reference search canceled by user.");
                    return allResults;
                }
            }

            for (int i = 0; i < validGuids.Count; i++)
            {
                string guid = validGuids[i];
                SearchResults res = BuildSearchResults(guid, matchedBatches[i], normalizedProjectDir);
                allResults.Add(res);

                if (res.TargetObject is Material && GuidKey.TryParse(guid, out GuidKey matGuidKey))
                    AppendCachedModelImporterReferences(matGuidKey, res);
            }

            stopwatch.Stop();
            Debug.Log($"Batch search for {validGuids.Count} assets completed in <b>{stopwatch.Elapsed.TotalSeconds:F3}</b> seconds.");
            return allResults;
        }

        /// <summary>
        /// Appends model assets (FBX, etc.) referencing the given material GUID using the cached
        /// per-model AssetDependencyHash table in ReferenceIndex.
        /// </summary>
        private static void AppendCachedModelImporterReferences(GuidKey materialGuid, SearchResults results)
        {
            var uiTimer = Stopwatch.StartNew();
            long lastUiUpdateMs = -ProgressBarIntervalMs;
            bool canceled = false;

            try
            {
                List<string> modelPaths = ReferenceIndex.QueryModelImporterReferences(
                    materialGuid,
                    (done, total) =>
                    {
                        if (_suppressProgressBar)
                            return;

                        long elapsedMs = uiTimer.ElapsedMilliseconds;
                        if (elapsedMs - lastUiUpdateMs < ProgressBarIntervalMs)
                            return;

                        lastUiUpdateMs = elapsedMs;
                        float progress = total > 0 ? (float)done / total : 0f;
                        if (EditorUtility.DisplayCancelableProgressBar(
                            "Quick Reference Finder",
                            $"Indexing model importers\u2026 ({done}/{total})",
                            progress))
                        {
                            canceled = true;
                        }
                    },
                    () => canceled);

                if (modelPaths.Count == 0)
                    return;

                var seen = new HashSet<Object>(results.Assets);
                for (int i = 0; i < modelPaths.Count; i++)
                {
                    Object modelAsset = AssetDatabase.LoadMainAssetAtPath(modelPaths[i]);
                    if (modelAsset != null && seen.Add(modelAsset))
                        results.Assets.Add(modelAsset);
                }
            }
            finally
            {
                if (!_suppressProgressBar)
                    EditorUtility.ClearProgressBar();
            }
        }

        /// <summary>
        /// Finds all references to the specified search text (e.g., GUID) in the project and fills the provided SearchResults object.
        /// </summary>
        /// <param name="searchText"></param>
        /// <param name="resultsToFill"></param>
        public static void FindReferencesToString(string searchText, SearchResults resultsToFill)
        {
            SearchResults results = FindReferencesToString(searchText);
            resultsToFill.SearchText    = results.SearchText;
            resultsToFill.TargetObject  = results.TargetObject;
            resultsToFill.Assets        = results.Assets;
            resultsToFill.NonAssetPaths = results.NonAssetPaths;
        }
        
        /// <summary>
        /// Finds all references to the specified search text (e.g., GUID) in the project.
        /// </summary>
        /// <param name="searchText">The text to search for</param>
        /// <returns>SearchResults containing all found references</returns>
        public static SearchResults FindReferencesToString(string searchText)
        {
            if (string.IsNullOrWhiteSpace(searchText))
            {
                Debug.LogError("No valid search text provided!");
                return new SearchResults();
            }
            
            if (searchText.Length < 3)
            {
                Debug.LogError("Search too wide, text to find must be at least 3 characters long!");
                return new SearchResults();
            }

            var stopwatch = Stopwatch.StartNew();

            string[] searchRoots = ReferenceFileScanner.GetSearchRoots(out string normalizedProjectDir);
            IList<string> matchedFiles;

            if (GuidKey.TryParse(searchText, out GuidKey guidKey))
            {
                if (!EnsureIndexUpToDate(searchRoots, normalizedProjectDir))
                {
                    Debug.Log("Reference search canceled by user.");
                    return new SearchResults { SearchText = searchText };
                }

                matchedFiles = ReferenceIndex.QueryRelativePaths(guidKey);
            }
            else
            {
                List<string>[] matchedBatches = RunParallelFileScan(
                    searchRoots,
                    new[] { searchText },
                    out bool canceled);

                if (canceled)
                {
                    Debug.Log("Reference search canceled by user.");
                    return new SearchResults { SearchText = searchText };
                }

                matchedFiles = matchedBatches[0];
            }

            SearchResults results = BuildSearchResults(searchText, matchedFiles, normalizedProjectDir);

            stopwatch.Stop();
            Debug.Log($"Search for {searchText} completed in <b>{stopwatch.Elapsed.TotalSeconds:F3}</b> seconds. Found {results.Assets.Count} asset references and {results.NonAssetPaths.Count} non-asset references.");

            return results;
        }

        /// <summary>
        /// Ensures ReferenceIndex is loaded and reconciled with disk, showing a cancelable progress bar if work is needed.
        /// Returns false if the user canceled reconciliation.
        /// </summary>
        private static bool EnsureIndexUpToDate(string[] searchRoots, string normalizedProjectDir)
        {
            if (ReferenceIndex.IsReadyForImmediateQuery)
                return true;

            int completed = 0;
            int total = 0;

            using (var cts = new CancellationTokenSource())
            {
                Task reconcileTask = Task.Run(() =>
                    ReferenceIndex.ReconcileOnWorker(
                        searchRoots,
                        normalizedProjectDir,
                        cts.Token,
                        (done, count) =>
                        {
                            Volatile.Write(ref completed, done);
                            Volatile.Write(ref total, count);
                        }));

                var uiTimer = Stopwatch.StartNew();
                long lastUiUpdateMs = -ProgressBarIntervalMs;

                try
                {
                    while (!reconcileTask.Wait(25))
                    {
                        if (_suppressProgressBar)
                            continue;

                        long elapsedMs = uiTimer.ElapsedMilliseconds;
                        if (elapsedMs - lastUiUpdateMs < ProgressBarIntervalMs)
                            continue;

                        lastUiUpdateMs = elapsedMs;
                        int doneNow = Volatile.Read(ref completed);
                        int totalNow = Volatile.Read(ref total);
                        float progress = totalNow > 0 ? (float)doneNow / totalNow : 0f;
                        string info = totalNow > 0
                            ? $"Updating reference index\u2026 ({doneNow}/{totalNow})"
                            : "Loading reference index\u2026";

                        if (EditorUtility.DisplayCancelableProgressBar("Quick Reference Finder", info, progress))
                        {
                            cts.Cancel();
                            try
                            {
                                reconcileTask.Wait(2000);
                            }
                            catch (AggregateException)
                            {
                                // Expected OperationCanceledException on cancel
                            }
                            return false;
                        }
                    }

                    // Propagate any non-cancellation fault
                    reconcileTask.GetAwaiter().GetResult();
                    ReferenceIndex.FinishReconcileOnMainThread();
                    return true;
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
                catch (AggregateException ae) when (ae.InnerExceptions.All(e => e is OperationCanceledException))
                {
                    return false;
                }
                finally
                {
                    if (!_suppressProgressBar)
                        EditorUtility.ClearProgressBar();
                }
            }
        }

        /// <summary>
        /// Runs the pure-C# parallel file scanner on a background task while keeping a responsive,
        /// cancelable progress bar on the main thread.
        /// </summary>
        private static List<string>[] RunParallelFileScan(
            string[] searchRoots,
            string[] needles,
            out bool canceled)
        {
            canceled = false;
            int completed = 0;
            int total = 0;

            using (var cts = new CancellationTokenSource())
            {
                Task<List<string>[]> scanTask = Task.Run(() =>
                    ReferenceFileScanner.SearchFiles(
                        searchRoots,
                        needles,
                        cts.Token,
                        (done, count) =>
                        {
                            Volatile.Write(ref completed, done);
                            Volatile.Write(ref total, count);
                        }));

                var uiTimer = Stopwatch.StartNew();
                long lastUiUpdateMs = -ProgressBarIntervalMs;

                try
                {
                    // Wait in short slices so the task finishes immediately with no 50ms sleep tail,
                    // while still keeping the cancelable progress bar responsive.
                    while (!scanTask.Wait(25))
                    {
                        if (_suppressProgressBar)
                            continue;

                        long elapsedMs = uiTimer.ElapsedMilliseconds;
                        if (elapsedMs - lastUiUpdateMs < ProgressBarIntervalMs)
                            continue;

                        lastUiUpdateMs = elapsedMs;
                        int doneNow = Volatile.Read(ref completed);
                        int totalNow = Volatile.Read(ref total);
                        float progress = totalNow > 0 ? (float)doneNow / totalNow : 0f;
                        string info = totalNow > 0
                            ? $"Scanning files\u2026 ({doneNow}/{totalNow})"
                            : "Enumerating project files\u2026";

                        if (EditorUtility.DisplayCancelableProgressBar("Quick Reference Finder", info, progress))
                        {
                            canceled = true;
                            cts.Cancel();
                            try
                            {
                                scanTask.Wait(2000);
                            }
                            catch (AggregateException)
                            {
                                // Expected OperationCanceledException on cancel
                            }
                            return null;
                        }
                    }

                    return scanTask.Result;
                }
                catch (AggregateException ae) when (ae.InnerExceptions.All(e => e is OperationCanceledException))
                {
                    canceled = true;
                    return null;
                }
                finally
                {
                    if (!_suppressProgressBar)
                        EditorUtility.ClearProgressBar();
                }
            }
        }

        /// <summary>
        /// Resolves matched absolute file paths into a SearchResults object, skipping .meta self-identity matches.
        /// </summary>
        private static SearchResults BuildSearchResults(
            string searchText,
            IList<string> matchedFiles,
            string normalizedProjectDir)
        {
            string targetPath = AssetDatabase.GUIDToAssetPath(searchText);
            var results = new SearchResults
            {
                SearchText = searchText,
                TargetObject = !string.IsNullOrEmpty(targetPath)
                    ? AssetDatabase.LoadMainAssetAtPath(targetPath)
                    : null,
            };

            if (matchedFiles == null || matchedFiles.Count == 0)
                return results;

            var seenAssets = new HashSet<Object>();
            var seenNonAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < matchedFiles.Count; i++)
            {
                string rawPath = matchedFiles[i];
                if (string.IsNullOrEmpty(rawPath))
                    continue;

                string normalizedPath = rawPath.Replace("\\", "/");
                string assetPath;
                string fullPath;
                if (normalizedPath.StartsWith(normalizedProjectDir, StringComparison.OrdinalIgnoreCase))
                {
                    assetPath = normalizedPath.Substring(normalizedProjectDir.Length);
                    fullPath = rawPath;
                }
                else
                {
                    assetPath = normalizedPath;
                    fullPath = normalizedProjectDir + normalizedPath;
                }

                // .meta file hits need the suffix stripped to resolve to the owning asset
                bool wasMeta = assetPath.EndsWith(".meta", StringComparison.OrdinalIgnoreCase);
                if (wasMeta)
                    assetPath = assetPath.Substring(0, assetPath.Length - 5);

                // A .meta file always contains its own asset's GUID — skip this
                // self-identity match so assets don't appear to reference themselves.
                if (wasMeta && string.Equals(AssetDatabase.AssetPathToGUID(assetPath), searchText, StringComparison.OrdinalIgnoreCase))
                    continue;

                AddResultPath(results, assetPath, fullPath, seenAssets, seenNonAssets);
                if (results.Assets.Count + results.NonAssetPaths.Count >= MaxResults)
                {
                    Debug.LogWarning($"Reference search aborted: too many results (>={MaxResults}).");
                    break;
                }
            }

            return results;
        }

        /// When true, inner methods skip their own progress bars (a batch caller is showing overall progress).
        private static bool _suppressProgressBar;

        [SerializeField] private string searchTargetGuid = "";
        [SerializeField] private Object searchTargetObject;
        
        [SerializeField] private SearchResults searchResults;
        [SerializeField] private List<SearchResults> allSearchResults = new List<SearchResults>();
        
        private SearchResults _displayedResults;
        
        // [SerializeField] private List<Object> results;
        // [SerializeField] private List<string> nonAssetResults;

        private sealed class DeepEnrichmentJob
        {
            public SearchResults Results;
            public CancellationTokenSource Cts;
            public ConcurrentQueue<ReferenceDetailParser.RawParsedFileData> CompletedQueue;
            public volatile bool WorkerDone;
        }

        private const double EnrichmentMainThreadBudgetMs = 4.0;
        private DeepEnrichmentJob _enrichmentJob;

        private Vector2 _scroll;
        private Vector2 _leftPanelScroll;
        private float _scrollViewportHeight = 600f;
        private int _lastHoveredRowKey;
        private int _frameHoveredRowKey;

        private static readonly GUIContent _tempContent = new GUIContent();
        private static readonly GUIContent _tooltipContent = new GUIContent();

        static GUIStyle leftButtonStyle;
        static GUIStyle detailRowButtonStyle;
        static GUIStyle detailAncestorLabelStyle;
        static GUIStyle detailMetaLabelStyle;
        static GUIStyle detailOrphanedMetaLabelStyle;
        static GUIStyle detailSubMatchLabelStyle;
        static GUIStyle detailOrphanedSubMatchStyle;
        static GUIStyle countBadgeStyle;
        static GUIStyle orphanedBadgeStyle;
        static Texture _gameObjectIcon;
        static Texture _prefabIcon;
        static Texture _searchIcon;
        static Texture _projectHoverIcon;

        private static void InitStyles()
        {
            if (leftButtonStyle == null)
            {
                leftButtonStyle = new GUIStyle(EditorStyles.miniButton)
                {
                    alignment = TextAnchor.MiddleLeft,
                    fontSize = 12
                };
            }

            if (detailRowButtonStyle == null)
            {
                detailRowButtonStyle = new GUIStyle(EditorStyles.label)
                {
                    alignment = TextAnchor.MiddleLeft,
                    fontSize = 11,
                    clipping = TextClipping.Clip,
                    padding = new RectOffset(2, 4, 1, 1),
                };
            }

            if (detailAncestorLabelStyle == null)
            {
                detailAncestorLabelStyle = new GUIStyle(EditorStyles.label)
                {
                    alignment = TextAnchor.MiddleLeft,
                    fontSize = 11,
                    clipping = TextClipping.Clip,
                    padding = new RectOffset(2, 4, 1, 1),
                };
                Color ancestorColor = EditorGUIUtility.isProSkin
                    ? new Color(0.62f, 0.62f, 0.62f, 1f)
                    : new Color(0.42f, 0.42f, 0.42f, 1f);
                detailAncestorLabelStyle.normal.textColor = ancestorColor;
            }

            if (detailMetaLabelStyle == null)
            {
                detailMetaLabelStyle = new GUIStyle(EditorStyles.miniLabel)
                {
                    alignment = TextAnchor.MiddleRight,
                    fontSize = 10,
                    clipping = TextClipping.Clip,
                    padding = new RectOffset(4, 4, 2, 2),
                };
                Color muted = EditorGUIUtility.isProSkin
                    ? new Color(0.65f, 0.72f, 0.80f, 1f)
                    : new Color(0.32f, 0.38f, 0.46f, 1f);
                detailMetaLabelStyle.normal.textColor = muted;
            }

            if (detailOrphanedMetaLabelStyle == null)
            {
                detailOrphanedMetaLabelStyle = new GUIStyle(detailMetaLabelStyle);
                Color warn = EditorGUIUtility.isProSkin
                    ? new Color(0.95f, 0.68f, 0.32f, 1f)
                    : new Color(0.72f, 0.42f, 0.05f, 1f);
                detailOrphanedMetaLabelStyle.normal.textColor = warn;
            }

            if (detailSubMatchLabelStyle == null)
            {
                detailSubMatchLabelStyle = new GUIStyle(detailMetaLabelStyle)
                {
                    alignment = TextAnchor.MiddleLeft,
                    fontSize = 11,
                    padding = new RectOffset(4, 4, 1, 1),
                };
            }

            if (detailOrphanedSubMatchStyle == null)
            {
                detailOrphanedSubMatchStyle = new GUIStyle(detailSubMatchLabelStyle);
                detailOrphanedSubMatchStyle.normal.textColor = detailOrphanedMetaLabelStyle.normal.textColor;
            }

            if (countBadgeStyle == null)
            {
                countBadgeStyle = new GUIStyle(EditorStyles.centeredGreyMiniLabel)
                {
                    alignment = TextAnchor.MiddleRight,
                    fontSize = 10,
                };
            }

            if (orphanedBadgeStyle == null)
            {
                orphanedBadgeStyle = new GUIStyle(countBadgeStyle);
                orphanedBadgeStyle.normal.textColor = detailOrphanedMetaLabelStyle.normal.textColor;
            }

            if (_gameObjectIcon == null)
                _gameObjectIcon = EditorGUIUtility.IconContent("GameObject Icon")?.image;

            if (_prefabIcon == null)
                _prefabIcon = EditorGUIUtility.IconContent("Prefab Icon")?.image;

            if (_searchIcon == null)
                _searchIcon = EditorGUIUtility.IconContent("Search Icon")?.image;

            if (_projectHoverIcon == null)
                _projectHoverIcon = EditorGUIUtility.IconContent("Project")?.image
                    ?? EditorGUIUtility.IconContent("Folder Icon")?.image;
        }
        
        private void OnEnable()
        {
            wantsMouseMove = true;
            Selection.selectionChanged += Repaint;
            Selection.selectionChanged += SetTargetOnSelectionChanged;
        }

        private void OnDisable()
        {
            Selection.selectionChanged -= Repaint;
            Selection.selectionChanged -= SetTargetOnSelectionChanged;
            CancelEnrichmentJob();
        }

        private void SetTargetOnSelectionChanged()
        {
            if (Selection.activeObject != null && AssetDatabase.Contains(Selection.activeObject))
            {
                searchTargetObject = Selection.activeObject;
                Repaint();
            }
        }
        
        [MenuItem("Assets/Find References In Project (Quick)", true, 19)]
        private static bool Validate_AssetContextMenuSearch()
        {
            return Selection.assetGUIDs != null && Selection.assetGUIDs.Length > 0;
        }      
        
        [MenuItem("Assets/Find References In Project (Quick)", false, 19)]
        private static void AssetContextMenuSearch()
        {
            QuickReferenceFinder window = GetWindow();
            
            if (Selection.assetGUIDs.Length == 1)
            {
                window.FindReferencesToSelectedObject();
                return;
            }
            
            int userAction;
            
            if (SessionState.GetBool("QRF_DoNotAskAgain", false))
            {
                userAction = 0; // Yes
            }
            else
            {
                userAction = EditorUtility.DisplayDialogComplex("Find References to Selected Object",
                    $"This will search for references to the selected object \"{Selection.activeObject.name}\" in the project. This may take some time depending on project size.\n\nDo you want to proceed?",
                    "Yes", "No", "Yes, Don't Ask Again");
                
                if (userAction == 2)
                {
                    SessionState.SetBool("QRF_DoNotAskAgain", true);
                    userAction = 0;
                }
            }
            
            if (userAction == 0)
                window.FindReferencesToAllSelectedObjects();
        }
        
        private void OnGUI()
        {
            InitStyles();
            
            using (var vs = new EditorGUILayout.VerticalScope("box"))
            {
                var labelWidth = 60;
                float btnH = EditorGUIUtility.singleLineHeight;
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUIUtility.labelWidth = labelWidth;

                    searchTargetObject = EditorGUILayout.ObjectField("Asset", searchTargetObject, typeof(Object), false);

                    bool canSearchAsset = searchTargetObject != null;
                    GUI.enabled = canSearchAsset;
                    GUIContent assetSearchContent = _searchIcon != null
                        ? new GUIContent(_searchIcon, canSearchAsset ? $"Find references to {searchTargetObject.name}" : "Select an asset to search")
                        : new GUIContent("\u2315", "Find references to asset");
                    if (GUILayout.Button(assetSearchContent, EditorStyles.miniButton, GUILayout.Width(26f), GUILayout.Height(btnH)))
                    {
                        AddAndDisplayResults(FindReferencesToAsset(searchTargetObject));
                    }
                    GUI.enabled = true;

                    if (GUILayout.Button(new GUIContent("\u21BB", "Rebuild persistent GUID reference index"), EditorStyles.miniButton, GUILayout.Width(26f), GUILayout.Height(btnH)))
                    {
                        ReferenceIndex.Invalidate();
                        string[] roots = ReferenceFileScanner.GetSearchRoots(out string normRoot);
                        EnsureIndexUpToDate(roots, normRoot);
                    }
                }

                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUIUtility.labelWidth = labelWidth;

                    GUI.SetNextControlName("QRF_TextField");
                    searchTargetGuid = EditorGUILayout.TextField("Text/guid", searchTargetGuid);

                    bool canSearchText = searchTargetGuid != null && searchTargetGuid.Length >= 3;
                    bool submitEnter = canSearchText
                        && Event.current.type == EventType.KeyDown
                        && (Event.current.keyCode == KeyCode.Return || Event.current.keyCode == KeyCode.KeypadEnter)
                        && GUI.GetNameOfFocusedControl() == "QRF_TextField";

                    GUI.enabled = canSearchText;
                    GUIContent textSearchContent = _searchIcon != null
                        ? new GUIContent(_searchIcon, canSearchText ? $"Search for \"{searchTargetGuid}\"" : "Enter at least 3 characters to search")
                        : new GUIContent("\u2315", canSearchText ? "Search text/GUID" : "Min 3 chars");
                    if (GUILayout.Button(textSearchContent, EditorStyles.miniButton, GUILayout.Width(26f), GUILayout.Height(btnH)) || submitEnter)
                    {
                        if (submitEnter)
                            Event.current.Use();
                        AddAndDisplayResults(FindReferencesToString(searchTargetGuid));
                    }
                    GUI.enabled = true;

                    bool hoverEnabled = ProjectViewHoverSearch.Enabled;
                    string hoverTip = hoverEnabled
                        ? "Project View hover search button: ON\nClick to hide the quick search icon when hovering assets in the Project window."
                        : "Project View hover search button: OFF\nClick to show a quick search icon when hovering assets in the Project window.";
                    GUIContent hoverContent = _projectHoverIcon != null
                        ? new GUIContent(_projectHoverIcon, hoverTip)
                        : new GUIContent("P", hoverTip);

                    Color prevBg = GUI.backgroundColor;
                    if (hoverEnabled)
                        GUI.backgroundColor = new Color(0.55f, 0.85f, 1f, 1f);

                    bool newHoverEnabled = GUILayout.Toggle(hoverEnabled, hoverContent, EditorStyles.miniButton, GUILayout.Width(26f), GUILayout.Height(btnH));
                    GUI.backgroundColor = prevBg;

                    if (newHoverEnabled != hoverEnabled)
                        ProjectViewHoverSearch.Enabled = newHoverEnabled;
                }
            }

            EditorGUIUtility.labelWidth = 0;
            
            var leftPanelWidth = allSearchResults.Count > 0 ? 250 : 0;
            
            EditorGUILayout.BeginHorizontal();

            GUILayout.BeginVertical();
            
            if (allSearchResults.Count > 0)
            {
                using (var vs = new EditorGUILayout.VerticalScope("box"))
                {
                    GUILayout.Label("Search History", EditorStyles.centeredGreyMiniLabel);

                    using (var scrollScope = new EditorGUILayout.ScrollViewScope(_leftPanelScroll))
                    {
                        for (var i = 0; i < allSearchResults.Count; i++)
                        {
                            var res = allSearchResults[i];

                            int refCount = res.Assets.Count + res.NonAssetPaths.Count;
                            string searchLabel = res.TargetObject != null
                                ? $"{res.TargetObject.name} ({res.TargetObject.GetType().Name})"
                                : $"\"{res.SearchText}\"";

                            using (var scope = new EditorGUILayout.HorizontalScope())
                            {
                                if (refCount == 0)
                                    GUI.color = new Color(1f, 0.5f, 0.5f);

                                var guiContent = new GUIContent(searchLabel, $"\"{res.SearchText}\"\n{res.SearchTime:U}");
                            
                                if (GUILayout.Toggle(allSearchResults.Count > 1 && _displayedResults == res, guiContent, leftButtonStyle, GUILayout.Width(leftPanelWidth - 50)))
                                {
                                    if (_displayedResults != res)
                                    {
                                        _displayedResults = res;
                                        StartDeepEnrichment(res);
                                    }
                                }

                                GUILayout.Label(refCount.ToString(), EditorStyles.miniLabel, GUILayout.Width(20));

                                GUI.color = Color.white;

                                if (GUILayout.Button("X", GUILayout.Width(20)))
                                {
                                    allSearchResults.RemoveAt(i);
                                    if (_displayedResults == res)
                                    {
                                        // select next if possible, otherwise previous, otherwise first
                                        if (i < allSearchResults.Count)
                                            _displayedResults = allSearchResults[i];
                                        else if (i - 1 >= 0)
                                            _displayedResults = allSearchResults[i - 1];
                                        else
                                            _displayedResults = allSearchResults.FirstOrDefault();
                                    }

                                    break;
                                }
                            }
                        }
                        
                        _leftPanelScroll = scrollScope.scrollPosition;
                    }

                    GUI.backgroundColor = Color.gray;
                    GUI.contentColor = new Color(0.75f, 0.75f, 0.75f, 1f);
                    if (GUILayout.Button("Clear All Searches", EditorStyles.miniButton, GUILayout.Width(leftPanelWidth - 5)))
                    {
                        CancelEnrichmentJob();
                        allSearchResults.Clear();
                        _displayedResults = null;
                    }

                    GUI.backgroundColor = Color.white;
                    GUI.contentColor = Color.white;
                }
            }

            GUILayout.EndVertical();
            
            float width = position.width - leftPanelWidth - 10;
            if (Event.current.type == EventType.MouseMove)
                _frameHoveredRowKey = 0;

            DrawResultsWithScrollAndButtons(_displayedResults, width);

            EditorGUILayout.EndHorizontal();

            if (Event.current.type == EventType.MouseMove && _frameHoveredRowKey != _lastHoveredRowKey)
            {
                _lastHoveredRowKey = _frameHoveredRowKey;
                Repaint();
            }
        }

        private void AddAndDisplayResults(SearchResults results)
        {
            allSearchResults.Add(results);
            _displayedResults = results;
            StartDeepEnrichment(results);
            Repaint();
        }

        /// <summary>
        /// Launches Pass 2 async deep enrichment for a SearchResults instance: parses matched files off the main
        /// thread and streams granular hierarchy details + orphaned override detection back into the UI.
        /// </summary>
        private void StartDeepEnrichment(SearchResults results)
        {
            CancelEnrichmentJob();

            if (results == null || results.Assets == null || results.Assets.Count == 0 || string.IsNullOrEmpty(results.SearchText))
                return;

            // Collect assets that have not yet been enriched on the main thread (reads AssetDatabase safely here).
            var workItems = new List<(string assetPath, string ownGuid)>(results.Assets.Count);
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < results.Assets.Count; i++)
            {
                Object obj = results.Assets[i];
                if (obj == null)
                    continue;

                string path = AssetDatabase.GetAssetPath(obj);
                if (string.IsNullOrEmpty(path) || !seenPaths.Add(path))
                    continue;

                if (results.TryGetCachedDetails(path, out _))
                    continue;

                workItems.Add((path, AssetDatabase.AssetPathToGUID(path)));
            }

            if (workItems.Count == 0)
                return;

            ReferenceFileScanner.GetSearchRoots(out string projectDir);
            string searchText = results.SearchText;

            var job = new DeepEnrichmentJob
            {
                Results = results,
                Cts = new CancellationTokenSource(),
                CompletedQueue = new ConcurrentQueue<ReferenceDetailParser.RawParsedFileData>(),
                WorkerDone = false,
            };

            _enrichmentJob = job;
            results.IsEnriching = true;

            EditorApplication.update -= PumpDeepEnrichment;
            EditorApplication.update += PumpDeepEnrichment;

            CancellationToken ct = job.Cts.Token;
            Task.Run(() =>
            {
                try
                {
                    int parallelism = Math.Min(4, Math.Max(1, Environment.ProcessorCount / 2));
                    if (workItems.Count <= 2 || parallelism == 1)
                    {
                        for (int i = 0; i < workItems.Count; i++)
                        {
                            if (ct.IsCancellationRequested)
                                break;
                            var item = workItems[i];
                            var raw = ReferenceDetailParser.ParseFileRawOnWorker(projectDir, item.assetPath, item.ownGuid, searchText);
                            job.CompletedQueue.Enqueue(raw);
                        }
                    }
                    else
                    {
                        var options = new ParallelOptions
                        {
                            CancellationToken = ct,
                            MaxDegreeOfParallelism = parallelism,
                        };
                        Parallel.ForEach(workItems, options, item =>
                        {
                            if (ct.IsCancellationRequested)
                                return;
                            var raw = ReferenceDetailParser.ParseFileRawOnWorker(projectDir, item.assetPath, item.ownGuid, searchText);
                            job.CompletedQueue.Enqueue(raw);
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                    // Clean cancellation when a new search starts or window closes
                }
                finally
                {
                    job.WorkerDone = true;
                }
            });
        }

        /// <summary>
        /// Main-thread time-budgeted drain for Pass 2 enrichment: finalizes Unity API lookups (script names,
        /// GlobalObjectId nested override targets, orphaned override checks) without hitching the Editor.
        /// </summary>
        private void PumpDeepEnrichment()
        {
            DeepEnrichmentJob job = _enrichmentJob;
            if (job == null)
            {
                EditorApplication.update -= PumpDeepEnrichment;
                return;
            }

            var frameBudget = Stopwatch.StartNew();
            bool anyFinalized = false;

            while (job.CompletedQueue.TryDequeue(out ReferenceDetailParser.RawParsedFileData raw))
            {
                if (job.Cts.IsCancellationRequested)
                    break;

                if (raw != null && !string.IsNullOrEmpty(raw.AssetPath))
                {
                    // Skip if user already manually expanded & synchronously parsed this asset
                    if (!job.Results.TryGetCachedDetails(raw.AssetPath, out _))
                    {
                        List<ReferenceMatchDetail> details = ReferenceDetailParser.FinalizeRawDataOnMainThread(raw);
                        job.Results.SetPreparsedDetails(raw.AssetPath, details);
                    }
                    anyFinalized = true;
                }

                if (frameBudget.Elapsed.TotalMilliseconds >= EnrichmentMainThreadBudgetMs)
                    break;
            }

            if (job.WorkerDone && job.CompletedQueue.IsEmpty)
            {
                job.Results.IsEnriching = false;
                job.Cts.Dispose();
                _enrichmentJob = null;
                EditorApplication.update -= PumpDeepEnrichment;
                Repaint();
                return;
            }

            if (anyFinalized)
                Repaint();
        }

        private void CancelEnrichmentJob()
        {
            EditorApplication.update -= PumpDeepEnrichment;
            DeepEnrichmentJob job = _enrichmentJob;
            _enrichmentJob = null;

            if (job == null)
                return;

            if (job.Results != null)
                job.Results.IsEnriching = false;

            try
            {
                job.Cts.Cancel();
                job.Cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed
            }
        }

        private void DrawResultsWithScrollAndButtons(SearchResults results, float width)
        {
            Rect areaRect = EditorGUILayout.BeginVertical(GUILayout.Width(width));
            if (Event.current.type == EventType.Repaint && areaRect.height > 1f)
                _scrollViewportHeight = areaRect.height;

            if (results != null/* && results.Assets.Count + results.NonAssetPaths.Count > 0*/)
            {
                _scroll = EditorGUILayout.BeginScrollView(_scroll);
                DrawResults(results);
                EditorGUILayout.EndScrollView();
            }
            else
            {
                EditorGUILayout.Space();
                // show help box
                EditorGUILayout.HelpBox("\nSelect an asset and click the search button to find references.\n\nYou can search for any kind of text, not just asset guids.\n", MessageType.Info);
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawResults(SearchResults results)
        {
            using (var verticalScope = new EditorGUILayout.VerticalScope("box"))
            {
                EditorGUIUtility.labelWidth = 85;
                if(results.TargetObject)
                    EditorGUILayout.ObjectField("Searched for:", results.TargetObject, typeof(Object), false);
                else
                    EditorGUILayout.LabelField("Searched for:", $"\"{results.SearchText}\"");
            
                List<Object> assets          = results.Assets;
                List<string> nonAssetResults = results.NonAssetPaths;

                if (assets.Count + nonAssetResults.Count >= 500)
                {
                    EditorGUILayout.HelpBox("Too many results (>500). Please narrow down your search.", MessageType.Warning);
                }
            
                if (assets.Count > 0)
                {
                    EditorGUILayout.BeginHorizontal();
                    EditorGUILayout.LabelField($"Found {assets.Count} references", GUILayout.Width(135));

                    if (results.IsEnriching)
                    {
                        GUILayout.Label($"Analyzing {results.EnrichedCount}/{assets.Count}\u2026", EditorStyles.centeredGreyMiniLabel);
                    }

                    GUILayout.FlexibleSpace();

                    bool anyExpanded = results.AnyExpanded;
                    if (GUILayout.Button(anyExpanded ? "Collapse All" : "Expand All", GUILayout.Width(88)))
                    {
                        if (anyExpanded)
                        {
                            results.CollapseAll();
                        }
                        else
                        {
                            ExpandAllAssets(results);
                        }
                    }

                    if (GUILayout.Button("Select All", GUILayout.Width(80)))
                    {
                        Selection.objects = results.Assets.ToArray();
                    }
                    EditorGUILayout.EndHorizontal();

                    Object pendingChainSearch = null;

                    using (var scope = new EditorGUILayout.VerticalScope("box"))
                    {
                        for (int i = 0; i < assets.Count; i++)
                        {
                            Object obj = assets[i];
                            if (obj == null)
                                continue;

                            if (DrawAssetResultRow(results, obj))
                                pendingChainSearch = obj;
                        }
                    }

                    if (pendingChainSearch != null)
                    {
                        searchTargetObject = pendingChainSearch;
                        AddAndDisplayResults(FindReferencesToAsset(pendingChainSearch));
                    }
                }

                if (nonAssetResults.Count > 0)
                {
                    string projectRoot = Application.dataPath.Substring(0, Application.dataPath.Length - "Assets".Length);
                    EditorGUILayout.LabelField($"Found {nonAssetResults.Count} non-asset references:");
                    foreach (var resultPath in nonAssetResults)
                    {
                        using (var scope = new EditorGUILayout.HorizontalScope())
                        {
                            string p = resultPath.Replace(projectRoot, ""); // make path relative to project
                            var shortenedPath = "..." + p.Substring(0, Math.Min(80, p.Length)) + "...";
                            GUILayout.Label(new GUIContent(shortenedPath, resultPath));
                            if (GUILayout.Button("Browse", GUILayout.Width(100)))
                            {
                                EditorUtility.RevealInFinder(resultPath);
                            }
                        }
                    }
                }
                
                // no results found
                if (assets.Count == 0 && nonAssetResults.Count == 0)
                {
                    EditorGUILayout.Space();
                    EditorGUILayout.LabelField("No references found.", EditorStyles.centeredGreyMiniLabel);
                    EditorGUILayout.Space();
                }
            }
        }

        /// <summary>
        /// Expands all matched assets in the search result, parsing granular details with a cancelable
        /// progress bar if parsing takes longer than a brief threshold.
        /// </summary>
        private static void ExpandAllAssets(SearchResults results)
        {
            List<Object> assets = results.Assets;
            var uiTimer = Stopwatch.StartNew();
            long lastUiUpdateMs = 0;
            bool showedProgress = false;

            try
            {
                for (int i = 0; i < assets.Count; i++)
                {
                    Object obj = assets[i];
                    if (obj == null)
                        continue;

                    string path = AssetDatabase.GetAssetPath(obj);
                    if (string.IsNullOrEmpty(path))
                        continue;

                    long elapsed = uiTimer.ElapsedMilliseconds;
                    if (elapsed > 150 && elapsed - lastUiUpdateMs >= ProgressBarIntervalMs)
                    {
                        lastUiUpdateMs = elapsed;
                        showedProgress = true;
                        if (EditorUtility.DisplayCancelableProgressBar(
                            "Quick Reference Finder",
                            $"Parsing details\u2026 ({i + 1}/{assets.Count}) {path}",
                            (float)i / assets.Count))
                        {
                            break;
                        }
                    }

                    results.GetDetailsForPath(path);
                    results.SetExpanded(path, true);
                }
            }
            finally
            {
                if (showedProgress)
                    EditorUtility.ClearProgressBar();
            }
        }

        /// <summary>
        /// Draws a single asset result row with a lazy-loaded foldout showing granular in-asset reference sites.
        /// Returns true if the user clicked the chained-search button for this asset.
        /// </summary>
        private bool DrawAssetResultRow(SearchResults results, Object obj)
        {
            string assetPath = AssetDatabase.GetAssetPath(obj);
            bool expanded = results.IsExpanded(assetPath);
            bool searchClicked = false;

            using (new EditorGUILayout.HorizontalScope())
            {
                Rect foldoutRect = GUILayoutUtility.GetRect(14f, EditorGUIUtility.singleLineHeight, GUILayout.Width(14f));
                bool newExpanded = EditorGUI.Foldout(foldoutRect, expanded, GUIContent.none, true);
                if (newExpanded != expanded)
                {
                    results.SetExpanded(assetPath, newExpanded);
                    expanded = newExpanded;
                }

                EditorGUILayout.ObjectField(obj, obj.GetType(), false);

                if (results.TryGetCachedDetails(assetPath, out List<ReferenceMatchDetail> cached) && cached != null)
                {
                    int orphanedCount = results.GetOrphanedCount(assetPath);
                    if (orphanedCount > 0 && orphanedCount == cached.Count)
                    {
                        string tip = $"{orphanedCount} orphaned Prefab override(s) only \u2014 target object no longer exists in the source prefab/model.\nOpen the prefab and clear Unused Overrides (or re-save) to remove.";
                        GUILayout.Label(
                            new GUIContent($"{orphanedCount} orphaned", tip),
                            orphanedBadgeStyle,
                            GUILayout.Width(64f));
                    }
                    else if (orphanedCount > 0)
                    {
                        string tip = $"{cached.Count} granular reference(s) ({orphanedCount} orphaned Prefab override)";
                        GUILayout.Label(
                            new GUIContent($"{cached.Count}*", tip),
                            orphanedBadgeStyle,
                            GUILayout.Width(32f));
                    }
                    else
                    {
                        GUILayout.Label(
                            new GUIContent(cached.Count.ToString(), $"{cached.Count} granular reference(s) inside this asset"),
                            countBadgeStyle,
                            GUILayout.Width(28f));
                    }
                }
                else if (results.IsEnriching)
                {
                    GUILayout.Label(
                        new GUIContent("\u2026", "Analyzing granular references in background\u2026"),
                        countBadgeStyle,
                        GUILayout.Width(28f));
                }

                GUIContent searchBtnContent = _searchIcon != null
                    ? new GUIContent(_searchIcon, $"Find references to {obj.name}")
                    : new GUIContent("\u2315", $"Find references to {obj.name}");
                if (GUILayout.Button(searchBtnContent, EditorStyles.miniButton, GUILayout.Width(24f), GUILayout.Height(EditorGUIUtility.singleLineHeight)))
                {
                    searchClicked = true;
                }
            }

            if (!expanded)
                return searchClicked;

            List<ReferenceMatchDetail> details = results.GetDetailsForPath(assetPath);
            if (details == null || details.Count == 0)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Space(22f);
                    GUILayout.Label("No granular entries found in file.", EditorStyles.centeredGreyMiniLabel);
                }
                return searchClicked;
            }

            bool isClosedScene = assetPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)
                && !ReferenceDetailParser.IsSceneLoaded(assetPath);

            using (new EditorGUILayout.VerticalScope())
            {
                if (isClosedScene)
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        GUILayout.Space(22f);
                        bool wasEnabled = GUI.enabled;
                        GUI.enabled = !EditorApplication.isPlaying;

                        string playTip = EditorApplication.isPlaying ? " (unavailable in Play mode)" : string.Empty;
                        if (GUILayout.Button(new GUIContent("Open Scene", $"Open {assetPath} (prompts to save modified scenes){playTip}"), EditorStyles.miniButtonLeft, GUILayout.Width(86f)))
                        {
                            if (EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                            {
                                EditorSceneManager.OpenScene(assetPath, OpenSceneMode.Single);
                                Repaint();
                            }
                        }

                        if (GUILayout.Button(new GUIContent("Open Additive", $"Load {assetPath} additively alongside open scenes{playTip}"), EditorStyles.miniButtonRight, GUILayout.Width(96f)))
                        {
                            EditorSceneManager.OpenScene(assetPath, OpenSceneMode.Additive);
                            Repaint();
                        }

                        GUI.enabled = wasEnabled;
                        GUILayout.FlexibleSpace();
                    }
                    GUILayout.Space(2f);
                }

                List<VisibleDetailRow> visibleRows = results.GetVisibleRowsForPath(assetPath);
                if (visibleRows != null && visibleRows.Count > 0)
                {
                    DrawVirtualizedDetailRows(results, assetPath, visibleRows, isClosedScene);
                }

                if (details.Count >= ReferenceDetailParser.MaxDetailsPerFile)
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        GUILayout.Space(TreeBaseIndent + 2f);
                        GUILayout.Label($"Showing first {ReferenceDetailParser.MaxDetailsPerFile} matches in this file.", EditorStyles.centeredGreyMiniLabel);
                    }
                }
            }

            GUILayout.Space(3f);
            return searchClicked;
        }

        private const float TreeBaseIndent = 20f;
        private const float TreeStepIndent = 14f;
        private const float TreeRowHeight = 18f;

        /// <summary>
        /// Renders a pre-flattened list of tree or flat detail rows with scroll-viewport culling, O(1) click/hover
        /// hit-testing, and cached label measurements so hundreds or thousands of sub-results stay smooth.
        /// </summary>
        private void DrawVirtualizedDetailRows(
            SearchResults results,
            string assetPath,
            List<VisibleDetailRow> rows,
            bool isClosedScene)
        {
            int totalRows = rows.Count;
            Rect fullBlockRect = GUILayoutUtility.GetRect(0f, totalRows * TreeRowHeight, GUILayout.ExpandWidth(true));
            Rect blockRect = new Rect(
                fullBlockRect.x + TreeBaseIndent,
                fullBlockRect.y,
                Mathf.Max(40f, fullBlockRect.width - TreeBaseIndent),
                fullBlockRect.height);

            Event evt = Event.current;
            EventType evtType = evt.type;

            // Layout only needs the single GetRect reservation above — zero per-row work!
            if (evtType == EventType.Layout)
                return;

            // Viewport culling: skip off-screen blocks completely on Repaint
            float viewTop = _scroll.y;
            float viewBottom = _scroll.y + Mathf.Max(200f, _scrollViewportHeight);
            if (evtType == EventType.Repaint && (blockRect.yMax < viewTop || blockRect.y > viewBottom))
                return;

            // O(1) hover tracking — only triggers Repaint when the hovered row actually changes
            if (evtType == EventType.MouseMove)
            {
                if (evt.mousePosition.y >= viewTop && evt.mousePosition.y <= viewBottom && blockRect.Contains(evt.mousePosition))
                {
                    int hitIdx = Mathf.FloorToInt((evt.mousePosition.y - blockRect.y) / TreeRowHeight);
                    if (hitIdx >= 0 && hitIdx < totalRows)
                        _frameHoveredRowKey = unchecked((assetPath.GetHashCode() * 397) ^ (hitIdx + 1));
                }
                return;
            }

            // O(1) click & double-click handling directly from mouse Y coordinate
            if (evtType == EventType.MouseDown && evt.button == 0 && blockRect.Contains(evt.mousePosition))
            {
                int rowIdx = Mathf.FloorToInt((evt.mousePosition.y - blockRect.y) / TreeRowHeight);
                if (rowIdx >= 0 && rowIdx < totalRows)
                {
                    VisibleDetailRow row = rows[rowIdx];
                    float indentPx = row.IsTreeRow ? row.Depth * TreeStepIndent : 0f;
                    float foldRightX = blockRect.x + indentPx + (row.IsExpandable ? 14f : 0f);

                    // Toggle foldout if user clicked the arrow or clicked a pure ancestor container row
                    if (row.IsExpandable && (evt.mousePosition.x <= foldRightX || row.Detail == null))
                    {
                        row.Node.Expanded = !row.Node.Expanded;
                        results.InvalidateVisibleRows(assetPath);
                        evt.Use();
                        Repaint();
                        return;
                    }

                    if (row.Detail != null)
                    {
                        if (isClosedScene && !EditorApplication.isPlaying && evt.clickCount == 2)
                        {
                            evt.Use();
                            PromptOpenSceneAndNavigate(row.Detail);
                            return;
                        }

                        if (evt.clickCount == 1)
                        {
                            evt.Use();
                            ReferenceDetailParser.NavigateToDetail(row.Detail);
                            return;
                        }
                    }
                }
                return;
            }

            if (evtType != EventType.Repaint)
                return;

            int firstVisible = Mathf.Max(0, Mathf.FloorToInt((viewTop - blockRect.y) / TreeRowHeight) - 1);
            int lastVisible = Mathf.Min(totalRows - 1, Mathf.CeilToInt((viewBottom - blockRect.y) / TreeRowHeight) + 1);

            bool isPro = EditorGUIUtility.isProSkin;
            Color guideColor = isPro ? new Color(1f, 1f, 1f, 0.09f) : new Color(0f, 0f, 0f, 0.12f);
            Color hoverMatchColor = isPro ? new Color(0.26f, 0.37f, 0.52f, 0.55f) : new Color(0.24f, 0.49f, 0.91f, 0.25f);
            Color hoverAncestorColor = isPro ? new Color(1f, 1f, 1f, 0.05f) : new Color(0f, 0f, 0f, 0.05f);
            Color stripeColor = isPro ? new Color(1f, 1f, 1f, 0.025f) : new Color(0f, 0f, 0f, 0.025f);

            Vector2 mousePos = evt.mousePosition;
            int hoveredVisibleIdx = (mousePos.y >= viewTop && mousePos.y <= viewBottom && blockRect.Contains(mousePos))
                ? Mathf.FloorToInt((mousePos.y - blockRect.y) / TreeRowHeight)
                : -1;

            for (int i = firstVisible; i <= lastVisible; i++)
            {
                VisibleDetailRow row = rows[i];
                float rowY = blockRect.y + i * TreeRowHeight;
                Rect rowRect = new Rect(blockRect.x, rowY, blockRect.width, TreeRowHeight);
                float indentPx = row.IsTreeRow ? row.Depth * TreeStepIndent : 0f;

                // Subtle vertical & horizontal tree guide lines
                if (row.IsTreeRow && row.Depth > 0)
                {
                    for (int level = 0; level < row.Depth; level++)
                    {
                        float gx = rowRect.x + level * TreeStepIndent + 6f;
                        EditorGUI.DrawRect(new Rect(gx, rowY, 1f, TreeRowHeight), guideColor);
                    }

                    float tickX = rowRect.x + (row.Depth - 1) * TreeStepIndent + 6f;
                    EditorGUI.DrawRect(new Rect(tickX, rowY + TreeRowHeight * 0.5f, 8f, 1f), guideColor);
                }

                // Hover & alternating stripe shading
                bool isHover = i == hoveredVisibleIdx;
                Rect contentBgRect = new Rect(rowRect.x + indentPx, rowY, Mathf.Max(20f, rowRect.width - indentPx), TreeRowHeight);
                if (row.Detail != null)
                {
                    if (isHover)
                        EditorGUI.DrawRect(contentBgRect, hoverMatchColor);
                    else if ((i & 1) == 1)
                        EditorGUI.DrawRect(contentBgRect, stripeColor);
                }
                else if (isHover)
                {
                    EditorGUI.DrawRect(contentBgRect, hoverAncestorColor);
                }

                float cursorX = rowRect.x + indentPx;

                // Foldout triangle (drawn directly without allocating an IMGUI control ID)
                if (row.IsExpandable)
                {
                    Rect foldRect = new Rect(cursorX, rowY, 14f, TreeRowHeight);
                    EditorStyles.foldout.Draw(foldRect, false, false, row.Node.Expanded, false);
                    cursorX += 14f;
                }
                else if (row.IsTreeRow)
                {
                    cursorX += 4f;
                }

                // Icon for matching tree GameObject/Prefab rows
                if (row.IsTreeRow && !row.IsSubMatch && row.Detail != null)
                {
                    Texture icon = (row.Detail.Kind == ReferenceDetailKind.PrefabInstance
                        || row.Detail.Kind == ReferenceDetailKind.PrefabOverride
                        || row.Detail.Kind == ReferenceDetailKind.OrphanedPrefabOverride)
                        ? (_prefabIcon ?? _gameObjectIcon)
                        : _gameObjectIcon;

                    if (icon != null)
                    {
                        GUI.DrawTexture(new Rect(cursorX, rowY + 2f, 14f, 14f), icon, ScaleMode.ScaleToFit);
                        cursorX += 16f;
                    }
                }

                // Right-side metadata label (measured once and cached on the row)
                bool isOrphaned = row.Detail != null && row.Detail.Kind == ReferenceDetailKind.OrphanedPrefabOverride;
                float availableWidth = Mathf.Max(40f, rowRect.xMax - cursorX);
                float rightWidth = 0f;
                if (!string.IsNullOrEmpty(row.RightLabel))
                {
                    if (row.CachedRightWidth < 0f)
                    {
                        _tempContent.text = row.RightLabel;
                        _tempContent.tooltip = null;
                        row.CachedRightWidth = detailMetaLabelStyle.CalcSize(_tempContent).x + 6f;
                        rows[i] = row;
                    }
                    float maxRight = availableWidth * (row.IsTreeRow ? 0.52f : 0.46f);
                    rightWidth = Mathf.Min(maxRight, Mathf.Max(60f, row.CachedRightWidth));
                }

                Rect labelRect = new Rect(cursorX, rowY, Mathf.Max(30f, availableWidth - rightWidth), TreeRowHeight);
                GUIStyle leftStyle = row.IsSubMatch
                    ? (isOrphaned ? detailOrphanedSubMatchStyle : detailSubMatchLabelStyle)
                    : (row.Detail != null ? detailRowButtonStyle : detailAncestorLabelStyle);

                _tempContent.text = row.LeftLabel;
                _tempContent.tooltip = null;
                GUI.Label(labelRect, _tempContent, leftStyle);

                if (rightWidth > 0f)
                {
                    Rect rightRect = new Rect(rowRect.xMax - rightWidth, rowY, rightWidth, TreeRowHeight);
                    _tempContent.text = row.RightLabel;
                    GUI.Label(rightRect, _tempContent, isOrphaned ? detailOrphanedMetaLabelStyle : detailMetaLabelStyle);
                }

                // Populate native Unity tooltip for the single hovered row only
                if (isHover)
                {
                    _tooltipContent.text = string.Empty;
                    _tooltipContent.tooltip = row.Detail != null
                        ? BuildDetailTooltip(row.Detail, isClosedScene)
                        : $"{row.Node.Name} ({row.Node.TotalMatchCount} reference(s) in subtree) \u2014 click to {(row.Node.Expanded ? "collapse" : "expand")}";
                    GUI.Label(contentBgRect, _tooltipContent, GUIStyle.none);
                }
            }
        }

        private static string BuildDetailTooltip(ReferenceMatchDetail detail, bool isClosedScene)
        {
            if (detail.Kind == ReferenceDetailKind.OrphanedPrefabOverride)
            {
                return $"{detail.DisplayPath}\n{detail.GetDetailLabel()}\nLine {detail.LineNumber} \u2014 Target object no longer exists in source prefab/model.\nOpen the prefab and clear Unused Overrides (or re-save) to remove this stale reference.";
            }

            string actionHint = isClosedScene
                ? "Click to ping Scene asset \u00B7 Double-click to open scene & select"
                : detail.AssetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)
                    ? "Click to open Prefab Stage and select object"
                    : "Click to select in Editor";
            return $"{detail.DisplayPath}\n{detail.GetDetailLabel()}\nLine {detail.LineNumber} \u2014 {actionHint}";
        }

        private static void PromptOpenSceneAndNavigate(ReferenceMatchDetail detail)
        {
            string sceneName = System.IO.Path.GetFileNameWithoutExtension(detail.AssetPath);
            int choice = EditorUtility.DisplayDialogComplex(
                "Open Scene?",
                $"\"{sceneName}\" is not currently open.\n\nOpen it and select \"{detail.DisplayPath}\"?",
                "Open Scene",
                "Cancel",
                "Open Additive");

            if (choice == 0)
            {
                if (EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                {
                    EditorSceneManager.OpenScene(detail.AssetPath, OpenSceneMode.Single);
                    ReferenceDetailParser.NavigateToDetail(detail);
                    GUIUtility.ExitGUI();
                }
            }
            else if (choice == 2)
            {
                EditorSceneManager.OpenScene(detail.AssetPath, OpenSceneMode.Additive);
                ReferenceDetailParser.NavigateToDetail(detail);
                GUIUtility.ExitGUI();
            }
        }

        /// <summary>
        /// Adds a resolved asset path to the search results.
        /// </summary>
        private static void AddResultPath(
            SearchResults results,
            string assetPath,
            string rawPath,
            HashSet<Object> seenAssets,
            HashSet<string> seenNonAssets)
        {
            Object obj = AssetDatabase.LoadMainAssetAtPath(assetPath);
            if (obj != null)
            {
                if (seenAssets.Add(obj))
                    results.Assets.Add(obj);
            }
            else
            {
                if (seenNonAssets.Add(rawPath))
                    results.NonAssetPaths.Add(rawPath);
            }
        }   
        
        private void FindReferencesToSelectedObject()
        {
            Object activeObject = Selection.activeObject;
            searchTargetObject = activeObject;
            AddAndDisplayResults(FindReferencesToAsset(activeObject));
        }

        private void FindReferencesToAllSelectedObjects()
        {
            List<SearchResults> batch = FindReferencesToAssetGuids(Selection.assetGUIDs);
            for (int i = 0; i < batch.Count; i++)
                AddAndDisplayResults(batch[i]);
        }
    }
}
