# QuickReferenceFinder — Changelog & Notes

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
