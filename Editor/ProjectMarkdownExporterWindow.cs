#if UNITY_EDITOR
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEngine;
#if UNITY_6000_2_OR_NEWER
using FolderTreeBase = UnityEditor.IMGUI.Controls.TreeView<int>;
using FolderTreeItem = UnityEditor.IMGUI.Controls.TreeViewItem<int>;
using FolderTreeState = UnityEditor.IMGUI.Controls.TreeViewState<int>;
#else
using FolderTreeBase = UnityEditor.IMGUI.Controls.TreeView;
using FolderTreeItem = UnityEditor.IMGUI.Controls.TreeViewItem;
using FolderTreeState = UnityEditor.IMGUI.Controls.TreeViewState;
#endif

namespace UnityProjectDumper.Editor
{
    public sealed class ProjectMarkdownExporterWindow : EditorWindow
    {
        [SerializeField] private ProjectMarkdownExporterSettings _settings;
        [SerializeField] private ProjectMarkdownExporterSettings _asset;
        [SerializeField] private Vector2 _scroll;
        [SerializeField] private string _lastOutputDirectory, _lastLog;
        [SerializeField] private int _profile;
        [SerializeField] private bool _advanced, _showPaths;
        [SerializeField] private string _filter = "";
        private ProjectMarkdownExporter.PreviewResult _preview;
        private UnityEditor.Editor _inspector;
        private string _previewSettings;
        private int _page;
        private bool _hierarchyDirty;
        private readonly Dictionary<ProjectMarkdownExportGroup, FolderTree> _trees = new Dictionary<ProjectMarkdownExportGroup, FolderTree>();
        private List<string> _filteredPaths;
        private sealed class FolderTree : FolderTreeBase
        {
            private sealed class Node : FolderTreeItem
            {
                public string Path;
                public bool Included;
                public int DirectCount, TotalCount;
                public long DirectBytes;
                public bool Mixed;
                public int Count;
                public long Bytes;
                public Node(int id, int depth, string name, string path) : base(id, depth, name) { Path = path; }
            }
            private readonly Dictionary<string, Node> _nodes = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
            private readonly Action<string, bool> _toggle;
            private readonly ProjectMarkdownExportGroup _group;
            public int Count => _root.Count;
            public long Bytes => _root.Bytes;
            private int _nextId = 1;
            private Node _root;
            public FolderTree(ProjectMarkdownExportGroup group, ProjectMarkdownExporter.PreviewGroup preview, Action<string, bool> toggle) : base(new FolderTreeState())
            {
                _group = group; _toggle = toggle;
                rowHeight = 21; showBorder = true; showAlternatingRowBackgrounds = true;
                _root = new Node(0, -1, "Root", "");
                foreach (var path in group.RootFolders) GetNode(path);
                foreach (var path in group.ExcludedFolders ?? new List<string>()) GetNode(path);
                if (preview != null)
                    foreach (var pair in preview.PathBytes)
                    {
                        string path = System.IO.Path.GetDirectoryName(pair.Key).Replace('\\', '/');
                        if (string.IsNullOrEmpty(path)) continue;
                        var node = GetNode(path); node.DirectCount++; node.DirectBytes += pair.Value;
                    }
                UpdateCounts(); Reload();
            }
            public void RefreshSelected(ProjectMarkdownExporter.PreviewGroup preview)
            {
                if (preview == null) return;
                foreach (var node in _nodes.Values)
                    if (node.Included) { node.DirectCount = 0; node.DirectBytes = 0; }
                foreach (var pair in preview.PathBytes)
                {
                    var path = System.IO.Path.GetDirectoryName(pair.Key).Replace('\\', '/');
                    if (string.IsNullOrEmpty(path)) continue;
                    var node = GetNode(path); node.DirectCount++; node.DirectBytes += pair.Value;
                }
                UpdateCounts(); Reload();
            }
            public void UpdateCounts()
            {
                var includes = new HashSet<string>(_group.RootFolders, StringComparer.OrdinalIgnoreCase);
                var excludes = new HashSet<string>(_group.ExcludedFolders ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
                UpdateNode(_root, !_group.ExplicitFolderSelection && includes.Count == 0, includes, excludes);
            }
            private static void UpdateNode(Node node, bool inherited, HashSet<string> includes, HashSet<string> excludes)
            {
                bool on = excludes.Contains(node.Path) ? false : includes.Contains(node.Path) ? true : inherited;
                node.Count = on ? node.DirectCount : 0; node.Bytes = on ? node.DirectBytes : 0;
                node.TotalCount = node.DirectCount; node.Included = on; node.Mixed = false;
                if (node.children != null)
                    foreach (Node child in node.children)
                    {
                        UpdateNode(child, on, includes, excludes);
                        node.Count += child.Count; node.Bytes += child.Bytes; node.TotalCount += child.TotalCount;
                        if (child.Mixed || child.Included != on) node.Mixed = true;
                    }
            }
            private Node GetNode(string path)
            {
                if (_nodes.TryGetValue(path, out var node)) return node;
                int slash = path.LastIndexOf('/');
                var parent = slash < 0 ? _root : GetNode(path.Substring(0, slash));
                node = new Node(_nextId++, parent.depth + 1, path.Substring(slash + 1), path);
                _nodes.Add(path, node); parent.AddChild(node); return node;
            }
            protected override FolderTreeItem BuildRoot() { return _root; }
            protected override void RowGUI(RowGUIArgs args)
            {
                var node = (Node)args.item;
                var rect = args.rowRect;
                var label = rect; label.width = Mathf.Max(0, rect.width - 160);
                label.xMin += GetContentIndent(node);
                var toggleRect = new Rect(label.x, rect.y, 18, rect.height);
                bool oldMixed = EditorGUI.showMixedValue;
                EditorGUI.showMixedValue = node.Mixed;
                EditorGUI.BeginChangeCheck();
                bool selected = EditorGUI.Toggle(toggleRect, node.Included && !node.Mixed);
                if (EditorGUI.EndChangeCheck()) { _toggle(node.Path, selected); UpdateCounts(); }
                EditorGUI.showMixedValue = oldMixed;
                label.xMin += 20;
                EditorGUI.LabelField(label, new GUIContent(node.displayName, node.Path));
                EditorGUI.LabelField(new Rect(rect.xMax - 155, rect.y, 120, rect.height), node.Count + " / " + Size(node.Bytes), EditorStyles.miniLabel);

            }
        }
        private readonly HashSet<ProjectMarkdownExportGroup> _expanded = new HashSet<ProjectMarkdownExportGroup>();
        private bool _scanQueued;
        private static readonly string[] Profiles = { "Recommended", "Code only", "Full", "Custom" };

