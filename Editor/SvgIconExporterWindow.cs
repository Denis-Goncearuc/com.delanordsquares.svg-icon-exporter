using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DelanordSquares.SvgIconExporter.Iconify;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace DelanordSquares.SvgIconExporter
{
    /// <summary>
    ///     Browses the Iconify catalog (https://iconify.design, 200k+ icons across many licensed sets, served by
    ///     the public api.iconify.design API) and exports icons as PNG sprites.
    ///     Left: icon sets (plus Favorites and Recent) and a paged thumbnail grid; Ctrl/Shift-click selects several.
    ///     Right: a preview, the export bar and the Inspector of the current <see cref="SvgIconStyle"/>, which holds
    ///     every look and output setting (and is drawn by its Sasquatch layout when Sasquatch is installed).
    /// </summary>
    public class SvgIconExporterWindow : EditorWindow
    {
        private const int GridColumns = 8;
        private const int PageSize = 64;
        private const int ThumbSize = 32;
        private const int RecentLimit = 48;
        private const string FavoritesPrefix = "★favorites";
        private const string RecentPrefix = "⟲recent";
        private const string StylePrefKey = "DelanordSquares.SvgIconExporter.Style";
        private const string FavoritesPrefKey = "DelanordSquares.SvgIconExporter.Favorites";
        private const string RecentPrefKey = "DelanordSquares.SvgIconExporter.Recent";

        // ---- state kept across domain reloads
        [SerializeField] private SvgIconStyle _style;
        [SerializeField] private string _selectedPrefix; // null = all sets
        [SerializeField] private string _packageFilter = "";
        [SerializeField] private string _iconQuery = "";
        [SerializeField] private int _pageIndex;
        [SerializeField] private List<string> _selectedIds = new();
        [SerializeField] private string _primaryId;
        [SerializeField] private string _outputName = "";
        [SerializeField] private float _leftPanelWidth = 380f;

        // ---- icon sets
        private List<IconifyCollectionMeta> _allCollections;
        private readonly Dictionary<string, IconifyCollectionMeta> _collectionsByPrefix = new();
        private bool _collectionsLoading;
        private string _collectionsError;
        private Vector2 _packageScroll;

        // ---- current page
        private int _pageTotal;
        private string[] _pageIconIds = Array.Empty<string>();
        private bool _pageLoading;
        private string _pageError;
        private Vector2 _gridScroll;
        private int _requestId; // answers of older requests are dropped

        // ---- in-memory caches (cleared on reload)
        private readonly Dictionary<string, string[]> _prefixNamesCache = new();
        private readonly Dictionary<string, string> _svgTextCache = new();
        private readonly Dictionary<string, Texture2D> _thumbCache = new();

        // ---- preview
        private Texture2D _previewTex;
        private Texture2D _checkerTex;
        private string _previewKey;
        private string _previewError;

        // ---- UI
        private VisualElement _styleHost;
        private IMGUIContainer _rightHeader;
        private GUIStyle _thumbStyle;

        [MenuItem("Tools/SVG Icon Exporter")]
        private static void Open()
        {
            var win = GetWindow<SvgIconExporterWindow>("SVG Icon Exporter");
            win.minSize = new Vector2(760, 560);
        }

        private void OnEnable()
        {
            if (_style == null) _style = LoadOrCreateStyle();
            LoadCollections(false);
            if (!string.IsNullOrEmpty(_selectedPrefix) || !string.IsNullOrWhiteSpace(_iconQuery)) LoadPage(false);
        }

        private void OnDisable()
        {
            if (_previewTex != null) DestroyImmediate(_previewTex);
            if (_checkerTex != null) DestroyImmediate(_checkerTex);
            foreach (var tex in _thumbCache.Values)
                if (tex != null) DestroyImmediate(tex);
            _thumbCache.Clear();
        }

        // ================================================================ layout

        private void CreateGUI()
        {
            var split = new TwoPaneSplitView(0, Mathf.Max(260f, _leftPanelWidth), TwoPaneSplitViewOrientation.Horizontal);
            rootVisualElement.Add(split);

            var left = new IMGUIContainer(DrawSearchPanel) { style = { flexGrow = 1, minWidth = 260 } };
            left.RegisterCallback<GeometryChangedEvent>(e => _leftPanelWidth = e.newRect.width);
            split.Add(left);

            var right = new VisualElement { style = { flexGrow = 1, minWidth = 380 } };
            _rightHeader = new IMGUIContainer(DrawRightHeader);
            right.Add(_rightHeader);
            var scroll = new ScrollView(ScrollViewMode.Vertical) { style = { flexGrow = 1 } };
            _styleHost = new VisualElement { style = { paddingLeft = 4, paddingRight = 4 } };
            scroll.Add(_styleHost);
            right.Add(scroll);
            split.Add(right);

            RebuildStyleInspector();
        }

        private void RebuildStyleInspector()
        {
            if (_styleHost == null) return;
            _styleHost.Clear();
            if (_style == null) return;

            var so = new SerializedObject(_style);
            var inspector = new InspectorElement(so);
            _styleHost.Add(inspector);
            // The preview reads the style every repaint; just tell it when something changed.
            _styleHost.TrackSerializedObjectValue(so, _ => _rightHeader?.MarkDirtyRepaint());
        }

        private void SetStyle(SvgIconStyle style)
        {
            _style = style;
            if (style != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(style, out string guid, out long _))
                EditorPrefs.SetString(StylePrefKey, guid);
            RebuildStyleInspector();
        }

        private static SvgIconStyle LoadOrCreateStyle()
        {
            string guid = EditorPrefs.GetString(StylePrefKey, "");
            var style = string.IsNullOrEmpty(guid) ? null : AssetDatabase.LoadAssetAtPath<SvgIconStyle>(AssetDatabase.GUIDToAssetPath(guid));
            if (style != null) return style;

            string found = AssetDatabase.FindAssets("t:" + nameof(SvgIconStyle)).FirstOrDefault();
            if (found != null) return AssetDatabase.LoadAssetAtPath<SvgIconStyle>(AssetDatabase.GUIDToAssetPath(found));

            return SvgIconExporterSetup.CreateSvgIconStyle();
        }

        // ================================================================ icon sets

        private void LoadCollections(bool refresh)
        {
            _collectionsLoading = true;
            _collectionsError = null;
            IconifyApi.GetCollections(
                list =>
                {
                    _collectionsLoading = false;
                    _allCollections = list;
                    _collectionsByPrefix.Clear();
                    foreach (var c in list) _collectionsByPrefix[c.Prefix] = c;
                    Repaint();
                },
                error =>
                {
                    _collectionsLoading = false;
                    _collectionsError = error;
                    Repaint();
                },
                refresh);
        }

        private void SelectPackage(string prefix)
        {
            _selectedPrefix = prefix;
            LoadPage(true);
        }

        private static bool IsLocalList(string prefix) => prefix == FavoritesPrefix || prefix == RecentPrefix;

        // ================================================================ paging

        private void LoadPage(bool resetToFirstPage)
        {
            if (resetToFirstPage) _pageIndex = 0;
            _pageError = null;
            int request = ++_requestId;

            if (IsLocalList(_selectedPrefix))
            {
                var ids = (_selectedPrefix == FavoritesPrefix ? Favorites : Recent).AsEnumerable();
                if (!string.IsNullOrWhiteSpace(_iconQuery))
                    ids = ids.Where(id => id.IndexOf(_iconQuery.Trim(), StringComparison.OrdinalIgnoreCase) >= 0);
                ApplyPage(ids.ToArray());
                if (_pageTotal == 0) _pageError = _selectedPrefix == FavoritesPrefix
                    ? "No favorites yet. Select an icon and click ☆ above its preview."
                    : "Nothing exported yet.";
                return;
            }

            if (string.IsNullOrWhiteSpace(_iconQuery))
            {
                if (string.IsNullOrEmpty(_selectedPrefix))
                {
                    _pageIconIds = Array.Empty<string>();
                    _pageTotal = 0;
                    _pageError = "Select an icon set, or type a search to look across all of them.";
                    Repaint();
                    return;
                }
                LoadPageFromCollectionBrowse(request);
            }
            else
            {
                LoadPageFromSearch(request);
            }
        }

        private void LoadPageFromCollectionBrowse(int request)
        {
            string prefix = _selectedPrefix;
            if (_prefixNamesCache.TryGetValue(prefix, out var cachedNames))
            {
                ApplyPage(cachedNames.Select(n => $"{prefix}:{n}").ToArray());
                return;
            }

            _pageLoading = true;
            IconifyApi.GetCollectionIconNames(prefix,
                names =>
                {
                    _prefixNamesCache[prefix] = names;
                    if (request != _requestId) return;
                    _pageLoading = false;
                    ApplyPage(names.Select(n => $"{prefix}:{n}").ToArray());
                },
                error =>
                {
                    if (request != _requestId) return;
                    _pageLoading = false;
                    _pageError = error;
                    Repaint();
                });
        }

        private void ApplyPage(string[] allIds)
        {
            _pageTotal = allIds.Length;
            _pageIndex = Mathf.Clamp(_pageIndex, 0, Mathf.Max(0, TotalPages - 1));
            _pageIconIds = allIds.Skip(_pageIndex * PageSize).Take(PageSize).ToArray();
            FetchSvgs(_pageIconIds);
        }

        private void LoadPageFromSearch(int request)
        {
            _pageLoading = true;
            IconifyApi.Search(_iconQuery, _selectedPrefix, PageSize, _pageIndex * PageSize,
                result =>
                {
                    if (request != _requestId) return;
                    _pageLoading = false;
                    _pageIconIds = result.IconIds;
                    _pageTotal = result.Total;
                    FetchSvgs(_pageIconIds);
                },
                error =>
                {
                    if (request != _requestId) return;
                    _pageLoading = false;
                    _pageError = error;
                    Repaint();
                });
        }

        /// <summary>Downloads the SVGs of these icons (one request per icon set) and renders their thumbnails.</summary>
        private void FetchSvgs(IEnumerable<string> iconIds)
        {
            foreach (var group in iconIds.Where(id => !_svgTextCache.ContainsKey(id)).GroupBy(PrefixOf))
            {
                var names = group.Select(NameOf).ToArray();
                IconifyApi.FetchIconsBulk(group.Key, names,
                    svgById =>
                    {
                        foreach (var kv in svgById) _svgTextCache[kv.Key] = kv.Value;
                        RenderThumbs();
                        Repaint();
                        _rightHeader?.MarkDirtyRepaint();
                    },
                    error =>
                    {
                        _pageError = error;
                        Repaint();
                    });
            }

            RenderThumbs();
            Repaint();
        }

        private void RenderThumbs()
        {
            foreach (var iconId in _pageIconIds)
            {
                if (_thumbCache.ContainsKey(iconId)) continue;
                if (!_svgTextCache.TryGetValue(iconId, out var svgText)) continue;
                try
                {
                    _thumbCache[iconId] = SvgIconRasterizer.Render(svgText, ThumbnailOptions(), ThumbSize);
                }
                catch
                {
                    _thumbCache[iconId] = null; // malformed for this parser: no thumbnail, don't retry
                }
            }
        }

        // Thumbnails show each icon in its own colours, independent of the style, so a page doesn't
        // re-render on every style tweak and full-colour sets keep their colours.
        private static SvgIconRasterizer.Options ThumbnailOptions() => new()
        {
            Padding = 0.08f,
            CurrentColorFallback = EditorGUIUtility.isProSkin ? Color.white : Color.black,
        };

        private int TotalPages => Mathf.Max(1, Mathf.CeilToInt(_pageTotal / (float)PageSize));

        private static string PrefixOf(string iconId)
        {
            int sep = iconId.IndexOf(':');
            return sep >= 0 ? iconId[..sep] : iconId;
        }

        private static string NameOf(string iconId) => iconId[(iconId.IndexOf(':') + 1)..];

        private static string FileNameFor(string iconId)
        {
            string name = NameOf(iconId);
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name;
        }

        // ================================================================ selection

        private void ClickIcon(string iconId, int indexOnPage)
        {
            var e = Event.current;
            bool toggle = e != null && (e.control || e.command);
            bool range = e != null && e.shift && _primaryId != null;

            if (range)
            {
                int from = Array.IndexOf(_pageIconIds, _primaryId);
                if (from < 0) from = indexOnPage;
                for (int i = Mathf.Min(from, indexOnPage); i <= Mathf.Max(from, indexOnPage); i++)
                    if (!_selectedIds.Contains(_pageIconIds[i])) _selectedIds.Add(_pageIconIds[i]);
            }
            else if (toggle)
            {
                if (!_selectedIds.Remove(iconId)) _selectedIds.Add(iconId);
            }
            else
            {
                _selectedIds.Clear();
                _selectedIds.Add(iconId);
            }

            _primaryId = _selectedIds.Contains(iconId) ? iconId : _selectedIds.LastOrDefault();
            _outputName = _primaryId != null ? FileNameFor(_primaryId) : "";
            _previewKey = null;
            _rightHeader?.MarkDirtyRepaint();
        }

        // ================================================================ favorites / recent

        private static List<string> ReadList(string key) =>
            EditorPrefs.GetString(key, "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).ToList();

        private static void WriteList(string key, IEnumerable<string> ids) => EditorPrefs.SetString(key, string.Join(";", ids));

        private static List<string> Favorites => ReadList(FavoritesPrefKey);
        private static List<string> Recent => ReadList(RecentPrefKey);

        private void ToggleFavorite(string iconId)
        {
            var list = Favorites;
            if (!list.Remove(iconId)) list.Insert(0, iconId);
            WriteList(FavoritesPrefKey, list);
            if (_selectedPrefix == FavoritesPrefix) LoadPage(false);
        }

        private static void AddRecent(IEnumerable<string> iconIds)
        {
            var list = Recent;
            foreach (var id in iconIds)
            {
                list.Remove(id);
                list.Insert(0, id);
            }
            WriteList(RecentPrefKey, list.Take(RecentLimit));
        }

        // ================================================================ left panel (IMGUI)

        private void DrawSearchPanel()
        {
            DrawPackagesPanel();
            EditorGUILayout.Space();
            DrawIconsPanel();
        }

        private void DrawPackagesPanel()
        {
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("Icon sets", EditorStyles.boldLabel);
            if (GUILayout.Button(new GUIContent("↻", "Download the icon-set list again (it is cached for a week)."), EditorStyles.miniButton, GUILayout.Width(24)))
                LoadCollections(true);
            EditorGUILayout.EndHorizontal();
            _packageFilter = EditorGUILayout.TextField(_packageFilter, EditorStyles.toolbarSearchField);

            if (_collectionsLoading)
                EditorGUILayout.HelpBox("Loading icon sets...", MessageType.None);
            else if (!string.IsNullOrEmpty(_collectionsError))
                EditorGUILayout.HelpBox(_collectionsError, MessageType.Error);

            _packageScroll = EditorGUILayout.BeginScrollView(_packageScroll, "box", GUILayout.Height(170));
            PackageRow(null, "All icon sets");
            PackageRow(FavoritesPrefix, $"★ Favorites ({Favorites.Count})");
            PackageRow(RecentPrefix, $"⟲ Recently exported ({Recent.Count})");

            if (_allCollections != null)
            {
                foreach (var c in _allCollections)
                {
                    if (!string.IsNullOrEmpty(_packageFilter) &&
                        c.Name.IndexOf(_packageFilter, StringComparison.OrdinalIgnoreCase) < 0 &&
                        c.Prefix.IndexOf(_packageFilter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    PackageRow(c.Prefix, $"{c.Name} ({c.Total})");
                }
            }
            EditorGUILayout.EndScrollView();
        }

        private void PackageRow(string prefix, string label)
        {
            bool selected = prefix == _selectedPrefix;
            if (GUILayout.Toggle(selected, label, selected ? EditorStyles.miniButtonMid : EditorStyles.label) && !selected)
                SelectPackage(prefix);
        }

        private void DrawIconsPanel()
        {
            EditorGUILayout.LabelField("Icons", EditorStyles.boldLabel);

            GUI.SetNextControlName("IconifyQueryField");
            EditorGUILayout.BeginHorizontal();
            _iconQuery = EditorGUILayout.TextField(_iconQuery, EditorStyles.toolbarSearchField);
            bool searchClicked = GUILayout.Button("Search", GUILayout.Width(60));
            EditorGUILayout.EndHorizontal();

            bool enterPressed = Event.current.type == EventType.KeyDown &&
                                (Event.current.keyCode == KeyCode.Return || Event.current.keyCode == KeyCode.KeypadEnter) &&
                                GUI.GetNameOfFocusedControl() == "IconifyQueryField";
            if (searchClicked || enterPressed)
            {
                LoadPage(true);
                if (enterPressed) Event.current.Use();
            }

            DrawIconGrid();

            if (_primaryId != null && _collectionsByPrefix.TryGetValue(PrefixOf(_primaryId), out var info))
            {
                EditorGUILayout.LabelField($"{info.Name} by {info.AuthorName}, {info.LicenseTitle}", EditorStyles.wordWrappedMiniLabel);
            }
        }

        private void DrawIconGrid()
        {
            EditorGUILayout.LabelField(
                _pageTotal > 0 ? $"Page {_pageIndex + 1} / {TotalPages}, {_pageTotal} icon(s). Ctrl/Shift-click selects several." : " ",
                EditorStyles.miniLabel);

            _gridScroll = EditorGUILayout.BeginScrollView(_gridScroll, "box", GUILayout.ExpandHeight(true));

            if (_pageLoading)
                EditorGUILayout.HelpBox("Loading...", MessageType.None);
            else if (!string.IsNullOrEmpty(_pageError))
                EditorGUILayout.HelpBox(_pageError, MessageType.Info);
            else
            {
                _thumbStyle ??= new GUIStyle(GUI.skin.button) { padding = new RectOffset(4, 4, 4, 4) };
                var selectedColor = EditorGUIUtility.isProSkin ? new Color(0.24f, 0.48f, 0.9f, 0.6f) : new Color(0.24f, 0.48f, 0.9f, 0.4f);
                int rows = Mathf.CeilToInt(_pageIconIds.Length / (float)GridColumns);
                for (int row = 0; row < rows; row++)
                {
                    EditorGUILayout.BeginHorizontal();
                    for (int col = 0; col < GridColumns; col++)
                    {
                        int idx = row * GridColumns + col;
                        if (idx >= _pageIconIds.Length) break;

                        string iconId = _pageIconIds[idx];
                        var content = _thumbCache.TryGetValue(iconId, out var tex) && tex != null
                            ? new GUIContent(tex, iconId)
                            : new GUIContent(_svgTextCache.ContainsKey(iconId) ? "?" : "…", iconId);

                        var rect = GUILayoutUtility.GetRect(ThumbSize + 10, ThumbSize + 10, GUILayout.Width(ThumbSize + 10), GUILayout.Height(ThumbSize + 10));
                        if (_selectedIds.Contains(iconId) && Event.current.type == EventType.Repaint)
                            EditorGUI.DrawRect(rect, selectedColor);
                        if (GUI.Button(rect, content, _thumbStyle))
                            ClickIcon(iconId, idx);
                    }
                    EditorGUILayout.EndHorizontal();
                }
            }
            EditorGUILayout.EndScrollView();

            EditorGUILayout.BeginHorizontal();
            using (new EditorGUI.DisabledScope(_pageIndex <= 0 || _pageLoading))
            {
                if (GUILayout.Button("< Prev"))
                {
                    _pageIndex--;
                    LoadPage(false);
                }
            }
            GUILayout.FlexibleSpace();
            if (_selectedIds.Count > 1 && GUILayout.Button($"Clear selection ({_selectedIds.Count})", EditorStyles.miniButton))
            {
                _selectedIds.Clear();
                if (_primaryId != null) _selectedIds.Add(_primaryId);
                _rightHeader?.MarkDirtyRepaint();
            }
            GUILayout.FlexibleSpace();
            using (new EditorGUI.DisabledScope((_pageIndex + 1) * PageSize >= _pageTotal || _pageLoading))
            {
                if (GUILayout.Button("Next >"))
                {
                    _pageIndex++;
                    LoadPage(false);
                }
            }
            EditorGUILayout.EndHorizontal();
        }

        // ================================================================ right panel header (IMGUI)

        private void DrawRightHeader()
        {
            EditorGUILayout.Space(2);
            EditorGUILayout.BeginHorizontal();
            EditorGUI.BeginChangeCheck();
            var picked = (SvgIconStyle)EditorGUILayout.ObjectField("Style", _style, typeof(SvgIconStyle), false);
            if (EditorGUI.EndChangeCheck() && picked != null) SetStyle(picked);
            if (GUILayout.Button(new GUIContent("New", "Create a new style, starting from a copy of this one."), EditorStyles.miniButton, GUILayout.Width(42)))
                NewStyle();
            EditorGUILayout.EndHorizontal();

            if (_style == null)
            {
                EditorGUILayout.HelpBox("Pick or create a style.", MessageType.Info);
                return;
            }

            if (_primaryId == null)
            {
                EditorGUILayout.HelpBox("Pick an icon set (or search across all of them) and select an icon on the left.", MessageType.Info);
                return;
            }

            EditorGUILayout.BeginHorizontal();

            // preview
            EditorGUILayout.BeginVertical(GUILayout.Width(200));
            EditorGUILayout.BeginHorizontal();
            bool favorite = Favorites.Contains(_primaryId);
            if (GUILayout.Button(new GUIContent(favorite ? "★" : "☆", favorite ? "Remove from favorites" : "Add to favorites"), EditorStyles.label, GUILayout.Width(16)))
                ToggleFavorite(_primaryId);
            EditorGUILayout.LabelField(_primaryId, EditorStyles.boldLabel);
            EditorGUILayout.EndHorizontal();
            var previewRect = GUILayoutUtility.GetRect(192, 192, GUILayout.ExpandWidth(false));
            DrawPreview(previewRect);
            if (!string.IsNullOrEmpty(_previewError))
                EditorGUILayout.HelpBox(_previewError, MessageType.Error);
            EditorGUILayout.EndVertical();

            // export
            EditorGUILayout.BeginVertical();
            EditorGUILayout.LabelField("Export", EditorStyles.boldLabel);
            EditorGUILayout.LabelField($"{_style.Pixels}x{_style.Pixels} PNG sprite to {_style.outputFolder}", EditorStyles.wordWrappedMiniLabel);

            int count = _selectedIds.Count;
            int missing = _selectedIds.Count(id => !_svgTextCache.ContainsKey(id));
            if (count <= 1)
                _outputName = EditorGUILayout.TextField("File name", _outputName);
            else
                EditorGUILayout.LabelField($"{count} icons selected; each is named after its icon.", EditorStyles.wordWrappedMiniLabel);

            if (missing > 0)
                EditorGUILayout.HelpBox($"{missing} selected icon(s) are still loading.", MessageType.None);

            using (new EditorGUI.DisabledScope(missing > 0 || (count <= 1 && string.IsNullOrWhiteSpace(_outputName))))
            {
                if (GUILayout.Button(count > 1 ? $"Export {count} PNG sprites" : "Export PNG sprite", GUILayout.Height(28)))
                    ExportSelection();
            }

            if (GUILayout.Button(new GUIContent("Re-export icons of this style", "Redo every PNG exported with this style, in place, with its current settings."), EditorStyles.miniButton))
                _style.ReexportIcons();

            EditorGUILayout.EndVertical();
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.Space(4);
        }

        private void NewStyle()
        {
            string folder = _style != null ? Path.GetDirectoryName(AssetDatabase.GetAssetPath(_style))!.Replace('\\', '/') : SvgIconExporterSetup.SettingsFolder;
            string path = EditorUtility.SaveFilePanelInProject("New icon style", "SvgIconStyle", "asset", "Save the new style", folder);
            if (string.IsNullOrEmpty(path)) return;

            var style = CreateInstance<SvgIconStyle>();
            if (_style != null) EditorUtility.CopySerialized(_style, style);
            AssetDatabase.CreateAsset(style, path);
            AssetDatabase.SaveAssets();
            SetStyle(style);
        }

        private void DrawPreview(Rect rect)
        {
            EnsurePreview();
            if (_checkerTex == null) _checkerTex = MakeChecker();
            GUI.DrawTextureWithTexCoords(rect, _checkerTex, new Rect(0, 0, rect.width / 16f, rect.height / 16f));
            if (_previewTex != null)
                GUI.DrawTexture(rect, _previewTex, ScaleMode.ScaleToFit, true);
        }

        private void EnsurePreview()
        {
            if (_primaryId == null || _style == null || !_svgTextCache.TryGetValue(_primaryId, out var svgText))
            {
                if (_previewTex != null) { DestroyImmediate(_previewTex); _previewTex = null; }
                _previewKey = null;
                return;
            }

            string key = _primaryId + "|" + _style.LookKey;
            if (key == _previewKey) return;
            _previewKey = key;

            try
            {
                _previewError = null;
                if (_previewTex != null) DestroyImmediate(_previewTex);
                _previewTex = SvgIconRasterizer.Render(svgText, _style.ToOptions(SvgIconExport.CurrentColorFallback), 256);
            }
            catch (Exception e)
            {
                _previewError = e.Message;
                _previewTex = null;
            }
        }

        private static Texture2D MakeChecker()
        {
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Repeat, hideFlags = HideFlags.DontSave };
            var a = new Color(0.32f, 0.32f, 0.32f, 1f);
            var b = new Color(0.42f, 0.42f, 0.42f, 1f);
            tex.SetPixels(new[] { a, b, b, a });
            tex.Apply();
            return tex;
        }

        // ================================================================ export

        private void ExportSelection()
        {
            var jobs = _selectedIds
                .Where(id => _svgTextCache.ContainsKey(id))
                .Select(id => (id, path: SvgIconExport.AssetPathFor(_style, _selectedIds.Count <= 1 ? _outputName.Trim() : FileNameFor(id))))
                .ToList();
            if (jobs.Count == 0) return;

            var existing = jobs.Where(j => File.Exists(j.path)).ToList();
            if (existing.Count > 0)
            {
                string list = string.Join("\n", existing.Take(8).Select(j => j.path)) + (existing.Count > 8 ? "\n…" : "");
                int choice = jobs.Count == 1
                    ? (EditorUtility.DisplayDialog("SVG Icon Exporter", $"{existing[0].path} already exists. Replace it?", "Replace", "Cancel") ? 0 : 1)
                    : EditorUtility.DisplayDialogComplex("SVG Icon Exporter", $"{existing.Count} of {jobs.Count} files already exist:\n{list}",
                        "Replace them", "Cancel", "Skip them");
                if (choice == 1) return;
                if (choice == 2) jobs = jobs.Except(existing).ToList();
            }

            string last = null;
            var done = new List<string>();
            try
            {
                for (int i = 0; i < jobs.Count; i++)
                {
                    var (id, path) = jobs[i];
                    if (jobs.Count > 1 && EditorUtility.DisplayCancelableProgressBar("SVG Icon Exporter", path, i / (float)jobs.Count)) break;
                    try
                    {
                        last = SvgIconExport.Export(id, _svgTextCache[id], _style, path);
                        done.Add(id);
                    }
                    catch (Exception e)
                    {
                        Debug.LogError($"SVG Icon Exporter: export of {id} failed: {e.Message}");
                    }
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }

            if (done.Count == 0) return;
            AddRecent(done);

            var obj = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(last);
            EditorGUIUtility.PingObject(obj);
            if (done.Count == 1) Selection.activeObject = obj;

            foreach (var set in done.GroupBy(PrefixOf))
            {
                string credit = _collectionsByPrefix.TryGetValue(set.Key, out var info)
                    ? $"'{info.Name}' by {info.AuthorName} ({info.LicenseTitle}{(string.IsNullOrEmpty(info.LicenseUrl) ? "" : ", " + info.LicenseUrl)})"
                    : $"set '{set.Key}'";
                Debug.Log($"SVG Icon Exporter: exported {string.Join(", ", set.Select(NameOf))} from {credit} to {_style.outputFolder}. Credit accordingly if this ships.");
            }
        }
    }
}
