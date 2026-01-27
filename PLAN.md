# QuickReferenceFinder — Async Streaming Results Plan

## Problem

`FindReferencesToString()` blocks the main thread with `Task.WaitAll()` while
57 findstr/grep processes run in parallel. The editor freezes for ~0.5s (this
project) or longer on larger projects. Results only appear after every process
has finished.

## Goal

Results stream into the UI as each process completes. The editor stays
responsive during the search. The user sees partial results immediately rather
than waiting for the slowest task.

## Timing Context

Individual task timings (this project, Windows, SSD):

| Extension | Time  | Notes |
|-----------|-------|-------|
| cginc, compute, hlsl, etc. | ~0.13s | Process startup overhead only |
| mat | ~0.19s | |
| prefab, unity | ~0.27s | |
| asset | ~0.49s | 542 MB of .asset files |
| meta | ~1.0s | 14,796 files |

When run in parallel, total wall-clock is ~0.5s. But the first tasks complete
at ~0.13s and the last (.meta) at ~1.0s. With streaming, the user sees the
first results within ~0.13s and the UI progressively fills in.

The main benefit isn't shaving 0.3s off perceived latency — it's that **the
editor doesn't freeze** during the search.

## Constraints

1. **Public API stays synchronous.** `FindReferencesToString()` and
   `FindReferencesToAsset()` are `public static` methods used by external
   scripts. They must continue returning `SearchResults` synchronously.
   The async path is internal to the EditorWindow only.

2. **Main thread only for AssetDatabase.** `AssetDatabase.LoadAssetAtPath`
   must be called from the main thread. Background tasks can only produce
   raw file paths.

3. **One search at a time.** Starting a new search cancels any in-progress
   search. Keeps the state machine simple.

## Design

### Architecture

```
Button click
    │
    ▼
StartAsyncSearch()
    │  Creates SearchResults, adds to history, sets _displayedResults
    │  Launches 57 Task<string> (same as today)
    │  Starts C# fallback task on background thread (Windows)
    │  Sets _activeSearch state
    │  Returns immediately (no blocking)
    │
    ▼
Update() (called every editor frame)
    │  Checks _activeSearch for completed tasks
    │  For each newly completed task:
    │    Parses output (file paths)
    │    Resolves via AssetDatabase.LoadAssetAtPath (main thread)
    │    Adds to _activeSearch.Results
    │    Calls Repaint()
    │  When all tasks done:
    │    Runs ModelImporter supplementary search (if Material)
    │    Logs completion time
    │    Clears _activeSearch
    │
    ▼
OnGUI() (repainted after each Update that found results)
    │  Draws _displayedResults — which now has partial results
    │  Shows search progress indicator while _activeSearch != null
```

### State Object

A new private class to track an in-progress async search:

```csharp
private class AsyncSearch
{
    public SearchResults Results;
    public Task<string>[] Tasks;
    public bool[] Processed;        // tracks which tasks have been processed
    public Task<List<string>> FallbackTask;  // C# non-ASCII fallback (Windows)
    public bool FallbackProcessed;
    public Object TargetAsset;      // for ModelImporter supplementary search
    public DateTime StartTime;
    public string NormalizedProjectDir;
}

private AsyncSearch _activeSearch;
```

### `StartAsyncSearch` (replaces blocking call from OnGUI)

Called from the Search button in OnGUI. Non-blocking.

```csharp
private void StartAsyncSearch(string searchText, Object targetAsset = null)
{
    // Cancel any in-progress search
    _activeSearch = null;

    string projectDir = Application.dataPath.Substring(0, Application.dataPath.Length - "Assets".Length);
    string normalizedProjectDir = projectDir.Replace("\\", "/");
    string[] searchRoots = {
        Path.Combine(projectDir, "Assets"),
        Path.Combine(projectDir, "Packages"),
        Path.Combine(projectDir, "ProjectSettings"),
    };

    // Launch all process tasks (same as today — no change to RunSearch)
    var tasks = SearchExtensions
        .SelectMany(ext => searchRoots.Select(root => RunSearch(searchText, root, ext)))
        .ToArray();

    // Launch C# fallback for non-ASCII paths (Windows only)
    Task<List<string>> fallbackTask = null;
    if (!IsMacOS())
    {
        fallbackTask = Task.Run(() => SearchNonAsciiFiles(searchText, searchRoots));
    }

    var results = new SearchResults
    {
        SearchText = searchText,
        TargetObject = AssetDatabase.LoadAssetAtPath<Object>(
            AssetDatabase.GUIDToAssetPath(searchText))
    };

    _activeSearch = new AsyncSearch
    {
        Results = results,
        Tasks = tasks,
        Processed = new bool[tasks.Length],
        FallbackTask = fallbackTask,
        FallbackProcessed = false,
        TargetAsset = targetAsset,
        StartTime = DateTime.Now,
        NormalizedProjectDir = normalizedProjectDir,
    };

    // Add to history and display immediately (empty, will fill progressively)
    AddAndDisplayResults(results);
}
```

### `Update` (new — polls for completed tasks)

