#if UNITY_EDITOR
using System;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace UnityProjectDumper.Editor
{
    internal static class DumperReleaseChecks
    {
        [MenuItem("Tools/Project Dumper/Run built-in self checks")]
        internal static void Run()
        {
            var before = new DumperSnapshots.Snapshot(); var after = new DumperSnapshots.Snapshot();
            before.files.Add(F("Assets/A.cs","a","1","1")); before.files.Add(F("Assets/B.cs","b","2","1"));
            before.files.Add(F("Assets/C.cs","c","3","1")); before.files.Add(F("Assets/Stable.cs","s","4","1"));
            before.files.Add(F("Assets/Meta.cs","m","5","1"));
            after.files.Add(F("Assets/A.cs","a","9","1")); after.files.Add(F("Assets/Renamed.cs","b","2","1"));
            after.files.Add(F("Assets/D.cs","d","7","1")); after.files.Add(F("Assets/Stable.cs","s","4","1"));
            after.files.Add(F("Assets/Meta.cs","m","5","2"));
            var diff = DumperSnapshots.Compare(before,after);
            Require(diff.Count == 5 && diff.Count(c => c.kind == "modified") == 2 && diff.Any(c => c.kind == "moved" && c.previousPath == "Assets/B.cs" && c.path == "Assets/Renamed.cs") && diff.Any(c => c.kind == "deleted" && c.path == "Assets/C.cs") && diff.Any(c => c.kind == "added" && c.path == "Assets/D.cs"), "delta compare");
            Require(DumperSnapshots.Compare(after,after).Count == 0,"no-change delta");
            var clean = DumperContextTools.Redact("{\"apiKey\": \"fixture-only-secret\", \"value\": 7}", out int n);
            Require(n == 1 && !clean.Contains("fixture-only-secret") && clean.Contains("[REDACTED]"),"redaction");
            Require(DumperContextTools.SensitivePath("Assets/google-services.json"),"sensitive path");
            string yaml = "--- !u!1 &1\nGameObject:\n  m_Name: Root\n--- !u!4 &2\nTransform:\n  m_GameObject: {fileID: 1}\n  m_Father: {fileID: 0}\n--- !u!1 &3\nGameObject:\n  m_Name: Child\n--- !u!4 &4\nTransform:\n  m_GameObject: {fileID: 3}\n  m_Father: {fileID: 2}\n";
            Require(DumperContextTools.SceneHierarchy(yaml,10).Contains("Root/Child"),"local scene hierarchy");
            Require(DumperContextTools.Targets("Assets/A; Assets/B").Length == 2,"target parsing");
            bool rejected = false; try { DumperContextTools.Targets("Assets/../Outside"); } catch (ArgumentException) { rejected = true; }
            Require(rejected,"target traversal rejection");
            Debug.Log("[Project Dumper] 7 built-in self checks passed. Run integration acceptance separately.");
        }
        private static DumperSnapshots.Fingerprint F(string path,string guid,string hash,string meta) => new DumperSnapshots.Fingerprint { path = path, guid = guid, sha256 = hash, metaSha256 = meta, contextSha256 = "" };
        private static void Require(bool condition,string name) { if (!condition) throw new InvalidOperationException("Dumper self check failed: " + name); }
    }
}
#endif
