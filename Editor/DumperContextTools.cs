#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace UnityProjectDumper.Editor
{
    internal static class DumperContextTools
    {
        [Serializable] internal sealed class DependencyRow { public string path; public string[] directAssets, csharpNameHints; }
        [Serializable] internal sealed class DependencyDocument { public string note = "Unity direct asset dependencies; C# name hints are lexical, not a semantic graph. Dependencies outside export scope are references only."; public List<DependencyRow> dependencies = new List<DependencyRow>(); }
        internal static bool AssetPath(string path) => path.StartsWith("Assets/", StringComparison.Ordinal) || path.StartsWith("Packages/", StringComparison.Ordinal);
        internal static bool Under(string path, string root) => path == root || path.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal);
        internal static string[] Targets(string value)
        {
            var roots = (value ?? "").Split(new[]{';','\n','\r'}, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim().Replace('\\','/').TrimEnd('/')).Where(p => p.Length != 0).Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToArray();
            foreach (var p in roots)
                if (!(p == "Assets" || p == "Packages" || p == "ProjectSettings" || AssetPath(p) || p.StartsWith("ProjectSettings/", StringComparison.Ordinal)) || p.Split('/').Any(x => x == ".." || x == "." || x == "")) throw new ArgumentException("Target must be a project-relative file or folder: " + p);
            return roots;
        }
        internal static string[] Dependencies(string path) => AssetPath(path) ? AssetDatabase.GetDependencies(path, false).Where(p => p != path).Distinct().OrderBy(p => p, StringComparer.Ordinal).ToArray() : Array.Empty<string>();
        internal static Dictionary<string, string[]> ScriptNames(IEnumerable<string> paths) => paths.Where(p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).GroupBy(p => Path.GetFileNameWithoutExtension(p), StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        internal static string[] NameHints(string root, string path, Dictionary<string, string[]> names)
        {
            if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || SensitivePath(path)) return Array.Empty<string>();
            var file = Path.Combine(root, path);
            if (!File.Exists(file) || new FileInfo(file).Length > 2 * 1024 * 1024) return Array.Empty<string>();
            var tokens = Regex.Matches(File.ReadAllText(file), @"\b[A-Za-z_][A-Za-z0-9_]*\b").Cast<Match>().Select(m => m.Value).Distinct(StringComparer.Ordinal);
            return tokens.Where(names.ContainsKey).SelectMany(t => names[t]).Where(p => p != path).Distinct().OrderBy(p => p, StringComparer.Ordinal).ToArray();
        }
        internal static HashSet<string> Select(string root, IEnumerable<string> discovered, ProjectMarkdownExporterSettings settings)
        {
            var all = new HashSet<string>(discovered, StringComparer.Ordinal);
            if (!settings.TargetedExport) return all;
            var roots = Targets(settings.TargetPaths);
            if (roots.Length == 0) throw new InvalidOperationException("Targeted export requires at least one path.");
            var selected = new HashSet<string>(all.Where(p => roots.Any(r => Under(p,r))), StringComparer.Ordinal);
            // A deleted target can legitimately have no matches in a delta; full export catches typos.
            if (selected.Count == 0 && !settings.DeltaExport) throw new InvalidOperationException("No matching files in the selected export profile. Check target paths and groups.");
            var frontier = selected.ToArray();
            var names = ScriptNames(all);
            Dictionary<string,List<string>> reverse = null;
            if (settings.IncludeReverseDependencies)
            {
                reverse = new Dictionary<string,List<string>>(StringComparer.Ordinal);
                foreach (var p in all)
                {
                    foreach (var d in (settings.IncludeAssetDependencies ? Dependencies(p) : Array.Empty<string>()).Concat(settings.IncludeCSharpNameHints ? NameHints(root,p,names) : Array.Empty<string>()))
                    {
                        if (!all.Contains(d)) continue;
                        if (!reverse.TryGetValue(d, out var list)) reverse[d] = list = new List<string>();
                        list.Add(p);
                    }
                }
            }
            for (int depth = 0; depth < Mathf.Clamp(settings.DependencyDepth,0,8) && frontier.Length > 0; depth++)
            {
                var next = new List<string>();
                foreach (var p in frontier)
                {
                    IEnumerable<string> deps = settings.IncludeAssetDependencies ? Dependencies(p) : Array.Empty<string>();
                    if (settings.IncludeCSharpNameHints) deps = deps.Concat(NameHints(root,p,names));
                    if (reverse != null && reverse.TryGetValue(p, out var incoming)) deps = deps.Concat(incoming);
                    foreach (var d in deps) if (all.Contains(d) && selected.Add(d)) next.Add(d);
                }
                frontier = next.ToArray();
            }
            return selected;
        }
        internal static DependencyDocument Graph(string root, IEnumerable<string> paths, IEnumerable<string> allPaths, bool hints)
        {
            var names = ScriptNames(allPaths);
            var result = new DependencyDocument();
            foreach (var p in paths.OrderBy(p => p, StringComparer.Ordinal))
                result.dependencies.Add(new DependencyRow { path = p, directAssets = Dependencies(p), csharpNameHints = hints ? NameHints(root,p,names) : Array.Empty<string>() });
            return result;
        }
        internal static bool SensitivePath(string path)
        {
            string n = Path.GetFileName(path).ToLowerInvariant();
            return n == "google-services.json" || n == "googleservice-info.plist" || n == ".env" || n.StartsWith(".env.") || n.Contains("service-account") || n.Contains("service_account") || n == "credentials.json" || n == "secrets.json" || n.EndsWith(".pem") || n.EndsWith(".p12") || n.EndsWith(".pfx") || n.EndsWith(".keystore") || n.EndsWith(".jks");
        }
        private static readonly Regex Assignment = new Regex(@"(?im)(\b(?:api[_-]?key|client[_-]?secret|access[_-]?token|refresh[_-]?token|auth[_-]?token|password|passwd|secret[_-]?key|private[_-]?key|authorization|clientSecret|apiKey|accessToken|refreshToken)\b[""']?\s*[:=]\s*)(?:""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*'|[^\s,;\]}]+)", RegexOptions.Compiled);
        private static readonly Regex Known = new Regex(@"(?:AIza[0-9A-Za-z_-]{35}|AKIA[0-9A-Z]{16}|gh[pousr]_[A-Za-z0-9_]{20,}|github_pat_[A-Za-z0-9_]{20,}|sk-[A-Za-z0-9_-]{20,}|eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+)", RegexOptions.Compiled);
        private static readonly Regex Pem = new Regex(@"-----BEGIN [^-\r\n]*PRIVATE KEY-----[\s\S]*?-----END [^-\r\n]*PRIVATE KEY-----", RegexOptions.Compiled);
        private static readonly Regex Bearer = new Regex(@"(?i)\bBearer\s+[A-Za-z0-9._~+/-]+=*", RegexOptions.Compiled);
        internal static string Redact(string text, out int matches)
        {
            int count = 0;
            text = Pem.Replace(text, m => { count++; return "[REDACTED_PRIVATE_KEY]"; });
            text = Known.Replace(text, m => { count++; return "[REDACTED_TOKEN]"; });
            text = Bearer.Replace(text, m => { count++; return "Bearer [REDACTED]"; });
            text = Assignment.Replace(text, m => { count++; return m.Groups[1].Value + "\"[REDACTED]\""; });
            matches = count; return text;
        }
        [Serializable] internal sealed class SecretFinding { public string path, action; public int matches; }
        [Serializable] internal sealed class SecretReport { public string note = "Heuristic scan of selected textual payloads only; not a confidentiality guarantee. No secret values recorded."; public List<SecretFinding> findings = new List<SecretFinding>(); }
        internal static SecretReport Findings = new SecretReport();
        internal static void RecordSensitive(string path, bool omit) => Findings.findings.Add(new SecretFinding { path = path, action = omit ? "omitted" : "warning_sensitive_path", matches = 0 });
        // Scan only bounded textual representations already selected for export. No secret values in reports.
        internal static string Protect(string text, ProjectMarkdownExporterSettings settings, string path)
        {
            if (!settings.ScanSecrets) return text;
            string clean = Redact(text, out int n);
            if (n > 0) Findings.findings.Add(new SecretFinding { path = path, action = settings.RedactSecrets ? "masked" : "warning", matches = n });
            if (n > 0) Debug.LogWarning("[Project Dumper] Potential secrets " + (settings.RedactSecrets ? "masked" : "detected") + " in " + path + " (" + n + " matches)");
            return settings.RedactSecrets ? clean : text;
        }
        internal static string SceneHierarchy(string text, int limit)
        {
            // Unity text YAML only. Never open scenes. Nested prefab instance names cannot be fully resolved here.
            var names = new Dictionary<string,string>(); var objects = new Dictionary<string,string>(); var parents = new Dictionary<string,string>(); var components = new Dictionary<string,List<string>>();
            var docs = Regex.Split(text, @"(?m)^--- !u!");
            foreach (var doc in docs.Skip(1))
            {
                var header = Regex.Match(doc, @"^(\d+) &(-?\d+)(?:[^\r\n]*)"); if (!header.Success) continue;
                string type = header.Groups[1].Value, id = header.Groups[2].Value;
                var go = Regex.Match(doc, @"(?m)^  m_GameObject: \{fileID: (-?\d+)\}");
                if (type == "1") { var name = Regex.Match(doc, @"(?m)^  m_Name: (.*)$"); if (name.Success) names[id] = name.Groups[1].Value.Trim(); }
                if (type == "4" || type == "224") { var father = Regex.Match(doc, @"(?m)^  m_Father: \{fileID: (-?\d+)\}"); if (go.Success) objects[id] = go.Groups[1].Value; if (father.Success) parents[id] = father.Groups[1].Value; }
                if (go.Success && type != "4" && type != "224")
                {
                    string k = go.Groups[1].Value; if (!components.TryGetValue(k,out var list)) components[k] = list = new List<string>();
                    var script = Regex.Match(doc, @"(?m)^  m_Script: .*guid: ([0-9a-f]{32})");
                    list.Add(script.Success ? "script:" + script.Groups[1].Value : "classId:" + type);
                }
            }
            var sb = new StringBuilder();
            foreach (var pair in objects.Take(limit))
            {
                if (!names.TryGetValue(pair.Value,out var name)) continue;
                var parts = new List<string>{name}; var seen = new HashSet<string>{pair.Key}; string id = pair.Key;
                while (parents.TryGetValue(id,out var parent) && parent != "0" && seen.Add(parent))
                {
                    if (!objects.TryGetValue(parent,out var parentObject) || !names.TryGetValue(parentObject,out var parentName)) { parts.Add("[unresolved prefab parent]"); break; }
                    parts.Add(parentName); id = parent;
                }
                parts.Reverse(); sb.Append(string.Join("/",parts)).Append(" [GO ").Append(pair.Value).Append("]");
                if (components.TryGetValue(pair.Value,out var list)) sb.Append(" : ").Append(string.Join(", ",list)); sb.AppendLine();
            }
            if (objects.Count > limit) sb.AppendLine("[Hierarchy truncated]");
            return sb.ToString();
        }
    }
}
#endif
