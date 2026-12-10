#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;

namespace UnityProjectDumper.Editor
{
    public static class ProjectMarkdownExporter
    {
        public const string ExporterOptimizationVersion = "snapshot-v3";

        private const string Unknown = "-";

        public sealed class ExportResult
        {
            public string OutputDirectory;
            public readonly List<string> WrittenFiles = new List<string>();
            public readonly Dictionary<string, int> GroupFileCounts = new Dictionary<string, int>();
            public int TotalFilesDiscovered;
            public int TotalFilesExported;
            public int TotalAssetsIndexed;
            public string SnapshotId;
            public int Added, Modified, Deleted, Moved;
        }

        private sealed class FileRecord
        {
            public string AbsolutePath;
            public string RelativePath;
            public string Extension;
            public long SizeBytes;
            public bool IsAssetDatabasePath;
            public string Guid;
            public string ImporterType;
            public string AssetType;
            public int LineCount = -1;
        }

        public static ExportResult Export(ProjectMarkdownExporterSettings settings, Action<string> log = null)
        {
            if (settings == null)
                settings = ProjectMarkdownExporterSettings.CreateRuntimeDefault();

            settings.EnsureDefaults();
            NormalizeSettings(settings);

            string projectRoot = GetProjectRoot();
            string outputDirectory = BuildOutputDirectory(projectRoot, settings);
            // Avoid stale files from older exports and never overwrite an existing export.
            if (Directory.Exists(outputDirectory)) outputDirectory += "_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            ExportResult result = new ExportResult { OutputDirectory = outputDirectory };
            DumperContextTools.Findings = new DumperContextTools.SecretReport();

            List<ProjectMarkdownExportGroup> enabledGroups = settings.Groups
                .Where(g => g != null && g.Enabled)
                .OrderBy(g => g.SortOrder)
                .ThenBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            List<FileRecord> discovered = DiscoverFiles(projectRoot, settings, enabledGroups, log);
            var selected = DumperContextTools.Select(projectRoot, discovered.Select(f => f.RelativePath), settings);
            var allFiles = discovered.Where(f => selected.Contains(f.RelativePath)).ToList();
            string scope = DumperSnapshots.Scope(settings);
            var baseline = settings.DeltaExport ? DumperSnapshots.Load(projectRoot, scope, settings.ParentSnapshotId) : null;
            if (settings.DeltaExport && baseline == null) throw new InvalidOperationException("No baseline for this exact profile. Export a Full Snapshot first.");
            var snapshot = DumperSnapshots.Capture(projectRoot, scope, allFiles.Select(f => f.RelativePath), baseline, settings.DeltaExport, settings.IncludeMigrationReceipts);
            var changes = baseline == null ? new List<DumperSnapshots.Change>() : DumperSnapshots.Compare(baseline, snapshot);
            var changedPaths = new HashSet<string>(changes.Where(c => c.kind != "deleted").Select(c => c.path), StringComparer.Ordinal);
            var exportFiles = settings.DeltaExport ? allFiles.Where(f => changedPaths.Contains(f.RelativePath)).ToList() : allFiles;
            result.SnapshotId = snapshot.snapshotId;
            result.Added = changes.Count(c => c.kind == "added"); result.Modified = changes.Count(c => c.kind == "modified");
            result.Deleted = changes.Count(c => c.kind == "deleted"); result.Moved = changes.Count(c => c.kind == "moved");
            result.TotalFilesDiscovered = allFiles.Count;
            Directory.CreateDirectory(outputDirectory);
            // Marker remains on any interrupted/failed output. Only a completed export is a valid source.
            string incomplete = Path.Combine(outputDirectory, "EXPORT_INCOMPLETE.txt");
            File.WriteAllText(incomplete, "Do not use this export until the marker is removed by Project Dumper.");
            foreach (ProjectMarkdownExportGroup group in enabledGroups)
            {
                List<FileRecord> groupFiles = exportFiles
                    .Where(file => MatchesGroup(file, group))
                    .OrderBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                result.GroupFileCounts[group.DisplayName] = groupFiles.Count;
                result.TotalFilesExported += groupFiles.Count;

                if (groupFiles.Count == 0)
                    continue;

                log?.Invoke("Exporting " + group.DisplayName + " (" + groupFiles.Count + " files)");
                ExportGroup(projectRoot, outputDirectory, settings, group, groupFiles, result);
            }

            if (settings.ExportAssetIndex)
            {
                log?.Invoke("Exporting Asset Index");
                ExportAssetIndex(outputDirectory, settings, exportFiles, result);
            }

            log?.Invoke("Exporting AI Project Index");
            ProjectMigrationAiIndexExporter.Export(
                projectRoot,
                outputDirectory,
                exportFiles.Select(file => file.RelativePath).ToArray(),
                result.WrittenFiles, settings.ProjectIndexTargetCount, settings, snapshot);

            string manifestName = settings.DeltaExport ? "PROJECT_DELTA.json" : "SNAPSHOT_INFO.json";
            File.WriteAllText(Path.Combine(outputDirectory, manifestName), JsonUtility.ToJson(DumperSnapshots.Manifest(snapshot, changes), true), new UTF8Encoding(false));
            result.WrittenFiles.Add(manifestName);
            if (settings.SemanticIndexes)
            {
                string graphName = "DEPENDENCY_INDEX.json";
                var graph = DumperContextTools.Graph(projectRoot, exportFiles.Select(f => f.RelativePath), discovered.Select(f => f.RelativePath), settings.IncludeCSharpNameHints);
                File.WriteAllText(Path.Combine(outputDirectory, graphName), JsonUtility.ToJson(graph, true), new UTF8Encoding(false));
                result.WrittenFiles.Add(graphName);
            }
            File.AppendAllText(Path.Combine(outputDirectory, "PROJECT_CONTEXT.md"),
                "\n## Snapshot protocol v3\n- Snapshot: " + snapshot.snapshotId + "\n- Parent: " + snapshot.parentSnapshotId + "\n- Scope: " + scope + "\n- Export: " + snapshot.exportType + "\n- Read `" + manifestName + "`. Delta indexes contain only changed/new/moved files; apply deletions and moves from PROJECT_DELTA.json to the exact parent snapshot. Removed paths may have left the selected scope, not necessarily been deleted from disk.\n- Hashes describe raw project bytes, not redacted or truncated output. Receipt summaries are historical hints, not proof of current migration state.\n- Secret detection is heuristic; review every output before sharing.\n", new UTF8Encoding(false));
            if (settings.ScanSecrets && DumperContextTools.Findings.findings.Count > 0)
            {
                File.WriteAllText(Path.Combine(outputDirectory, "SECRET_SCAN.json"), JsonUtility.ToJson(DumperContextTools.Findings, true), new UTF8Encoding(false));
                result.WrittenFiles.Add("SECRET_SCAN.json");
                log?.Invoke("Potential secret findings: " + DumperContextTools.Findings.findings.Count + ". Review SECRET_SCAN.json and all output files before sharing.");
            }
            if (settings.ExportOverview)
            {
                log?.Invoke("Exporting Project Overview");
                ExportOverview(outputDirectory, settings, allFiles, enabledGroups, result);
                string overview = Path.Combine(outputDirectory, "00_PROJECT_OVERVIEW.md");
                string context = Path.Combine(outputDirectory, "PROJECT_CONTEXT.md");
                File.AppendAllText(context, "\n" + File.ReadAllText(overview), new UTF8Encoding(false));
                File.Delete(overview);
                result.WrittenFiles.Remove("00_PROJECT_OVERVIEW.md");
            }

            // Reject files modified during export; filesystem additions after discovery are not atomic.
            DumperSnapshots.Verify(projectRoot, snapshot);
            File.Delete(incomplete);
            try { DumperSnapshots.Commit(projectRoot, snapshot); }
            catch { File.WriteAllText(incomplete, "Snapshot baseline commit failed. Do not use this export; retry."); throw; }
            log?.Invoke("Markdown export complete: " + outputDirectory);
            return result;
        }

