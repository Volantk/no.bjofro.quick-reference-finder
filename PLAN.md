# QuickReferenceFinder — Search Process Rework Plan

## Current Approach

`RunSearch()` spawns external processes to search for a text string across
project files. On Windows it uses `findstr`, on macOS it uses `grep` via
`/bin/bash`. One process is spawned **per extension per directory**:

- 19 extensions × 3 directories (Assets, Packages, ProjectSettings) = **57
  processes** per search
- All 57 run in parallel via `Task.Run()`
- Output format: `path:lineNumber:content` (parsed to extract file path and
  line number, though line number is unused)

### Benchmarks (this project, Windows, SSD)

| Approach                                     | Wall-clock |
|----------------------------------------------|------------|
| **57 parallel findstr** (current)            | **~0.5s**  |
| 19 serial findstr (Assets only)              | ~4.1s      |
| 1 grep (all includes, all dirs)              | ~3.9s      |
| 3 parallel grep (one per dir)                | ~3.3s      |
| 6 parallel grep (grouped includes)           | ~1.9s      |
| find + xargs -P16 grep -l                   | ~1.6s      |
| 1 findstr *.* (no extension filter)          | ~14.5s     |

### Project stats

| Metric           | Value        |
|------------------|--------------|
| Searchable files | 19,506       |
| Total size       | 846 MB       |
| .meta files      | 14,796 (21 MB) — bulk of file count |
| .asset files     | 1,814 (542 MB) — bulk of data volume |
| Largest file     | 98 MB (`Easy Save 3 Reference Manager Sets.asset`) |
| Non-ASCII paths  | 7 files (all audio `.mp3.meta`) |

### Current problems

1. **findstr fails on non-ASCII file paths.** It emits `FINDSTR: Cannot open`
   for files with characters like en-dash `–` or umlaut `ö`. Currently
   suppressed in error handling, but those files are silently skipped.

2. **Platform-conditional code.** Windows path (`cmd.exe /C findstr`) and macOS
   path (`/bin/bash -c grep`) are maintained separately with different argument
   escaping.

3. **57 processes per search.** Works due to parallelism but is architecturally
   heavy — each process does its own directory walk for one extension.

4. **Line numbers parsed but unused.** The `/N` flag and line-number parsing add
   complexity for a feature that's commented out.

---

## Options Considered

### Option A: Pure C# (`Parallel.ForEach` + `File.ReadAllBytes` + byte search)

Enumerate all matching files with `Directory.EnumerateFiles`, then search each
file's contents in parallel using C# directly — no external processes.

```
Speed:       ~1.5–3s estimated (I/O bound on 846 MB across 19,506 files)
Reliability: Perfect — handles all Unicode paths, no external dependencies
Complexity:  ~40 lines, single code path for all platforms
```

**Pros:**
- Zero external dependencies — no findstr, no grep, no Git required
- Handles all file paths (Unicode, spaces, special characters)
- Single code path for Windows, macOS, and Linux
- No process spawn overhead
- Can optimize: search as raw bytes (GUIDs are ASCII), skip small files, stop at
  first match per file

**Cons:**
- Slower than parallel findstr (~1.5–3s vs ~0.5s) due to .NET file I/O overhead
  opening 19,506 files
- Loads file content into managed memory (GC pressure on large files)

### Option B: Keep parallel findstr/grep (status quo with cleanup)

Keep the current external-process approach but clean up the code.

```
Speed:       ~0.5s (measured)
Reliability: Skips non-ASCII paths on Windows (7 files in this project)
Complexity:  Platform-conditional, 57 processes
```

**Pros:**
- Fastest measured approach by 3–6×
- Already working and tested

**Cons:**
- Non-ASCII path bug (unfixable with findstr)
- Platform-conditional code maintenance
- 57 process spawns per search

### Option C: Use `grep.exe` from Git for Windows on all platforms

Replace findstr with grep everywhere. On Windows, locate `grep.exe` from the Git
installation (`C:\Program Files\Git\usr\bin\grep.exe`).

```
Speed:       ~1.9–3.9s (1–6 parallel processes)
Reliability: Handles Unicode paths; requires Git for Windows installed
Complexity:  Unified code, but needs grep.exe discovery logic
```

**Pros:**
- Single search tool across platforms
- Handles Unicode paths
- Supports `--include` for multiple extensions in one process

**Cons:**
- 4–8× slower than parallel findstr
- Depends on Git for Windows being installed (common but not guaranteed)
- Need to discover grep.exe path (registry, PATH, well-known locations)

### Option D: Hybrid — parallel findstr primary, C# fallback

Keep findstr for speed but add a C# pass for files that findstr skipped.

```
Speed:       ~0.5s primary + ~0.01s fallback (only non-ASCII files)
Reliability: Complete coverage
Complexity:  Highest — two search implementations
```

**Pros:**
- Best of both worlds: fast primary path, complete coverage

