#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace UnityProjectDumper.Editor
{
    /// <summary>
    /// Builds a compact machine-readable project index from the file set already discovered by
    /// ProjectMarkdownExporter. This is intentionally an extension of the existing exporter rather
    /// than a second project scanner.
    /// </summary>
    internal static class ProjectMigrationAiIndexExporter
    {
        public const string GeneratorVersion = "unity-project-index-v3-compatible";
        public const string IndexFileName = "PROJECT_INDEX.json";
        public const string MigratorContextFileName = "PROJECT_CONTEXT.md";

        private const int MaxCSharpNamesPerCategory = 96;
        private const int MaxPrefabHierarchyPaths = 64;
        private const int MaxPrefabComponentTypes = 64;
        private const int MaxSerializedProperties = 64;
        private const int MaxWarnings = 128;
        private const long MaxCSharpBytes = 2L * 1024L * 1024L;

        private static readonly Regex NamespaceRegex = new Regex(
            @"(?m)^[ \t]*namespace[ \t]+([A-Za-z_][A-Za-z0-9_\.]*)[ \t]*(?:\{|;)",
            RegexOptions.Compiled);

        private static readonly Regex TypeRegex = new Regex(
            @"(?m)^[ \t]*(?:(?:public|internal|private|protected|abstract|sealed|static|partial|readonly|ref)[ \t]+)*(class|struct|interface|enum|record)[ \t]+([A-Za-z_][A-Za-z0-9_]*)",
            RegexOptions.Compiled);

        private static readonly Regex MethodRegex = new Regex(
            @"(?m)^[ \t]*(?:(?:public|internal|private|protected|static|virtual|override|abstract|sealed|async|extern|new|partial|unsafe)[ \t]+)+[A-Za-z_][A-Za-z0-9_<>,\[\]\.\?]*[ \t]+([A-Za-z_][A-Za-z0-9_]*)[ \t]*(?:<[^>\r\n]+>[ \t]*)?\(",
            RegexOptions.Compiled);

        private static readonly Regex FieldRegex = new Regex(
            @"(?m)^[ \t]*(?:(?:public|internal|private|protected|static|readonly|const|volatile|new)[ \t]+)+[A-Za-z_][A-Za-z0-9_<>,\[\]\.\?]*[ \t]+([A-Za-z_][A-Za-z0-9_]*)[ \t]*(?:=|;)",
            RegexOptions.Compiled);


        public static void Export(
            string projectRoot,
            string outputDirectory,
            IReadOnlyList<string> discoveredProjectPaths,
            ICollection<string> writtenFiles, int targetCount, ProjectMarkdownExporterSettings settings, DumperSnapshots.Snapshot snapshot)
        {
            if (string.IsNullOrWhiteSpace(projectRoot))
                throw new ArgumentException("Project root is required.", nameof(projectRoot));
            if (string.IsNullOrWhiteSpace(outputDirectory))
                throw new ArgumentException("Output directory is required.", nameof(outputDirectory));

            Directory.CreateDirectory(outputDirectory);

            string[] paths = (discoveredProjectPaths ?? Array.Empty<string>())
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(NormalizePath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            int parts = Math.Min(Mathf.Clamp(targetCount, 1, 1000), Math.Max(1, paths.Length));
            var names = new List<string>();
            var fingerprints = snapshot.files.ToDictionary(f => f.path, StringComparer.Ordinal);
            var semantic = settings.SemanticIndexes ? new ProjectIndexDocument() : null;
            for (int i = 0; i < parts; i++)
            {
                int start = (int)((long)i * paths.Length / parts);
                int end = (int)((long)(i + 1) * paths.Length / parts);
                var index = BuildIndex(projectRoot, paths.Skip(start).Take(end - start).ToArray(), fingerprints, settings);
                index.snapshotId = snapshot.snapshotId; index.parentSnapshotId = snapshot.parentSnapshotId; index.exportType = snapshot.exportType;
                if (semantic != null) { semantic.files.AddRange(index.files); semantic.csharp.AddRange(index.csharp); semantic.prefabs.AddRange(index.prefabs); semantic.scenes.AddRange(index.scenes); semantic.scriptableObjects.AddRange(index.scriptableObjects); semantic.assets.AddRange(index.assets); }
                string name = parts == 1 ? IndexFileName : $"PROJECT_INDEX_part{i + 1:000}.json";
                File.WriteAllText(Path.Combine(outputDirectory, name), JsonUtility.ToJson(index, true), new UTF8Encoding(false));
                AddWrittenFile(writtenFiles, name);
                names.Add(name);
            }
            if (semantic != null)
            {
                WriteSemantic(outputDirectory, "FILE_INDEX.json", new FileDocument { files = semantic.files }, writtenFiles);
                WriteSemantic(outputDirectory, "TYPE_INDEX.json", new TypeDocument { csharp = semantic.csharp }, writtenFiles);
                WriteSemantic(outputDirectory, "PREFAB_INDEX.json", new PrefabDocument { prefabs = semantic.prefabs }, writtenFiles);
                WriteSemantic(outputDirectory, "SCENE_INDEX.json", new SceneDocument { scenes = semantic.scenes }, writtenFiles);
                WriteSemantic(outputDirectory, "SCRIPTABLE_OBJECT_INDEX.json", new ScriptableDocument { scriptableObjects = semantic.scriptableObjects }, writtenFiles);
                WriteSemantic(outputDirectory, "ASSEMBLY_INDEX.json", new FileDocument { files = semantic.files.Where(f => f.path.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase) || f.path.EndsWith(".asmref", StringComparison.OrdinalIgnoreCase) || f.path.EndsWith(".rsp", StringComparison.OrdinalIgnoreCase) || f.path == "Packages/manifest.json" || f.path == "Packages/packages-lock.json").ToList() }, writtenFiles);
                WriteSemantic(outputDirectory, "OTHER_ASSET_INDEX.json", new AssetDocument { assets = semantic.assets }, writtenFiles);
            }
            string context = BuildMigratorContext(projectRoot, paths, null);
            context = context.Replace("- Index: `PROJECT_INDEX.json` (schema 2)",
                "- Index (schema 2): " + string.Join(", ", names.Select(n => "`" + n + "`")) +
                "\n- Each JSON part is standalone; combine arrays across all parts. Summaries and warnings are local to each part.");
            File.WriteAllText(Path.Combine(outputDirectory, MigratorContextFileName), context, new UTF8Encoding(false));
            AddWrittenFile(writtenFiles, MigratorContextFileName);
        }

        private static void WriteSemantic(string dir, string name, object value, ICollection<string> writtenFiles)
        {
            File.WriteAllText(Path.Combine(dir, name), JsonUtility.ToJson(value, true), new UTF8Encoding(false)); AddWrittenFile(writtenFiles, name);
        }
        [Serializable] private sealed class FileDocument { public List<FileFingerprint> files; }
        [Serializable] private sealed class TypeDocument { public List<CSharpFileIndex> csharp; }
        [Serializable] private sealed class PrefabDocument { public List<PrefabIndex> prefabs; }
        [Serializable] private sealed class SceneDocument { public List<SceneIndex> scenes; }
        [Serializable] private sealed class ScriptableDocument { public List<ScriptableObjectIndex> scriptableObjects; }
        [Serializable] private sealed class AssetDocument { public List<AssetIndex> assets; }

        private static ProjectIndexDocument BuildIndex(string projectRoot, IReadOnlyList<string> paths, Dictionary<string, DumperSnapshots.Fingerprint> fingerprints, ProjectMarkdownExporterSettings settings)
        {
            var index = new ProjectIndexDocument
            {
                schemaVersion = 2,
                generatorVersion = GeneratorVersion,
                generatedUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                unityVersion = Application.unityVersion,
                productName = PlayerSettings.productName,
                activeBuildTarget = EditorUserBuildSettings.activeBuildTarget.ToString()
            };

            Dictionary<string, SceneBuildInfo> buildScenes = BuildSceneMap();

            for (int i = 0; i < paths.Count; i++)
            {
                string path = paths[i];
                string extension = Path.GetExtension(path).ToLowerInvariant();
                var f = fingerprints[path];
                index.files.Add(new FileFingerprint { path = path, sha256 = f.sha256, guid = f.guid, metaSha256 = f.metaSha256, sizeBytes = f.sizeBytes });
                if (settings.ScanSecrets && settings.RedactSecrets && DumperContextTools.SensitivePath(path)) continue;

                try
                {
                    if (string.Equals(extension, ".cs", StringComparison.Ordinal))
                    {
                        CSharpFileIndex csharp = TryBuildCSharpIndex(projectRoot, path);
                        if (csharp != null)
                            index.csharp.Add(csharp);
                        continue;
                    }

                    if (string.Equals(extension, ".prefab", StringComparison.Ordinal))
                    {
                        PrefabIndex prefab = TryBuildPrefabIndex(path);
                        if (prefab != null)
                            index.prefabs.Add(prefab);
                        continue;
                    }

                    if (string.Equals(extension, ".unity", StringComparison.Ordinal))
                    {
                        index.scenes.Add(BuildSceneIndex(path, buildScenes));
                        continue;
                    }

                    if (string.Equals(extension, ".asset", StringComparison.Ordinal))
                    {
                        ScriptableObjectIndex scriptableObject = TryBuildScriptableObjectIndex(path);
                        if (scriptableObject != null)
                        {
                            index.scriptableObjects.Add(scriptableObject);
                            continue;
                        }
                    }

                    AssetIndex asset = BuildAssetIndex(projectRoot, path);
                    if (asset != null)
                        index.assets.Add(asset);
                }
                catch (Exception exception)
                {
                    AddWarning(index, path + ": " + exception.GetType().Name + ": " + exception.Message);
                }
            }

            index.summary.discoveredPaths = paths.Count;
            index.summary.csharpFiles = index.csharp.Count;
            index.summary.prefabs = index.prefabs.Count;
            index.summary.scenes = index.scenes.Count;
            index.summary.scriptableObjects = index.scriptableObjects.Count;
            index.summary.otherAssetsAndConfigs = index.assets.Count;
            index.summary.warnings = index.warnings.Count;
            return index;
        }

        private static CSharpFileIndex TryBuildCSharpIndex(string projectRoot, string path)
        {
            string absolute = GetAbsolutePath(projectRoot, path);
            if (!File.Exists(absolute))
                return null;

            var info = new FileInfo(absolute);
            if (info.Length > MaxCSharpBytes)
            {
                return new CSharpFileIndex
                {
                    path = path,
                    guid = GetGuid(path),
                    namespaceName = string.Empty,
                    typeDeclarations = Array.Empty<string>(),
                    methods = Array.Empty<string>(),
                    fields = Array.Empty<string>(),
                    sourceTooLargeToParse = true
                };
            }

            string source = File.ReadAllText(absolute);
            Match namespaceMatch = NamespaceRegex.Match(source);

            return new CSharpFileIndex
            {
                path = path,
                guid = GetGuid(path),
                namespaceName = namespaceMatch.Success ? namespaceMatch.Groups[1].Value : string.Empty,
                typeDeclarations = CollectTypeDeclarations(source),
                methods = CollectMatchNames(MethodRegex, source, 1, MaxCSharpNamesPerCategory),
                fields = CollectMatchNames(FieldRegex, source, 1, MaxCSharpNamesPerCategory),
                sourceTooLargeToParse = false
            };
        }

        private static string[] CollectTypeDeclarations(string source)
        {
            var values = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            MatchCollection matches = TypeRegex.Matches(source);
            for (int i = 0; i < matches.Count && values.Count < MaxCSharpNamesPerCategory; i++)
            {
                Match match = matches[i];
                string declaration = match.Groups[1].Value + " " + match.Groups[2].Value;
                if (seen.Add(declaration))
                    values.Add(declaration);
            }

            return values.ToArray();
        }

        private static string[] CollectMatchNames(Regex regex, string source, int groupIndex, int maxCount)
        {
            var values = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            MatchCollection matches = regex.Matches(source);
            for (int i = 0; i < matches.Count && values.Count < maxCount; i++)
            {
                string value = matches[i].Groups[groupIndex].Value;
                if (!string.IsNullOrEmpty(value) && seen.Add(value))
                    values.Add(value);
            }

            values.Sort(StringComparer.Ordinal);
            return values.ToArray();
        }

        private static PrefabIndex TryBuildPrefabIndex(string path)
        {
            GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (prefab == null)
                return null;

            Transform[] transforms = prefab.GetComponentsInChildren<Transform>(true);
            Component[] components = prefab.GetComponentsInChildren<Component>(true);
            var componentCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            int missingScripts = 0;

            for (int i = 0; i < components.Length; i++)
            {
                Component component = components[i];
                if (component == null)
                {
                    missingScripts++;
                    continue;
                }

                string typeName = component.GetType().FullName ?? component.GetType().Name;
                componentCounts[typeName] = componentCounts.TryGetValue(typeName, out int count) ? count + 1 : 1;
            }

            ComponentCountIndex[] componentTypes = componentCounts
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Take(MaxPrefabComponentTypes)
                .Select(pair => new ComponentCountIndex { type = pair.Key, count = pair.Value })
                .ToArray();

            string[] hierarchy = transforms
                .Skip(1)
                .Select(transform => BuildTransformPath(prefab.transform, transform))
                .Where(value => !string.IsNullOrEmpty(value))
                .Take(MaxPrefabHierarchyPaths)
                .ToArray();

            string basePrefabPath = string.Empty;
            if (PrefabUtility.GetPrefabAssetType(prefab) == PrefabAssetType.Variant)
            {
                UnityEngine.Object source = PrefabUtility.GetCorrespondingObjectFromSource(prefab);
                if (source != null)
                    basePrefabPath = AssetDatabase.GetAssetPath(source) ?? string.Empty;
            }

            return new PrefabIndex
            {
                path = path,
                guid = GetGuid(path),
                rootName = prefab.name,
                prefabAssetType = PrefabUtility.GetPrefabAssetType(prefab).ToString(),
                basePrefabPath = NormalizePath(basePrefabPath),
                gameObjectCount = transforms.Length,
                missingScripts = missingScripts,
                hierarchyPaths = hierarchy,
                hierarchyTruncated = transforms.Length - 1 > hierarchy.Length,
                components = componentTypes,
                componentsTruncated = componentCounts.Count > componentTypes.Length
            };
        }

        private static string BuildTransformPath(Transform root, Transform transform)
        {
            if (root == null || transform == null || transform == root)
                return string.Empty;

            var names = new Stack<string>();
            Transform current = transform;
            while (current != null && current != root)
            {
                names.Push(current.name);
                current = current.parent;
            }

            if (current != root)
                return transform.name;

            return string.Join("/", names.ToArray());
        }

        private static ScriptableObjectIndex TryBuildScriptableObjectIndex(string path)
        {
            UnityEngine.Object main = AssetDatabase.LoadMainAssetAtPath(path);
            ScriptableObject scriptableObject = main as ScriptableObject;
            if (scriptableObject == null)
                return null;

            var properties = new List<string>();
            try
            {
                var serializedObject = new SerializedObject(scriptableObject);
                SerializedProperty iterator = serializedObject.GetIterator();
                bool enterChildren = true;
                while (iterator.NextVisible(enterChildren))
                {
                    enterChildren = false;
                    if (iterator.depth != 0 || string.Equals(iterator.name, "m_Script", StringComparison.Ordinal))
                        continue;

                    properties.Add(iterator.name + ":" + iterator.propertyType);
                    if (properties.Count >= MaxSerializedProperties)
                        break;
                }
            }
            catch
            {
                properties.Clear();
            }

            return new ScriptableObjectIndex
            {
                path = path,
                guid = GetGuid(path),
                name = scriptableObject.name,
                type = scriptableObject.GetType().FullName ?? scriptableObject.GetType().Name,
                serializedProperties = properties.ToArray()
            };
        }

        private static SceneIndex BuildSceneIndex(string path, IReadOnlyDictionary<string, SceneBuildInfo> buildScenes)
        {
            SceneBuildInfo buildInfo = buildScenes.TryGetValue(path, out SceneBuildInfo value)
                ? value
                : new SceneBuildInfo { index = -1, enabled = false };

            return new SceneIndex
            {
                path = path,
                guid = GetGuid(path),
                buildIndex = buildInfo.index,
                enabledInBuild = buildInfo.enabled
            };
        }

        private static AssetIndex BuildAssetIndex(string projectRoot, string path)
        {
            string absolute = GetAbsolutePath(projectRoot, path);
            if (!File.Exists(absolute))
                return null;

            Type assetType = path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)
                ? AssetDatabase.GetMainAssetTypeAtPath(path)
                : null;

            return new AssetIndex
            {
                path = path,
                guid = GetGuid(path),
                extension = Path.GetExtension(path).ToLowerInvariant(),
                type = assetType != null ? assetType.FullName : string.Empty,
                sizeBytes = new FileInfo(absolute).Length
            };
        }

        private static Dictionary<string, SceneBuildInfo> BuildSceneMap()
        {
            var result = new Dictionary<string, SceneBuildInfo>(StringComparer.OrdinalIgnoreCase);
            EditorBuildSettingsScene[] scenes = EditorBuildSettings.scenes;
            for (int i = 0; i < scenes.Length; i++)
            {
                string path = NormalizePath(scenes[i].path);
                result[path] = new SceneBuildInfo { index = i, enabled = scenes[i].enabled };
            }

            return result;
        }

        private static string BuildMigratorContext(string projectRoot, IReadOnlyList<string> discoveredPaths, ProjectIndexDocument index)
        {
            var md = new StringBuilder();
            md.AppendLine("# Unity project context");
            md.AppendLine("- Unity: " + Application.unityVersion);
            md.AppendLine("- Product: " + EscapeMarkdown(PlayerSettings.productName));
            md.AppendLine("- Index: `PROJECT_INDEX.json` (schema 2)");
            md.AppendLine("- Scope: discovered files matching the export profile; not necessarily the entire project.");
            md.AppendLine("- C# names are regex-derived hints, not a compiler semantic model. Prefab and property lists are capped. Scenes contain build metadata, not a complete hierarchy.");
            md.AppendLine("- Consult the Markdown source/YAML exports for exact content. Request missing or truncated data; never invent paths, GUIDs, hashes or serialized properties.");
            md.AppendLine("- `files[]` records project-relative path and SHA-256 of raw file bytes. Empty hash means unavailable. Regenerate after edits; exports are not atomic snapshots.");
            md.AppendLine("- For Refactor Migration, obtain its separately exported migration-context.md for the authoritative package protocol (ZIP + manifest.json, optional .stage.json authoring). Run Dry Run before Apply; review executable code.");
            md.AppendLine("- Review exported source and settings for confidential data before sharing.");
            return md.ToString();
        }

        private static string ComputeSha256(string path)
        {
            using (var stream = File.OpenRead(path))
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        private static string GetGuid(string path)
        {
            return path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)
                ? AssetDatabase.AssetPathToGUID(path) ?? string.Empty
                : string.Empty;
        }

        private static string GetAbsolutePath(string projectRoot, string projectPath)
        {
            return Path.Combine(projectRoot, NormalizePath(projectPath).Replace('/', Path.DirectorySeparatorChar));
        }

        private static void AddWarning(ProjectIndexDocument index, string warning)
        {
            if (index.warnings.Count < MaxWarnings)
                index.warnings.Add(warning);
        }

        private static void AddWrittenFile(ICollection<string> writtenFiles, string fileName)
        {
            if (writtenFiles == null)
                return;

            foreach (string existing in writtenFiles)
            {
                if (string.Equals(existing, fileName, StringComparison.OrdinalIgnoreCase))
                    return;
            }

            writtenFiles.Add(fileName);
        }

        private static string NormalizePath(string path)
        {
            return string.IsNullOrEmpty(path) ? string.Empty : path.Replace('\\', '/');
        }

        private static string EscapeMarkdown(string value)
        {
            return (value ?? string.Empty)
                .Replace("`", "'")
                .Replace("\r", string.Empty)
                .Replace("\n", " ");
        }

        private sealed class SceneBuildInfo
        {
            public int index;
            public bool enabled;
        }

        [Serializable]
        private sealed class ProjectIndexDocument
        {
            public int schemaVersion;
            public string snapshotId, parentSnapshotId, exportType;
            public List<FileFingerprint> files = new List<FileFingerprint>();
            public string generatorVersion;
            public string generatedUtc;
            public string unityVersion;
            public string productName;
            public string activeBuildTarget;
            public ProjectIndexSummary summary = new ProjectIndexSummary();
            public List<CSharpFileIndex> csharp = new List<CSharpFileIndex>();
            public List<PrefabIndex> prefabs = new List<PrefabIndex>();
            public List<SceneIndex> scenes = new List<SceneIndex>();
            public List<ScriptableObjectIndex> scriptableObjects = new List<ScriptableObjectIndex>();
            public List<AssetIndex> assets = new List<AssetIndex>();
            public List<string> warnings = new List<string>();
        }

        [Serializable]
        private sealed class FileFingerprint
        {
            public string path;
            public string sha256, guid, metaSha256;
            public long sizeBytes;
        }

        [Serializable]
        private sealed class ProjectIndexSummary
        {
            public int discoveredPaths;
            public int csharpFiles;
            public int prefabs;
            public int scenes;
            public int scriptableObjects;
            public int otherAssetsAndConfigs;
            public int warnings;
        }

        [Serializable]
        private sealed class CSharpFileIndex
        {
            public string path;
            public string guid;
            public string namespaceName;
            public string[] typeDeclarations;
            public string[] methods;
            public string[] fields;
            public bool sourceTooLargeToParse;
        }

        [Serializable]
        private sealed class PrefabIndex
        {
            public string path;
            public string guid;
            public string rootName;
            public string prefabAssetType;
            public string basePrefabPath;
            public int gameObjectCount;
            public int missingScripts;
            public string[] hierarchyPaths;
            public bool hierarchyTruncated;
            public ComponentCountIndex[] components;
            public bool componentsTruncated;
        }

        [Serializable]
        private sealed class ComponentCountIndex
        {
            public string type;
            public int count;
        }

        [Serializable]
        private sealed class SceneIndex
        {
            public string path;
            public string guid;
            public int buildIndex;
            public bool enabledInBuild;
        }

        [Serializable]
        private sealed class ScriptableObjectIndex
        {
            public string path;
            public string guid;
            public string name;
            public string type;
            public string[] serializedProperties;
        }

        [Serializable]
        private sealed class AssetIndex
        {
            public string path;
            public string guid;
            public string extension;
            public string type;
            public long sizeBytes;
        }
    }
}
#endif
