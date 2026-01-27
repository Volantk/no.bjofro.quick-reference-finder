# QuickReferenceFinder — Recent Changes

## Summary of all changes (v0.1.3 → v0.2.0)

### 1. ModelImporter material resolution (`7db76e1`)

**Problem:** Searching for references to `River.mat` did not find `River_geo.fbx`
because the material is assigned via Unity's name-based import-time search — no
GUID is stored on disk.

**Fix:**
- Added `FindModelImporterReferences()`: when the target is a Material, iterates
  all `t:Model` assets and checks their resolved `Renderer.sharedMaterials`.
- Called from `FindReferencesToAsset()` after the GUID text search.

### 2. `.meta` file search and explicit externalObjects (`7db76e1`)

**Problem:** FBX importers can map materials via `externalObjects` in their
`.meta` file, but `.meta` was not in the searched extension list.

**Fix:**
- Added `"meta"` to the extensions list.
- Added `.meta` suffix stripping before `AssetDatabase.LoadAssetAtPath` so hits
  resolve to the owning asset.

### 3. Packages path conversion (`ada21dc`)

**Problem:** Search hits under `Packages/` never converted to valid Unity asset
paths because the code replaced `Application.dataPath` (ending in `Assets/`)
which isn't a substring of Packages paths.

**Fix:** Replace the project root directory prefix instead, producing correct
relative paths for both `Assets/` and `Packages/`.

### 4. Missing searchable extensions (`ada21dc`)

**Problem:** Many serialized asset types that can hold GUID references were not
searched.

**Fix:** Added: `shadergraph`, `shadersubgraph`, `hlsl`, `controller`, `anim`,
`overrideController`, `lighting`, `playable`, `signal`, `brush`, `terrainlayer`,
`spriteatlas`.

### 5. Non-ASCII path support — hybrid search (`320c963`)

**Problem:** `findstr` on Windows cannot open files with non-ASCII characters in
their paths (en-dashes, umlauts, etc.), silently skipping them.

**Fix:** Hybrid approach — keep the fast parallel findstr/grep primary path
(~0.5s), add a C# fallback that enumerates files with non-ASCII paths and
searches them via `File.ReadAllBytes` + `ContainsBytes` byte matching. Only runs
on Windows.

New helpers: `SearchNonAsciiFiles()`, `HasNonAsciiChars()`, `ContainsBytes()`.

### 6. Output simplification (`320c963`)

- Switched findstr `/N` → `/M` and grep `-rn` → `-rl` (filenames only). This
  stops at first match per file and produces simpler output.
- Dropped unused line-number parsing (`fileLineNumber`, `colonIndex` extraction).
- Extracted `AddResultPath()` helper to deduplicate asset-loading logic.
- Extracted `SearchExtensions` to a shared static constant.

### 7. findstr error filtering (`3219000`)

Suppressed non-fatal `"FINDSTR: Cannot open"` stderr lines so they don't spam
the Unity console. Only actual fatal errors are logged.