        internal static string ExactDeltaSummary(ProjectMarkdownExporterSettings settings)
        {
            settings.EnsureDefaults(); NormalizeSettings(settings);
            string root = GetProjectRoot(), scope = DumperSnapshots.Scope(settings);
            var baseline = DumperSnapshots.Load(root, scope, settings.ParentSnapshotId);
            if (baseline == null) throw new InvalidOperationException("No matching baseline. Export Full Snapshot first.");
            var groups = settings.Groups.Where(g => g != null && g.Enabled).ToList();
            var discovered = DiscoverFiles(root, settings, groups, null);
            var selected = DumperContextTools.Select(root, discovered.Select(f => f.RelativePath), settings);
            var now = DumperSnapshots.Capture(root, scope, selected, baseline, true, false);
            var changes = DumperSnapshots.Compare(baseline, now);
            return "Parent: " + baseline.snapshotId + "\nAdded: " + changes.Count(c => c.kind == "added") + " / Modified: " + changes.Count(c => c.kind == "modified") + " / Removed from scope: " + changes.Count(c => c.kind == "deleted") + " / Moved: " + changes.Count(c => c.kind == "moved") + "\nCalculated from disk; rechecked during actual export.";
        }
        internal static string PreviewSecrets(ProjectMarkdownExporterSettings settings, IEnumerable<string> paths)
        {
            string root = GetProjectRoot(); var list = paths.ToArray(); int flagged = 0, hits = 0, skipped = 0;
            for (int i = 0; i < list.Length; i++)
            {
                string path = list[i];
                if (i % 64 == 0 && EditorUtility.DisplayCancelableProgressBar("Project Dumper", "Scanning potential secrets", (float)i / Math.Max(1, list.Length))) throw new OperationCanceledException("Secret scan cancelled.");
                if (DumperContextTools.SensitivePath(path)) { flagged++; continue; }
                if (!IsKnownTextExtension(Path.GetExtension(path).ToLowerInvariant())) continue;
                string absolute = Path.Combine(root,path);
                if (!File.Exists(absolute) || new FileInfo(absolute).Length > 16L * 1024 * 1024) { skipped++; continue; }
                if (!TryReadText(absolute, out var text, out var error)) { skipped++; continue; }
                DumperContextTools.Redact(text, out int n); if (n > 0) { flagged++; hits += n; }
            }
            return "Potential sensitive files: " + flagged + " / value matches: " + hits + " / skipped large or unreadable text: " + skipped + ". Heuristic raw-text preview only; generated JSON is scanned during export. Review all outputs.";
        }
        public sealed class PreviewGroup
        {
            public string Name, Mode, GroupKey;
            public Dictionary<string, long> PathBytes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            public int Count, EstimatedParts;
            public long SourceBytes, EstimatedBytes;
            public List<string> Paths = new List<string>();
        }

        public sealed class PreviewResult
        {
            public List<PreviewGroup> Groups = new List<PreviewGroup>();
            public List<string> IndexedPaths = new List<string>();
            public List<string> Warnings = new List<string>();
            public long EstimatedBytes;
            public int EstimatedFiles;
            public int AssetCount, AssetParts, IndexParts;
            public long AssetBytes;
        }

        public static PreviewResult Preview(ProjectMarkdownExporterSettings settings)
        {
            settings.EnsureDefaults();
            NormalizeSettings(settings);
            var result = new PreviewResult();
            var groups = settings.Groups.Where(g => g != null && g.Enabled).ToList();
            if (groups.Count == 0 && !settings.ExportAssetIndex)
                throw new InvalidOperationException("Select at least one content group or enable the asset index.");
            var files = DiscoverFiles(GetProjectRoot(), settings, groups, result.Warnings.Add, false);
            var selected = DumperContextTools.Select(GetProjectRoot(), files.Select(f => f.RelativePath), settings);
            files = files.Where(f => selected.Contains(f.RelativePath)).ToList();
            if (settings.DeltaExport) result.Warnings.Add("Delta preview shows the scoped inventory. Exact changes are calculated by SHA-256 during export; output is smaller or equal except service files.");
            result.IndexedPaths = files.Select(f => f.RelativePath).OrderBy(p => p).ToList();
            // Heuristic only: generated JSON, metadata and Unicode can change the final size.
            result.AssetCount = files.Count(f => f.IsAssetDatabasePath);
            result.AssetBytes = 1024 + files.Where(f => f.IsAssetDatabasePath).Sum(f => 100L + Encoding.UTF8.GetByteCount(f.RelativePath) + Encoding.UTF8.GetByteCount(f.Guid ?? "") + Encoding.UTF8.GetByteCount(f.AssetType ?? "") + Encoding.UTF8.GetByteCount(f.ImporterType ?? ""));
            RefreshServiceEstimate(result, settings);
            result.EstimatedBytes = 4096 + files.Count * 700L + (settings.ExportAssetIndex ? result.AssetBytes : 0);
            foreach (var group in groups)
            {
                var row = new PreviewGroup { Name = group.DisplayName, Mode = group.ContentMode.ToString(), GroupKey = group.OutputFileName };
                long chars = 512;
                foreach (var file in files.Where(f => MatchesGroup(f, group)))
                {
                    row.Paths.Add(file.RelativePath);
                    row.PathBytes[file.RelativePath] = file.SizeBytes;
                    row.SourceBytes += file.SizeBytes;
                    chars += 500 + file.RelativePath.Length * 3;
                    if (group.ContentMode == ProjectMarkdownContentMode.CSharpCode ||
                        (group.ContentMode != ProjectMarkdownContentMode.IndexOnly && group.IncludeRawText && IsKnownTextExtension(file.Extension)))
                        chars += Math.Min(file.SizeBytes, (long)settings.MaxCharactersPerSourceFile);
                    if (group.ContentMode == ProjectMarkdownContentMode.UnityObjectJson || group.ContentMode == ProjectMarkdownContentMode.PrefabSummaryAndYaml)
                        chars += Math.Min(file.SizeBytes, (long)settings.MaxCharactersPerSourceFile) + 1000;
                    if (group.IncludeMetaFile && File.Exists(file.AbsolutePath + ".meta"))
                        chars += Math.Min(new FileInfo(file.AbsolutePath + ".meta").Length, (long)settings.MaxCharactersPerSourceFile);
                }
                row.Count = row.Paths.Count;
                row.EstimatedBytes = row.Count == 0 ? 0 : chars;
                row.EstimatedParts = EstimateParts(group, settings, row.Count, chars);
                result.Groups.Add(row);
                result.EstimatedBytes += row.EstimatedBytes;
                result.EstimatedFiles += row.EstimatedParts;
            }
            return result;
        }

        internal static void RefreshServiceEstimate(PreviewResult result, ProjectMarkdownExporterSettings settings)
        {
            result.EstimatedFiles -= result.AssetParts + result.IndexParts;
            result.AssetParts = !settings.ExportAssetIndex ? 0 : settings.AssetIndexSplitMode == 1
                ? Math.Min(Math.Max(1, result.AssetCount), Mathf.Clamp(settings.AssetIndexTargetCount, 1, 1000))
                : (int)Math.Min(Math.Max(1, result.AssetCount), Math.Max(1, Math.Ceiling((double)result.AssetBytes / (Mathf.Clamp(settings.AssetIndexTargetKiB, 16, 65536) * 1024L))));
            result.IndexParts = Math.Min(Math.Max(1, result.IndexedPaths.Count), Mathf.Clamp(settings.ProjectIndexTargetCount, 1, 1000));
            result.EstimatedFiles = 2 + result.AssetParts + result.IndexParts + result.Groups.Sum(g => g.EstimatedParts) + (settings.SemanticIndexes ? 8 : 0);
        }

        internal static int EstimateParts(ProjectMarkdownExportGroup group, ProjectMarkdownExporterSettings settings, int count, long bytes)
        {
            if (count == 0) return 0;
            if (group.SplitMode == 1) return Math.Min(count, Mathf.Clamp(group.TargetFileCount, 1, 1000));
            if (group.SplitMode == 0 && !settings.SplitLargeMarkdownFiles) return 1;
            long limit = group.SplitMode == 2 ? Mathf.Clamp(group.TargetSizeKiB, 16, 65536) * 1024L : settings.MaxCharactersPerOutputFile;
            return (int)Math.Min(count, Math.Max(1, Math.Ceiling((double)bytes / limit)));
        }

