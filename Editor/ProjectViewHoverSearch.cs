using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Bears
{
    /// <summary>
    /// Draws a quick reference-search icon button when hovering assets in the Unity Project window.
    /// Toggleable from the Quick Reference Finder window and persisted in EditorPrefs.
    /// </summary>
    [InitializeOnLoad]
    internal static class ProjectViewHoverSearch
    {
        private const string PrefKey = "QRF_ProjectHoverButton";

        private static bool _enabled;
        private static string _hoveredGuid;
        private static Texture _searchIcon;
        private static GUIStyle _buttonStyle;
        private static readonly GUIContent _buttonContent = new GUIContent();

        static ProjectViewHoverSearch()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess())
                return;

            _enabled = EditorPrefs.GetBool(PrefKey, true);
            EditorApplication.projectWindowItemOnGUI -= OnProjectWindowItemGUI;
            EditorApplication.projectWindowItemOnGUI += OnProjectWindowItemGUI;
        }

        internal static bool Enabled
        {
            get => _enabled;
            set
            {
                if (_enabled == value)
                    return;

                _enabled = value;
                _hoveredGuid = null;
                EditorPrefs.SetBool(PrefKey, value);
                EditorApplication.RepaintProjectWindow();
            }
        }

        private static void OnProjectWindowItemGUI(string guid, Rect selectionRect)
        {
            if (!_enabled || string.IsNullOrEmpty(guid))
                return;

            Event evt = Event.current;
            if (evt == null)
                return;

            bool isMouseInside = selectionRect.Contains(evt.mousePosition);

            // Track hover transitions so the button appears/disappears immediately as the cursor moves.
            if (evt.type == EventType.MouseMove)
            {
                if (isMouseInside && _hoveredGuid != guid)
                {
                    _hoveredGuid = guid;
                    EditorApplication.RepaintProjectWindow();
                }
                else if (!isMouseInside && _hoveredGuid == guid)
                {
                    _hoveredGuid = null;
                    EditorApplication.RepaintProjectWindow();
                }
                return;
            }

            if (!isMouseInside)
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
                _buttonContent.tooltip = "Find References In Project (Quick)";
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
