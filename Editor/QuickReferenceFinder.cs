using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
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

        private Vector2 _scroll;
        private Vector2 _leftPanelScroll;
        
        static GUIStyle leftButtonStyle;
        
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
        }
        
        private void OnEnable()
        {
            Selection.selectionChanged += Repaint;
            Selection.selectionChanged += SetTargetOnSelectionChanged;
            
        }

        private void OnDisable()
        {
            Selection.selectionChanged -= Repaint;
            Selection.selectionChanged -= SetTargetOnSelectionChanged;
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
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUIUtility.labelWidth = labelWidth;

                    searchTargetObject = EditorGUILayout.ObjectField("Asset", searchTargetObject, typeof(Object), false);

                    GUI.enabled = searchTargetObject;
                    GUI.color   = Color.yellow;
                    if (GUILayout.Button("Search", GUILayout.Width(90)))
                    {
                        AddAndDisplayResults(FindReferencesToAsset(searchTargetObject));
                    }

                    GUI.color   = Color.white;
                    GUI.enabled = true;
                }

                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUIUtility.labelWidth = labelWidth;

                    searchTargetGuid = EditorGUILayout.TextField("Text/guid", searchTargetGuid);

                    GUI.enabled = searchTargetGuid != null && searchTargetGuid.Length >= 3;
                    GUI.color   = Color.yellow;
                    if (GUILayout.Button(GUI.enabled ? "Search" : "Min 3 chars!", GUILayout.Width(90)))
                    {
                        AddAndDisplayResults(FindReferencesToString(searchTargetGuid));
                    }

                    GUI.color   = Color.white;
                    GUI.enabled = true;

                    if (GUILayout.Button(new GUIContent("\u21BB", "Rebuild persistent GUID reference index"), GUILayout.Width(26)))
                    {
                        ReferenceIndex.Invalidate();
                        string[] roots = ReferenceFileScanner.GetSearchRoots(out string normRoot);
                        EnsureIndexUpToDate(roots, normRoot);
                    }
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
                                    _displayedResults = res;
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
                        allSearchResults.Clear();
                        _displayedResults = null;
                    }

                    GUI.backgroundColor = Color.white;
                    GUI.contentColor = Color.white;
                }
            }

            GUILayout.EndVertical();
            
            float width = position.width - leftPanelWidth - 10;
            DrawResultsWithScrollAndButtons(_displayedResults, width);
            
            EditorGUILayout.EndHorizontal();
        }

        private void AddAndDisplayResults(SearchResults results)
        {
            allSearchResults.Add(results);
            _displayedResults = results;
            Repaint();
        }

        private void DrawResultsWithScrollAndButtons(SearchResults results, float width)
        {
            using (new EditorGUILayout.VerticalScope(GUILayout.Width(width)))
            {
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
                    EditorGUILayout.HelpBox("\nSelect an asset and click 'Search' to find references.\n\nYou can search for any kind of text, not just asset guids.\n", MessageType.Info);
                }
            }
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
                    EditorGUILayout.LabelField($"Found {assets.Count} references", GUILayout.Width(120));
                
                    GUILayout.FlexibleSpace();
                    if (GUILayout.Button("Select All", GUILayout.Width(100)))
                    {
                        Selection.objects = results.Assets.ToArray();
                    }
                    EditorGUILayout.EndHorizontal();

                    using (var scope = new EditorGUILayout.VerticalScope("box"))
                    {
                        foreach (var obj in assets)
                        {
                            EditorGUILayout.ObjectField(obj, obj.GetType(), false);
                        }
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