        private static void NormalizeSettings(ProjectMarkdownExporterSettings settings)
        {
            settings.MaxCharactersPerOutputFile = Mathf.Max(50000, settings.MaxCharactersPerOutputFile);
            settings.MaxCharactersPerSourceFile = Mathf.Max(5000, settings.MaxCharactersPerSourceFile);
            settings.MaxTableRowsPerSection = Mathf.Max(100, settings.MaxTableRowsPerSection);

            if (settings.ExcludedPathContains == null)
                settings.ExcludedPathContains = new List<string>();

            foreach (ProjectMarkdownExportGroup group in settings.Groups)
            {
                if (group == null)
                    continue;

                if (string.IsNullOrWhiteSpace(group.DisplayName))
                    group.DisplayName = "Export Group";

                if (string.IsNullOrWhiteSpace(group.OutputFileName))
                    group.OutputFileName = MakeSafeFileName(group.DisplayName) + ".md";

                if (group.OutputFileName != Path.GetFileName(group.OutputFileName) || group.OutputFileName.Contains("\\") || group.OutputFileName.Contains(":") || group.OutputFileName == "." || group.OutputFileName == "..") throw new ArgumentException("Invalid group output filename: " + group.OutputFileName);
                if (!group.OutputFileName.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                    group.OutputFileName += ".md";

                if (group.OutputFileName.Equals("PROJECT_CONTEXT.md", StringComparison.OrdinalIgnoreCase) || group.OutputFileName.StartsWith("00_PROJECT_OVERVIEW", StringComparison.OrdinalIgnoreCase) || group.OutputFileName.StartsWith("00_ASSET_INDEX", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Reserved group output name: " + group.OutputFileName);
                group.RootFolders = NormalizeList(group.RootFolders, false);
                group.ExcludedFolders = NormalizeList(group.ExcludedFolders, false);
                group.Extensions = NormalizeList(group.Extensions, true);
                group.IncludePathContains = NormalizeList(group.IncludePathContains, false);
                group.ExcludePathContains = NormalizeList(group.ExcludePathContains, false);
            }
            var names = settings.Groups.Where(g => g != null && g.Enabled).Select(g => Path.GetFileNameWithoutExtension(g.OutputFileName)).ToArray();
            if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length || names.Any(a => names.Any(b => a != b && a.StartsWith(b + "_part", StringComparison.OrdinalIgnoreCase)))) throw new ArgumentException("Group output names must be distinct, including numbered parts.");
        }

        private static List<string> NormalizeList(List<string> values, bool extensions)
        {
            if (values == null)
                return new List<string>();

            List<string> result = new List<string>();
            foreach (string rawValue in values)
            {
                if (string.IsNullOrWhiteSpace(rawValue))
                    continue;

                string value = NormalizePath(rawValue.Trim());
                if (extensions)
                {
                    value = value.ToLowerInvariant();
                    if (!value.StartsWith(".", StringComparison.Ordinal))
                        value = "." + value;
                }

                if (!result.Contains(value, StringComparer.OrdinalIgnoreCase))
                    result.Add(value);
            }

            return result;
        }

        private static string BuildOutputDirectory(string projectRoot, ProjectMarkdownExporterSettings settings)
        {
            string rootFolder = string.IsNullOrWhiteSpace(settings.OutputRootFolder)
                ? "_ProjectMarkdownExports"
                : settings.OutputRootFolder.Trim();

            rootFolder = rootFolder.Replace('\\', '/').Trim('/');
            string folderName = settings.AddTimestampToOutputFolder
                ? "Export_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture)
                : "Export";

            if (rootFolder.Split('/').Any(x => x == ".." || x == ".") || rootFolder.Contains(":")) throw new ArgumentException("Output must be a safe project-relative folder outside Assets, Packages and ProjectSettings.");
            if (new[] { "Assets", "Packages", "ProjectSettings", "Library" }.Any(r => rootFolder.Equals(r, StringComparison.OrdinalIgnoreCase) || rootFolder.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("Output must be outside project source roots and Library.");
            return Path.Combine(projectRoot, rootFolder, folderName);
        }

        private static List<FileRecord> DiscoverFiles(
            string projectRoot,
            ProjectMarkdownExporterSettings settings,
            IReadOnlyList<ProjectMarkdownExportGroup> enabledGroups,
            Action<string> log, bool strict = true)
        {
            List<FileRecord> files = new List<FileRecord>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<string> discoveryRoots = BuildDiscoveryRoots(settings, enabledGroups);

            foreach (string discoveryRoot in discoveryRoots)
            {
                string absoluteRoot = Path.Combine(
                    projectRoot,
                    discoveryRoot.Replace('/', Path.DirectorySeparatorChar));

                if (File.Exists(absoluteRoot))
                {
                    TryAddDiscoveredFile(absoluteRoot, projectRoot, settings, enabledGroups, seenPaths, files);
                    continue;
                }

                if (!Directory.Exists(absoluteRoot))
                {
                    log?.Invoke("Discovery root does not exist: " + discoveryRoot);
                    continue;
                }

                string[] discovered;
                try
                {
                    discovered = Directory.GetFiles(absoluteRoot, "*", SearchOption.AllDirectories);
                }
                catch (Exception exception)
                {
                    if (strict) throw new IOException("Discovery failed: " + discoveryRoot, exception);
                    log?.Invoke("Failed to enumerate " + discoveryRoot + ": " + exception.Message);
                    continue;
                }

                foreach (string absolutePath in discovered)
                    TryAddDiscoveredFile(absolutePath, projectRoot, settings, enabledGroups, seenPaths, files);
            }

            return files;
        }

        private static List<string> BuildDiscoveryRoots(
            ProjectMarkdownExporterSettings settings,
            IReadOnlyList<ProjectMarkdownExportGroup> enabledGroups)
        {
            string[] supportedRoots = { "Assets", "Packages", "ProjectSettings" };

            if (settings.ExportAssetIndex || enabledGroups == null || enabledGroups.Count == 0)
                return new List<string>(supportedRoots);

            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ProjectMarkdownExportGroup group in enabledGroups)
            {
                if (group.RootFolders == null || group.RootFolders.Count == 0)
                    return new List<string>(supportedRoots);

                foreach (string rawRoot in group.RootFolders)
                {
                    string root = NormalizePath(rawRoot).Trim('/');
                    if (root.Split('/').Any(part => part == ".." || part == "."))
                        throw new ArgumentException("Invalid discovery root: " + rawRoot);
                    if (string.IsNullOrEmpty(root))
                        return new List<string>(supportedRoots);

                    bool supported = supportedRoots.Any(supportedRoot =>
                        string.Equals(root, supportedRoot, StringComparison.OrdinalIgnoreCase) ||
                        root.StartsWith(supportedRoot + "/", StringComparison.OrdinalIgnoreCase));

                    if (supported)
                        candidates.Add(root);
                }
            }

            if (candidates.Count == 0)
                return new List<string>(supportedRoots);

            List<string> ordered = candidates
                .OrderBy(root => root.Length)
                .ThenBy(root => root, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var result = new List<string>();
            foreach (string candidate in ordered)
            {
                if (result.Any(existing => IsUnderRoot(candidate, existing)))
                    continue;

                result.Add(candidate);
            }

            return result;
        }

        private static void TryAddDiscoveredFile(
            string absolutePath,
            string projectRoot,
            ProjectMarkdownExporterSettings settings,
            IReadOnlyList<ProjectMarkdownExportGroup> enabledGroups,
            HashSet<string> seenPaths,
            List<FileRecord> files)
        {
            string relativePath = ToProjectRelativePath(projectRoot, absolutePath);
            if (!seenPaths.Add(relativePath) || ShouldSkipFile(relativePath, settings))
                return;

            var record = new FileRecord
            {
                AbsolutePath = absolutePath,
                RelativePath = relativePath,
                Extension = Path.GetExtension(relativePath).ToLowerInvariant(),
                IsAssetDatabasePath = IsAssetDatabasePath(relativePath)
            };

            if (!settings.ExportAssetIndex &&
                enabledGroups != null &&
                enabledGroups.Count > 0 &&
                !enabledGroups.Any(group => MatchesGroup(record, group)))
            {
                return;
            }

            try
            {
                FileInfo fileInfo = new FileInfo(absolutePath);
                record.SizeBytes = fileInfo.Exists ? fileInfo.Length : 0;
            }
            catch (Exception ex)
            {
                throw new IOException("Cannot read file metadata: " + relativePath, ex);
            }

            PopulateAssetDatabaseInfo(record, settings);
            files.Add(record);
        }

        private static bool ShouldSkipFile(string relativePath, ProjectMarkdownExporterSettings settings)
        {
            string normalized = "/" + NormalizePath(relativePath);

            if (!settings.IncludeMetaFilesAsRegularFiles && normalized.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                return true;

            if (settings.ExcludedPathContains != null)
            {
                foreach (string rawExclude in settings.ExcludedPathContains)
                {
                    if (string.IsNullOrWhiteSpace(rawExclude))
                        continue;

                    string exclude = NormalizePath(rawExclude.Trim());
                    if (!exclude.StartsWith("/", StringComparison.Ordinal))
                        exclude = "/" + exclude;

                    if (normalized.IndexOf(exclude, StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
            }

            string fileName = Path.GetFileName(relativePath);
            if (string.Equals(fileName, ".DS_Store", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fileName, "Thumbs.db", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private static void PopulateAssetDatabaseInfo(FileRecord record, ProjectMarkdownExporterSettings settings)
        {
            if (!record.IsAssetDatabasePath)
                return;

            try
            {
                if (settings.IncludeAssetGuid)
                    record.Guid = AssetDatabase.AssetPathToGUID(record.RelativePath);

                Type assetType = AssetDatabase.GetMainAssetTypeAtPath(record.RelativePath);
                record.AssetType = assetType != null ? assetType.FullName : Unknown;

                if (settings.IncludeImporterType)
                {
                    AssetImporter importer = AssetImporter.GetAtPath(record.RelativePath);
                    record.ImporterType = importer != null ? importer.GetType().FullName : Unknown;
                }
            }
            catch
            {
                record.AssetType = Unknown;
                record.ImporterType = Unknown;
            }
        }

        internal static bool FolderIncluded(string path, ProjectMarkdownExportGroup group)
        {
            int best = -1;
            bool included = !group.ExplicitFolderSelection && (group.RootFolders == null || group.RootFolders.Count == 0);
            if (group.RootFolders != null)
                foreach (var root in group.RootFolders)
                    if (root.Length > best && IsUnderRoot(path, root)) { best = root.Length; included = true; }
            if (group.ExcludedFolders != null)
                foreach (var root in group.ExcludedFolders)
                    if (root.Length >= best && IsUnderRoot(path, root)) { best = root.Length; included = false; }
            return included;
        }

        private static bool MatchesGroup(FileRecord file, ProjectMarkdownExportGroup group)
        {
            if (!FolderIncluded(file.RelativePath, group)) return false;

            if (group.Extensions != null && group.Extensions.Count > 0)
            {
                if (!group.Extensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase))
                    return false;
            }
            else if (!IsKnownTextExtension(file.Extension))
            {
                return false;
            }

            if (group.IncludePathContains != null && group.IncludePathContains.Count > 0)
            {
                bool includeMatch = false;
                foreach (string include in group.IncludePathContains)
                {
                    if (ContainsPathPart(file.RelativePath, include))
                    {
                        includeMatch = true;
                        break;
                    }
                }

                if (!includeMatch)
                    return false;
            }

            if (group.ExcludePathContains != null)
            {
                foreach (string exclude in group.ExcludePathContains)
                {
                    if (ContainsPathPart(file.RelativePath, exclude))
                        return false;
                }
            }

            return true;
        }

        private static void ExportGroup(
            string projectRoot,
            string outputDirectory,
            ProjectMarkdownExporterSettings settings,
            ProjectMarkdownExportGroup group,
            IReadOnlyList<FileRecord> files,
            ExportResult result)
        {
            using (MarkdownChunkWriter writer = new MarkdownChunkWriter(outputDirectory, group.OutputFileName, group.DisplayName, settings.SplitLargeMarkdownFiles, settings.MaxCharactersPerOutputFile, group.SplitMode, group.TargetFileCount, group.TargetSizeKiB))
            {
                writer.AppendLine("Generated: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                writer.AppendLine("Unity: " + Application.unityVersion);
                writer.AppendLine("Mode: " + group.ContentMode);
                writer.AppendLine("Files: " + files.Count);
                writer.AppendLine();

                AppendFileTable(writer, files, settings, "Files in this export", settings.MaxTableRowsPerSection);

                foreach (FileRecord file in files)
                {
                    writer.BeginSection();
                    writer.AppendLine();
                    writer.AppendLine("---");
                    writer.AppendLine();
                    writer.AppendLine("## " + EscapeMarkdownHeading(file.RelativePath));
                    AppendFileMetadata(writer, file, settings);

                    if (settings.ScanSecrets && DumperContextTools.SensitivePath(file.RelativePath))
                    {
                        DumperContextTools.RecordSensitive(file.RelativePath, settings.RedactSecrets);
                        Debug.LogWarning("[Project Dumper] Sensitive file: " + file.RelativePath);
                        if (settings.RedactSecrets) { writer.AppendLine("> Content omitted by sensitive-file policy; raw fingerprint retained."); continue; }
                    }
                    switch (group.ContentMode)
                    {
                        case ProjectMarkdownContentMode.IndexOnly:
                            break;

                        case ProjectMarkdownContentMode.CSharpCode:
                            AppendRawFile(writer, file, "csharp", settings.MaxCharactersPerSourceFile, settings);
                            break;

                        case ProjectMarkdownContentMode.UnityObjectJson:
                            AppendUnityObjectJson(writer, file, settings);
                            if (group.IncludeRawText)
                                AppendRawFile(writer, file, GuessFenceLanguage(file.Extension), settings.MaxCharactersPerSourceFile, settings);
                            break;

                        case ProjectMarkdownContentMode.PrefabSummaryAndYaml:
                            AppendPrefabOrSceneSummary(writer, file, settings);
                            if (group.IncludeRawText && !settings.CompactHierarchy)
                                AppendRawFile(writer, file, GuessFenceLanguage(file.Extension), settings.MaxCharactersPerSourceFile, settings);
                            break;

                        case ProjectMarkdownContentMode.RawText:
                        default:
                            if (group.IncludeRawText)
                                AppendRawFile(writer, file, GuessFenceLanguage(file.Extension), settings.MaxCharactersPerSourceFile, settings);
                            break;
                    }

                    if (group.IncludeMetaFile)
                        AppendMetaFileIfExists(writer, file, settings);
                }

                writer.Flush();
                result.WrittenFiles.AddRange(writer.WrittenFiles);
            }
        }

        private static void AppendFileMetadata(MarkdownChunkWriter writer, FileRecord file, ProjectMarkdownExporterSettings settings)
        {
            writer.AppendLine();
            writer.AppendLine("| Property | Value |");
            writer.AppendLine("|---|---|");
            writer.AppendLine("| Path | `" + EscapeTableCell(file.RelativePath) + "` |");
            writer.AppendLine("| Extension | `" + EscapeTableCell(file.Extension) + "` |");

            if (settings.IncludeFileSize)
                writer.AppendLine("| Size | " + FormatBytes(file.SizeBytes) + " |");

            if (settings.IncludeAssetGuid && !string.IsNullOrEmpty(file.Guid))
                writer.AppendLine("| GUID | `" + EscapeTableCell(file.Guid) + "` |");

            if (!string.IsNullOrEmpty(file.AssetType))
                writer.AppendLine("| Asset Type | `" + EscapeTableCell(file.AssetType) + "` |");

            if (settings.IncludeImporterType && !string.IsNullOrEmpty(file.ImporterType))
                writer.AppendLine("| Importer | `" + EscapeTableCell(file.ImporterType) + "` |");

            if (settings.IncludeLineCount && TryGetLineCount(file, out int lineCount))
                writer.AppendLine("| Lines | " + lineCount.ToString(CultureInfo.InvariantCulture) + " |");

            if (settings.IncludeAssetLabels && file.IsAssetDatabasePath)
            {
                string labels = GetAssetLabels(file.RelativePath);
                if (!string.IsNullOrEmpty(labels))
                    writer.AppendLine("| Labels | " + EscapeTableCell(labels) + " |");
            }

            writer.AppendLine();
        }

        private static void AppendRawFile(MarkdownChunkWriter writer, FileRecord file, string fenceLanguage, int maxCharacters, ProjectMarkdownExporterSettings settings)
        {
            if (!TryReadText(file.AbsolutePath, out string text, out string error))
            {
                writer.AppendLine("> Could not read as text: " + EscapeMarkdownText(error));
                writer.AppendLine();
                return;
            }

            text = DumperContextTools.Protect(text, settings, file.RelativePath);
            bool truncated = text.Length > maxCharacters;
            if (truncated)
                text = text.Substring(0, maxCharacters);

            writer.AppendLine("`​``" + fenceLanguage);
            writer.AppendLine(EscapeCodeFenceContent(text));
            if (truncated)
            {
                writer.AppendLine();
                writer.AppendLine("/* TRUNCATED: source file exceeded MaxCharactersPerSourceFile = " + maxCharacters.ToString(CultureInfo.InvariantCulture) + " */");
            }
            writer.AppendLine("`​``");
        }

        private static void AppendMetaFileIfExists(MarkdownChunkWriter writer, FileRecord file, ProjectMarkdownExporterSettings settings)
        {
            string metaPath = file.AbsolutePath + ".meta";
            if (!File.Exists(metaPath))
                return;

            writer.AppendLine();
            writer.AppendLine("### Meta file");
            writer.AppendLine();

            FileRecord metaRecord = new FileRecord
            {
                AbsolutePath = metaPath,
                RelativePath = file.RelativePath + ".meta",
                Extension = ".meta",
                SizeBytes = new FileInfo(metaPath).Length
            };

            AppendRawFile(writer, metaRecord, "yaml", settings.MaxCharactersPerSourceFile, settings);
        }

        private static void AppendUnityObjectJson(MarkdownChunkWriter writer, FileRecord file, ProjectMarkdownExporterSettings settings)
        {
            if (!file.IsAssetDatabasePath)
            {
                writer.AppendLine("> Not an AssetDatabase path. Skipped Unity object JSON export.");
                return;
            }

            UnityEngine.Object[] objects;
            try
            {
                objects = AssetDatabase.LoadAllAssetsAtPath(file.RelativePath);
            }
            catch (Exception exception)
            {
                writer.AppendLine("> Failed to load Unity objects: " + EscapeMarkdownText(exception.Message));
                return;
            }

            if (objects == null || objects.Length == 0)
            {
                writer.AppendLine("> No Unity objects loaded from this asset.");
                return;
            }

            int exportedCount = 0;
            int skippedNonScriptableObjects = 0;
            foreach (UnityEngine.Object unityObject in objects)
            {
                if (unityObject == null)
                    continue;

                if (!(unityObject is ScriptableObject))
                {
                    skippedNonScriptableObjects++;
                    continue;
                }

                Type type = unityObject.GetType();
                bool isScriptableObject = true;
                bool isMainAsset = AssetDatabase.IsMainAsset(unityObject);
                bool isSubAsset = AssetDatabase.IsSubAsset(unityObject);

                writer.AppendLine("### Unity Object: " + EscapeMarkdownHeading(unityObject.name));
                writer.AppendLine();
                writer.AppendLine("| Property | Value |");
                writer.AppendLine("|---|---|");
                writer.AppendLine("| Type | `" + EscapeTableCell(type.FullName) + "` |");
                writer.AppendLine("| Main Asset | `" + isMainAsset + "` |");
                writer.AppendLine("| Sub Asset | `" + isSubAsset + "` |");
                writer.AppendLine("| ScriptableObject | `" + isScriptableObject + "` |");
                writer.AppendLine();

                try
                {
                    string json = DumperContextTools.Protect(EditorJsonUtility.ToJson(unityObject, true), settings, file.RelativePath);
                    if (!string.IsNullOrWhiteSpace(json))
                    {
                        bool truncated = json.Length > settings.MaxCharactersPerSourceFile;
                        if (truncated)
                            json = json.Substring(0, settings.MaxCharactersPerSourceFile);

                        writer.AppendLine("`​``json");
                        writer.AppendLine(EscapeCodeFenceContent(json));
                        if (truncated)
                            writer.AppendLine("/* TRUNCATED: serialized object exceeded MaxCharactersPerSourceFile */");
                        writer.AppendLine("`​``");
                        writer.AppendLine();
                        exportedCount++;
                    }
                }
                catch (Exception exception)
                {
                    writer.AppendLine("> Failed to serialize object with EditorJsonUtility: " + EscapeMarkdownText(exception.Message));
                    writer.AppendLine();
                }
            }

            if (skippedNonScriptableObjects > 0)
            {
                writer.AppendLine("> Skipped " + skippedNonScriptableObjects.ToString(CultureInfo.InvariantCulture) +
                                  " non-ScriptableObject sub-asset(s).");
                writer.AppendLine();
            }

            if (exportedCount == 0)
                writer.AppendLine("> No serializable ScriptableObject JSON was produced.");
        }

        private static void AppendPrefabOrSceneSummary(MarkdownChunkWriter writer, FileRecord file, ProjectMarkdownExporterSettings settings)
        {
            if (!file.IsAssetDatabasePath)
                return;

            if (string.Equals(file.Extension, ".prefab", StringComparison.OrdinalIgnoreCase))
            {
                AppendPrefabSummary(writer, file);
                if (settings.CompactHierarchy)
                {
                    var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(file.RelativePath);
                    if (prefab != null)
                    {
                        writer.AppendLine("#### Hierarchy and components");
                        var ts = prefab.GetComponentsInChildren<Transform>(true);
                        foreach (var t in ts.Take(Mathf.Clamp(settings.HierarchyLimit, 1, 20000)))
                        {
                            var parts = new List<string>(); for (var cur = t; cur != null; cur = cur.parent) { parts.Add(cur.name); if (cur == prefab.transform) break; } parts.Reverse();
                            writer.AppendLine("- " + EscapeMarkdownText(string.Join("/", parts)) + " : " + string.Join(", ", t.GetComponents<Component>().Select(c => c == null ? "[missing]" : c.GetType().FullName)));
                        }
                        if (ts.Length > settings.HierarchyLimit) writer.AppendLine("> Hierarchy truncated.");
                    }
                }
                return;
            }

            if (string.Equals(file.Extension, ".unity", StringComparison.OrdinalIgnoreCase))
            {
                AppendSceneSummary(writer, file);
                if (settings.CompactHierarchy && TryReadText(file.AbsolutePath, out var yaml, out var error))
                {
                    writer.AppendLine("#### Local YAML hierarchy (nested prefab instances may be unresolved)");
                    writer.AppendLine("`​``text"); writer.AppendLine(EscapeCodeFenceContent(DumperContextTools.Protect(DumperContextTools.SceneHierarchy(yaml, Mathf.Clamp(settings.HierarchyLimit, 1, 20000)), settings, file.RelativePath))); writer.AppendLine("`​``");
                }
            }
        }

        private static void AppendPrefabSummary(MarkdownChunkWriter writer, FileRecord file)
        {
            GameObject prefab = null;
            try
            {
                prefab = AssetDatabase.LoadAssetAtPath<GameObject>(file.RelativePath);
            }
            catch (Exception exception)
            {
                writer.AppendLine("> Failed to load prefab summary: " + EscapeMarkdownText(exception.Message));
                return;
            }

            if (prefab == null)
            {
                writer.AppendLine("> Prefab could not be loaded as GameObject.");
                return;
            }

            Transform[] transforms = prefab.GetComponentsInChildren<Transform>(true);
            Component[] components = prefab.GetComponentsInChildren<Component>(true);
            Dictionary<string, int> componentCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int missingScripts = 0;

            foreach (Component component in components)
            {
                if (component == null)
                {
                    missingScripts++;
                    continue;
                }

                string typeName = component.GetType().FullName;
                if (!componentCounts.ContainsKey(typeName))
                    componentCounts[typeName] = 0;
                componentCounts[typeName]++;
            }

            writer.AppendLine("### Prefab summary");
            writer.AppendLine();
            writer.AppendLine("| Property | Value |");
            writer.AppendLine("|---|---|");
            writer.AppendLine("| Root name | `" + EscapeTableCell(prefab.name) + "` |");
            writer.AppendLine("| GameObjects | " + transforms.Length.ToString(CultureInfo.InvariantCulture) + " |");
            writer.AppendLine("| Components | " + components.Length.ToString(CultureInfo.InvariantCulture) + " |");
            writer.AppendLine("| Missing scripts | " + missingScripts.ToString(CultureInfo.InvariantCulture) + " |");
            writer.AppendLine();

            writer.AppendLine("#### Component counts");
            writer.AppendLine();
            writer.AppendLine("| Component | Count |");
            writer.AppendLine("|---|---:|");

            foreach (KeyValuePair<string, int> pair in componentCounts.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Take(120))
                writer.AppendLine("| `" + EscapeTableCell(pair.Key) + "` | " + pair.Value.ToString(CultureInfo.InvariantCulture) + " |");

            writer.AppendLine();
        }

        private static void AppendSceneSummary(MarkdownChunkWriter writer, FileRecord file)
        {
            bool enabledInBuild = false;
            int buildIndex = -1;

            EditorBuildSettingsScene[] scenes = EditorBuildSettings.scenes;
            for (int i = 0; i < scenes.Length; i++)
            {
                if (string.Equals(scenes[i].path, file.RelativePath, StringComparison.OrdinalIgnoreCase))
                {
                    enabledInBuild = scenes[i].enabled;
                    buildIndex = i;
                    break;
                }
            }

            writer.AppendLine("### Scene summary");
            writer.AppendLine();
            writer.AppendLine("| Property | Value |");
            writer.AppendLine("|---|---|");
            writer.AppendLine("| In Build Settings | `" + (buildIndex >= 0) + "` |");
            writer.AppendLine("| Build Index | " + (buildIndex >= 0 ? buildIndex.ToString(CultureInfo.InvariantCulture) : Unknown) + " |");
            writer.AppendLine("| Enabled In Build | `" + enabledInBuild + "` |");
            writer.AppendLine();
            writer.AppendLine("> Scene contents may be exported as YAML or a compact local hierarchy. The exporter does not open scenes automatically.");
            writer.AppendLine();
        }

        private static void ExportAssetIndex(string outputDirectory, ProjectMarkdownExporterSettings settings, IReadOnlyList<FileRecord> allFiles, ExportResult result)
        {
            List<FileRecord> assets = allFiles
                .Where(file => file.IsAssetDatabasePath)
                .OrderBy(file => file.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToList();

            result.TotalAssetsIndexed = assets.Count;

            int count = Math.Min(Math.Max(1, assets.Count), Mathf.Clamp(settings.AssetIndexTargetCount, 1, 1000));
            var batches = new List<List<FileRecord>>();
            if (settings.AssetIndexSplitMode == 1)
            {
                for (int i = 0; i < count; i++)
                {
                    int start = (int)((long)i * assets.Count / count);
                    int end = (int)((long)(i + 1) * assets.Count / count);
                    batches.Add(assets.GetRange(start, end - start));
                }
            }
            else
            {
                long limit = Mathf.Clamp(settings.AssetIndexTargetKiB, 16, 65536) * 1024L;
                var batch = new List<FileRecord>(); long bytes = 1024;
                foreach (var f in assets)
                {
                    long row = Encoding.UTF8.GetByteCount(AssetTableRow(f, settings)) + 2;
                    if (batch.Count > 0 && bytes + row > limit) { batches.Add(batch); batch = new List<FileRecord>(); bytes = 1024; }
                    batch.Add(f); bytes += row;
                }
                batches.Add(batch);
            }
            for (int i = 0; i < batches.Count; i++)
            {
                string name = batches.Count == 1 ? "00_ASSET_INDEX.md" : $"00_ASSET_INDEX_part{i + 1:000}.md";
                using (var writer = new MarkdownChunkWriter(outputDirectory, name, "Asset Index", false, int.MaxValue))
                {
                    writer.AppendLine($"Part {i + 1}/{batches.Count}; total assets: {assets.Count}");
                    if (i == 0) { AppendExtensionSummary(writer, assets, "Asset extension summary"); AppendAssetTypeSummary(writer, assets); }
                    AppendFileTable(writer, batches[i], settings, "Assets", int.MaxValue);
                    writer.Flush(); result.WrittenFiles.AddRange(writer.WrittenFiles);
                }
            }
        }

        private static string AssetTableRow(FileRecord file, ProjectMarkdownExporterSettings settings)
        {
            return "| `" + EscapeTableCell(file.RelativePath) + "` | `" + EscapeTableCell(file.Extension) + "` |" +
                (settings.IncludeFileSize ? " " + FormatBytes(file.SizeBytes) + " |" : "") +
                (settings.IncludeAssetGuid ? " `" + EscapeTableCell(file.Guid) + "` |" : "") +
                " `" + EscapeTableCell(file.AssetType) + "` | `" + EscapeTableCell(file.ImporterType) + "` |";
        }

        private static void ExportOverview(
            string outputDirectory,
            ProjectMarkdownExporterSettings settings,
            IReadOnlyList<FileRecord> allFiles,
            IReadOnlyList<ProjectMarkdownExportGroup> groups,
            ExportResult result)
        {
            using (MarkdownChunkWriter writer = new MarkdownChunkWriter(outputDirectory, "00_PROJECT_OVERVIEW.md", "Project Markdown Export Overview", false, int.MaxValue))
            {
                writer.AppendLine("Generated: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                writer.AppendLine();
                writer.AppendLine("## Environment");
                writer.AppendLine();
                writer.AppendLine("| Property | Value |");
                writer.AppendLine("|---|---|");
                writer.AppendLine("| Unity Version | `" + EscapeTableCell(Application.unityVersion) + "` |");
                writer.AppendLine("| Platform | `" + EscapeTableCell(Application.platform.ToString()) + "` |");
                writer.AppendLine("| Active Build Target | `" + EscapeTableCell(EditorUserBuildSettings.activeBuildTarget.ToString()) + "` |");
                writer.AppendLine("| Selected Build Target Group | `" + EscapeTableCell(EditorUserBuildSettings.selectedBuildTargetGroup.ToString()) + "` |");
                writer.AppendLine("| Project Root | (local path omitted) |");
                writer.AppendLine();

                AppendPlayerSettingsSummary(writer);
                AppendBuildScenesSummary(writer);

                writer.AppendLine("## Export summary");
                writer.AppendLine();
                writer.AppendLine("| Metric | Value |");
                writer.AppendLine("|---|---:|");
                writer.AppendLine("| Files discovered | " + result.TotalFilesDiscovered.ToString(CultureInfo.InvariantCulture) + " |");
                writer.AppendLine("| Files matched by groups | " + result.TotalFilesExported.ToString(CultureInfo.InvariantCulture) + " |");
                writer.AppendLine("| Assets indexed | " + result.TotalAssetsIndexed.ToString(CultureInfo.InvariantCulture) + " |");
                writer.AppendLine("| Output files written | " + result.WrittenFiles.Count.ToString(CultureInfo.InvariantCulture) + " |");
                writer.AppendLine();

                writer.AppendLine("## Group counts");
                writer.AppendLine();
                writer.AppendLine("| Group | Output | Matched files |");
                writer.AppendLine("|---|---|---:|");
                foreach (ProjectMarkdownExportGroup group in groups)
                {
                    int count = result.GroupFileCounts.TryGetValue(group.DisplayName, out int value) ? value : 0;
                    writer.AppendLine("| " + EscapeTableCell(group.DisplayName) + " | `" + EscapeTableCell(group.OutputFileName) + "` | " + count.ToString(CultureInfo.InvariantCulture) + " |");
                }
                writer.AppendLine();

                AppendExtensionSummary(writer, allFiles, "Discovered file extension summary");

                writer.AppendLine("## Written output files");
                writer.AppendLine();
                writer.AppendLine("| File | Size |");
                writer.AppendLine("|---|---:|");
                foreach (string file in result.WrittenFiles.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    string absolute = Path.Combine(outputDirectory, file);
                    long size = File.Exists(absolute) ? new FileInfo(absolute).Length : 0;
                    writer.AppendLine("| `" + EscapeTableCell(file) + "` | " + FormatBytes(size) + " |");
                }
                writer.AppendLine();

                writer.Flush();
                result.WrittenFiles.AddRange(writer.WrittenFiles);
            }
        }

        private static void AppendPlayerSettingsSummary(MarkdownChunkWriter writer)
        {
            writer.AppendLine("## Player settings snapshot");
            writer.AppendLine();
            writer.AppendLine("| Property | Value |");
            writer.AppendLine("|---|---|");
            writer.AppendLine("| Product Name | `" + EscapeTableCell(PlayerSettings.productName) + "` |");
            writer.AppendLine("| Company Name | `" + EscapeTableCell(PlayerSettings.companyName) + "` |");
            writer.AppendLine("| Bundle Version | `" + EscapeTableCell(PlayerSettings.bundleVersion) + "` |");

            try
            {
                BuildTargetGroup group = EditorUserBuildSettings.selectedBuildTargetGroup;
                writer.AppendLine("| Scripting Backend | `" + EscapeTableCell(PlayerSettings.GetScriptingBackend(NamedBuildTarget.FromBuildTargetGroup(group)).ToString()) + "` |");
                writer.AppendLine("| API Compatibility | `" + EscapeTableCell(PlayerSettings.GetApiCompatibilityLevel(NamedBuildTarget.FromBuildTargetGroup(group)).ToString()) + "` |");
                writer.AppendLine("| Scripting Defines | `" + EscapeTableCell(PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.FromBuildTargetGroup(group))) + "` |");
            }
            catch (Exception exception)
            {
                writer.AppendLine("| Build Target Settings | `Unavailable: " + EscapeTableCell(exception.Message) + "` |");
            }

            writer.AppendLine();
        }

        private static void AppendBuildScenesSummary(MarkdownChunkWriter writer)
        {
            writer.AppendLine("## Build scenes");
            writer.AppendLine();
            writer.AppendLine("| Index | Enabled | Path |");
            writer.AppendLine("|---:|---|---|");

            EditorBuildSettingsScene[] scenes = EditorBuildSettings.scenes;
            for (int i = 0; i < scenes.Length; i++)
            {
                EditorBuildSettingsScene scene = scenes[i];
                writer.AppendLine("| " + i.ToString(CultureInfo.InvariantCulture) + " | `" + scene.enabled + "` | `" + EscapeTableCell(scene.path) + "` |");
            }

            if (scenes.Length == 0)
                writer.AppendLine("| - | - | No scenes in Build Settings | ");

            writer.AppendLine();
        }

        private static void AppendExtensionSummary(MarkdownChunkWriter writer, IEnumerable<FileRecord> files, string title)
        {
            writer.AppendLine("## " + EscapeMarkdownHeading(title));
            writer.AppendLine();
            writer.AppendLine("| Extension | Files | Size |");
            writer.AppendLine("|---|---:|---:|");

            foreach (var group in files.GroupBy(file => string.IsNullOrEmpty(file.Extension) ? "[none]" : file.Extension.ToLowerInvariant())
                         .OrderByDescending(g => g.Count())
                         .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                long size = group.Sum(file => file.SizeBytes);
                writer.AppendLine("| `" + EscapeTableCell(group.Key) + "` | " + group.Count().ToString(CultureInfo.InvariantCulture) + " | " + FormatBytes(size) + " |");
            }

            writer.AppendLine();
        }

        private static void AppendAssetTypeSummary(MarkdownChunkWriter writer, IEnumerable<FileRecord> files)
        {
            writer.AppendLine("## Asset type summary");
            writer.AppendLine();
            writer.AppendLine("| Asset Type | Files |");
            writer.AppendLine("|---|---:|");

            foreach (var group in files.GroupBy(file => string.IsNullOrEmpty(file.AssetType) ? Unknown : file.AssetType)
                         .OrderByDescending(g => g.Count())
                         .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                writer.AppendLine("| `" + EscapeTableCell(group.Key) + "` | " + group.Count().ToString(CultureInfo.InvariantCulture) + " |");
            }

            writer.AppendLine();
        }

        private static void AppendFileTable(MarkdownChunkWriter writer, IReadOnlyList<FileRecord> files, ProjectMarkdownExporterSettings settings, string title, int maxRows)
        {
            writer.AppendLine("## " + EscapeMarkdownHeading(title));
            writer.AppendLine();

            int rows = Math.Min(files.Count, maxRows);
            writer.Append("| Path | Ext |");
            if (settings.IncludeFileSize)
                writer.Append(" Size |");
            if (settings.IncludeAssetGuid)
                writer.Append(" GUID |");
            writer.Append(" Type | Importer |");
            writer.AppendLine();

            writer.Append("|---|---|");
            if (settings.IncludeFileSize)
                writer.Append("---:|");
            if (settings.IncludeAssetGuid)
                writer.Append("---|");
            writer.Append("---|---|");
            writer.AppendLine();

            for (int i = 0; i < rows; i++)
            {
                FileRecord file = files[i];
                writer.AppendLine(AssetTableRow(file, settings));
            }

            if (files.Count > rows)
                writer.AppendLine("\n> Table truncated: " + rows.ToString(CultureInfo.InvariantCulture) + " of " + files.Count.ToString(CultureInfo.InvariantCulture) + " rows shown.");

            writer.AppendLine();
        }

        private static bool TryGetLineCount(FileRecord file, out int lineCount)
        {
            if (file.LineCount >= 0)
            {
                lineCount = file.LineCount;
                return true;
            }

            lineCount = -1;
            if (!IsKnownTextExtension(file.Extension) || file.SizeBytes > 8L * 1024L * 1024L)
                return false;

            try
            {
                int count = 0;
                using (StreamReader reader = new StreamReader(file.AbsolutePath, Encoding.UTF8, true))
                {
                    while (reader.ReadLine() != null)
                        count++;
                }

                file.LineCount = count;
                lineCount = count;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string GetAssetLabels(string assetPath)
        {
            try
            {
                string[] labels = AssetDatabase.GetLabels(AssetDatabase.LoadMainAssetAtPath(assetPath));
                return labels != null && labels.Length > 0 ? string.Join(", ", labels) : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool TryReadText(string absolutePath, out string text, out string error)
        {
            text = string.Empty;
            error = string.Empty;

            try
            {
                byte[] bytes = File.ReadAllBytes(absolutePath);
                if (bytes.Any(b => b == 0))
                {
                    error = "file contains null bytes and is likely binary";
                    return false;
                }

                text = File.ReadAllText(absolutePath, Encoding.UTF8);
                return true;
            }
            catch (Exception exception)
            {
                error = exception.Message;
                return false;
            }
        }

        private static bool IsKnownTextExtension(string extension)
        {
            if (string.IsNullOrEmpty(extension))
                return false;

            switch (extension.ToLowerInvariant())
            {
                case ".cs":
                case ".asmdef":
                case ".asmref":
                case ".rsp":
                case ".json":
                case ".asset":
                case ".prefab":
                case ".unity":
                case ".mat":
                case ".controller":
                case ".overridecontroller":
                case ".anim":
                case ".playable":
                case ".mixer":
                case ".shader":
                case ".hlsl":
                case ".cginc":
                case ".compute":
                case ".shadergraph":
                case ".shadersubgraph":
                case ".uxml":
                case ".uss":
                case ".md":
                case ".txt":
                case ".csv":
                case ".tsv":
                case ".xml":
                case ".yaml":
                case ".yml":
                case ".ini":
                case ".cfg":
                case ".config":
                case ".properties":
                case ".gradle":
                case ".template":
                case ".plist":
                case ".bytes":
                    return true;
                default:
                    return false;
            }
        }

        private static string GuessFenceLanguage(string extension)
        {
            switch ((extension ?? string.Empty).ToLowerInvariant())
            {
                case ".cs": return "csharp";
                case ".json":
                case ".asmdef":
                case ".asmref": return "json";
                case ".xml":
                case ".uxml":
                case ".plist": return "xml";
                case ".shader":
                case ".hlsl":
                case ".cginc":
                case ".compute": return "hlsl";
                case ".uss": return "css";
                case ".md": return "markdown";
                case ".gradle": return "gradle";
                case ".asset":
                case ".prefab":
                case ".unity":
                case ".mat":
                case ".controller":
                case ".overridecontroller":
                case ".anim":
                case ".playable":
                case ".mixer":
                case ".yaml":
                case ".yml":
                case ".meta": return "yaml";
                default: return string.Empty;
            }
        }

        private static bool IsAssetDatabasePath(string relativePath)
        {
            return relativePath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) ||
                   relativePath.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsUnderRoot(string relativePath, string root)
        {
            if (string.IsNullOrWhiteSpace(root))
                return true;

            string normalizedPath = NormalizePath(relativePath).Trim('/');
            string normalizedRoot = NormalizePath(root).Trim('/');

            return string.Equals(normalizedPath, normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
                   normalizedPath.StartsWith(normalizedRoot + "/", StringComparison.OrdinalIgnoreCase);
        }

        private static bool ContainsPathPart(string relativePath, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;

            string path = "/" + NormalizePath(relativePath).Trim('/');
            string needle = NormalizePath(value.Trim());
            if (!needle.StartsWith("/", StringComparison.Ordinal))
                needle = "/" + needle;

            return path.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string GetProjectRoot()
        {
            return Directory.GetParent(Application.dataPath).FullName;
        }

        private static string ToProjectRelativePath(string projectRoot, string absolutePath)
        {
            string fullRoot = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string fullPath = Path.GetFullPath(absolutePath);
            string relative = fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)
                ? fullPath.Substring(fullRoot.Length)
                : absolutePath;

            return NormalizePath(relative);
        }

        private static string NormalizePath(string path)
        {
            return string.IsNullOrEmpty(path) ? string.Empty : path.Replace('\\', '/');
        }

        private static string MakeSafeFileName(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return "Export";

            char[] invalid = Path.GetInvalidFileNameChars();
            StringBuilder builder = new StringBuilder(value.Length);
            foreach (char character in value)
                builder.Append(invalid.Contains(character) ? '_' : character);

            return builder.ToString().Replace(' ', '_');
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024L)
                return bytes.ToString(CultureInfo.InvariantCulture) + " B";

            double value = bytes / 1024d;
            if (value < 1024d)
                return value.ToString("0.##", CultureInfo.InvariantCulture) + " KB";

            value /= 1024d;
            if (value < 1024d)
                return value.ToString("0.##", CultureInfo.InvariantCulture) + " MB";

            value /= 1024d;
            return value.ToString("0.##", CultureInfo.InvariantCulture) + " GB";
        }

        private static string EscapeCodeFenceContent(string text)
        {
            return (text ?? string.Empty).Replace("`​``", "`\u200B``");
        }

        private static string EscapeMarkdownHeading(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            return text.Replace("#", "\\#").Replace("\r", string.Empty).Replace("\n", " ");
        }

        private static string EscapeMarkdownText(string text)
        {
            return (text ?? string.Empty).Replace("\r", string.Empty).Replace("\n", " ");
        }

        private static string EscapeTableCell(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            return text.Replace("|", "\\|").Replace("\r", string.Empty).Replace("\n", "<br>");
        }

        private sealed class MarkdownChunkWriter : IDisposable
        {
            private readonly string _outputDirectory;
            private readonly string _baseFileName;
            private readonly string _title;
            private readonly bool _split;
            private readonly int _maxCharacters;
            private readonly StringBuilder _builder = new StringBuilder(128 * 1024);
            private int _part = 1;
            private readonly int _mode, _targetCount;
            private readonly long _targetBytes;
            private readonly List<string> _sections = new List<string>();
            public void BeginSection()
            {
                if (_mode == 0) return;
                _sections.Add(_builder.ToString());
                _builder.Clear();
            }

            private bool _hasWrittenAnyPart;

            public readonly List<string> WrittenFiles = new List<string>();

            public MarkdownChunkWriter(string outputDirectory, string baseFileName, string title, bool split, int maxCharacters, int mode = 0, int targetCount = 4, int targetSizeKiB = 256)
            {
                _mode = mode; _targetCount = Mathf.Clamp(targetCount, 1, 1000);
                _targetBytes = Mathf.Clamp(targetSizeKiB, 16, 65536) * 1024L;
                _outputDirectory = outputDirectory;
                _baseFileName = string.IsNullOrWhiteSpace(baseFileName) ? "Export.md" : baseFileName;
                _title = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(_baseFileName) : title;
                _split = split;
                _maxCharacters = Mathf.Max(50000, maxCharacters);
                AppendChunkHeader();
            }

            public void Append(string text)
            {
                text = text ?? string.Empty;
                if (_mode == 0 && _split && _builder.Length > 0 && _builder.Length + text.Length > _maxCharacters)
                    FlushInternal(false);

                _builder.Append(text);
            }

            public void AppendLine()
            {
                Append(Environment.NewLine);
            }

            public void AppendLine(string text)
            {
                Append((text ?? string.Empty) + Environment.NewLine);
            }

            public void Flush()
            {
                if (_mode == 0) { FlushInternal(true); return; }
                if (_hasWrittenAnyPart) return;
                if (_builder.Length > 0) _sections.Add(_builder.ToString());
                _builder.Clear();
                if (_sections.Count == 0) return;
                string intro = _sections[0];
                var sections = _sections.Skip(1).ToList();
                var sizes = sections.Select(x => (long)Encoding.UTF8.GetByteCount(x)).ToArray();
                long remaining = sizes.Sum() + Encoding.UTF8.GetByteCount(intro);
                int parts = _mode == 1 ? Math.Min(_targetCount, Math.Max(1, sections.Count)) : int.MaxValue;
                int index = 0;
                int outputCount = 0;
                do
                {
                    var part = new StringBuilder(outputCount == 0 ? intro : "# " + _title + " — continued\n\n");
                    long bytes = Encoding.UTF8.GetByteCount(part.ToString());
                    long target = _mode == 1 ? (long)Math.Ceiling((double)remaining / Math.Max(1, parts - outputCount)) : _targetBytes;
                    int start = index;
                    while (index < sections.Count)
                    {
                        if (index > start && (_mode == 1 ? sections.Count - index <= parts - outputCount - 1 || (bytes + sizes[index] > target && parts - outputCount > 1) : bytes + sizes[index] > target)) break;
                        part.Append(sections[index]); bytes += sizes[index++];
                    }
                    remaining -= bytes;
                    outputCount++;
                    WriteFile(BuildPartFileName(_baseFileName, outputCount), part.ToString());
                } while (index < sections.Count);
                if (outputCount == 1)
                {
                    string numbered = BuildPartFileName(_baseFileName, 1);
                    File.Move(Path.Combine(_outputDirectory, numbered), Path.Combine(_outputDirectory, _baseFileName));
                    WrittenFiles.Remove(numbered); WrittenFiles.Add(_baseFileName);
                }
                _sections.Clear();
            }

            public void Dispose()
            {
                Flush();
            }

            private void AppendChunkHeader()
            {
                _builder.Append("# ").Append(_title);
                if (_split)
                    _builder.Append(" — part ").Append(_part.ToString("000", CultureInfo.InvariantCulture));
                _builder.AppendLine();
                _builder.AppendLine();
            }

            private void FlushInternal(bool final)
            {
                if (_builder.Length == 0)
                    return;

                if (final && !_hasWrittenAnyPart && !_split)
                {
                    WriteFile(_baseFileName, _builder.ToString());
                    _builder.Length = 0;
                    return;
                }

                if (final && !_hasWrittenAnyPart && _split)
                {
                    WriteFile(_baseFileName, _builder.ToString());
                    _builder.Length = 0;
                    return;
                }

                string fileName = BuildPartFileName(_baseFileName, _part);
                WriteFile(fileName, _builder.ToString());
                _part++;
                _builder.Length = 0;

                if (!final)
                    AppendChunkHeader();
            }

            private void WriteFile(string fileName, string content)
            {
                string path = Path.Combine(_outputDirectory, fileName);
                File.WriteAllText(path, content, new UTF8Encoding(false));
                if (!WrittenFiles.Contains(fileName, StringComparer.OrdinalIgnoreCase))
                    WrittenFiles.Add(fileName);
                _hasWrittenAnyPart = true;
            }

            private static string BuildPartFileName(string baseFileName, int part)
            {
                string name = Path.GetFileNameWithoutExtension(baseFileName);
                string extension = Path.GetExtension(baseFileName);
                if (string.IsNullOrEmpty(extension))
                    extension = ".md";

                return name + "_part" + part.ToString("000", CultureInfo.InvariantCulture) + extension;
            }
        }
    }
}
#endif
