using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace Bears
{
    /// <summary>
    /// Draws a quick reference-search icon button when hovering assets in the Unity Project window.
    /// Toggleable from the Quick Reference Finder window and persisted in EditorPrefs.
    /// Uses UIElements PointerMoveEvent/PointerLeaveEvent on ProjectBrowser.rootVisualElement so the
    /// Project window only repaints while the pointer is actively moving over it (zero idle overhead).
    /// </summary>
    [InitializeOnLoad]
    internal static class ProjectViewHoverSearch
    {
        private const string PrefKey = "QRF_ProjectHoverButton";
        private const double MinRepaintIntervalSec = 1.0 / 60.0;

        private static bool _enabled;
        private static bool _pointerInsideProject;
        private static double _lastRepaintTime;
        private static Vector2 _lastPointerPos;
        private static Texture _searchIcon;
        private static GUIStyle _buttonStyle;
        private static readonly GUIContent _buttonContent = new GUIContent();
        private static readonly HashSet<int> _hookedWindowIds = new HashSet<int>();

        static ProjectViewHoverSearch()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
                return;

            _enabled = EditorPrefs.GetBool(PrefKey, true);
            EditorApplication.projectWindowItemOnGUI -= OnProjectWindowItemGUI;
            EditorApplication.projectWindowItemOnGUI += OnProjectWindowItemGUI;
            EditorApplication.delayCall += HookAllOpenProjectBrowsers;
        }

        internal static bool Enabled
        {
            get => _enabled;
            set
            {
                if (_enabled == value)
                    return;

                _enabled = value;
                _pointerInsideProject = false;
                EditorPrefs.SetBool(PrefKey, value);
                if (value)
                    HookAllOpenProjectBrowsers();
                EditorApplication.RepaintProjectWindow();
            }
        }

        private static void HookAllOpenProjectBrowsers()
        {
            if (!_enabled)
                return;

            Type pbType = typeof(Editor).Assembly.GetType("UnityEditor.ProjectBrowser");
            if (pbType == null)
                return;

            Object[] windows = Resources.FindObjectsOfTypeAll(pbType);
            for (int i = 0; i < windows.Length; i++)
            {
                if (windows[i] is EditorWindow win)
                    EnsureWindowHooked(win);
            }
        }

        private static void EnsureWindowHooked(EditorWindow win)
        {
            if (win == null)
                return;

            int id = win.GetInstanceID();
            if (!_hookedWindowIds.Add(id))
                return;

            win.wantsMouseMove = true;

            VisualElement root = win.rootVisualElement;
            VisualElement host = root != null ? (root.parent ?? root) : null;
            if (host == null)
            {
                _hookedWindowIds.Remove(id);
                return;
            }

            // Register on the panel root (parent of DockArea IMGUIContainer) with TrickleDown, because
            // IMGUI windows set rootVisualElement.pickingMode = Ignore and never receive pointer events directly.
            host.RegisterCallback<PointerMoveEvent>(evt =>
            {
                if (!_enabled || win == null || EditorWindow.mouseOverWindow != win)
                    return;

                _pointerInsideProject = true;
                Vector2 pos = evt.position;
                if ((pos - _lastPointerPos).sqrMagnitude < 1f)
                    return;

                double now = EditorApplication.timeSinceStartup;
                if (now - _lastRepaintTime < MinRepaintIntervalSec)
                    return;

                _lastPointerPos = pos;
                _lastRepaintTime = now;
                win.Repaint();
            }, TrickleDown.TrickleDown);

            host.RegisterCallback<PointerLeaveEvent>(_ =>
            {
                if (win == null)
                    return;

                _pointerInsideProject = false;
                if (_enabled)
                    win.Repaint();
            }, TrickleDown.TrickleDown);
        }

        private static void OnProjectWindowItemGUI(string guid, Rect selectionRect)
        {
            if (!_enabled || string.IsNullOrEmpty(guid))
                return;

            EditorWindow over = EditorWindow.mouseOverWindow;
            if (over != null && over.GetType().Name == "ProjectBrowser")
                EnsureWindowHooked(over);

            Event evt = Event.current;
            if (evt == null)
                return;

            // Hide immediately if pointer left the Project window (prevents a stale icon lingering at the edge).
            if (!_pointerInsideProject && (over == null || over.GetType().Name != "ProjectBrowser"))
                return;

            if (!selectionRect.Contains(evt.mousePosition))
                return;

            // Only query AssetDatabase for the single hovered item — zero cost on all other visible rows.
            string assetPath = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(assetPath) || AssetDatabase.IsValidFolder(assetPath))
                return;

            bool isGridTile = selectionRect.height > 20f;
            Rect buttonRect = isGridTile
                ? new Rect(selectionRect.xMax - 20f, selectionRect.y + 2f, 18f, 18f)
                : new Rect(selectionRect.xMax - 20f, selectionRect.y + (selectionRect.height - 16f) * 0.5f, 18f, 16f);

            bool isButtonHover = buttonRect.Contains(evt.mousePosition);

            if (evt.type == EventType.MouseDown && evt.button == 0 && isButtonHover)
            {
                evt.Use();
                string capturedPath = assetPath;
                // Defer outside ProjectBrowser.OnGUI so GetWindow / progress bars never disturb its IMGUI stack.
                EditorApplication.delayCall += () =>
                {
                    Object asset = AssetDatabase.LoadMainAssetAtPath(capturedPath);
                    if (asset != null)
                        QuickReferenceFinder.SearchAssetInWindow(asset);
                };
                return;
            }

            if ((evt.type == EventType.ContextClick || (evt.type == EventType.MouseDown && evt.button == 1)) && isButtonHover)
            {
                evt.Use();
                var menu = new GenericMenu();
                menu.AddItem(new GUIContent("Hide Hover Search Button"), false, () => Enabled = false);
                menu.AddSeparator(string.Empty);
                menu.AddItem(new GUIContent("Open Quick Reference Finder"), false, QuickReferenceFinder.ShowWindow);
                menu.ShowAsContext();
                return;
            }

            if (evt.type != EventType.Repaint)
                return;

            EnsureResources();

            // Draw subtle pill background (stronger on grid thumbnails or direct button hover so icon stays legible).
            Color bgColor;
            if (isButtonHover)
            {
                bgColor = EditorGUIUtility.isProSkin
                    ? new Color(0.24f, 0.45f, 0.72f, 0.92f)
                    : new Color(0.22f, 0.48f, 0.88f, 0.85f);
            }
            else if (isGridTile)
            {
                bgColor = EditorGUIUtility.isProSkin
                    ? new Color(0.12f, 0.12f, 0.12f, 0.72f)
                    : new Color(0.92f, 0.92f, 0.92f, 0.82f);
            }
            else
            {
                bgColor = EditorGUIUtility.isProSkin
                    ? new Color(0.18f, 0.18f, 0.18f, 0.65f)
                    : new Color(0.84f, 0.84f, 0.84f, 0.75f);
            }

            EditorGUI.DrawRect(buttonRect, bgColor);

            if (_searchIcon != null)
            {
                Rect iconRect = new Rect(
                    buttonRect.x + (buttonRect.width - 13f) * 0.5f,
                    buttonRect.y + (buttonRect.height - 13f) * 0.5f,
                    13f,
                    13f);
                GUI.DrawTexture(iconRect, _searchIcon, ScaleMode.ScaleToFit);
            }
            else
            {
                _buttonContent.text = "\u2315";
                _buttonContent.tooltip = null;
                GUI.Label(buttonRect, _buttonContent, _buttonStyle);
            }

            if (isButtonHover)
            {
                _buttonContent.text = string.Empty;
                _buttonContent.tooltip = "Find References In Project (Quick)\nRight-click to hide";
                GUI.Label(buttonRect, _buttonContent, GUIStyle.none);
            }
        }

        private static void EnsureResources()
        {
            if (_searchIcon == null)
                _searchIcon = EditorGUIUtility.IconContent("Search Icon")?.image;

            if (_buttonStyle == null)
            {
                _buttonStyle = new GUIStyle(EditorStyles.miniLabel)
                {
                    alignment = TextAnchor.MiddleCenter,
                    padding = new RectOffset(0, 0, 0, 0),
                };
            }
        }
    }
}
