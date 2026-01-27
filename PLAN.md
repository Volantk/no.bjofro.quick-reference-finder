# QuickReferenceFinder — Missed References Fix Plan

## Problem

When searching for references to `River.mat`, QuickReferenceFinder fails to find
`River_geo.fbx` as a referencing asset. The material is assigned to the FBX mesh
through Unity's **name-based material search** at import time — not through an
explicit GUID stored in any serialized file.

## Root Cause Analysis

QuickReferenceFinder works by taking the target asset's GUID and running
`findstr`/`grep` across serialized project files looking for that GUID string.
This misses the River case because of how Unity's `ModelImporter` resolves
materials.

### How River_geo.fbx finds River.mat (without a GUID)

The FBX file embeds a material named `"River"`. The importer settings in
`River_geo.fbx.meta` are:

```yaml
externalObjects: {}        # No explicit material GUID mapping
materials:
  materialImportMode: 1    # Import Via Material Description
  materialName: 1          # Match by model's material name
  materialSearch: 2        # Search recursively upward from FBX directory
  materialLocation: 0      # Use external materials
```

At import time Unity walks up from `Assets/TechArt/` looking for a `.mat` file
whose asset name matches `"River"`. It finds `Assets/TechArt/river/River.mat`
and binds it. **No GUID is ever written to disk.** The association lives only in
Unity's import pipeline at runtime.

### Contrast: an FBX that _would_ be found

`Pig_F.fbx.meta` has an explicit `externalObjects` block that maps material
names to GUIDs:

```yaml
externalObjects:
  - first:  { name: Pig_F_Eyes }
    second: { guid: 7a9e2686e6bf000409845b4796aa2a7e, ... }
```

That GUID _is_ a literal string on disk — but it's in a `.meta` file, and
`.meta` is not in the extension list either.

### Two gaps in the current search

| # | Gap | Impact |
|---|-----|--------|
| 1 | **`.meta` not in extension list** | Misses explicit `externalObjects` GUID mappings in FBX/model `.meta` files. |
| 2 | **Name-based ModelImporter material resolution is invisible to text search** | Misses any FBX whose `externalObjects` is empty and `materialSearch != 0` — Unity resolves the material by name at import time with no GUID on disk. |

---

## Fix Plan

### Fix 1 — Add `.meta` to the searched extensions

**File:** `Editor/QuickReferenceFinder.cs`
**Location:** `FindReferencesToString()`, line ~94

```csharp
// Before:
string[] exts = { "prefab", "unity", "mat", "asset", "shader", "cginc", "compute" };

// After:
string[] exts = { "prefab", "unity", "mat", "asset", "shader", "cginc", "compute", "meta" };
```

This catches the Pig_F-style case where the FBX `.meta` contains an explicit
GUID in `externalObjects`. Cheap change, no new APIs needed.

**Note:** `.meta` results will resolve to the owning asset (the path minus
`.meta`) when passed through `AssetDatabase.LoadAssetAtPath`. The existing
path-cleanup code strips the file path back to an asset path, and Unity will
load the main asset. However, verify that a `.meta` hit like
`Assets/Foo/Bar.fbx.meta` correctly resolves — the current code does
`normalizedFilePath.Replace(normalizedDataPath, "Assets")` which would produce
`Assets/Foo/Bar.fbx.meta`. That path won't load as an asset. We need to strip
the `.meta` suffix:

```csharp
// After computing assetPath:
if (assetPath.EndsWith(".meta"))
    assetPath = assetPath.Substring(0, assetPath.Length - 5);
```

### Fix 2 — Add ModelImporter material resolution pass

**File:** `Editor/QuickReferenceFinder.cs`
**Location:** New private static method, called from `FindReferencesToAsset()`

When the target asset is a `Material`, run a secondary search after the GUID
text search that queries Unity's `ModelImporter` API to find FBX assets whose
imported materials resolve to the target.

