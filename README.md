# Bear's Quick Reference Finder

Fast asset, GUID, and text reference finder for the Unity Editor (Unity 2022.3+ / Unity 6, Windows & macOS). Finds which scenes, prefabs, materials, ScriptableObjects, models, shaders, and project settings reference an asset — and drills down into the exact GameObjects, components, scripts, material slots, and prefab overrides inside them.

## Installation

Add via Unity Package Manager (**Window > Package Manager > + > Add package from git URL...**):

```text
https://github.com/Volantk/no.bjofro.quick-reference-finder.git#release
```

## Usage

- **Right-click** one or more assets in the Project window and pick **Assets > Find References In Project (Quick)**.
- **Project window hover button**: hover any asset in the Project window (list or grid view) and click the quick magnifying-glass icon to search immediately. Toggle it on/off with the Project icon button in the Quick Reference Finder window, or right-click the hover icon to hide it directly.
- Or open **Tools > Quick Reference Finder** to search by Asset reference or arbitrary text / GUID (min 3 characters).
- **Two-pass granular inspection**: Pass 1 returns all matching assets immediately (~1 ms indexed); Pass 2 automatically enriches each matched file in the background, streaming exact reference counts and **orphaned Prefab override** flags (`orphaned` amber badge when a stale YAML override targets a deleted/renamed object in a source prefab or FBX) directly onto result rows without hitching the Editor. Click the foldout arrow (`▸`) — or **Expand All** — to inspect:
  - **Scenes & Prefabs**: indented visual hierarchy tree grouping shared parents (with dense containers auto-collapsed when a file has >30 matches), resolved C# script class names (`MyScript (Script)`), component types and serialized properties (`MeshRenderer · m_Materials[0]`), `PrefabInstance` entries, and nested Prefab / FBX override child paths (`Driver/Driver_Hat · SkinnedMeshRenderer · m_Materials.Array.data[0]`).
  - **Materials**: shader texture property slot (`Material · _MainTex`).
  - **Models (`.fbx`, etc.)**: catches both explicit `.meta` `externalObjects` mappings and legacy name-based `ModelImporter` material resolution.
  - **Shaders / Text / `.meta`**: matching line number and context snippet.
- **Click any granular row to navigate**:
  - **Open scene**: selects and pings the exact GameObject, component, or `PrefabInstance` in the Hierarchy.
  - **Closed scene**: use **Open Scene** / **Open Additive** under the scene row, single-click a row to ping the `SceneAsset`, or double-click any matching row to open the scene and jump straight to that object.
  - **Prefab**: opens Prefab Stage and selects the exact matching child GameObject.
  - **Sub-asset / Shader / Text**: selects the sub-asset in the Inspector or opens the file at the matching line.
- **Chained search**: click the magnifying-glass button next to any result asset to immediately search for references to that asset (e.g. Texture → Material → Prefab → Scene).
- **Search History**: past searches stay in the left panel with reference counts (0-reference entries are highlighted red for quick cleanup).
- **Rebuild Index (`↻`)**: clears and rebuilds the persistent GUID index if needed.

## Scripting API

```csharp
using System.Collections.Generic;
using Bears;
using UnityEngine;

// Find references to an asset (includes ModelImporter material refs for Materials)
QuickReferenceFinder.SearchResults results = QuickReferenceFinder.FindReferencesToAsset(myAsset);

// Find references to an arbitrary string or GUID
QuickReferenceFinder.SearchResults textResults = QuickReferenceFinder.FindReferencesToString("MySearchText");

// Batch-search multiple asset GUIDs in one pass
List<QuickReferenceFinder.SearchResults> batch = QuickReferenceFinder.FindReferencesToAssetGuids(guids);

// Lazily inspect granular reference sites inside a matched asset
List<ReferenceMatchDetail> details = results.GetDetails(results.Assets[0]);
```

## How It Works

- **Persistent inverted GUID index (`Library/QuickReferenceFinder.idx`)**: 32-character asset GUID searches hit an in-memory inverted index (~3 MB for ~24k files) that persists across domain reloads and Editor restarts. It updates incrementally via `AssetPostprocessor.OnPostprocessAllAssets` and reconciles modified file timestamps when the Editor regains focus. `ModelImporter` material dependencies are cached per model using `AssetDatabase.GetAssetDependencyHash` + `AssetDatabase.GetDependencies` without loading model meshes into memory.
- **Pure-C# parallel scanner**: arbitrary free-text searches (and initial index builds) run in pure C# across dedicated worker threads using pooled buffers and Boyer-Moore-Horspool byte search, skipping binary `.asset` files and large `Texture2DArray` / `Texture3D` / `Mesh` hex blobs.
- **Two-pass async detail enrichment**: Pass 1 answers which assets reference the target in < 1 ms from the inverted index; Pass 2 parses matched YAML/text files on background threads and drains `GlobalObjectId` / script-name / orphaned-override finalization on the main thread within a 4 ms/frame budget, so live counts and trees populate with zero Editor stalls.

## Layout

| File | Role |
|---|---|
| `Editor/QuickReferenceFinder.cs` | EditorWindow UI, context menu, search history, public static API, async Pass 2 enrichment runner, and virtualized granular result tree. |
| `Editor/ReferenceIndex.cs` | Persistent incremental inverted GUID index, `AssetPostprocessor` hook, and cached `ModelImporter` material dependency lookup. |
| `Editor/ReferenceFileScanner.cs` | Pure-C# multi-threaded Boyer-Moore-Horspool scanner, directory enumerator, and binary/blob `.asset` header filter. |
| `Editor/ReferenceDetailParser.cs` | Background-capable YAML/JSON/text parser for hierarchy paths, script/property names, nested & orphaned prefab overrides, and `GlobalObjectId` Editor navigation. |
| `Editor/ProjectViewHoverSearch.cs` | Toggleable Project window hover search button (list & grid views) using `EditorPanelRootElement` pointer callbacks and a right-click hide menu. |

## Platform Support & Limits

- **Windows & macOS**: 100% pure C# + Unity Editor API (no external `findstr`/`grep` processes, native Unicode path support). Requires Unity 2022.3 or newer.
- **Result cap**: capped at 500 matching files per search and 1,000 granular entries per expanded file (virtualized with viewport culling so large result trees stay responsive).
- **Binary `.asset` files**: binary-serialized assets (e.g. `TerrainData`) cannot be text-searched; YAML-serialized assets (Force Text serialization) are fully supported.
