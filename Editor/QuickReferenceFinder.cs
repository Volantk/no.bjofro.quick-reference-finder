using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Bears
{
    public class QuickReferenceFinder : EditorWindow
    {
        private static readonly string[] SearchExtensions = {
            "prefab", "unity", "mat", "asset", "shader", "cginc", "compute", "meta",
            "vfx", "vfxoperator",
            "shadergraph", "shadersubgraph", "hlsl",
            "controller", "anim", "overrideController",
            "lighting", "playable", "signal",
            "brush", "terrainlayer", "spriteatlas",
        };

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
            if (asset is Material targetMaterial)
            {
                List<Object> modelRefs = FindModelImporterReferences(targetMaterial);
                foreach (Object modelRef in modelRefs)
                {
                    if (!results.Assets.Contains(modelRef))
                        results.Assets.Add(modelRef);
                }
            }

            return results;
        }

        /// <summary>
        /// Finds model assets (FBX, etc.) that use the given material through
        /// the ModelImporter's name-based material resolution — references that
        /// are invisible to a GUID text search because no GUID is stored on disk.
        /// </summary>
        private static List<Object> FindModelImporterReferences(Material targetMaterial)
        {
            var results = new List<Object>();

            string[] modelGuids = AssetDatabase.FindAssets("t:Model");

            for (int i = 0; i < modelGuids.Length; i++)
            {
                if (!_suppressProgressBar && EditorUtility.DisplayCancelableProgressBar(
                    "Quick Reference Finder",
                    $"Checking model importers\u2026 ({i}/{modelGuids.Length})",
                    (float)i / modelGuids.Length))
                {
                    break;
                }

                string modelPath = AssetDatabase.GUIDToAssetPath(modelGuids[i]);

                GameObject modelRoot = AssetDatabase.LoadAssetAtPath<GameObject>(modelPath);
                if (modelRoot == null)
                    continue;

                Renderer[] renderers = modelRoot.GetComponentsInChildren<Renderer>(true);
                foreach (Renderer renderer in renderers)
                {
                    foreach (Material mat in renderer.sharedMaterials)
                    {
                        if (mat == targetMaterial)
                        {
                            Object modelAsset = AssetDatabase.LoadMainAssetAtPath(modelPath);
                            if (modelAsset != null && !results.Contains(modelAsset))
                                results.Add(modelAsset);
                            goto nextModel;
                        }
                    }
                }
                nextModel:;
            }
            if (!_suppressProgressBar)
                EditorUtility.ClearProgressBar();

            return results;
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

            var startTime = DateTime.Now;

            string projectDir = Application.dataPath.Substring(0, Application.dataPath.Length - "Assets".Length);
            string normalizedProjectDir = projectDir.Replace("\\", "/");
            string[] searchRoots = {
                Path.Combine(projectDir, "Assets"),
                Path.Combine(projectDir, "Packages"),
                Path.Combine(projectDir, "ProjectSettings"),
            };

            // Create a temporary instance to access instance methods
            var window = CreateInstance<QuickReferenceFinder>();
            
            IEnumerable<Task<string>> assetTasks = SearchExtensions.Select(ext => window.RunSearch(searchText, searchRoots[0], ext));
            IEnumerable<Task<string>> packageTasks = SearchExtensions.Select(ext => window.RunSearch(searchText, searchRoots[1], ext));
            IEnumerable<Task<string>> settingsTasks = SearchExtensions.Select(ext => window.RunSearch(searchText, searchRoots[2], ext));

            Task<string>[] tasks = assetTasks.Concat(packageTasks).Concat(settingsTasks).ToArray();

            // Poll tasks with a cancelable progress bar
            int totalTasks = tasks.Length;
            while (true)
            {
                int completed = tasks.Count(t => t.IsCompleted);
                if (completed >= totalTasks)
                    break;

                if (!_suppressProgressBar)
                {
                    bool canceled = EditorUtility.DisplayCancelableProgressBar(
                        "Quick Reference Finder",
                        $"Searching files\u2026 ({completed}/{totalTasks} tasks)",
                        (float)completed / totalTasks);

                    if (canceled)
                    {
                        EditorUtility.ClearProgressBar();
                        Debug.Log("Reference search canceled by user.");
                        return new SearchResults { SearchText = searchText };
                    }
                }

                System.Threading.Thread.Sleep(50);
            }
            if (!_suppressProgressBar)
                EditorUtility.ClearProgressBar();

            string combinedOutput = string.Join(Environment.NewLine, tasks.Select(t => t.Result));

            // On Windows, findstr silently skips files with non-ASCII paths.
            // Search those separately with C#.
            List<string> fallbackPaths = null;
            if (!window.IsMacOS())
            {
                fallbackPaths = SearchNonAsciiFiles(searchText, searchRoots);
            }

            DestroyImmediate(window);

            var results = new SearchResults
            {
                SearchText = searchText,
                TargetObject = AssetDatabase.LoadAssetAtPath<Object>(AssetDatabase.GUIDToAssetPath(searchText))
            };

            // Process findstr/grep results.
            // Output uses /M (findstr) or -l (grep): one filepath per line, no line numbers.
            string[] matchedFiles = combinedOutput.Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string rawPath in matchedFiles)
            {
                string cleanFilePath = rawPath.Trim();
                if (string.IsNullOrEmpty(cleanFilePath))
                    continue;

                string assetPath = cleanFilePath.Replace("\\", "/").Replace(normalizedProjectDir, "");

                // .meta file hits need the suffix stripped to resolve to the owning asset
                bool wasMeta = assetPath.EndsWith(".meta");
                if (wasMeta)
                    assetPath = assetPath.Substring(0, assetPath.Length - 5);

                // A .meta file always contains its own asset's GUID — skip this
                // self-identity match so assets don't appear to reference themselves.
                if (wasMeta && AssetDatabase.AssetPathToGUID(assetPath) == searchText)
                    continue;

                AddResultPath(results, assetPath, cleanFilePath);
                if (results.Assets.Count + results.NonAssetPaths.Count >= 500)
                {
                    Debug.LogWarning("Reference search aborted: too many results (>500).");
                    break;
                }
            }

            // Process C# fallback results (Windows only, non-ASCII paths)
            if (fallbackPaths != null)
            {
                foreach (string filePath in fallbackPaths)
                {
                    string assetPath = filePath.Replace("\\", "/").Replace(normalizedProjectDir, "");

                    bool wasMeta = assetPath.EndsWith(".meta");
                    if (wasMeta)
                        assetPath = assetPath.Substring(0, assetPath.Length - 5);

                    // Skip .meta self-identity (same fix as main loop above)
                    if (wasMeta && AssetDatabase.AssetPathToGUID(assetPath) == searchText)
                        continue;

                    AddResultPath(results, assetPath, filePath);
                    if (results.Assets.Count + results.NonAssetPaths.Count >= 500)
                    {
                        Debug.LogWarning("Reference search aborted: too many results (>500).");
                        break;
                    }
                }
            }

            var endTime = DateTime.Now;
            var duration = endTime - startTime;
            
            Debug.Log($"Search for {searchText} completed in <b>{duration.TotalSeconds:F2}</b> seconds. Found {results.Assets.Count} asset references and {results.NonAssetPaths.Count} non-asset references.");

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
            // if (leftButtonStyle == null)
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
                    EditorGUILayout.LabelField($"Found {nonAssetResults.Count} non-asset references:");
                    foreach (var resultPath in nonAssetResults)
                    {
                        using (var scope = new EditorGUILayout.HorizontalScope())
                        {
                            string p = resultPath;
                            p = p.Replace(Application.dataPath.Substring(0, Application.dataPath.Length - "Assets".Length), ""); // make path relative to project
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
        private static void AddResultPath(SearchResults results, string assetPath, string rawPath)
        {
            Object obj = AssetDatabase.LoadAssetAtPath<Object>(assetPath);
            if (obj != null)
            {
                if (!results.Assets.Contains(obj))
                    results.Assets.Add(obj);
            }
            else
            {
                if (!results.NonAssetPaths.Contains(rawPath))
                    results.NonAssetPaths.Add(rawPath);
            }
        }

        /// <summary>
        /// Searches files with non-ASCII paths that findstr on Windows cannot open.
        /// Returns absolute file paths of matches.
        /// </summary>
        private static List<string> SearchNonAsciiFiles(string searchText, string[] searchRoots)
        {
            byte[] needle = System.Text.Encoding.ASCII.GetBytes(searchText);
            var matchedPaths = new List<string>();

            var extensionSet = new HashSet<string>(
                SearchExtensions.Select(e => "." + e),
                StringComparer.OrdinalIgnoreCase);

            foreach (string root in searchRoots)
            {
                if (!Directory.Exists(root))
                    continue;

                foreach (string filePath in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    if (!extensionSet.Contains(Path.GetExtension(filePath)))
                        continue;

                    if (!HasNonAsciiChars(filePath))
                        continue;

                    try
                    {
                        byte[] content = File.ReadAllBytes(filePath);
                        if (ContainsBytes(content, needle))
                            matchedPaths.Add(filePath);
                    }
                    catch (Exception e)
                    {
                        Debug.LogWarning($"Could not search file: {filePath} ({e.Message})");
                    }
                }
            }

            return matchedPaths;
        }

        private static bool HasNonAsciiChars(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] > 127)
                    return true;
            }
            return false;
        }

        private static bool ContainsBytes(byte[] haystack, byte[] needle)
        {
            if (needle.Length == 0 || haystack.Length < needle.Length)
                return false;

            int end = haystack.Length - needle.Length;
            byte first = needle[0];

            for (int i = 0; i <= end; i++)
            {
                if (haystack[i] != first)
                    continue;

                bool match = true;
                for (int j = 1; j < needle.Length; j++)
                {
                    if (haystack[i + j] != needle[j])
                    {
                        match = false;
                        break;
                    }
                }
                if (match)
                    return true;
            }

            return false;
        }

        private bool IsMacOS()
        {
            return Application.platform == RuntimePlatform.OSXEditor;
        }

        private Task<string> RunSearch(string selectedGuid, string dataPath, string ext)
        {
            return Task.Run(() =>
            {
                string processName;
                string arguments;
                
                if (IsMacOS())
                {
                    // macOS: use grep with bash
                    // -r = recursive, -l = filenames only, --include = file pattern
                    processName = "/bin/bash";
                    arguments = $"-c \"grep -rl '{selectedGuid}' --include='*.{ext}' '{dataPath}'\"";
                }
                else
                {
                    // Windows: use findstr with cmd
                    // /S = recursive, /M = filenames only, /C = literal search string
                    processName = "cmd.exe";
                    arguments = $"/C findstr /S /M /C:\"{selectedGuid}\" \"{dataPath}\\*.{ext}\"";
                }
                
                var psi = new System.Diagnostics.ProcessStartInfo(processName, arguments)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError  = true,
                    UseShellExecute        = false,
                    CreateNoWindow         = true
                };
                
                using (var process = System.Diagnostics.Process.Start(psi))
                {
                    string output = process.StandardOutput.ReadToEnd();
                    string error = process.StandardError.ReadToEnd();
                    
                    process.WaitForExit();
                    
                    if (!string.IsNullOrEmpty(error))
                    {
                        // findstr on Windows emits "FINDSTR: Cannot open <path>" for files
                        // with non-ASCII characters in their paths (e.g. en-dashes, accents).
                        // These are non-fatal — findstr continues past them — so filter them out.
                        string[] errorLines = error.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                        var fatalErrors = errorLines.Where(line => !line.Contains("Cannot open")).ToArray();
                        if (fatalErrors.Length > 0)
                            Debug.LogWarning($"Search error: {string.Join(Environment.NewLine, fatalErrors)}");
                    }
                    
                    // normalize line endings to environment
                    output = output.Replace("\r\n", Environment.NewLine).Replace("\n", Environment.NewLine);
                    return output;
                }
            });
        }   
        
        private void FindReferencesToSelectedObject()
        {
            Object activeObject = Selection.activeObject;
            
            searchTargetObject = activeObject;
            
            string selectedPath = AssetDatabase.GetAssetPath(activeObject);
            string selectedGuid = AssetDatabase.AssetPathToGUID(selectedPath);
            AddAndDisplayResults(FindReferencesToString(selectedGuid));
        }     
        
        private void FindReferencesToAllSelectedObjects()
        {
            string[] assetGUIDs = Selection.assetGUIDs;

            _suppressProgressBar = true;
            try
            {
                for (int i = 0; i < assetGUIDs.Length; i++)
                {
                    string guid = assetGUIDs[i];
                    string assetPath = AssetDatabase.GUIDToAssetPath(guid);

                    bool canceled = EditorUtility.DisplayCancelableProgressBar(
                        "Quick Reference Finder",
                        $"Searching {i + 1}/{assetGUIDs.Length}: {assetPath}",
                        (float)i / assetGUIDs.Length);

                    if (canceled)
                        break;

                    AddAndDisplayResults(FindReferencesToString(guid));
                }
            }
            finally
            {
                _suppressProgressBar = false;
                EditorUtility.ClearProgressBar();
            }
        }
    }
}
