#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using UnityEngine;

namespace UnityProjectDumper.Editor
{
    public enum ProjectMarkdownContentMode
    {
        IndexOnly = 0,
        RawText = 1,
        CSharpCode = 2,
        UnityObjectJson = 3,
        PrefabSummaryAndYaml = 4
    }

    [Serializable]
    public sealed class ProjectMarkdownExportGroup
    {
        public bool Enabled = true;
        public int SplitMode = 0; // 0: global, 1: count, 2: size
        public int TargetFileCount = 4;
        public int TargetSizeKiB = 256;
        public int SortOrder;
        public string DisplayName = "Export Group";
        public string OutputFileName = "Export.md";
        public ProjectMarkdownContentMode ContentMode = ProjectMarkdownContentMode.RawText;

        [Tooltip("Project-relative root folders. Examples: Assets, Packages, ProjectSettings. Empty means all supported roots.")]
        public List<string> RootFolders = new List<string>();
        [HideInInspector] public bool ExplicitFolderSelection;
        [Tooltip("Excluded recursive folders. More specific included roots override exclusions.")]
        public List<string> ExcludedFolders = new List<string>();

        [Tooltip("File extensions with dot, lower/upper case accepted. Empty means all extensions, but only text-safe files will be read.")]
        public List<string> Extensions = new List<string>();

        [Tooltip("If non-empty, file path must contain at least one of these substrings. Use forward slashes.")]
        public List<string> IncludePathContains = new List<string>();

        [Tooltip("Group-specific excludes. Use forward slashes.")]
        public List<string> ExcludePathContains = new List<string>();

        [Tooltip("Adds .meta file content after the original file where available. Usually disabled because GUID/importer data is already exported.")]
        public bool IncludeMetaFile;

        [Tooltip("For Unity YAML files, include raw text after generated summaries.")]
        public bool IncludeRawText = true;
    }

    [CreateAssetMenu(menuName = "Tools/Project Markdown Exporter Settings", fileName = "ProjectMarkdownExporterSettings")]
    public sealed class ProjectMarkdownExporterSettings : ScriptableObject
    {
        public const string ExportProfileVersion = "project-markdown-export-profile-v2";
        public const string OutputPackingVersion = "single-file-per-group-v1";

        [Header("Snapshot and context")]
        [HideInInspector] public bool DeltaExport;
        [HideInInspector] public string ParentSnapshotId = "";
        [HideInInspector] public bool TargetedExport;
        [HideInInspector] public string TargetPaths = "";
        [HideInInspector] public bool IncludeAssetDependencies = true;
        [HideInInspector] public bool IncludeCSharpNameHints = false;
        [HideInInspector] public bool IncludeReverseDependencies = false;
        [HideInInspector] public int DependencyDepth = 2;
        [HideInInspector] public bool SemanticIndexes = false;
        [HideInInspector] public bool IncludeMigrationReceipts = true;
        [HideInInspector] public bool ScanSecrets = true;
        [HideInInspector] public bool RedactSecrets = true;
        [HideInInspector] public bool CompactHierarchy = false;
        [HideInInspector] public int HierarchyLimit = 2000;

        [Header("Output")]
        public string OutputRootFolder = "_ProjectMarkdownExports";
        public bool AddTimestampToOutputFolder = true;
        public bool SplitLargeMarkdownFiles = true;
        public int MaxCharactersPerOutputFile = 240000;
        public int MaxCharactersPerSourceFile = 200000;
        public int MaxTableRowsPerSection = 5000;

        [Header("Global Includes")]
        public bool ExportOverview = true;
        public bool ExportAssetIndex = false;
        [HideInInspector] public int AssetIndexSplitMode = 1;
        [HideInInspector] public int AssetIndexTargetCount = 4;
        [HideInInspector] public int AssetIndexTargetKiB = 256;
        [HideInInspector] public int ProjectIndexTargetCount = 4;
        public bool IncludeAssetGuid = true;
        public bool IncludeAssetLabels = false;
        public bool IncludeImporterType = true;
        public bool IncludeFileSize = true;
        public bool IncludeLineCount = true;

