#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace UnityProjectDumper.Editor
{
    // Local full baseline; never publish this file as a delta. Only advance after successful export.
    internal static class DumperSnapshots
    {
        [Serializable] internal sealed class Fingerprint
        {
            public string path, guid, sha256, metaSha256, contextSha256;
            public long sizeBytes;
        }
        [Serializable] internal sealed class Receipt
        {
            public string stageId, stageVersion, status, finishedAtUtc;
            public ReceiptFile[] files;
        }
        [Serializable] internal sealed class ReceiptFile { public string path, afterSha256, change; }
        [Serializable] internal sealed class Snapshot
        {
            public int schemaVersion = 3;
            public string snapshotId, parentSnapshotId, exportType, scopeId, unityVersion, activeBuildTarget, generatedUtc, gitCommit;
            public List<Fingerprint> files = new List<Fingerprint>();
            public List<Receipt> migrationReceipts = new List<Receipt>();
        }
        [Serializable] internal sealed class Change
        {
            public string kind, path, previousPath, beforeSha256, afterSha256, beforeMetaSha256, afterMetaSha256, guid;
        }
        [Serializable] internal sealed class Delta
        {
            public int schemaVersion = 3;
            public string snapshotId, parentSnapshotId, scopeId, exportType, unityVersion, generatedUtc, gitCommit;
            public int totalCurrentFiles;
            public List<Change> changes = new List<Change>();
            public List<Receipt> migrationReceipts = new List<Receipt>();
        }
        internal static string Hash(string path)
        {
            using (var stream = File.OpenRead(path)) using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }
        internal static string HashText(string text)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").ToLowerInvariant();
        }
        internal static string Scope(ProjectMarkdownExporterSettings settings)
        {
            // Deliberately conservative: any content/profile change requires a new baseline.
            var copy = UnityEngine.Object.Instantiate(settings);
            try
            {
                copy.name = ""; copy.hideFlags = HideFlags.None;
                copy.DeltaExport = false; copy.ParentSnapshotId = ""; copy.OutputRootFolder = ""; copy.AddTimestampToOutputFolder = false;
                copy.ProjectIndexTargetCount = 1; copy.AssetIndexTargetCount = 1; copy.AssetIndexTargetKiB = 256; copy.AssetIndexSplitMode = 1;
                copy.MaxCharactersPerOutputFile = 240000; copy.SplitLargeMarkdownFiles = false;
                foreach (var group in copy.Groups.Where(g => g != null)) { group.SplitMode = 0; group.TargetFileCount = 1; group.TargetSizeKiB = 256; }
                return HashText(Application.unityVersion + "\n" + EditorUserBuildSettings.activeBuildTarget + "\n" + JsonUtility.ToJson(copy));
            }
            finally { UnityEngine.Object.DestroyImmediate(copy); }
        }
        internal static string Root(string projectRoot) => Path.Combine(projectRoot, "Library", "UnityProjectDumper", "Snapshots");
        internal static Snapshot Load(string root, string scope, string explicitId = "")
        {
            string pointer = Path.Combine(Root(root), scope + ".latest");
            if (string.IsNullOrWhiteSpace(explicitId) && !File.Exists(pointer)) return null;
            string id = string.IsNullOrWhiteSpace(explicitId) ? File.ReadAllText(pointer).Trim() : explicitId.Trim();
            if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException("Invalid snapshot pointer. Export a full snapshot.");
            var data = JsonUtility.FromJson<Snapshot>(File.ReadAllText(Path.Combine(Root(root), id + ".json")));
            if (data == null || data.schemaVersion != 3 || data.scopeId != scope || data.snapshotId != id || data.files == null || data.files.Any(f => f == null || string.IsNullOrEmpty(f.path) || string.IsNullOrEmpty(f.sha256)))
                throw new InvalidDataException("Invalid local baseline. Export a full snapshot.");
            return data;
        }
        internal static Snapshot Capture(string root, string scope, IEnumerable<string> paths, Snapshot previous, bool delta, bool receipts)
        {
            var s = new Snapshot { snapshotId = Guid.NewGuid().ToString("N"), parentSnapshotId = delta ? previous.snapshotId : "", exportType = delta ? "delta" : "full", scopeId = scope, unityVersion = Application.unityVersion, activeBuildTarget = EditorUserBuildSettings.activeBuildTarget.ToString(), generatedUtc = DateTime.UtcNow.ToString("o"), gitCommit = GitCommit(root) };
            var scenes = SceneContext();
            var list = paths.OrderBy(p => p, StringComparer.Ordinal).ToArray();
            for (int i = 0; i < list.Length; i++)
            {
                string p = list[i], absolute = Path.Combine(root, p);
                if (i % 64 == 0 && EditorUtility.DisplayCancelableProgressBar("Project Dumper", "Fingerprinting " + p, (float)i / Math.Max(1, list.Length))) throw new OperationCanceledException("Snapshot cancelled; baseline unchanged.");
                // No timestamp shortcut: exact byte hashes are the source of truth.
                s.files.Add(new Fingerprint { path = p, guid = p.StartsWith("Assets/", StringComparison.Ordinal) || p.StartsWith("Packages/", StringComparison.Ordinal) ? AssetDatabase.AssetPathToGUID(p) : "", sha256 = Hash(absolute), metaSha256 = File.Exists(absolute + ".meta") ? Hash(absolute + ".meta") : "", sizeBytes = new FileInfo(absolute).Length, contextSha256 = scenes.TryGetValue(p, out var sceneHash) ? sceneHash : "" });
            }
            if (receipts) s.migrationReceipts = ReadReceipts(root, s.files);
            return s;
        }
        internal static List<Change> Compare(Snapshot previous, Snapshot current)
        {
            var old = previous.files.ToDictionary(f => f.path, StringComparer.Ordinal);
            var now = current.files.ToDictionary(f => f.path, StringComparer.Ordinal);
            var removed = old.Values.Where(f => !now.ContainsKey(f.path)).ToList();
            var added = now.Values.Where(f => !old.ContainsKey(f.path)).ToList();
            var changes = new List<Change>();
            foreach (var f in now.Values.Where(f => old.ContainsKey(f.path)))
            {
                var before = old[f.path];
                if (before.sha256 != f.sha256 || before.metaSha256 != f.metaSha256 || before.guid != f.guid || before.contextSha256 != f.contextSha256) changes.Add(Make("modified", before, f));
            }
            var oldGuids = old.Values.Where(f => !string.IsNullOrEmpty(f.guid)).GroupBy(f => f.guid).ToDictionary(g => g.Key, g => g.Count());
            var newGuids = now.Values.Where(f => !string.IsNullOrEmpty(f.guid)).GroupBy(f => f.guid).ToDictionary(g => g.Key, g => g.Count());
            foreach (var a in added.ToArray())
            {
                if (string.IsNullOrEmpty(a.guid) || !oldGuids.TryGetValue(a.guid, out int n) || n != 1 || newGuids[a.guid] != 1) continue;
                var r = removed.FirstOrDefault(x => x.guid == a.guid);
                if (r == null) continue;
                changes.Add(Make("moved", r, a)); removed.Remove(r); added.Remove(a);
            }
            changes.AddRange(removed.Select(f => Make("deleted", f, null)));
            changes.AddRange(added.Select(f => Make("added", null, f)));
            return changes.OrderBy(c => c.path, StringComparer.Ordinal).ToList();
        }
        private static Change Make(string kind, Fingerprint a, Fingerprint b) => new Change { kind = kind, path = b != null ? b.path : a.path, previousPath = a == null ? "" : a.path, beforeSha256 = a?.sha256 ?? "", afterSha256 = b?.sha256 ?? "", beforeMetaSha256 = a?.metaSha256 ?? "", afterMetaSha256 = b?.metaSha256 ?? "", guid = b?.guid ?? a?.guid ?? "" };
        internal static Delta Manifest(Snapshot s, List<Change> changes) => new Delta { snapshotId = s.snapshotId, parentSnapshotId = s.parentSnapshotId, scopeId = s.scopeId, exportType = s.exportType, unityVersion = s.unityVersion, generatedUtc = s.generatedUtc, gitCommit = s.gitCommit, totalCurrentFiles = s.files.Count, changes = changes, migrationReceipts = s.migrationReceipts };
        internal static void Verify(string root, Snapshot snapshot)
        {
            var scenes = SceneContext();
            for (int i = 0; i < snapshot.files.Count; i++)
            {
                var f = snapshot.files[i];
                if (i % 64 == 0 && EditorUtility.DisplayCancelableProgressBar("Project Dumper", "Verifying " + f.path, (float)i / Math.Max(1, snapshot.files.Count))) throw new OperationCanceledException("Verification cancelled; baseline unchanged.");
                var absolute = Path.Combine(root, f.path);
                if (!File.Exists(absolute) || Hash(absolute) != f.sha256 || (File.Exists(absolute + ".meta") ? Hash(absolute + ".meta") : "") != f.metaSha256 || (scenes.TryGetValue(f.path, out var sceneHash) ? sceneHash : "") != f.contextSha256)
                    throw new IOException("Project changed during export: " + f.path + ". Baseline not advanced; retry.");
            }
        }
        internal static void Commit(string root, Snapshot s)
        {
            string dir = Root(root); Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, s.snapshotId + ".json");
            File.WriteAllText(path, JsonUtility.ToJson(s, true), new UTF8Encoding(false));
            string pointer = Path.Combine(dir, s.scopeId + ".latest"), temp = pointer + "." + s.snapshotId + ".tmp";
            File.WriteAllText(temp, s.snapshotId, new UTF8Encoding(false));
            if (File.Exists(pointer)) File.Replace(temp, pointer, null); else File.Move(temp, pointer);
        }
        private static Dictionary<string,string> SceneContext()
        {
            var result = new Dictionary<string,string>(StringComparer.Ordinal);
            var scenes = EditorBuildSettings.scenes;
            for (int i = 0; i < scenes.Length; i++) result[scenes[i].path] = HashText(i + ":" + scenes[i].enabled);
            return result;
        }
        private static string GitCommit(string root)
        {
            try
            {
                string git = Path.Combine(root, ".git");
                if (!Directory.Exists(git)) return "";
                string value = File.ReadAllText(Path.Combine(git,"HEAD")).Trim();
                if (value.StartsWith("ref: refs/", StringComparison.Ordinal))
                {
                    string reference = value.Substring(5);
                    if (reference.Contains("..") || reference.Contains("\\") || reference.Contains(":")) return "";
                    string path = Path.Combine(git, reference);
                    if (File.Exists(path)) value = File.ReadAllText(path).Trim();
                    else if (File.Exists(Path.Combine(git,"packed-refs"))) value = File.ReadLines(Path.Combine(git,"packed-refs")).FirstOrDefault(l => l.EndsWith(" " + reference, StringComparison.Ordinal))?.Split(' ')[0] ?? "";
                }
                return (value.Length == 40 || value.Length == 64) && value.All(Uri.IsHexDigit) ? value : "";
            }
            catch { return ""; }
        }
        private static List<Receipt> ReadReceipts(string root, List<Fingerprint> current)
        {
            var result = new List<Receipt>();
            string dir = Path.Combine(root, "Library", "RefactorMigration", "Reports");
            if (!Directory.Exists(dir)) return result;
            var byPath = current.ToDictionary(f => f.path, StringComparer.Ordinal);
            foreach (var path in Directory.GetFiles(dir, "*.json").OrderByDescending(File.GetLastWriteTimeUtc))
            {
                try
                {
                    var r = JsonUtility.FromJson<Receipt>(File.ReadAllText(path));
                    if (r == null || r.status != "completed" || string.IsNullOrEmpty(r.stageId) || r.files == null) continue;
                    // Receipts are local history, not proof of current state. Export only scoped file hashes matching the current snapshot.
                    r.files = r.files.Where(f => f != null && f.path != null && byPath.TryGetValue(f.path, out var cur) && cur.sha256 == f.afterSha256).ToArray();
                    if (r.files.Length == 0) continue;
                    result.Add(r);
                    if (result.Count >= 100) break;
                }
                catch (Exception ex) { Debug.LogWarning("[Project Dumper] Receipt skipped: " + ex.GetType().Name); }
            }
            return result;
        }
    }
}
#endif
