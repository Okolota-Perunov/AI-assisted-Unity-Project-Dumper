#if UNITY_EDITOR
using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace UnityProjectDumper.Editor
{
    public sealed class ProjectMarkdownExporterWindow : EditorWindow
    {
        private const string DefaultSettingsAssetPath = "Assets/Editor/UnityProjectDumper/ProjectMarkdownExporterSettings.asset";

        [SerializeField] private ProjectMarkdownExporterSettings _settings;
        [SerializeField] private Vector2 _scroll;
        [SerializeField] private string _lastOutputDirectory;
        [SerializeField] private string _lastLog;

        [MenuItem("Tools/Project Dumper/Open")]
        public static void Open()
        {
            ProjectMarkdownExporterWindow window = GetWindow<ProjectMarkdownExporterWindow>();
            window.titleContent = new GUIContent("Markdown Exporter");
            window.minSize = new Vector2(620f, 520f);
            window.TryAutoLoadSettings();
            window.Show();
        }

        private void OnEnable()
        {
            TryAutoLoadSettings();
        }

        private void OnGUI()
        {
            _scroll = EditorGUILayout.BeginScrollView(_scroll);

            EditorGUILayout.LabelField("Unity Project Markdown Exporter", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Exports project audit context into separated Markdown files: C# sources, asset index, ScriptableObjects, prefabs/scenes YAML, packages, project settings, animation and text configs.",
                MessageType.Info);

            EditorGUILayout.Space(8f);
            DrawSettingsBlock();
            EditorGUILayout.Space(8f);
            DrawActionsBlock();
            EditorGUILayout.Space(8f);
            DrawLastResultBlock();

            EditorGUILayout.EndScrollView();
        }

        private void DrawSettingsBlock()
        {
            EditorGUILayout.LabelField("Settings", EditorStyles.boldLabel);

            using (new EditorGUILayout.HorizontalScope())
            {
                _settings = (ProjectMarkdownExporterSettings)EditorGUILayout.ObjectField(
                    "Settings Asset",
                    _settings,
                    typeof(ProjectMarkdownExporterSettings),
                    false);

                if (GUILayout.Button("Create Default", GUILayout.Width(120f)))
                    CreateDefaultSettingsAsset();
            }

            if (_settings == null)
            {
                EditorGUILayout.HelpBox("No settings asset selected. Export will use runtime defaults.", MessageType.Warning);
                return;
            }

            using (new EditorGUI.DisabledScope(true))
            {
                EditorGUILayout.TextField("Output Root", _settings.OutputRootFolder);
                EditorGUILayout.IntField("Groups", _settings.Groups != null ? _settings.Groups.Count : 0);
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Select Asset"))
                    Selection.activeObject = _settings;

                if (GUILayout.Button("Reset Groups To Defaults"))
                {
                    Undo.RecordObject(_settings, "Reset Markdown Export Groups");
                    _settings.ResetToDefaultGroups();
                    EditorUtility.SetDirty(_settings);
                    AssetDatabase.SaveAssets();
                }
            }
        }

        private void DrawActionsBlock()
        {
            EditorGUILayout.LabelField("Export", EditorStyles.boldLabel);

            if (GUILayout.Button("Export Markdown Audit Dump", GUILayout.Height(38f)))
                RunExport();

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Open Last Output Folder"))
                {
                    if (!string.IsNullOrEmpty(_lastOutputDirectory) && Directory.Exists(_lastOutputDirectory))
                        EditorUtility.RevealInFinder(_lastOutputDirectory);
                    else
                        EditorUtility.DisplayDialog("Markdown Exporter", "No existing output folder found yet.", "OK");
                }

                if (GUILayout.Button("Ping Settings Asset"))
                {
                    if (_settings != null)
                        EditorGUIUtility.PingObject(_settings);
                }
            }
        }

        private void DrawLastResultBlock()
        {
            EditorGUILayout.LabelField("Last Result", EditorStyles.boldLabel);

            using (new EditorGUI.DisabledScope(true))
            {
                EditorGUILayout.TextField("Output", _lastOutputDirectory ?? string.Empty);
            }

            if (!string.IsNullOrEmpty(_lastLog))
            {
                EditorGUILayout.LabelField("Log");
                EditorGUILayout.TextArea(_lastLog, GUILayout.MinHeight(120f));
            }
        }

        private void RunExport()
        {
            try
            {
                _lastLog = string.Empty;
                ProjectMarkdownExporterSettings effectiveSettings = _settings != null
                    ? _settings
                    : ProjectMarkdownExporterSettings.CreateRuntimeDefault();

                ProjectMarkdownExporter.ExportResult result;
                try { result = ProjectMarkdownExporter.Export(effectiveSettings, AppendLog); }
                finally { if (_settings == null) DestroyImmediate(effectiveSettings); }
                _lastOutputDirectory = result.OutputDirectory;

                AppendLog("Files discovered: " + result.TotalFilesDiscovered);
                AppendLog("Files matched by groups: " + result.TotalFilesExported);
                AppendLog("Output files written: " + result.WrittenFiles.Count);
                AppendLog("Output: " + result.OutputDirectory);

                EditorUtility.DisplayDialog(
                    "Markdown Export Complete",
                    "Exported " + result.WrittenFiles.Count + " markdown file(s).\n\n" + result.OutputDirectory,
                    "OK");
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                AppendLog("ERROR: " + exception);
                EditorUtility.DisplayDialog("Markdown Export Failed", exception.Message, "OK");
            }
        }

        private void AppendLog(string message)
        {
            Debug.Log("[ProjectMarkdownExporter] " + message);
            _lastLog += DateTime.Now.ToString("HH:mm:ss") + "  " + message + Environment.NewLine;
            Repaint();
        }

        private void TryAutoLoadSettings()
        {
            if (_settings != null)
                return;

            _settings = AssetDatabase.LoadAssetAtPath<ProjectMarkdownExporterSettings>(DefaultSettingsAssetPath);
        }

        private void CreateDefaultSettingsAsset()
        {
            string directory = Path.GetDirectoryName(DefaultSettingsAssetPath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                Directory.CreateDirectory(directory);

            ProjectMarkdownExporterSettings existing = AssetDatabase.LoadAssetAtPath<ProjectMarkdownExporterSettings>(DefaultSettingsAssetPath);
            if (existing != null)
            {
                _settings = existing;
                Selection.activeObject = existing;
                EditorGUIUtility.PingObject(existing);
                return;
            }

            ProjectMarkdownExporterSettings asset = CreateInstance<ProjectMarkdownExporterSettings>();
            asset.ResetToDefaultGroups();
            AssetDatabase.CreateAsset(asset, DefaultSettingsAssetPath);
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            _settings = asset;
            Selection.activeObject = asset;
            EditorGUIUtility.PingObject(asset);
        }
    }
}
#endif