        [Header("Global Excludes")]
        public bool IncludeMetaFilesAsRegularFiles = false;
        public List<string> ExcludedPathContains = new List<string>
        {
            "/Library/",
            "/Temp/",
            "/Obj/",
            "/Build/",
            "/Builds/",
            "/Logs/",
            "/UserSettings/",
            "/MemoryCaptures/",
            "/.git/",
            "/.gradle/",
            "/.vs/",
            "/.idea/",
            "/.vscode/",
            "/Samples~/",
            "/Documentation~/",
            "/Tests/",
            "/Test/"
        };

        [Header("Groups")]
        public List<ProjectMarkdownExportGroup> Groups = new List<ProjectMarkdownExportGroup>();

        public void EnsureDefaults()
        {
            if (Groups == null)
                Groups = new List<ProjectMarkdownExportGroup>();

            if (Groups.Count == 0)
                ResetToDefaultGroups();
        }

        [ContextMenu("Reset To Default Groups")]
        public void ResetToDefaultGroups()
        {
            Groups = CreateDefaultGroups();
        }

        public static ProjectMarkdownExporterSettings CreateRuntimeDefault()
        {
            ProjectMarkdownExporterSettings settings = CreateInstance<ProjectMarkdownExporterSettings>();
            settings.ResetToDefaultGroups();
            return settings;
        }

        public static List<ProjectMarkdownExportGroup> CreateDefaultGroups()
        {
            return new List<ProjectMarkdownExportGroup>
            {
                new ProjectMarkdownExportGroup
                {
                    Enabled = true,
                    SortOrder = 10,
                    DisplayName = "C# Sources",
                    OutputFileName = "01_CS_SOURCES.md",
                    ContentMode = ProjectMarkdownContentMode.CSharpCode,
                    RootFolders = new List<string> { "Assets" },
                    Extensions = new List<string> { ".cs" },
                    IncludeRawText = true
                },
                new ProjectMarkdownExportGroup
                {
                    Enabled = true,
                    SortOrder = 20,
                    DisplayName = "Assembly Definitions and Package Configs",
                    OutputFileName = "02_ASMDEFS_PACKAGES_JSON.md",
                    ContentMode = ProjectMarkdownContentMode.RawText,
                    RootFolders = new List<string> { "Assets", "Packages" },
                    Extensions = new List<string> { ".asmdef", ".asmref", ".rsp", ".json", ".inputactions" },
                    IncludeRawText = true
                },
                new ProjectMarkdownExportGroup
                {
                    Enabled = true,
                    SortOrder = 30,
                    DisplayName = "ScriptableObject Assets",
                    OutputFileName = "03_SCRIPTABLE_OBJECTS.md",
                    ContentMode = ProjectMarkdownContentMode.UnityObjectJson,
                    RootFolders = new List<string> { "Assets" },
                    Extensions = new List<string> { ".asset" },
                    IncludeRawText = false
                },
                new ProjectMarkdownExportGroup
                {
                    Enabled = true,
                    SortOrder = 40,
                    DisplayName = "Prefabs and Scenes",
                    OutputFileName = "04_PREFABS_SCENES_YAML.md",
                    ContentMode = ProjectMarkdownContentMode.PrefabSummaryAndYaml,
                    RootFolders = new List<string> { "Assets" },
                    Extensions = new List<string> { ".prefab", ".unity" },
                    IncludeRawText = true
                },
                new ProjectMarkdownExportGroup
                {
                    Enabled = true,
                    SortOrder = 50,
                    DisplayName = "Animation Assets",
                    OutputFileName = "05_ANIMATIONS.md",
                    ContentMode = ProjectMarkdownContentMode.RawText,
                    RootFolders = new List<string> { "Assets" },
                    Extensions = new List<string>
                    {
                        ".anim", ".controller", ".overridecontroller", ".playable", ".mask"
                    },
                    IncludeRawText = true
                },
                new ProjectMarkdownExportGroup
                {
                    Enabled = true,
                    SortOrder = 60,
                    DisplayName = "Project Settings",
                    OutputFileName = "06_PROJECT_SETTINGS.md",
                    ContentMode = ProjectMarkdownContentMode.RawText,
                    RootFolders = new List<string> { "ProjectSettings" },
                    Extensions = new List<string> { ".asset", ".json", ".yaml", ".yml", ".txt", ".xml" },
                    IncludeRawText = true
                }
            };
        }
    }
}
#endif
