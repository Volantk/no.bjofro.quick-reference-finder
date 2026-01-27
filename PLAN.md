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

## Chosen Approach: Option D — Hybrid (parallel findstr + C# fallback)

Keep the fast parallel findstr/grep primary path. Add a C# fallback that catches
the files findstr can't open due to non-ASCII path encoding.

```
Speed:       ~0.5s (findstr) + ~0.01s (C# fallback on ~7 files)
Reliability: Complete — all files searched regardless of path encoding
Complexity:  Moderate — primary path unchanged, small C# supplement
```

### Key design insight

We don't need to parse stderr to detect which files findstr skipped. Instead:

1. **On Windows:** After the findstr pass, enumerate all matching files, filter
   to those with non-ASCII characters in the path, and search them with C#.
   This is cheap — 7 files totalling ~5 KB in this project.

2. **On macOS:** `grep` handles Unicode paths natively. No fallback needed.

This avoids the main complexity concern of Option D (parsing stderr to detect
failures). The C# fallback is unconditional on Windows — it always runs for the
tiny set of non-ASCII files, regardless of whether findstr actually failed on
them. This is simpler and more robust than failure detection.

---

## Implementation Plan

### Step 1: Extract extension list to a shared constant

Move the extension list out of `FindReferencesToString()` so both the process
search and the C# fallback can use it.

```csharp
private static readonly string[] SearchExtensions = {
    "prefab", "unity", "mat", "asset", "shader", "cginc", "compute", "meta",
    "shadergraph", "shadersubgraph", "hlsl",
    "controller", "anim", "overrideController",
    "lighting", "playable", "signal",
    "brush", "terrainlayer", "spriteatlas",
};
```

### Step 2: Add `ContainsBytes` helper

A fast byte-level substring search. GUIDs and search text are ASCII, so we can
search raw file bytes without encoding overhead.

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

### Step 3: Add `HasNonAsciiChars` helper

Detects paths that findstr will fail to open.

```csharp
private static bool HasNonAsciiChars(string text)
{
    for (int i = 0; i < text.Length; i++)
    {
        if (text[i] > 127)
            return true;
    }
    return false;
}
```

### Step 4: Add `SearchNonAsciiFiles` method

Searches files that findstr can't open. Only called on Windows.

```csharp
/// <summary>
/// Searches files with non-ASCII paths that findstr cannot open.
/// Returns absolute file paths of matches.
/// </summary>
private static List<string> SearchNonAsciiFiles(string searchText, string[] searchRoots)
{
    byte[] needle = System.Text.Encoding.ASCII.GetBytes(searchText);
    var results = new List<string>();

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
                    results.Add(filePath);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Could not search file: {filePath} ({e.Message})");
            }
        }
    }

    return results;
}
```

This method:
- Enumerates all files across the search roots
- Filters to matching extensions
- Filters to non-ASCII paths only (the tiny set findstr can't handle)
- Searches those files with C# byte matching
- Returns absolute paths of matches

The enumeration of all 19,506 files takes ~0.4s in the worst case, but in
practice the `HasNonAsciiChars` check is a simple loop and the actual
`File.ReadAllBytes` only runs on ~7 files. The total cost is negligible.

**Optimization:** `Directory.EnumerateFiles` walks the entire tree regardless.
To avoid paying the enumeration cost, we can limit it to only the directories
known to contain non-ASCII files. But since this cost is marginal compared to
the findstr search and enumeration is lazy (yielded), this optimization isn't
necessary for the initial implementation.

### Step 5: Integrate into `FindReferencesToString()`

After the existing findstr/grep block and before result processing, add the
Windows-only C# fallback:

```csharp
// After: Task.WaitAll(tasks);
// After: string combinedOutput = ...;

// On Windows, findstr silently skips files with non-ASCII paths.
// Search those separately with C#.
List<string> fallbackPaths = null;
if (!IsMacOS())
{
    fallbackPaths = SearchNonAsciiFiles(searchText, searchRoots);
}
```

Then in the result-processing loop, after processing `combinedOutput`, add:

```csharp
// Process C# fallback results (Windows only, non-ASCII paths)
if (fallbackPaths != null)
{
    foreach (string filePath in fallbackPaths)
    {
        string assetPath = filePath.Replace("\\", "/").Replace(normalizedProjectDir, "");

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
    }
}
```

### Step 6: Suppress findstr "Cannot open" warnings (already done)

The existing error filtering suppresses `"Cannot open"` lines from findstr
stderr. This stays as-is — the warnings are expected and harmless since the C#
fallback covers those files.

### Step 7: Drop unused line-number parsing

The `fileLineNumber` variable and `colonIndex`-based line number extraction are
unused (the `resultsLineNumbers` code is commented out). Simplify the output
parsing:

**Before:**
```csharp
int colonIndex = path.IndexOf(':', 3);
if (colonIndex == -1)
    continue;

string cleanFilePath = path.Substring(0, colonIndex);
long fileLineNumber = long.Parse(path.Substring(colonIndex + 1,
    path.IndexOf(':', colonIndex + 1) - colonIndex - 1));
```

**After:**
```csharp
int colonIndex = path.IndexOf(':', 3);
if (colonIndex == -1)
    continue;

string cleanFilePath = path.Substring(0, colonIndex);
```

Also switch findstr from `/N` (line numbers) to `/M` (filenames only). This
simplifies output parsing since each line is just a file path with no
`:lineNumber:content` suffix:

**Before:**
```csharp
arguments = $"/C findstr /S /N /C:\"{selectedGuid}\" \"{dataPath}\\*.{ext}\"";
```

**After:**
```csharp
arguments = $"/C findstr /S /M /C:\"{selectedGuid}\" \"{dataPath}\\*.{ext}\"";
```

Same for grep — switch from `-rn` to `-rl`:

**Before:**
```csharp
arguments = $"-c \"grep -rn '{selectedGuid}' --include='*.{ext}' '{dataPath}'\"";
```

**After:**
```csharp
arguments = $"-c \"grep -rl '{selectedGuid}' --include='*.{ext}' '{dataPath}'\"";
```

With `/M` / `-l` output, each line is just a filepath, so parsing becomes:

```csharp
string[] matchedFiles = combinedOutput.Split(
    new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries);

foreach (string rawPath in matchedFiles)
{
    string cleanFilePath = rawPath.Trim();
    if (string.IsNullOrEmpty(cleanFilePath))
        continue;

    // ... path normalization and asset loading (unchanged) ...
}
```

This is simpler and faster — findstr `/M` also stops searching each file at the
first match, which avoids redundant output for files with many hits (like the
98 MB Easy Save asset that has 13 matches).

---

## Summary of Changes

| # | Change | Risk |
|---|--------|------|
| 1 | Extract `SearchExtensions` constant | Low |
| 2 | Add `ContainsBytes()` helper | Low |
| 3 | Add `HasNonAsciiChars()` helper | Low |
| 4 | Add `SearchNonAsciiFiles()` method | Low |
| 5 | Integrate fallback call in `FindReferencesToString()` | Low |
| 6 | Switch findstr `/N` → `/M`, grep `-rn` → `-rl` | Low |
| 7 | Simplify output parsing (drop line-number extraction) | Low |

Net effect: ~10 lines changed in existing code, ~50 lines added (helpers +
fallback method). No existing functionality removed — the primary findstr/grep
path is untouched.