```csharp
/// <summary>
/// Finds model assets (FBX, etc.) that use the given material through
/// the ModelImporter's name-based material resolution — references that
/// are invisible to a GUID text search.
/// </summary>
private static List<Object> FindModelImporterReferences(Material targetMaterial)
{
    var results = new List<Object>();
    string targetPath = AssetDatabase.GetAssetPath(targetMaterial);

    // Find all model assets in the project
    string[] modelGuids = AssetDatabase.FindAssets("t:Model");

    foreach (string guid in modelGuids)
    {
        string modelPath = AssetDatabase.GUIDToAssetPath(guid);
        var importer = AssetImporter.GetAtPath(modelPath) as ModelImporter;
        if (importer == null)
            continue;

        // Load all sub-assets of the model — this includes the materials
        // Unity resolved at import time
        Object[] allAssets = AssetDatabase.LoadAllAssetsAtPath(modelPath);
        foreach (Object sub in allAssets)
        {
            if (sub is Material embeddedMat)
            {
                // For materialLocation 0 (external), Unity replaces the
                // embedded material with the found external one.
                // We can't directly compare embedded materials, so instead
                // check the external object map.
            }
        }

        // More reliable: check the importer's external object map
        // This contains entries when the user explicitly remapped, but for
        // name-based search we need a different approach.

        // Best approach: check what materials Unity actually assigned to
        // the model's renderers by loading the asset as a GameObject
        // and inspecting its MeshRenderer / SkinnedMeshRenderer materials.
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
                    goto nextModel; // Found a match, skip to next model
                }
            }
        }
        nextModel:;
    }

    return results;
}
```

#### Integration point

In `FindReferencesToAsset()`, after the GUID search completes, check if the
target is a Material and run the ModelImporter pass:

```csharp
public static SearchResults FindReferencesToAsset(Object asset)
{
    // ... existing GUID search ...
    SearchResults results = FindReferencesToString(selectedGuid);

    // Supplementary: find model importers that resolve to this material by name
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
```

### Performance Considerations

- **Fix 1** adds one more extension to the parallel `findstr`/`grep` search.
  `.meta` files are small; the cost is negligible.
- **Fix 2** calls `AssetDatabase.FindAssets("t:Model")` and iterates all models.
  In a large project this could be thousands of FBX files. Mitigations:
  - `LoadAssetAtPath<GameObject>` on an already-imported FBX is fast (reads from
    the Library cache, no re-import).
  - The loop can be made async or show a progress bar for large projects.
  - Consider caching or only running this pass when the target is a `Material`.
  - As an optimization, pre-filter: only check models whose importer has
    `materialSearch != 0` (name-based search enabled) — skip models that only
    use embedded materials.

---

## Summary of Changes

| Change | File | Lines | Risk |
|--------|------|-------|------|
| Add `"meta"` to `exts` array | `QuickReferenceFinder.cs` | ~1 | Low |
| Strip `.meta` suffix before `LoadAssetAtPath` | `QuickReferenceFinder.cs` | ~2 | Low |
| New `FindModelImporterReferences()` method | `QuickReferenceFinder.cs` | ~40 | Medium — iterates all models |
| Call supplementary search from `FindReferencesToAsset()` | `QuickReferenceFinder.cs` | ~8 | Low |

## Out of Scope (but noted)

- **Packages path conversion bug:** Results from `Packages/` don't convert to
  valid Unity asset paths because the code does
  `normalizedFilePath.Replace(normalizedDataPath, "Assets")` — but
  `Application.dataPath` (`…/Assets`) is not a substring of a Packages path.
  These results currently fall into the `NonAssetPaths` list silently. A
  separate fix would detect and convert Packages paths (replace the project root
  prefix with the appropriate `Packages/` relative path).
- **Missing extensions:** `.shadergraph`, `.shadersubgraph`, `.hlsl`,
  `.controller`, `.anim`, `.overrideController`, `.lighting`, `.playable`,
  `.signal`, `.brush`, `.terrainlayer`, `.spriteatlas` — any serialized asset
  type that can hold GUID references but isn't in the extensions list. A more
  robust approach would search `*.meta` and all YAML-serialized types, or use a
  broader glob.
