using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Bears
{
    /// <summary>
    /// Classifies how a granular reference site inside a scene or asset references the search target.
    /// </summary>
    public enum ReferenceDetailKind
    {
        ComponentScript,
        ComponentProperty,
        PrefabInstance,
        PrefabOverride,
        OrphanedPrefabOverride,
        SubAsset,
        MetaReference,
        ModelImporterMaterial,
        TextLine,
    }

    /// <summary>
    /// Describes a single concrete reference location inside a Unity scene, prefab, material, or other asset.
    /// </summary>
    [Serializable]
    public class ReferenceMatchDetail
    {
        public string AssetPath;
        public string DisplayPath;
        public string ComponentOrType;
        public string PropertyName;
        public long LocalFileId;
        public long PrefabInstanceFileId;
        public int LineNumber;
        public ReferenceDetailKind Kind;

        /// <summary>
        /// Formats a concise right-hand detail label describing the component/type and property.
        /// </summary>
        public string GetDetailLabel()
        {
            switch (Kind)
            {
                case ReferenceDetailKind.ComponentScript:
                    return string.IsNullOrEmpty(ComponentOrType) ? "Script" : $"{ComponentOrType} (Script)";
                case ReferenceDetailKind.PrefabInstance:
                    return "Prefab Instance";
                case ReferenceDetailKind.OrphanedPrefabOverride:
                    string orphanPrefix = string.IsNullOrEmpty(ComponentOrType) ? "Orphaned Override" : ComponentOrType;
                    return string.IsNullOrEmpty(PropertyName) ? orphanPrefix : $"{orphanPrefix} \u00B7 {PropertyName}";
                case ReferenceDetailKind.ModelImporterMaterial:
                    return "ModelImporter (name-based material)";
                case ReferenceDetailKind.MetaReference:
                    return string.IsNullOrEmpty(PropertyName) ? ".meta" : $".meta \u00B7 {PropertyName}";
                case ReferenceDetailKind.TextLine:
                    return string.IsNullOrEmpty(PropertyName) ? $"Line {LineNumber}" : $"Line {LineNumber}: {PropertyName}";
                default:
                    if (!string.IsNullOrEmpty(ComponentOrType) && !string.IsNullOrEmpty(PropertyName))
                        return $"{ComponentOrType} \u00B7 {PropertyName}";
                    if (!string.IsNullOrEmpty(PropertyName))
                        return PropertyName;
                    if (!string.IsNullOrEmpty(ComponentOrType))
                        return ComponentOrType;
                    return $"Line {LineNumber}";
            }
        }
    }

    /// <summary>
    /// Tree node used to display slash-separated scene and prefab hierarchy paths as an indented visual tree.
    /// </summary>
    internal sealed class ReferenceDetailTreeNode
    {
        public string Name;
        public readonly List<ReferenceDetailTreeNode> Children = new List<ReferenceDetailTreeNode>();
        public readonly List<ReferenceMatchDetail> Matches = new List<ReferenceMatchDetail>();
        public int TotalMatchCount;
        public bool Expanded = true;

        private Dictionary<string, ReferenceDetailTreeNode> _childMap;

        public ReferenceDetailTreeNode GetOrAddChild(string name)
        {
            if (_childMap == null)
                _childMap = new Dictionary<string, ReferenceDetailTreeNode>(StringComparer.Ordinal);

            if (!_childMap.TryGetValue(name, out ReferenceDetailTreeNode child))
            {
                child = new ReferenceDetailTreeNode { Name = name };
                _childMap[name] = child;
                Children.Add(child);
            }

            return child;
        }
    }

    /// <summary>
    /// Pre-flattened row for O(visible) viewport-culled IMGUI rendering of large scene/prefab trees and detail lists.
    /// </summary>
    internal struct VisibleDetailRow
    {
        public ReferenceDetailTreeNode Node;
        public ReferenceMatchDetail Detail;
        public int Depth;
        public bool IsTreeRow;
        public bool IsSubMatch;
        public bool IsExpandable;
        public string LeftLabel;
        public string RightLabel;
        public float CachedRightWidth;
    }

    /// <summary>
    /// Parses a single matched Unity YAML/JSON/text file on demand to extract granular object paths,
    /// component/script names, serialized property names, and fileIDs for direct Editor navigation.
    /// </summary>
    internal static class ReferenceDetailParser
    {
        internal const int MaxDetailsPerFile = 1000;
        private const int AutoCollapseSceneThreshold = 30;
        private const int AutoCollapseDirectChildrenThreshold = 20;

        /// <summary>
        /// Groups granular reference details into a visual hierarchy tree by splitting DisplayPath on '/'.
        /// Auto-collapses very dense container nodes when a scene/prefab has many matches so large results stay scannable.
        /// Returns null when the asset is not a hierarchy asset (so non-hierarchy assets stay flat).
        /// </summary>
        internal static List<ReferenceDetailTreeNode> BuildHierarchyTree(string assetPath, List<ReferenceMatchDetail> details)
        {
            if (details == null || details.Count == 0 || string.IsNullOrEmpty(assetPath))
                return null;

            bool isHierarchyAsset = assetPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)
                || assetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase);

            if (!isHierarchyAsset)
                return null;

            var roots = new List<ReferenceDetailTreeNode>();
            var rootMap = new Dictionary<string, ReferenceDetailTreeNode>(StringComparer.Ordinal);

            for (int i = 0; i < details.Count; i++)
            {
                ReferenceMatchDetail detail = details[i];
                string path = !string.IsNullOrEmpty(detail.DisplayPath)
                    ? detail.DisplayPath
                    : Path.GetFileNameWithoutExtension(assetPath);

                string[] segments = path.Split('/');
                if (!rootMap.TryGetValue(segments[0], out ReferenceDetailTreeNode current))
                {
                    current = new ReferenceDetailTreeNode { Name = segments[0] };
                    rootMap[segments[0]] = current;
                    roots.Add(current);
                }

                current.TotalMatchCount++;

                for (int s = 1; s < segments.Length; s++)
                {
                    current = current.GetOrAddChild(segments[s]);
                    current.TotalMatchCount++;
                }

                current.Matches.Add(detail);
            }

            if (details.Count > AutoCollapseSceneThreshold)
            {
                for (int r = 0; r < roots.Count; r++)
                    CollapseDenseContainers(roots[r]);
            }

            return roots;
        }

        private static void CollapseDenseContainers(ReferenceDetailTreeNode node)
        {
            if (node.Children.Count > AutoCollapseDirectChildrenThreshold)
            {
                node.Expanded = false;
                return;
            }

            for (int i = 0; i < node.Children.Count; i++)
                CollapseDenseContainers(node.Children[i]);
        }

        /// <summary>
        /// Flattens the currently expanded nodes of a hierarchy tree into a linear list for virtualized rendering.
        /// </summary>
        internal static void FlattenHierarchyTree(List<ReferenceDetailTreeNode> roots, List<VisibleDetailRow> output)
        {
            output.Clear();
            if (roots == null)
                return;

            for (int i = 0; i < roots.Count; i++)
                AppendTreeNodeRows(roots[i], 0, output);
        }

        private static void AppendTreeNodeRows(ReferenceDetailTreeNode node, int depth, List<VisibleDetailRow> output)
        {
            bool hasChildren = node.Children.Count > 0;
            bool hasMatches = node.Matches.Count > 0;
            bool hasMultipleMatches = node.Matches.Count > 1;
            bool isExpandable = hasChildren || hasMultipleMatches;

            string rightLabel = null;
            if (node.Matches.Count == 1)
                rightLabel = node.Matches[0].GetDetailLabel();
            else if (hasMultipleMatches)
                rightLabel = $"{node.Matches.Count} refs";
            else if (!node.Expanded)
                rightLabel = $"{node.TotalMatchCount} refs";

            output.Add(new VisibleDetailRow
            {
                Node = node,
                Detail = hasMatches ? node.Matches[0] : null,
                Depth = depth,
                IsTreeRow = true,
                IsSubMatch = false,
                IsExpandable = isExpandable,
                LeftLabel = node.Name,
                RightLabel = rightLabel,
                CachedRightWidth = -1f,
            });

            if (!node.Expanded)
                return;

            if (hasMultipleMatches)
            {
                for (int m = 0; m < node.Matches.Count; m++)
                {
                    ReferenceMatchDetail match = node.Matches[m];
                    output.Add(new VisibleDetailRow
                    {
                        Node = null,
                        Detail = match,
                        Depth = depth + 1,
                        IsTreeRow = true,
                        IsSubMatch = true,
                        IsExpandable = false,
                        LeftLabel = match.GetDetailLabel(),
                        RightLabel = null,
                        CachedRightWidth = -1f,
                    });
                }
            }

            for (int c = 0; c < node.Children.Count; c++)
                AppendTreeNodeRows(node.Children[c], depth + 1, output);
        }

        /// <summary>
        /// Flattens a non-hierarchy detail list into VisibleDetailRow entries for the same virtualized renderer.
        /// </summary>
        internal static void FlattenFlatDetails(List<ReferenceMatchDetail> details, List<VisibleDetailRow> output)
        {
            output.Clear();
            if (details == null)
                return;

            for (int i = 0; i < details.Count; i++)
            {
                ReferenceMatchDetail detail = details[i];
                output.Add(new VisibleDetailRow
                {
                    Node = null,
                    Detail = detail,
                    Depth = 0,
                    IsTreeRow = false,
                    IsSubMatch = false,
                    IsExpandable = false,
                    LeftLabel = !string.IsNullOrEmpty(detail.DisplayPath) ? detail.DisplayPath : detail.AssetPath,
                    RightLabel = detail.GetDetailLabel(),
                    CachedRightWidth = -1f,
                });
            }
        }

        internal sealed class RawYamlHit
        {
            public int ClassId;
            public string TypeName;
            public long DocFileId;
            public bool DocIsStripped;
            public int LineNumber;
            public string PropertyName;
            public long GameObjectFileId;
            public long DocPrefabInstanceId;
            public string DocName;
            public string ScriptGuid;
            public long ModTargetFileId;
            public string ModTargetGuid;
            public string ModPropertyPath;
            public bool IsPrefabSourceHit;
            public bool IsPrefabTargetBoilerplate;
        }

        internal sealed class TransformInfo
        {
            public long GameObjectId;
            public long FatherTransformId;
            public long PrefabInstanceId;
        }

        internal sealed class PrefabInstanceInfo
        {
            public long TransformParentId;
            public string SourcePrefabGuid;
            public string RootNameOverride;
        }

        private struct IndentFrame
        {
            public int Indent;
            public string Key;
            public int ArrayIndex;
        }

        private enum OverrideTargetStatus
        {
            Resolved,
            OrphanedTarget,
            MissingSourceAsset,
        }

        /// <summary>
        /// Thread-safe intermediate result produced on a background worker (pure file I/O + YAML parsing,
        /// zero Unity API calls), then finalized into ReferenceMatchDetail entries on the main thread.
        /// </summary>
        internal sealed class RawParsedFileData
        {
            public string AssetPath;
            public bool IsHierarchyAsset;
            public Dictionary<long, string> GameObjectNames;
            public Dictionary<long, long> StrippedGoToPrefab;
            public Dictionary<long, TransformInfo> Transforms;
            public Dictionary<long, long> GoToTransform;
            public Dictionary<long, PrefabInstanceInfo> PrefabInstances;
            public List<RawYamlHit> RawYamlHits;
            public List<ReferenceMatchDetail> PrebuiltDetails;
        }

        /// <summary>
        /// Parses granular references to searchText within the specified Unity asset path synchronously.
        /// </summary>
        internal static List<ReferenceMatchDetail> ParseAssetDetails(string assetPath, string searchText)
        {
            if (string.IsNullOrEmpty(assetPath) || string.IsNullOrEmpty(searchText))
                return new List<ReferenceMatchDetail>();

            ReferenceFileScanner.GetSearchRoots(out string projectDir);
            string ownGuid = AssetDatabase.AssetPathToGUID(assetPath);
            RawParsedFileData raw = ParseFileRawOnWorker(projectDir, assetPath, ownGuid, searchText);
            return FinalizeRawDataOnMainThread(raw);
        }

        /// <summary>
        /// Pure-C# background worker pass: reads and parses the YAML/text/.meta file without calling any Unity APIs.
        /// </summary>
        internal static RawParsedFileData ParseFileRawOnWorker(
            string projectDir,
            string assetPath,
            string ownAssetGuid,
            string searchText)
        {
            var data = new RawParsedFileData
            {
                AssetPath = assetPath,
                IsHierarchyAsset = assetPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)
                    || assetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase),
            };

            if (string.IsNullOrEmpty(assetPath) || string.IsNullOrEmpty(searchText))
                return data;

            string fullPath = Path.Combine(projectDir, assetPath);

            if (ReferenceFileScanner.IsSearchableExtension(assetPath) && File.Exists(fullPath))
            {
                if (IsYamlFile(fullPath))
                {
                    ParseYamlFileRaw(fullPath, data, searchText);
                }
                else
                {
                    data.PrebuiltDetails = new List<ReferenceMatchDetail>();
                    ParseTextFile(fullPath, assetPath, searchText, false, data.PrebuiltDetails);
                }
            }

            bool hasYamlHits = data.RawYamlHits != null && data.RawYamlHits.Count > 0;
            bool hasPrebuilt = data.PrebuiltDetails != null && data.PrebuiltDetails.Count > 0;

            // If no matches were found in the asset body (or for importers like .fbx/.cs/.shader),
            // also check the companion .meta file (skipping the asset's own self-identity guid).
            if (!hasYamlHits && !hasPrebuilt)
            {
                string metaPath = fullPath + ".meta";
                if (File.Exists(metaPath))
                {
                    bool skipOwnGuidLine = string.Equals(ownAssetGuid, searchText, StringComparison.OrdinalIgnoreCase);
                    data.PrebuiltDetails = new List<ReferenceMatchDetail>();
                    ParseMetaFile(metaPath, assetPath, searchText, skipOwnGuidLine, data.PrebuiltDetails);
                    hasPrebuilt = data.PrebuiltDetails.Count > 0;
                }
            }

            // If still empty and the asset is a model referencing a material via ModelImporter name-search,
            // surface that clearly rather than showing an empty foldout.
            if (!hasYamlHits && !hasPrebuilt && IsModelAsset(assetPath))
            {
                data.PrebuiltDetails = new List<ReferenceMatchDetail>
                {
                    new ReferenceMatchDetail
                    {
                        AssetPath = assetPath,
                        DisplayPath = Path.GetFileNameWithoutExtension(assetPath),
                        ComponentOrType = "ModelImporter",
                        PropertyName = "Name-based material resolution",
                        Kind = ReferenceDetailKind.ModelImporterMaterial,
                    },
                };
            }

            return data;
        }

        /// <summary>
        /// Main-thread finalization pass: resolves script/prefab names via AssetDatabase and nested
        /// PrefabOverride targets (including Orphaned Override detection) via GlobalObjectId.
        /// </summary>
        internal static List<ReferenceMatchDetail> FinalizeRawDataOnMainThread(RawParsedFileData data)
        {
            if (data == null)
                return new List<ReferenceMatchDetail>();

            if (data.PrebuiltDetails != null && data.PrebuiltDetails.Count > 0)
                return data.PrebuiltDetails;

            var output = new List<ReferenceMatchDetail>();
            List<RawYamlHit> rawHits = data.RawYamlHits;
            if (rawHits == null || rawHits.Count == 0)
                return output;

            // Collapse boilerplate PrefabInstance modification target lines:
            // When searching for a Prefab GUID, each PrefabInstance has 1 m_SourcePrefab hit plus 5-30
            // "- target: {guid: <PREFAB>}" lines. Keep only the clean PrefabInstance entry unless it's a real override.
            var prefabInstancesWithSourceHit = new HashSet<long>();
            var prefabInstancesEmittedFallback = new HashSet<long>();
            for (int i = 0; i < rawHits.Count; i++)
            {
                if (rawHits[i].IsPrefabSourceHit)
                    prefabInstancesWithSourceHit.Add(rawHits[i].DocFileId);
            }

            var scriptNameCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var prefabNameCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < rawHits.Count && output.Count < MaxDetailsPerFile; i++)
            {
                RawYamlHit hit = rawHits[i];

                if (hit.IsPrefabTargetBoilerplate)
                {
                    if (prefabInstancesWithSourceHit.Contains(hit.DocFileId))
                        continue;
                    if (!prefabInstancesEmittedFallback.Add(hit.DocFileId))
                        continue;
                    hit.IsPrefabSourceHit = true;
                }

                ReferenceMatchDetail detail = BuildYamlDetail(
                    hit,
                    data.AssetPath,
                    data.IsHierarchyAsset,
                    data.GameObjectNames,
                    data.StrippedGoToPrefab,
                    data.Transforms,
                    data.GoToTransform,
                    data.PrefabInstances,
                    scriptNameCache,
                    prefabNameCache);

                output.Add(detail);
            }

            return output;
        }

        /// <summary>
        /// Navigates the Unity Editor to the exact object, sub-asset, Prefab Stage child, or text line
        /// represented by the given ReferenceMatchDetail.
        /// </summary>
        internal static void NavigateToDetail(ReferenceMatchDetail detail)
        {
            if (detail == null || string.IsNullOrEmpty(detail.AssetPath))
                return;

            string assetPath = detail.AssetPath;

            if (assetPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
            {
                NavigateInScene(detail);
                return;
            }

            if (assetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
            {
                NavigateInPrefab(detail);
                return;
            }

            if (detail.Kind == ReferenceDetailKind.TextLine && detail.LineNumber > 0)
            {
                Object textAsset = AssetDatabase.LoadMainAssetAtPath(assetPath);
                if (textAsset != null)
                {
                    AssetDatabase.OpenAsset(textAsset, detail.LineNumber);
                    return;
                }
            }

            // Sub-asset inside .asset / .controller / .playable / .mat
            if (detail.LocalFileId != 0)
            {
                Object subObj = ResolveAssetObjectByFileId(assetPath, detail.LocalFileId, detail.PrefabInstanceFileId);
                if (subObj != null)
                {
                    Selection.activeObject = subObj;
                    EditorGUIUtility.PingObject(subObj);
                    return;
                }
            }

            Object fallback = AssetDatabase.LoadMainAssetAtPath(assetPath);
            if (fallback != null)
            {
                Selection.activeObject = fallback;
                EditorGUIUtility.PingObject(fallback);
            }
        }

        /// <summary>
        /// Returns true if the scene at assetPath is currently loaded in the Editor.
        /// </summary>
        internal static bool IsSceneLoaded(string sceneAssetPath)
        {
            Scene scene = SceneManager.GetSceneByPath(sceneAssetPath);
            return scene.IsValid() && scene.isLoaded;
        }

        private static void NavigateInScene(ReferenceMatchDetail detail)
        {
            Scene scene = SceneManager.GetSceneByPath(detail.AssetPath);
            if (!scene.IsValid() || !scene.isLoaded)
            {
                // Do not unexpectedly close or alter the user's open scenes; ping the SceneAsset instead.
                Object sceneAsset = AssetDatabase.LoadMainAssetAtPath(detail.AssetPath);
                if (sceneAsset != null)
                    EditorGUIUtility.PingObject(sceneAsset);
                Debug.Log($"QuickReferenceFinder: Open scene \"{detail.AssetPath}\" to select \"{detail.DisplayPath}\".");
                return;
            }

            string sceneGuid = AssetDatabase.AssetPathToGUID(detail.AssetPath);
            Object resolved = null;

            // 1. Direct GlobalObjectId lookup:
            //    - PrefabOverride uses (targetFileId, prefabInstanceFileId) to hit the nested child object/component.
            //    - Regular/added scene components and GameObjects are scene-owned, so targetPrefabId is 0.
            if (detail.LocalFileId != 0)
            {
                ulong targetId = unchecked((ulong)detail.LocalFileId);
                ulong prefabId = detail.Kind == ReferenceDetailKind.PrefabOverride
                    ? unchecked((ulong)detail.PrefabInstanceFileId)
                    : 0UL;
                string gidStr = $"GlobalObjectId_V1-2-{sceneGuid}-{targetId}-{prefabId}";
                if (GlobalObjectId.TryParse(gidStr, out GlobalObjectId gid))
                    resolved = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(gid);
            }

            // 2. If it resolved to a PrefabInstance handle (non-GameObject/Component), locate its root GameObject
            GameObject targetGo = null;
            if (resolved is Component comp)
                targetGo = comp.gameObject;
            else if (resolved is GameObject go)
                targetGo = go;
            else if (resolved != null && detail.PrefabInstanceFileId != 0)
                targetGo = FindPrefabInstanceRootInScene(scene, resolved);

            // If we only had a PrefabInstance ID (e.g. m_SourcePrefab hit), resolve the handle and find its root GO
            if (targetGo == null && detail.PrefabInstanceFileId != 0)
            {
                ulong piId = unchecked((ulong)detail.PrefabInstanceFileId);
                if (GlobalObjectId.TryParse($"GlobalObjectId_V1-2-{sceneGuid}-{piId}-0", out GlobalObjectId piGid))
                {
                    Object piHandle = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(piGid);
                    if (piHandle != null)
                        targetGo = FindPrefabInstanceRootInScene(scene, piHandle);
                }
            }

            // 3. Fallback: walk the scene hierarchy by DisplayPath
            if (targetGo == null && !string.IsNullOrEmpty(detail.DisplayPath))
                targetGo = FindGameObjectByPathInScene(scene, detail.DisplayPath);

            if (targetGo != null)
            {
                Selection.activeGameObject = targetGo;
                EditorGUIUtility.PingObject(targetGo);
                return;
            }

            Object fallbackScene = AssetDatabase.LoadMainAssetAtPath(detail.AssetPath);
            if (fallbackScene != null)
                EditorGUIUtility.PingObject(fallbackScene);
        }

        private static void NavigateInPrefab(ReferenceMatchDetail detail)
        {
            string relativeHierarchyPath = null;

            // Resolve the exact child inside the prefab asset first so we can map it into the opened PrefabStage.
            if (detail.LocalFileId != 0)
            {
                Object assetSubObj = ResolveAssetObjectByFileId(detail.AssetPath, detail.LocalFileId, detail.PrefabInstanceFileId);
                GameObject subGo = assetSubObj is Component c ? c.gameObject : assetSubObj as GameObject;
                GameObject prefabRoot = AssetDatabase.LoadAssetAtPath<GameObject>(detail.AssetPath);
                if (subGo != null && prefabRoot != null)
                    relativeHierarchyPath = GetRelativePathFromRoot(prefabRoot.transform, subGo.transform);
            }

            PrefabStage stage = PrefabStageUtility.OpenPrefab(detail.AssetPath);
            if (stage == null || stage.prefabContentsRoot == null)
                return;

            GameObject liveGo = null;
            if (relativeHierarchyPath != null)
            {
                liveGo = relativeHierarchyPath.Length == 0
                    ? stage.prefabContentsRoot
                    : stage.prefabContentsRoot.transform.Find(relativeHierarchyPath)?.gameObject;
            }

            // Fallback: match using DisplayPath (strip leading root name if present)
            if (liveGo == null && !string.IsNullOrEmpty(detail.DisplayPath))
            {
                string rootName = stage.prefabContentsRoot.name;
                if (string.Equals(detail.DisplayPath, rootName, StringComparison.Ordinal))
                {
                    liveGo = stage.prefabContentsRoot;
                }
                else if (detail.DisplayPath.StartsWith(rootName + "/", StringComparison.Ordinal))
                {
                    string rel = detail.DisplayPath.Substring(rootName.Length + 1);
                    liveGo = stage.prefabContentsRoot.transform.Find(rel)?.gameObject;
                }
            }

            if (liveGo == null)
                liveGo = stage.prefabContentsRoot;

            Selection.activeGameObject = liveGo;
            EditorGUIUtility.PingObject(liveGo);
        }

        private static Object ResolveAssetObjectByFileId(string assetPath, long localFileId, long prefabInstanceFileId)
        {
            string guid = AssetDatabase.AssetPathToGUID(assetPath);
            if (string.IsNullOrEmpty(guid))
                return null;

            ulong targetId = unchecked((ulong)localFileId);
            ulong piId = unchecked((ulong)prefabInstanceFileId);
            string gidStr = $"GlobalObjectId_V1-1-{guid}-{targetId}-{piId}";
            if (GlobalObjectId.TryParse(gidStr, out GlobalObjectId gid))
            {
                Object obj = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(gid);
                if (obj != null)
                    return obj;
            }

            return null;
        }

        private static GameObject FindPrefabInstanceRootInScene(Scene scene, Object prefabInstanceHandle)
        {
            GameObject[] roots = scene.GetRootGameObjects();
            for (int r = 0; r < roots.Length; r++)
            {
                Transform[] transforms = roots[r].GetComponentsInChildren<Transform>(true);
                for (int t = 0; t < transforms.Length; t++)
                {
                    GameObject go = transforms[t].gameObject;
                    if (PrefabUtility.IsAnyPrefabInstanceRoot(go)
                        && PrefabUtility.GetPrefabInstanceHandle(go) == prefabInstanceHandle)
                    {
                        return go;
                    }
                }
            }
            return null;
        }

        private static GameObject FindGameObjectByPathInScene(Scene scene, string hierarchyPath)
        {
            int slash = hierarchyPath.IndexOf('/');
            string rootName = slash >= 0 ? hierarchyPath.Substring(0, slash) : hierarchyPath;
            string childRel = slash >= 0 ? hierarchyPath.Substring(slash + 1) : null;

            GameObject[] roots = scene.GetRootGameObjects();
            for (int i = 0; i < roots.Length; i++)
            {
                if (!string.Equals(roots[i].name, rootName, StringComparison.Ordinal))
                    continue;

                if (childRel == null)
                    return roots[i];

                Transform child = roots[i].transform.Find(childRel);
                if (child != null)
                    return child.gameObject;
            }
            return null;
        }

        private static string GetRelativePathFromRoot(Transform root, Transform target)
        {
            if (target == root)
                return string.Empty;

            var parts = new List<string>();
            Transform cur = target;
            while (cur != null && cur != root)
            {
                parts.Add(cur.name);
                cur = cur.parent;
            }

            if (cur != root)
                return null;

            parts.Reverse();
            return string.Join("/", parts);
        }

        private static bool IsYamlFile(string fullPath)
        {
            try
            {
                using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64))
                {
                    byte[] hdr = new byte[5];
                    int n = fs.Read(hdr, 0, 5);
                    return n == 5 && hdr[0] == '%' && hdr[1] == 'Y' && hdr[2] == 'A' && hdr[3] == 'M' && hdr[4] == 'L';
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool IsModelAsset(string assetPath)
        {
            string ext = Path.GetExtension(assetPath);
            return string.Equals(ext, ".fbx", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".obj", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".dae", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".3ds", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".blend", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".glb", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".gltf", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Pure-C# single-pass streaming YAML parser that collects GameObject/Transform/PrefabInstance hierarchy maps
        /// alongside every line matching searchText. Safe to run on background threads.
        /// </summary>
        private static void ParseYamlFileRaw(
            string fullPath,
            RawParsedFileData data,
            string searchText)
        {
            bool isHierarchyAsset = data.IsHierarchyAsset;

            var gameObjectNames = isHierarchyAsset ? new Dictionary<long, string>(512) : null;
            var strippedGoToPrefab = isHierarchyAsset ? new Dictionary<long, long>(128) : null;
            var transforms = isHierarchyAsset ? new Dictionary<long, TransformInfo>(512) : null;
            var goToTransform = isHierarchyAsset ? new Dictionary<long, long>(512) : null;
            var prefabInstances = isHierarchyAsset ? new Dictionary<long, PrefabInstanceInfo>(128) : null;

            var rawHits = new List<RawYamlHit>();
            var indentStack = new IndentFrame[16];
            int stackDepth = 0;

            int curClassId = 0;
            long curFileId = 0;
            bool curStripped = false;
            string curTypeName = null;
            long curGameObjectId = 0;
            long curDocPrefabInstanceId = 0;
            string curDocName = null;
            string curScriptGuid = null;

            // Current Transform / PrefabInstance state being accumulated
            TransformInfo curTransform = null;
            PrefabInstanceInfo curPrefabInst = null;

            // Current PrefabInstance.m_Modifications item state
            long curModTargetFileId = 0;
            string curModTargetGuid = null;
            string curModPropertyPath = null;
            bool curModIsRootName = false;
            bool inModifications = false;

            // Hits captured inside the current YAML document before m_Script/m_Name/m_GameObject may have been seen
            int docHitStartIndex = 0;

            void FinalizeCurrentDocument()
            {
                if (docHitStartIndex < rawHits.Count)
                {
                    for (int i = docHitStartIndex; i < rawHits.Count; i++)
                    {
                        RawYamlHit h = rawHits[i];
                        if (h.GameObjectFileId == 0) h.GameObjectFileId = curGameObjectId;
                        if (h.DocPrefabInstanceId == 0) h.DocPrefabInstanceId = curDocPrefabInstanceId;
                        if (string.IsNullOrEmpty(h.DocName)) h.DocName = curDocName;
                        if (string.IsNullOrEmpty(h.ScriptGuid)) h.ScriptGuid = curScriptGuid;
                    }
                    docHitStartIndex = rawHits.Count;
                }

                if (curTransform != null && curTransform.GameObjectId != 0 && goToTransform != null)
                    goToTransform[curTransform.GameObjectId] = curFileId;
            }

            try
            {
                using (var reader = new StreamReader(
                    new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.SequentialScan)))
                {
                    int lineNumber = 0;
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        lineNumber++;
                        int len = line.Length;
                        if (len == 0)
                            continue;

                        // Document header: "--- !u!<classId> &<fileId> [stripped]"
                        if (len >= 9 && line[0] == '-' && line[1] == '-' && line[2] == '-' && line[4] == '!')
                        {
                            FinalizeCurrentDocument();

                            ParseDocHeader(line, out curClassId, out curFileId, out curStripped);
                            curTypeName = null;
                            curGameObjectId = 0;
                            curDocPrefabInstanceId = 0;
                            curDocName = null;
                            curScriptGuid = null;
                            curTransform = null;
                            curPrefabInst = null;
                            curModTargetFileId = 0;
                            curModTargetGuid = null;
                            curModPropertyPath = null;
                            curModIsRootName = false;
                            inModifications = false;
                            stackDepth = 0;

                            if (isHierarchyAsset)
                            {
                                if (curClassId == 4 || curClassId == 224)
                                {
                                    curTransform = new TransformInfo();
                                    transforms[curFileId] = curTransform;
                                }
                                else if (curClassId == 1001)
                                {
                                    curPrefabInst = new PrefabInstanceInfo();
                                    prefabInstances[curFileId] = curPrefabInst;
                                }
                            }

                            continue;
                        }

                        // Skip huge hex blob lines (e.g. image data / _typelessdata) quickly
                        if (len > 4096)
                            continue;

                        // Root type line (indent 0, ends with ':')
                        if (line[0] != ' ' && line[0] != '%' && line[len - 1] == ':')
                        {
                            curTypeName = line.Substring(0, len - 1);
                            stackDepth = 0;
                            continue;
                        }

                        // Measure indentation
                        int indent = 0;
                        while (indent < len && line[indent] == ' ')
                            indent++;
                        if (indent >= len)
                            continue;

                        bool isListItem = line[indent] == '-' && (indent + 1 < len && line[indent + 1] == ' ');
                        int keyStart = isListItem ? indent + 2 : indent;

                        // Track YAML key/value and indentation stack
                        string key = null;
                        int colonIdx = line.IndexOf(':', keyStart);
                        if (colonIdx > keyStart)
                        {
                            // Ensure it's an actual property key (no '{' before ':')
                            int braceIdx = line.IndexOf('{', keyStart, colonIdx - keyStart);
                            if (braceIdx < 0)
                                key = line.Substring(keyStart, colonIdx - keyStart);
                        }

                        // Maintain indent stack for readable property paths (e.g. m_Materials[0], _BaseColorMap)
                        if (isListItem)
                        {
                            // Pop frames deeper than the '-' indent
                            while (stackDepth > 0 && indentStack[stackDepth - 1].Indent > indent)
                                stackDepth--;

                            if (stackDepth > 0 && indentStack[stackDepth - 1].Indent == indent)
                            {
                                indentStack[stackDepth - 1].ArrayIndex++;
                            }

                            if (key != null && stackDepth < indentStack.Length)
                            {
                                indentStack[stackDepth++] = new IndentFrame
                                {
                                    Indent = keyStart,
                                    Key = key,
                                    ArrayIndex = -1,
                                };
                            }
                        }
                        else if (key != null)
                        {
                            while (stackDepth > 0 && indentStack[stackDepth - 1].Indent >= indent)
                                stackDepth--;

                            if (stackDepth < indentStack.Length)
                            {
                                indentStack[stackDepth++] = new IndentFrame
                                {
                                    Indent = indent,
                                    Key = key,
                                    ArrayIndex = -1,
                                };
                            }
                        }

                        // Capture structural hierarchy fields
                        if (key != null)
                        {
                            if (indent == 2)
                            {
                                if (key == "m_Name")
                                {
                                    string val = ExtractTrimmedValue(line, colonIdx + 1);
                                    curDocName = val;
                                    if (isHierarchyAsset && curClassId == 1)
                                        gameObjectNames[curFileId] = val;
                                }
                                else if (key == "m_GameObject")
                                {
                                    long goId = ExtractFileId(line, colonIdx + 1);
                                    curGameObjectId = goId;
                                    if (curTransform != null)
                                        curTransform.GameObjectId = goId;
                                }
                                else if (key == "m_Father" && curTransform != null)
                                {
                                    curTransform.FatherTransformId = ExtractFileId(line, colonIdx + 1);
                                }
                                else if (key == "m_PrefabInstance")
                                {
                                    long piId = ExtractFileId(line, colonIdx + 1);
                                    curDocPrefabInstanceId = piId;
                                    if (isHierarchyAsset && curClassId == 1 && curStripped && piId != 0)
                                        strippedGoToPrefab[curFileId] = piId;
                                    if (curTransform != null)
                                        curTransform.PrefabInstanceId = piId;
                                }
                                else if (key == "m_Script")
                                {
                                    curScriptGuid = ExtractGuid(line, colonIdx + 1);
                                }
                                else if (key == "m_SourcePrefab" && curPrefabInst != null)
                                {
                                    curPrefabInst.SourcePrefabGuid = ExtractGuid(line, colonIdx + 1);
                                }
                            }
                            else if (curPrefabInst != null)
                            {
                                if (key == "m_TransformParent")
                                {
                                    curPrefabInst.TransformParentId = ExtractFileId(line, colonIdx + 1);
                                }
                                else if (key == "m_Modifications")
                                {
                                    inModifications = true;
                                }
                                else if (key == "m_RemovedComponents" || key == "m_AddedGameObjects" || key == "m_AddedComponents")
                                {
                                    inModifications = false;
                                }
                                else if (inModifications)
                                {
                                    if (isListItem && key == "target")
                                    {
                                        curModTargetFileId = ExtractFileId(line, colonIdx + 1);
                                        curModTargetGuid = ExtractGuid(line, colonIdx + 1);
                                        curModPropertyPath = null;
                                        curModIsRootName = false;
                                    }
                                    else if (key == "propertyPath")
                                    {
                                        curModPropertyPath = ExtractTrimmedValue(line, colonIdx + 1);
                                        curModIsRootName = string.Equals(curModPropertyPath, "m_Name", StringComparison.Ordinal);
                                    }
                                    else if (key == "value" && curModIsRootName && string.IsNullOrEmpty(curPrefabInst.RootNameOverride))
                                    {
                                        string v = ExtractTrimmedValue(line, colonIdx + 1);
                                        if (!string.IsNullOrEmpty(v))
                                            curPrefabInst.RootNameOverride = v;
                                    }
                                }
                            }
                        }

                        // Check if this line matches searchText
                        if (line.IndexOf(searchText, StringComparison.Ordinal) >= 0)
                        {
                            // Skip m_CorrespondingSourceObject / m_PrefabAsset noise on stripped components when
                            // the enclosing PrefabInstance already reports the prefab reference.
                            if (curStripped && (key == "m_CorrespondingSourceObject" || key == "m_PrefabAsset"))
                                continue;

                            bool isPiSourceHit = curClassId == 1001 && key == "m_SourcePrefab";
                            bool isPiTargetBoilerplate = curClassId == 1001 && inModifications && isListItem && key == "target";

                            string propName = FormatPropertyPath(indentStack, stackDepth, key, isListItem, curClassId, inModifications, curModPropertyPath);

                            rawHits.Add(new RawYamlHit
                            {
                                ClassId = curClassId,
                                TypeName = curTypeName,
                                DocFileId = curFileId,
                                DocIsStripped = curStripped,
                                LineNumber = lineNumber,
                                PropertyName = propName,
                                GameObjectFileId = curGameObjectId,
                                DocPrefabInstanceId = curDocPrefabInstanceId,
                                DocName = curDocName,
                                ScriptGuid = curScriptGuid,
                                ModTargetFileId = curClassId == 1001 && inModifications ? curModTargetFileId : 0,
                                ModTargetGuid = curClassId == 1001 && inModifications ? curModTargetGuid : null,
                                ModPropertyPath = curClassId == 1001 && inModifications ? curModPropertyPath : null,
                                IsPrefabSourceHit = isPiSourceHit,
                                IsPrefabTargetBoilerplate = isPiTargetBoilerplate,
                            });
                        }
                    }

                    FinalizeCurrentDocument();
                }
            }
            catch (Exception)
            {
                return;
            }

            data.GameObjectNames = gameObjectNames;
            data.StrippedGoToPrefab = strippedGoToPrefab;
            data.Transforms = transforms;
            data.GoToTransform = goToTransform;
            data.PrefabInstances = prefabInstances;
            data.RawYamlHits = rawHits;
        }

        private static ReferenceMatchDetail BuildYamlDetail(
            RawYamlHit hit,
            string assetPath,
            bool isHierarchyAsset,
            Dictionary<long, string> gameObjectNames,
            Dictionary<long, long> strippedGoToPrefab,
            Dictionary<long, TransformInfo> transforms,
            Dictionary<long, long> goToTransform,
            Dictionary<long, PrefabInstanceInfo> prefabInstances,
            Dictionary<string, string> scriptNameCache,
            Dictionary<string, string> prefabNameCache)
        {
            string componentType = hit.TypeName;
            if (hit.ClassId == 114 && !string.IsNullOrEmpty(hit.ScriptGuid))
            {
                string scriptName = ResolveAssetNameFromGuid(hit.ScriptGuid, scriptNameCache);
                if (!string.IsNullOrEmpty(scriptName))
                    componentType = scriptName;
            }

            // Determine kind, fileIDs, and display path
            if (isHierarchyAsset && hit.ClassId == 1001)
            {
                string piPath = ResolvePrefabInstancePath(
                    hit.DocFileId,
                    prefabInstances,
                    transforms,
                    gameObjectNames,
                    strippedGoToPrefab,
                    prefabNameCache);

                if (hit.IsPrefabSourceHit)
                {
                    return new ReferenceMatchDetail
                    {
                        AssetPath = assetPath,
                        DisplayPath = piPath,
                        ComponentOrType = "PrefabInstance",
                        PropertyName = "m_SourcePrefab",
                        LocalFileId = 0,
                        PrefabInstanceFileId = hit.DocFileId,
                        LineNumber = hit.LineNumber,
                        Kind = ReferenceDetailKind.PrefabInstance,
                    };
                }

                // Resolve the overridden child's relative path & real Component type from the source prefab/model,
                // and flag stale serialized overrides whose target fileID no longer exists in the source asset.
                string overridePath = piPath;
                string overrideCompType = "Prefab Override";
                ReferenceDetailKind overrideKind = ReferenceDetailKind.PrefabOverride;

                if (hit.ModTargetFileId != 0 && !string.IsNullOrEmpty(hit.ModTargetGuid))
                {
                    OverrideTargetStatus status = ResolvePrefabOverrideTarget(
                        hit.ModTargetGuid,
                        hit.ModTargetFileId,
                        out string childRelPath,
                        out string compTypeName);

                    if (status == OverrideTargetStatus.Resolved)
                    {
                        if (!string.IsNullOrEmpty(childRelPath))
                            overridePath = piPath + "/" + childRelPath;
                        if (!string.IsNullOrEmpty(compTypeName))
                            overrideCompType = compTypeName;
                    }
                    else if (status == OverrideTargetStatus.OrphanedTarget)
                    {
                        overrideKind = ReferenceDetailKind.OrphanedPrefabOverride;
                        overrideCompType = "Orphaned Override";
                    }
                    else if (status == OverrideTargetStatus.MissingSourceAsset)
                    {
                        overrideKind = ReferenceDetailKind.OrphanedPrefabOverride;
                        overrideCompType = "Orphaned Override (missing source)";
                    }
                }

                return new ReferenceMatchDetail
                {
                    AssetPath = assetPath,
                    DisplayPath = overridePath,
                    ComponentOrType = overrideCompType,
                    PropertyName = !string.IsNullOrEmpty(hit.ModPropertyPath) ? hit.ModPropertyPath : hit.PropertyName,
                    LocalFileId = hit.ModTargetFileId != 0 ? hit.ModTargetFileId : 0,
                    PrefabInstanceFileId = hit.DocFileId,
                    LineNumber = hit.LineNumber,
                    Kind = overrideKind,
                };
            }

            if (isHierarchyAsset && (hit.ClassId == 1 || hit.GameObjectFileId != 0))
            {
                long goId = hit.ClassId == 1 ? hit.DocFileId : hit.GameObjectFileId;
                string goPath = ResolveGameObjectPath(
                    goId,
                    gameObjectNames,
                    strippedGoToPrefab,
                    transforms,
                    goToTransform,
                    prefabInstances,
                    prefabNameCache);

                bool isScriptAttachment = hit.ClassId == 114
                    && string.Equals(hit.PropertyName, "m_Script", StringComparison.Ordinal);

                long piId = 0;
                if (strippedGoToPrefab != null && strippedGoToPrefab.TryGetValue(goId, out long owningPi))
                    piId = owningPi;

                return new ReferenceMatchDetail
                {
                    AssetPath = assetPath,
                    DisplayPath = goPath,
                    ComponentOrType = componentType,
                    PropertyName = hit.PropertyName,
                    LocalFileId = hit.DocFileId,
                    PrefabInstanceFileId = piId,
                    LineNumber = hit.LineNumber,
                    Kind = isScriptAttachment ? ReferenceDetailKind.ComponentScript : ReferenceDetailKind.ComponentProperty,
                };
            }

            // Non-hierarchy YAML assets: .asset (ScriptableObject), .mat, .controller, .playable, .lighting, etc.
            string displayName = !string.IsNullOrEmpty(hit.DocName)
                ? hit.DocName
                : Path.GetFileNameWithoutExtension(assetPath);

            bool isSoScript = hit.ClassId == 114 && string.Equals(hit.PropertyName, "m_Script", StringComparison.Ordinal);

            return new ReferenceMatchDetail
            {
                AssetPath = assetPath,
                DisplayPath = displayName,
                ComponentOrType = componentType,
                PropertyName = hit.PropertyName,
                LocalFileId = hit.DocFileId,
                PrefabInstanceFileId = 0,
                LineNumber = hit.LineNumber,
                Kind = isSoScript ? ReferenceDetailKind.ComponentScript : ReferenceDetailKind.SubAsset,
            };
        }

        private static string ResolveGameObjectPath(
            long goId,
            Dictionary<long, string> gameObjectNames,
            Dictionary<long, long> strippedGoToPrefab,
            Dictionary<long, TransformInfo> transforms,
            Dictionary<long, long> goToTransform,
            Dictionary<long, PrefabInstanceInfo> prefabInstances,
            Dictionary<string, string> prefabNameCache)
        {
            // If this GameObject is a stripped child/root of a PrefabInstance, resolve through the PrefabInstance.
            if (strippedGoToPrefab != null && strippedGoToPrefab.TryGetValue(goId, out long piId))
            {
                return ResolvePrefabInstancePath(
                    piId,
                    prefabInstances,
                    transforms,
                    gameObjectNames,
                    strippedGoToPrefab,
                    prefabNameCache);
            }

            var parts = new List<string>(8);
            if (gameObjectNames != null && gameObjectNames.TryGetValue(goId, out string selfName) && !string.IsNullOrEmpty(selfName))
                parts.Add(selfName);
            else
                parts.Add($"GameObject (&{goId})");

            if (goToTransform != null && goToTransform.TryGetValue(goId, out long tfId)
                && transforms != null && transforms.TryGetValue(tfId, out TransformInfo tf))
            {
                AppendParentTransforms(tf.FatherTransformId, parts, transforms, gameObjectNames, strippedGoToPrefab, prefabInstances, prefabNameCache);
            }

            parts.Reverse();
            return string.Join("/", parts);
        }

        private static string ResolvePrefabInstancePath(
            long piId,
            Dictionary<long, PrefabInstanceInfo> prefabInstances,
            Dictionary<long, TransformInfo> transforms,
            Dictionary<long, string> gameObjectNames,
            Dictionary<long, long> strippedGoToPrefab,
            Dictionary<string, string> prefabNameCache)
        {
            var parts = new List<string>(8);

            if (prefabInstances != null && prefabInstances.TryGetValue(piId, out PrefabInstanceInfo pi))
            {
                string name = !string.IsNullOrEmpty(pi.RootNameOverride)
                    ? pi.RootNameOverride
                    : ResolveAssetNameFromGuid(pi.SourcePrefabGuid, prefabNameCache);
                parts.Add(!string.IsNullOrEmpty(name) ? name : $"PrefabInstance (&{piId})");

                AppendParentTransforms(pi.TransformParentId, parts, transforms, gameObjectNames, strippedGoToPrefab, prefabInstances, prefabNameCache);
            }
            else
            {
                parts.Add($"PrefabInstance (&{piId})");
            }

            parts.Reverse();
            return string.Join("/", parts);
        }

        private static void AppendParentTransforms(
            long parentTransformId,
            List<string> parts,
            Dictionary<long, TransformInfo> transforms,
            Dictionary<long, string> gameObjectNames,
            Dictionary<long, long> strippedGoToPrefab,
            Dictionary<long, PrefabInstanceInfo> prefabInstances,
            Dictionary<string, string> prefabNameCache)
        {
            int depth = 0;
            long curTf = parentTransformId;

            while (curTf != 0 && depth < 64 && transforms != null && transforms.TryGetValue(curTf, out TransformInfo tf))
            {
                depth++;

                if (tf.PrefabInstanceId != 0 && prefabInstances != null && prefabInstances.TryGetValue(tf.PrefabInstanceId, out PrefabInstanceInfo pi))
                {
                    string piName = !string.IsNullOrEmpty(pi.RootNameOverride)
                        ? pi.RootNameOverride
                        : ResolveAssetNameFromGuid(pi.SourcePrefabGuid, prefabNameCache);
                    parts.Add(!string.IsNullOrEmpty(piName) ? piName : $"PrefabInstance (&{tf.PrefabInstanceId})");
                    curTf = pi.TransformParentId;
                    continue;
                }

                if (tf.GameObjectId != 0 && gameObjectNames != null && gameObjectNames.TryGetValue(tf.GameObjectId, out string parentName))
                {
                    parts.Add(!string.IsNullOrEmpty(parentName) ? parentName : $"GameObject (&{tf.GameObjectId})");
                }
                else if (tf.GameObjectId != 0 && strippedGoToPrefab != null && strippedGoToPrefab.TryGetValue(tf.GameObjectId, out long owningPi)
                    && prefabInstances != null && prefabInstances.TryGetValue(owningPi, out PrefabInstanceInfo owningPiInfo))
                {
                    string piName = !string.IsNullOrEmpty(owningPiInfo.RootNameOverride)
                        ? owningPiInfo.RootNameOverride
                        : ResolveAssetNameFromGuid(owningPiInfo.SourcePrefabGuid, prefabNameCache);
                    parts.Add(!string.IsNullOrEmpty(piName) ? piName : $"PrefabInstance (&{owningPi})");
                    curTf = owningPiInfo.TransformParentId;
                    continue;
                }

                curTf = tf.FatherTransformId;
            }
        }

        private static OverrideTargetStatus ResolvePrefabOverrideTarget(
            string sourceAssetGuid,
            long targetFileId,
            out string relativeChildPath,
            out string componentTypeName)
        {
            relativeChildPath = null;
            componentTypeName = null;

            string sourcePath = AssetDatabase.GUIDToAssetPath(sourceAssetGuid);
            if (string.IsNullOrEmpty(sourcePath))
                return OverrideTargetStatus.MissingSourceAsset;

            ulong tid = unchecked((ulong)targetFileId);
            if (!GlobalObjectId.TryParse($"GlobalObjectId_V1-1-{sourceAssetGuid}-{tid}-0", out GlobalObjectId gid))
                return OverrideTargetStatus.OrphanedTarget;

            Object srcObj = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(gid);
            if (srcObj == null)
                return OverrideTargetStatus.OrphanedTarget;

            GameObject childGo = null;
            if (srcObj is Component comp)
            {
                componentTypeName = comp.GetType().Name;
                childGo = comp.gameObject;
            }
            else if (srcObj is GameObject go)
            {
                componentTypeName = "GameObject";
                childGo = go;
            }

            if (childGo != null && childGo.transform.root != childGo.transform)
                relativeChildPath = GetRelativePathFromRoot(childGo.transform.root, childGo.transform);

            return OverrideTargetStatus.Resolved;
        }

        private static string ResolveAssetNameFromGuid(string guid, Dictionary<string, string> cache)
        {
            if (string.IsNullOrEmpty(guid))
                return null;

            if (cache.TryGetValue(guid, out string cached))
                return cached;

            string path = AssetDatabase.GUIDToAssetPath(guid);
            string name = !string.IsNullOrEmpty(path) ? Path.GetFileNameWithoutExtension(path) : null;
            cache[guid] = name;
            return name;
        }

        private static string FormatPropertyPath(
            IndentFrame[] stack,
            int stackDepth,
            string lineKey,
            bool isListItem,
            int classId,
            bool inModifications,
            string modPropertyPath)
        {
            if (classId == 1001 && inModifications && !string.IsNullOrEmpty(modPropertyPath))
                return modPropertyPath;

            // Material texture property: m_SavedProperties -> m_TexEnvs -> _BaseColorMap -> m_Texture
            if (classId == 21 && string.Equals(lineKey, "m_Texture", StringComparison.Ordinal) && stackDepth >= 2)
                return stack[stackDepth - 2].Key;

            if (isListItem && string.IsNullOrEmpty(lineKey) && stackDepth > 0)
            {
                IndentFrame top = stack[stackDepth - 1];
                return top.ArrayIndex >= 0 ? $"{top.Key}[{top.ArrayIndex}]" : top.Key;
            }

            if (!string.IsNullOrEmpty(lineKey))
            {
                // Include parent property for short nested keys (e.g. "m_PersistentCalls -> m_Target")
                if (stackDepth >= 2)
                {
                    string parentKey = stack[stackDepth - 2].Key;
                    if (!string.IsNullOrEmpty(parentKey)
                        && parentKey != "m_SavedProperties"
                        && parentKey != "m_Modification"
                        && parentKey != "m_TexEnvs")
                    {
                        int parentIdx = stack[stackDepth - 2].ArrayIndex;
                        return parentIdx >= 0
                            ? $"{parentKey}[{parentIdx}].{lineKey}"
                            : $"{parentKey}.{lineKey}";
                    }
                }
                return lineKey;
            }

            return stackDepth > 0 ? stack[stackDepth - 1].Key : string.Empty;
        }

        private static void ParseMetaFile(
            string metaFullPath,
            string assetPath,
            string searchText,
            bool skipOwnGuidLine,
            List<ReferenceMatchDetail> output)
        {
            try
            {
                string displayName = Path.GetFileName(assetPath);
                string currentSection = null;
                bool skippedOwn = false;

                using (var reader = new StreamReader(
                    new FileStream(metaFullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 16384, FileOptions.SequentialScan)))
                {
                    int lineNumber = 0;
                    string line;
                    while ((line = reader.ReadLine()) != null && output.Count < MaxDetailsPerFile)
                    {
                        lineNumber++;
                        if (line.Length == 0 || line.Length > 4096)
                            continue;

                        if (skipOwnGuidLine && !skippedOwn && lineNumber <= 5 && line.StartsWith("guid: ", StringComparison.Ordinal))
                        {
                            skippedOwn = true;
                            continue;
                        }

                        string trimmed = line.Trim();
                        int colon = trimmed.IndexOf(':');
                        if (colon > 0 && !trimmed.StartsWith("-", StringComparison.Ordinal) && trimmed.IndexOf('{', 0, colon) < 0)
                        {
                            string k = trimmed.Substring(0, colon);
                            if (k == "externalObjects" || k == "defaultReferences" || k == "secondarySpriteTextures")
                                currentSection = k;
                        }

                        if (line.IndexOf(searchText, StringComparison.Ordinal) >= 0)
                        {
                            string prop = !string.IsNullOrEmpty(currentSection) ? currentSection : trimmed;
                            if (prop.Length > 60)
                                prop = prop.Substring(0, 60) + "\u2026";

                            output.Add(new ReferenceMatchDetail
                            {
                                AssetPath = assetPath,
                                DisplayPath = displayName,
                                ComponentOrType = ".meta",
                                PropertyName = prop,
                                LineNumber = lineNumber,
                                Kind = ReferenceDetailKind.MetaReference,
                            });
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Non-fatal
            }
        }

        private static void ParseTextFile(
            string fullPath,
            string assetPath,
            string searchText,
            bool isMeta,
            List<ReferenceMatchDetail> output)
        {
            try
            {
                string displayName = Path.GetFileName(assetPath);
                using (var reader = new StreamReader(
                    new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 32768, FileOptions.SequentialScan)))
                {
                    int lineNumber = 0;
                    string line;
                    while ((line = reader.ReadLine()) != null && output.Count < MaxDetailsPerFile)
                    {
                        lineNumber++;
                        if (line.IndexOf(searchText, StringComparison.Ordinal) < 0)
                            continue;

                        string snippet = line.Trim();
                        if (snippet.Length > 72)
                        {
                            int idx = snippet.IndexOf(searchText, StringComparison.Ordinal);
                            int start = Math.Max(0, idx - 20);
                            int len = Math.Min(72, snippet.Length - start);
                            snippet = (start > 0 ? "\u2026" : "") + snippet.Substring(start, len) + (start + len < snippet.Length ? "\u2026" : "");
                        }

                        output.Add(new ReferenceMatchDetail
                        {
                            AssetPath = assetPath,
                            DisplayPath = displayName,
                            ComponentOrType = Path.GetExtension(assetPath),
                            PropertyName = snippet,
                            LineNumber = lineNumber,
                            Kind = ReferenceDetailKind.TextLine,
                        });
                    }
                }
            }
            catch (Exception)
            {
                // Non-fatal
            }
        }

        private static void ParseDocHeader(string line, out int classId, out long fileId, out bool isStripped)
        {
            classId = 0;
            fileId = 0;
            isStripped = line.EndsWith("stripped", StringComparison.Ordinal);

            int uIdx = line.IndexOf("!u!", StringComparison.Ordinal);
            if (uIdx >= 0)
            {
                int start = uIdx + 3;
                int end = start;
                while (end < line.Length && line[end] >= '0' && line[end] <= '9')
                    end++;
                if (end > start)
                    int.TryParse(line.Substring(start, end - start), out classId);
            }

            int ampIdx = line.IndexOf('&');
            if (ampIdx >= 0)
            {
                int start = ampIdx + 1;
                int end = start;
                if (end < line.Length && line[end] == '-')
                    end++;
                while (end < line.Length && line[end] >= '0' && line[end] <= '9')
                    end++;
                if (end > start)
                    long.TryParse(line.Substring(start, end - start), out fileId);
            }
        }

        private static long ExtractFileId(string line, int searchFrom)
        {
            int idx = line.IndexOf("fileID:", searchFrom, StringComparison.Ordinal);
            if (idx < 0)
                return 0;

            int p = idx + 7;
            while (p < line.Length && line[p] == ' ')
                p++;

            int start = p;
            if (p < line.Length && line[p] == '-')
                p++;
            while (p < line.Length && line[p] >= '0' && line[p] <= '9')
                p++;

            if (p > start && long.TryParse(line.Substring(start, p - start), out long id))
                return id;
            return 0;
        }

        private static string ExtractGuid(string line, int searchFrom)
        {
            int idx = line.IndexOf("guid:", searchFrom, StringComparison.Ordinal);
            if (idx < 0)
                return null;

            int p = idx + 5;
            while (p < line.Length && line[p] == ' ')
                p++;

            if (p + 32 <= line.Length)
                return line.Substring(p, 32);
            return null;
        }

        private static string ExtractTrimmedValue(string line, int start)
        {
            if (start >= line.Length)
                return string.Empty;

            string val = line.Substring(start).Trim();
            if (val.Length >= 2 && ((val[0] == '"' && val[val.Length - 1] == '"') || (val[0] == '\'' && val[val.Length - 1] == '\'')))
                val = val.Substring(1, val.Length - 2);
            return val;
        }
    }
}