        [MenuItem("Tools/Project Dumper/Open")]
        public static void Open()
        {
            var window = GetWindow<ProjectMarkdownExporterWindow>();
            window.titleContent = new GUIContent("Project Dumper");
            window.minSize = new Vector2(560, 480);
            window.Show();
        }
        private void OnEnable() { if (_settings == null) ApplyProfile(0); QueueScan(); }
        private void OnDisable() { EditorApplication.delayCall -= AutoScan; _scanQueued = false; }
        private void QueueScan() { if (_hierarchyDirty) return; _preview = null; _trees.Clear(); _filteredPaths = null; if (_scanQueued) return; _scanQueued = true; EditorApplication.delayCall += AutoScan; }
        private void AutoScan() { _scanQueued = false; if (this == null || _settings == null || _hierarchyDirty) return; if (_settings.Groups.Any(g => g != null && g.Enabled) || _settings.ExportAssetIndex) Scan(); Repaint(); }
        private void OnDestroy() { if (_inspector != null) DestroyImmediate(_inspector); if (_settings != null) DestroyImmediate(_settings); }
        private void ReplaceSettings(ProjectMarkdownExporterSettings value)
        {
            if (_inspector != null) DestroyImmediate(_inspector);
            _inspector = null;
            if (_settings != null) DestroyImmediate(_settings);
            _expanded.Clear();
            _hierarchyDirty = false;
            _settings = value;
            _settings.hideFlags = HideFlags.HideAndDontSave;
            QueueScan();
        }
        private void ApplyProfile(int profile)
        {
            var value = ProjectMarkdownExporterSettings.CreateRuntimeDefault();
            foreach (var group in value.Groups)
                group.Enabled = profile == 2 || (profile == 1 ? group.SortOrder <= 20 : group.SortOrder <= 40);
            ReplaceSettings(value);
            foreach (var group in value.Groups.Where(g => g.Enabled)) Detect(group);
            _profile = profile;
        }
        private void OnGUI()
        {
            if (_settings == null) ApplyProfile(0);
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            EditorGUILayout.LabelField("Project Dumper", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("Choose content, scan a preview, then export. No settings asset required. Save project changes first and review dumps for secrets before sharing.", MessageType.Info);
            int profile = EditorGUILayout.Popup("Export profile", _profile, Profiles);
            if (profile != _profile) { if (profile < 3) ApplyProfile(profile); else _profile = 3; }
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Snapshot and context", EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();
            _settings.DeltaExport = EditorGUILayout.Popup("Export mode", _settings.DeltaExport ? 1 : 0, new[]{"Full Snapshot", "Incremental / Delta"}) == 1;
            if (_settings.DeltaExport) _settings.ParentSnapshotId = EditorGUILayout.DelayedTextField("Parent ID (blank = latest)", _settings.ParentSnapshotId);
            _settings.TargetedExport = EditorGUILayout.ToggleLeft("Targeted export (within selected content scope)", _settings.TargetedExport);
            if (_settings.TargetedExport)
            {
                _settings.TargetPaths = EditorGUILayout.DelayedTextField("Paths (; separated)", _settings.TargetPaths);
                _settings.IncludeAssetDependencies = EditorGUILayout.ToggleLeft("Unity asset dependencies", _settings.IncludeAssetDependencies);
                _settings.IncludeCSharpNameHints = EditorGUILayout.ToggleLeft("C# filename reference hints (heuristic)", _settings.IncludeCSharpNameHints);
                _settings.IncludeReverseDependencies = EditorGUILayout.ToggleLeft("Reverse dependencies (slower)", _settings.IncludeReverseDependencies);
                _settings.DependencyDepth = Mathf.Clamp(EditorGUILayout.DelayedIntField("Dependency depth", _settings.DependencyDepth), 0, 8);
            }
            _settings.SemanticIndexes = EditorGUILayout.ToggleLeft("Semantic indexes (+8 JSON files)", _settings.SemanticIndexes);
            _settings.CompactHierarchy = EditorGUILayout.ToggleLeft("Compact prefab/scene hierarchy instead of full YAML", _settings.CompactHierarchy);
            if (_settings.CompactHierarchy) _settings.HierarchyLimit = Mathf.Clamp(EditorGUILayout.DelayedIntField("Hierarchy row limit per asset", _settings.HierarchyLimit), 1, 20000);
            _settings.IncludeMigrationReceipts = EditorGUILayout.ToggleLeft("Include matching local migration receipts", _settings.IncludeMigrationReceipts);
            _settings.ScanSecrets = EditorGUILayout.ToggleLeft("Scan selected text for potential secrets", _settings.ScanSecrets);
            if (_settings.ScanSecrets) _settings.RedactSecrets = EditorGUILayout.ToggleLeft("Mask detected values / omit sensitive config content", _settings.RedactSecrets);
            if (EditorGUI.EndChangeCheck()) { _profile = 3; QueueScan(); }
            if (_settings.DeltaExport) EditorGUILayout.HelpBox("Requires a Full Snapshot with the same profile. Baseline is stored in Library; output is changed content + delta manifest. Preview shows scoped inventory, exact diff computed on Export.", MessageType.Info);
            if (!_settings.ScanSecrets || !_settings.RedactSecrets) EditorGUILayout.HelpBox("Sensitive source text may be exported unmasked. Review before sharing.", MessageType.Warning);
            if (GUILayout.Button("Open local snapshot folder")) { string dir = DumperSnapshots.Root(Directory.GetParent(Application.dataPath).FullName); Directory.CreateDirectory(dir); EditorUtility.RevealInFinder(dir); }
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Content to export", EditorStyles.boldLabel);
            foreach (var group in _settings.Groups.Where(g => g != null)) DrawGroup(group);
            EditorGUI.BeginChangeCheck();
            _settings.ExportOverview = EditorGUILayout.ToggleLeft("Project overview", _settings.ExportOverview);
            _settings.ExportAssetIndex = EditorGUILayout.ToggleLeft("Full asset index (includes other discovered files)", _settings.ExportAssetIndex);
            if (EditorGUI.EndChangeCheck()) { _profile = 3; QueueScan(); }
            EditorGUILayout.LabelField("Service output splitting", EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();
            if (_settings.ExportAssetIndex)
            {
                _settings.AssetIndexSplitMode = EditorGUILayout.Popup("Asset index split by", Mathf.Clamp(_settings.AssetIndexSplitMode, 1, 2) - 1, new[] { "File count", "File size (KiB)" }) + 1;
                if (_settings.AssetIndexSplitMode == 1) _settings.AssetIndexTargetCount = Mathf.Clamp(EditorGUILayout.DelayedIntField("Asset index target files", _settings.AssetIndexTargetCount), 1, 1000);
                else _settings.AssetIndexTargetKiB = Mathf.Clamp(EditorGUILayout.DelayedIntField("Asset index target KiB", _settings.AssetIndexTargetKiB), 16, 65536);
            }
            _settings.ProjectIndexTargetCount = Mathf.Clamp(EditorGUILayout.DelayedIntField("Project index target JSON files", _settings.ProjectIndexTargetCount), 1, 1000);
            if (EditorGUI.EndChangeCheck()) { _profile = 3; if (_preview != null) ProjectMarkdownExporter.RefreshServiceEstimate(_preview, _settings); }
            EditorGUILayout.HelpBox("PROJECT_CONTEXT.md includes the optional overview. JSON index parts are standalone; use all parts. Full asset index broadens discovery beyond selected groups.", MessageType.None);
            _advanced = EditorGUILayout.Foldout(_advanced, "Advanced settings / reusable profiles", true);
            if (_advanced)
            {
                _asset = (ProjectMarkdownExporterSettings)EditorGUILayout.ObjectField("Settings asset", _asset, typeof(ProjectMarkdownExporterSettings), false);
                using (new EditorGUILayout.HorizontalScope())
                {
                    using (new EditorGUI.DisabledScope(_asset == null))
                        if (GUILayout.Button("Load copy")) { ReplaceSettings(Instantiate(_asset)); _profile = 3; }
                    using (new EditorGUI.DisabledScope(_hierarchyDirty)) if (GUILayout.Button("Save as asset")) SaveProfile();
                }
                UnityEditor.Editor.CreateCachedEditor(_settings, null, ref _inspector);
                EditorGUI.BeginChangeCheck();
                _inspector.OnInspectorGUI();
                if (EditorGUI.EndChangeCheck()) { _profile = 3; QueueScan(); }
            }

            bool valid = _settings.Groups.Any(g => g != null && g.Enabled) || _settings.ExportAssetIndex;
            using (new EditorGUI.DisabledScope(!valid))
                if (GUILayout.Button(_hierarchyDirty ? "Apply Hierarchy / Refresh Preview" : "Scan / Refresh Preview", GUILayout.Height(30))) Scan(_hierarchyDirty);
            if (!valid) EditorGUILayout.HelpBox("Select at least one group or the full asset index.", MessageType.Warning);
            if (_hierarchyDirty) EditorGUILayout.HelpBox("Unapplied hierarchy changes. Apply once to refresh the export preview.", MessageType.Warning);
            else DrawPreview();
            using (new EditorGUI.DisabledScope(!valid || _preview == null || _hierarchyDirty))
                if (GUILayout.Button("Export Project Context", GUILayout.Height(36))) RunExport();
            if (!string.IsNullOrEmpty(_lastOutputDirectory) && GUILayout.Button("Open last output folder"))
                EditorUtility.RevealInFinder(_lastOutputDirectory);
            if (!string.IsNullOrEmpty(_lastLog)) EditorGUILayout.HelpBox(_lastLog, MessageType.None);
            EditorGUILayout.EndScrollView();
        }
        private void Changed() { _profile = 3; QueueScan(); }
        private static bool Under(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase);
        private void Detect(ProjectMarkdownExportGroup group)
        {
            var copy = Instantiate(_settings);
            try
            {
                int index = _settings.Groups.IndexOf(group);
                foreach (var g in copy.Groups.Where(g => g != null)) g.Enabled = false;
                var target = copy.Groups[index]; target.Enabled = true; copy.ExportAssetIndex = false; copy.TargetedExport = false; copy.DeltaExport = false;
                var defaults = ProjectMarkdownExporterSettings.CreateDefaultGroups().FirstOrDefault(g => g.OutputFileName == group.OutputFileName);
                target.RootFolders = defaults == null ? new List<string>{"Assets", "Packages", "ProjectSettings"} : new List<string>(defaults.RootFolders);
                target.ExplicitFolderSelection = false;
                target.ExcludedFolders.Clear();
                var result = ProjectMarkdownExporter.Preview(copy);
                if (result.Warnings.Count > 0) { _lastLog = string.Join("\n", result.Warnings); return; }
                // Direct parent folders preserve root-level files; overlapping roots are counted once by discovery.
                group.RootFolders = result.Groups[0].Paths.Select(p => Path.GetDirectoryName(p).Replace('\\','/')).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p).ToList();
                group.ExplicitFolderSelection = true;
                group.ExcludedFolders.Clear();
            }
            catch (Exception e) { _lastLog = e.Message; Debug.LogException(e); }
            finally { DestroyImmediate(copy); }
        }
        private void DrawGroup(ProjectMarkdownExportGroup group)
        {
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                var row = _preview?.Groups.FirstOrDefault(g => g.GroupKey == group.OutputFileName);
                using (new EditorGUILayout.HorizontalScope())
                {
                    bool enabled = EditorGUILayout.Toggle(group.Enabled, GUILayout.Width(18));
                    if (enabled != group.Enabled) { group.Enabled = enabled; if (enabled && !group.ExplicitFolderSelection) Detect(group); Changed(); }
                    bool open = EditorGUILayout.Foldout(_expanded.Contains(group), group.DisplayName, true);
                    if (open) _expanded.Add(group); else _expanded.Remove(group);
                    GUILayout.Label(!group.Enabled ? "Disabled" : _hierarchyDirty && _trees.TryGetValue(group, out var cached) ? cached.Count + " files / " + Size(cached.Bytes) : row == null ? "Scanning / refresh" : row.Count + " files / " + Size(row.SourceBytes), GUILayout.Width(150));
                }
                if (!_expanded.Contains(group)) return;
                EditorGUILayout.LabelField("Output splitting", EditorStyles.boldLabel);
                EditorGUI.BeginChangeCheck();
                group.SplitMode = EditorGUILayout.Popup("Split by", Mathf.Clamp(group.SplitMode, 0, 2), new[]{"Global default", "File count", "File size (KiB)"});
                if (group.SplitMode == 1) group.TargetFileCount = Mathf.Clamp(EditorGUILayout.DelayedIntField("Target files", group.TargetFileCount), 1, 1000);
                if (group.SplitMode == 2) group.TargetSizeKiB = Mathf.Clamp(EditorGUILayout.DelayedIntField("Target KiB", group.TargetSizeKiB), 16, 65536);
                if (EditorGUI.EndChangeCheck())
                {
                    _profile = 3;
                    if (row != null && _preview != null)
                    {
                        _preview.EstimatedFiles -= row.EstimatedParts;
                        row.EstimatedParts = ProjectMarkdownExporter.EstimateParts(group, _settings, row.Count, row.EstimatedBytes);
                        _preview.EstimatedFiles += row.EstimatedParts;
                    }
                }
                if (row != null && row.EstimatedParts > 0 && !_hierarchyDirty)
                    EditorGUILayout.LabelField("Output estimate", "~" + row.EstimatedParts + " MD / ~" + Size(row.EstimatedBytes / row.EstimatedParts) + " each");
                EditorGUILayout.HelpBox("Whole source sections are preserved in custom modes. Sizes are approximate.", MessageType.None);

                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Label("Included folders (recursive)");
                    if (GUILayout.Button("Auto-detect", GUILayout.Width(100))) { Detect(group); _trees.Remove(group); _hierarchyDirty = true; _profile = 3; }
                }
                if (group.RootFolders == null) group.RootFolders = new List<string>();
                if (!_trees.TryGetValue(group, out var tree))
                {
                    tree = new FolderTree(group, row, (path, include) =>
                    {
                        SetFolder(group, path, include);
                    });
                    _trees[group] = tree;
                }
                tree.OnGUI(GUILayoutUtility.GetRect(0, 230, GUILayout.ExpandWidth(true)));
                if (GUILayout.Button("+ Add folder"))
                {
                    string project = Path.GetFullPath(Path.Combine(Application.dataPath, "..")).Replace('\\','/').TrimEnd('/');
                    string selected = EditorUtility.OpenFolderPanel("Select project folder", Application.dataPath, "");
                    if (!string.IsNullOrEmpty(selected))
                    {
                        selected = Path.GetFullPath(selected).Replace('\\','/').TrimEnd('/');
                        string relative = Under(selected, project) && selected.Length > project.Length ? selected.Substring(project.Length + 1) : "";
                        if (!new[]{"Assets", "Packages", "ProjectSettings"}.Any(r => Under(relative,r))) EditorUtility.DisplayDialog("Invalid folder", "Select a folder inside Assets, Packages or ProjectSettings.", "OK");
                        else { SetFolder(group, relative, true); _trees.Remove(group); }

                    }
                }
                if (group.RootFolders.Count == 0) EditorGUILayout.HelpBox(group.ExplicitFolderSelection ? "No folders selected: this category exports no files." : "All supported roots (advanced profile).", MessageType.Info);
                EditorGUILayout.LabelField("Selected (cached; new folders require Apply): " + tree.Count + " files / " + Size(tree.Bytes), EditorStyles.miniLabel);
                using (new EditorGUI.DisabledScope(!_hierarchyDirty))
                    if (GUILayout.Button("Apply Hierarchy")) Scan(true);
            }
        }
        private void SetFolder(ProjectMarkdownExportGroup group, string path, bool include)
        {
            if (group.ExcludedFolders == null) group.ExcludedFolders = new List<string>();
            if (!group.ExplicitFolderSelection && group.RootFolders.Count == 0)
                group.RootFolders.AddRange(new[]{"Assets", "Packages", "ProjectSettings"});
            group.RootFolders.RemoveAll(r => Under(r, path));
            group.ExcludedFolders.RemoveAll(r => Under(r, path));
            if (include) group.RootFolders.Add(path); else group.ExcludedFolders.Add(path);
            group.ExplicitFolderSelection = true;
            _hierarchyDirty = true; _profile = 3;
        }
        private void Scan(bool preserveTrees = false)
        {
            try { EditorUtility.DisplayProgressBar("Project Dumper", "Scanning project files...", .5f); _preview = ProjectMarkdownExporter.Preview(_settings); _previewSettings = JsonUtility.ToJson(_settings); _page = 0; if (!preserveTrees) _trees.Clear(); else foreach (var pair in _trees) pair.Value.RefreshSelected(_preview.Groups.FirstOrDefault(g => g.GroupKey == pair.Key.OutputFileName)); _filteredPaths = null; _hierarchyDirty = false; }
            catch (Exception e) { _preview = null; _lastLog = e.Message; Debug.LogException(e); }
            finally { EditorUtility.ClearProgressBar(); }
        }
        private static string Size(long bytes) => bytes < 1024 ? bytes + " B" : bytes < 1048576 ? (bytes / 1024d).ToString("F1") + " KiB" : (bytes / 1048576d).ToString("F2") + " MiB";
        private void DrawPreview()
        {
            if (_preview == null) return;
            EditorGUILayout.LabelField("Export preview", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("Unique indexed files", _preview.IndexedPaths.Count.ToString());
            if (_settings.DeltaExport && GUILayout.Button("Calculate exact delta (hash disk files)"))
            {
                try { _lastLog = ProjectMarkdownExporter.ExactDeltaSummary(_settings); }
                catch (Exception e) { _lastLog = e.Message; }
                finally { EditorUtility.ClearProgressBar(); }
            }
            if (_settings.ScanSecrets && GUILayout.Button("Scan preview paths for secrets"))
            {
                try { _lastLog = ProjectMarkdownExporter.PreviewSecrets(_settings, _preview.IndexedPaths); }
                catch (Exception e) { _lastLog = e.Message; }
                finally { EditorUtility.ClearProgressBar(); }
            }
            EditorGUILayout.LabelField("Estimated output", "~" + Size(_preview.EstimatedBytes) + " / ~" + _preview.EstimatedFiles + " files");
            EditorGUILayout.HelpBox("Approximation, not a size guarantee. Generated JSON, YAML summaries, encoding and chunk boundaries affect the result. Source sizes are measured; output sizes are estimated. Refresh after project changes.", MessageType.Info);
            foreach (var group in _preview.Groups)
            {
                EditorGUILayout.LabelField(group.Name, EditorStyles.boldLabel);
                EditorGUILayout.LabelField(group.Count + " inputs / " + Size(group.SourceBytes) + " on disk", "~" + Size(group.EstimatedBytes) + " / ~" + group.EstimatedParts + " MD");
            }
            EditorGUILayout.LabelField("Project context (including optional overview)", "1 MD");
            EditorGUILayout.LabelField("Project index", _preview.IndexParts + " JSON");
            EditorGUILayout.LabelField(_settings.DeltaExport ? "PROJECT_DELTA.json" : "SNAPSHOT_INFO.json", "1 JSON");
            if (_settings.SemanticIndexes) EditorGUILayout.LabelField("Semantic indexes", "8 JSON");
            if (_settings.ScanSecrets) EditorGUILayout.LabelField("Secret scan (if findings)", "+1 JSON");
            if (_settings.ExportAssetIndex) EditorGUILayout.LabelField("Asset index", "~" + _preview.AssetParts + " MD / ~" + Size(_preview.AssetBytes));
            foreach (var warning in _preview.Warnings) EditorGUILayout.HelpBox(warning, MessageType.Warning);
            _showPaths = EditorGUILayout.Foldout(_showPaths, "Inspect included paths", true);
            if (!_showPaths) return;
            string filter = EditorGUILayout.TextField("Filter paths", _filter);
            if (filter != _filter) { _filter = filter; _page = 0; _filteredPaths = null; }
            var paths = _filteredPaths ?? (_filteredPaths = _preview.IndexedPaths.Where(p => p.IndexOf(_filter ?? "", StringComparison.OrdinalIgnoreCase) >= 0).ToList());
            int pages = Math.Max(1, (paths.Count + 49) / 50);
            _page = Mathf.Clamp(_page, 0, pages - 1);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Previous")) _page = Math.Max(0, _page - 1);
                GUILayout.Label(($"{_page + 1}/{pages} ({paths.Count} paths)"));
                if (GUILayout.Button("Next")) _page = Math.Min(pages - 1, _page + 1);
            }
            foreach (var path in paths.Skip(_page * 50).Take(50)) EditorGUILayout.SelectableLabel(path, GUILayout.Height(EditorGUIUtility.singleLineHeight));
        }
        private void SaveProfile()
        {
            string path = EditorUtility.SaveFilePanelInProject("Save export profile", "DumperProfile", "asset", "Choose a location");
            if (string.IsNullOrEmpty(path)) return;
            if (AssetDatabase.LoadMainAssetAtPath(path) != null) { EditorUtility.DisplayDialog("Profile", "Choose a new file name.", "OK"); return; }
            var copy = Instantiate(_settings); copy.hideFlags = HideFlags.None;
            AssetDatabase.CreateAsset(copy, path); AssetDatabase.SaveAssets(); _asset = copy;
        }
        private void RunExport()
        {
            if (!EditorUtility.DisplayDialog("Export context", "Export selected project content? Files may contain confidential information even with masking enabled. Preview is an estimate and project files may have changed.", "Export", "Cancel")) return;
            try
            {
                EditorUtility.DisplayProgressBar("Project Dumper", "Exporting context...", .5f);
                var result = ProjectMarkdownExporter.Export(_settings, message => Debug.Log("[Project Dumper] " + message));
                _lastOutputDirectory = result.OutputDirectory;
                long bytes = result.WrittenFiles.Select(f => new FileInfo(Path.Combine(result.OutputDirectory, f))).Where(f => f.Exists).Sum(f => f.Length);
                _lastLog = "Export complete: " + result.WrittenFiles.Count + " files, " + Size(bytes) + "\nSnapshot: " + result.SnapshotId + (_settings.DeltaExport ? "\nAdded: " + result.Added + " / Modified: " + result.Modified + " / Deleted or out of scope: " + result.Deleted + " / Moved: " + result.Moved : "") + "\n" + result.OutputDirectory;
                _preview = null;
            }
            catch (Exception e) { _lastLog = e.Message; Debug.LogException(e); }
            finally { EditorUtility.ClearProgressBar(); }
        }
    }
}
#endif
