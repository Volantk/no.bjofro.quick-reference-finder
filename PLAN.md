# QuickReferenceFinder — Changelog & Notes

## v0.6.0

### Project window hover button, async Pass 2 deep enrichment & orphaned override detection (`3d46b93`..`8cb4213`)
- Added `Editor/ProjectViewHoverSearch.cs`: toggleable magnifying-glass search icon when hovering assets in the Project window (list and grid views), driven by `EditorPanelRootElement` `PointerMoveEvent`/`PointerLeaveEvent` (zero idle repaints), with a right-click context menu to hide it directly and a toggle in the Quick Reference Finder window (`EditorPrefs`).
- Split `ReferenceDetailParser` into background-safe raw YAML/text parsing (`ParseFileRawOnWorker`) and main-thread Unity-API finalization (`FinalizeRawDataOnMainThread`).
- Added automatic async Pass 2 enrichment in `QuickReferenceFinder`: Pass 1 returns matched assets immediately (~1 ms indexed), while Pass 2 parses matched files off the main thread and streams finalized counts and trees back within a 4 ms/frame main-thread budget.
- Added `ReferenceDetailKind.OrphanedPrefabOverride` detection for stale Prefab Variant / PrefabInstance overrides whose target `fileID` no longer exists in the source asset, surfaced with amber `orphaned` badges and explanatory tooltips.

## v0.5.0

### Hierarchy tree UI, scene loading, chained search & virtualized rendering (`1bf0d59`..`2749c05`)
- Rendered scene and prefab granular references as an indented visual hierarchy tree with guide lines, GameObject/Prefab icons, collapsible ancestor folders, and sub-rows for multi-match GameObjects.
- Added **Open Scene** and **Open Additive** buttons under unloaded scenes, plus double-click on any unloaded-scene match row to prompt to open the scene and select that object.
- Added a chained-search icon button next to each result row and updated the top search bar to use matching compact icon buttons with Enter-key submit.
- Virtualized granular sub-result rendering with scroll-viewport culling, O(1) click/hover hit-testing, cached label widths, auto-collapse for dense containers (>20 direct children in >30-match files), and raised per-file cap to 1,000 matches.
- Added `README.md`.

## v0.4.0

### Granular in-scene and in-asset reference results (`f53ba97`, `fe20361`)
- Added `Editor/ReferenceDetailParser.cs`: on-demand single-pass YAML/text parser that extracts exact GameObject hierarchy paths, C# script names (`m_Script` resolved via GUID), component types, serialized property names (including array indices like `m_Materials[0]` and Material texture slots like `_MainTex`), `PrefabInstance` hierarchy paths (collapsing boilerplate modification target hits), nested `PrefabOverride` child paths/components, `.meta` sections, and `ModelImporter` name-based material matches.
- Added direct click navigation via `GlobalObjectId`:
  - Loaded scenes: selects and pings the exact GameObject, component, or `PrefabInstance` in the Hierarchy.
  - Unloaded scenes: displays an unobtrusive notice and pings the `SceneAsset` without altering open scenes.
  - Prefabs: opens Prefab Stage and selects the exact matching child GameObject.
  - Sub-assets (`.asset`, `.mat`, `.controller`, `.playable`) and text/shader files: selects the exact sub-asset or opens the file at the matching line number.
- Added per-result foldouts, cached match counts, hover-highlighted clickable rows, `Expand All / Collapse All`, and public `SearchResults.GetDetails(Object)` / `QuickReferenceFinder.GetReferenceDetails(Object, string)` APIs.
- Parsing runs lazily on expand so search latency stays < 1 ms and `Library/QuickReferenceFinder.idx` stays compact (~3.3 MB).

## v0.3.0

### 1. Pure-C# parallel BMH scanner (`adf38b7`)
- Replaced the 66 parallel `cmd.exe /C findstr` / `/bin/bash -c grep` child processes and the sequential Windows non-ASCII fallback with a single-walk, pure-C# scanner (`Editor/ReferenceFileScanner.cs`).
- Pipelines `Directory.EnumerateFiles` into dedicated worker threads (avoiding Mono `ThreadPool` ramp-up) with pooled `ArrayPool<byte>` buffers and Boyer-Moore-Horspool search (~92× faster than Mono's unvectorized `ReadOnlySpan<byte>.IndexOf`).
- Peeks large `.asset` headers (>256 KB) to skip binary assets and hundreds of MB of hex pixel/vertex blobs (`Texture2DArray`, `Texture3D`, `Mesh`) while still scanning YAML headers.
- Real `CancellationToken` cancellation and native Unicode path handling on Windows and macOS.

### 2. ArtifactDB ModelImporter lookup, single-pass multi-select & UI fixes (`297fc9c`)
- Replaced `FindModelImporterReferences`'s `LoadAssetAtPath<GameObject>` loop across all `t:Model` assets with `AssetDatabase.GetDependencies(modelPath, false)`, eliminating multi-second stalls and GB-scale heap spikes / Asset GCs on Material searches.
- Added single-pass `FindReferencesToAssetGuids` for multi-select; fixed right-click context menu skipping ModelImporter material refs; restored `InitStyles()` guard; switched result dedup to `HashSet`.

### 3. Persistent incremental inverted GUID & ModelImporter index (`9d4dacf`)
- Added `Editor/ReferenceIndex.cs`: 16-byte `GuidKey` inverted index persisted to `Library/QuickReferenceFinder.idx`, kept fresh incrementally via `AssetPostprocessor.OnPostprocessAllAssets` (guarded with `AssetDatabase.IsAssetImportWorkerProcess()`), and reconciled on Editor focus/reload via parallel `File.GetLastWriteTimeUtc`.
- Extracts all standalone 32-hex GUID tokens with a 32-byte stride-skipping scanner (handling YAML `guid:`, JSON `"guid":`, escaped ShaderGraph JSON, and `GUID:`) while skipping `.meta` self-identity headers.
- Caches per-model Material dependencies keyed on `AssetDatabase.GetAssetDependencyHash`.
- Warm asset & Material searches drop from ~2.4–12+ s to < 1 ms; arbitrary non-GUID text searches use `ReferenceFileScanner` (~1 s).
- Added a `↻` Rebuild Index button in the window.