```csharp
private void Update()
{
    if (_activeSearch == null)
        return;

    bool anyNew = false;

    // Check each task
    for (int i = 0; i < _activeSearch.Tasks.Length; i++)
    {
        if (_activeSearch.Processed[i])
            continue;

        Task<string> task = _activeSearch.Tasks[i];
        if (!task.IsCompleted)
            continue;

        _activeSearch.Processed[i] = true;
        anyNew = true;

        if (task.IsFaulted)
        {
            Debug.LogWarning($"Search task failed: {task.Exception?.InnerException?.Message}");
            continue;
        }

        ProcessTaskOutput(task.Result, _activeSearch);
    }

    // Check fallback task
    if (_activeSearch.FallbackTask != null && !_activeSearch.FallbackProcessed
        && _activeSearch.FallbackTask.IsCompleted)
    {
        _activeSearch.FallbackProcessed = true;
        anyNew = true;

        if (!_activeSearch.FallbackTask.IsFaulted)
        {
            foreach (string filePath in _activeSearch.FallbackTask.Result)
            {
                string assetPath = filePath.Replace("\\", "/")
                    .Replace(_activeSearch.NormalizedProjectDir, "");
                if (assetPath.EndsWith(".meta"))
                    assetPath = assetPath.Substring(0, assetPath.Length - 5);
                AddResultPath(_activeSearch.Results, assetPath, filePath);
            }
        }
    }

    // Check if all done
    bool allDone = _activeSearch.Processed.All(p => p)
        && (_activeSearch.FallbackTask == null || _activeSearch.FallbackProcessed);

    if (allDone)
    {
        // Run ModelImporter supplementary search (synchronous, fast)
        if (_activeSearch.TargetAsset is Material targetMaterial)
        {
            List<Object> modelRefs = FindModelImporterReferences(targetMaterial);
            foreach (Object modelRef in modelRefs)
            {
                if (!_activeSearch.Results.Assets.Contains(modelRef))
                    _activeSearch.Results.Assets.Add(modelRef);
            }
        }

        var duration = DateTime.Now - _activeSearch.StartTime;
        var r = _activeSearch.Results;
        Debug.Log($"Search for {r.SearchText} completed in " +
            $"<b>{duration.TotalSeconds:F2}</b> seconds. " +
            $"Found {r.Assets.Count} asset references and " +
            $"{r.NonAssetPaths.Count} non-asset references.");

        _activeSearch = null;
    }

    if (anyNew)
        Repaint();
}

private void ProcessTaskOutput(string output, AsyncSearch search)
{
    if (string.IsNullOrEmpty(output))
        return;

    string[] matchedFiles = output.Split(
        new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries);

    foreach (string rawPath in matchedFiles)
    {
        string cleanFilePath = rawPath.Trim();
        if (string.IsNullOrEmpty(cleanFilePath))
            continue;

        string assetPath = cleanFilePath.Replace("\\", "/")
            .Replace(search.NormalizedProjectDir, "");

        if (assetPath.EndsWith(".meta"))
            assetPath = assetPath.Substring(0, assetPath.Length - 5);

        AddResultPath(search.Results, assetPath, cleanFilePath);

        if (search.Results.Assets.Count + search.Results.NonAssetPaths.Count >= 500)
        {
            Debug.LogWarning("Reference search aborted: too many results (>500).");
            return;
        }
    }
}
```

### OnGUI changes

1. **Search buttons** call `StartAsyncSearch()` instead of the blocking
   `FindReferencesToAsset()` / `FindReferencesToString()`.

2. **Disable search buttons** while `_activeSearch != null`.

3. **Show progress** while searching — e.g. a label like
   `"Searching... (34/57 tasks done)"` above the results.

```csharp
// In OnGUI, replace the button handler:
if (GUILayout.Button("Search", GUILayout.Width(90)))
{
    string guid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(searchTargetObject));
    StartAsyncSearch(guid, searchTargetObject);
}

// Disable while searching:
GUI.enabled = searchTargetObject && _activeSearch == null;

// Progress indicator (in DrawResults or above scroll view):
if (_activeSearch != null)
{
    int done = _activeSearch.Processed.Count(p => p);
    int total = _activeSearch.Processed.Length;
    EditorGUILayout.HelpBox($"Searching... ({done}/{total} tasks complete)", MessageType.Info);
}
```

### Public API preserved

`FindReferencesToString()` and `FindReferencesToAsset()` remain unchanged —
synchronous, blocking, return complete `SearchResults`. External scripts are
unaffected. The async path is entirely internal to the EditorWindow's button
handlers.

### `FindReferencesToAllSelectedObjects` (unchanged for now)

This method uses `EditorUtility.DisplayCancelableProgressBar` which is
inherently blocking. It stays synchronous. Could be made async in a future
iteration by replacing the progress bar with the same streaming approach, but
that's out of scope.

---

## Summary of Changes

| # | Change | Risk |
|---|--------|------|
| 1 | Add `AsyncSearch` private class | Low |
| 2 | Add `StartAsyncSearch()` instance method | Low |
| 3 | Add `Update()` with task polling and result processing | Medium |
| 4 | Add `ProcessTaskOutput()` helper | Low |
| 5 | Modify OnGUI button handlers to call `StartAsyncSearch()` | Low |
| 6 | Add progress indicator in OnGUI | Low |
| 7 | Disable search button while `_activeSearch != null` | Low |

The synchronous `FindReferencesToString()` and `FindReferencesToAsset()`
are untouched. `RunSearch()`, `SearchNonAsciiFiles()`, and all helpers
are reused as-is.