**Cons:**
- Most complex to implement and maintain
- Need to detect which files findstr skipped (parse stderr)
- Two code paths = two sets of bugs

---

## Recommendation: Option A — Pure C#

Despite being ~3× slower than the current approach, the pure C# option is the
best long-term choice because:

1. **Reliability over raw speed.** 0.5s vs ~2s is imperceptible in an
   interactive editor tool. Both feel instant. The non-ASCII bug is a real
   correctness issue.

2. **Zero dependencies.** No findstr, no grep, no Git. Works on any Unity
   platform.

3. **Single code path.** Eliminates the `IsMacOS()` branch and all
   platform-specific argument escaping.

4. **Simpler codebase.** No process spawning, no stdout/stderr parsing, no error
   filtering. ~40 lines replaces ~50 lines.

5. **Optimizable.** Byte-level search on raw file content avoids encoding
   overhead. Can skip files by size. Can stop at first match per file. Can use
   `Parallel.ForEach` with tunable degree of parallelism.

---

## Implementation Plan

### Replace `RunSearch()` and the call site in `FindReferencesToString()`

Remove `RunSearch()` and the `IsMacOS()` helper. Replace the process-spawning
block in `FindReferencesToString()` with:

```csharp
private static readonly string[] SearchExtensions = {
    ".prefab", ".unity", ".mat", ".asset", ".shader", ".cginc", ".compute", ".meta",
    ".shadergraph", ".shadersubgraph", ".hlsl",
    ".controller", ".anim", ".overrideController",
    ".lighting", ".playable", ".signal",
    ".brush", ".terrainlayer", ".spriteatlas",
};

private static readonly HashSet<string> SearchExtensionSet =
    new HashSet<string>(SearchExtensions, StringComparer.OrdinalIgnoreCase);
```

The search itself:

```csharp
string projectDir = Application.dataPath.Substring(0, Application.dataPath.Length - "Assets".Length);
string[] searchRoots = {
    Path.Combine(projectDir, "Assets"),
    Path.Combine(projectDir, "Packages"),
    Path.Combine(projectDir, "ProjectSettings"),
};

byte[] needle = System.Text.Encoding.ASCII.GetBytes(searchText);
var foundPaths = new System.Collections.Concurrent.ConcurrentBag<string>();

var allFiles = searchRoots
    .Where(Directory.Exists)
    .SelectMany(root => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
    .Where(f => SearchExtensionSet.Contains(Path.GetExtension(f)));

Parallel.ForEach(allFiles, filePath =>
{
    try
    {
        byte[] content = File.ReadAllBytes(filePath);
        if (ContainsBytes(content, needle))
            foundPaths.Add(filePath);
    }
    catch (Exception e)
    {
        // Log but don't fail — file may be locked or inaccessible
        Debug.LogWarning($"Could not search file: {filePath} ({e.Message})");
    }
});
```

With a fast byte search helper:

```csharp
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
```

### Update result processing

The current code parses `path:lineNumber:content` output. Replace with direct
path processing:

```csharp
string normalizedProjectDir = projectDir.Replace("\\", "/");

foreach (string filePath in foundPaths)
{
    string assetPath = filePath.Replace("\\", "/")
                               .Replace(normalizedProjectDir, "");

    if (assetPath.EndsWith(".meta"))
        assetPath = assetPath.Substring(0, assetPath.Length - 5);

    Object obj = AssetDatabase.LoadAssetAtPath<Object>(assetPath);
    if (obj != null)
    {
        if (!results.Assets.Contains(obj))
            results.Assets.Add(obj);
    }
    else
    {
        if (!results.NonAssetPaths.Contains(filePath))
            results.NonAssetPaths.Add(filePath);
    }

    if (results.Assets.Count + results.NonAssetPaths.Count >= 500)
    {
        Debug.LogWarning("Reference search aborted: too many results (>500).");
        break;
    }
}
```

### Code removed

- `RunSearch()` method (~30 lines)
- `IsMacOS()` method (~4 lines)
- `CreateInstance<QuickReferenceFinder>()` workaround (instance was only needed
  to call `RunSearch` which was an instance method to access `IsMacOS()`)
- findstr/grep error filtering logic
- Line number parsing (`fileLineNumber`, `colonIndex` logic)

---

## Summary of Changes

| Change | Lines removed | Lines added | Risk |
|--------|---------------|-------------|------|
| Remove `RunSearch()` + `IsMacOS()` | ~35 | 0 | Low |
| Remove process-spawning block in `FindReferencesToString()` | ~15 | 0 | Low |
| Add `SearchExtensions` + `SearchExtensionSet` constants | 0 | ~8 | Low |
| Add `ContainsBytes()` helper | 0 | ~20 | Low |
| Add C# search block in `FindReferencesToString()` | 0 | ~25 | Low |
| Simplify result processing (no line-number parsing) | ~5 | ~15 | Low |
| Remove `CreateInstance` workaround | ~3 | 0 | Low |
| **Net** | **~58** | **~68** | — |
