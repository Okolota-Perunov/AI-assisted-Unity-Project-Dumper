# Unity Project Dumper

Editor-only Markdown and JSON exporter. Install via Unity Package Manager using the Git URL of the repository containing this package.json. Git must be available on PATH. Unity 2022.3 is a provisional minimum; compilation has not been tested.

Open **Tools > Project Dumper > Open**. Choose Recommended, Code only, Full or Custom, select categories, and click Scan / Refresh Preview. Inspect estimated output size, file counts and searchable included paths. Click Export Project Context. Advanced settings allow editing and saving reusable Settings Assets; loaded profiles are copied, not edited in place. Preview uses the same discovery and matching rules as export, but output size and chunk count are heuristic estimates. Default output is _ProjectMarkdownExports in the project root. Review all files for secrets before sharing. Add the output directory to your project .gitignore.

PROJECT_INDEX.json schema 2 includes files[] with path and raw-byte SHA-256, C# name hints, prefab summaries, scene build metadata, ScriptableObject property names and other indexed files. PROJECT_CONTEXT.md describes scope and limitations. Markdown groups retain source and YAML according to settings. Chunk limits are soft; individual sections may exceed them. Only discovered matching files are indexed by default. Package cache sources are not automatically scanned. Save changes before export; hashes are not an atomic snapshot.

For migrations, export migration-context.md from Refactor Migration separately. This package does not depend on the migrator. No migration execution is performed.

### Folder selection
Expand a category to inspect recursive roots, remove roots or add a project folder. Auto-detect replaces the selection. Category totals deduplicate overlapping roots; removing a child root does not exclude it from an included parent. Full asset index may still include files outside selected categories. Preview refreshes after changes.

### Service output (0.7.0)
Asset index has independent count or soft UTF-8 size controls. Project index is split by path count into standalone schema 2 JSON documents; select 1 for the legacy filename. Read all parts for complete coverage. The optional overview is appended to PROJECT_CONTEXT.md. Preview sizes are estimates. Use a fresh output directory to avoid stale files.

## 1.0.0-rc.1 — snapshot workflow

1. Choose content/profile; export **Full Snapshot**. Keep the output and snapshot ID.
2. After editing or applying migration, select **Incremental / Delta** with the same profile. Blank Parent ID uses latest matching local baseline; explicit ID can branch from an older local baseline.
3. Optionally calculate exact delta; export. Upload PROJECT_DELTA.json and all emitted context/index/content parts along with prior snapshot chain. Apply changes to the exact parent; never treat omitted unchanged paths as deletions. A deleted entry means removed from this scope. Do not upload Library or EXPORT_INCOMPLETE folders.
4. Targeted export filters the selected profile by project-relative paths; dependency depth and reverse references are optional. C# filename hints are lexical. Semantic indexes add 8 files; compact hierarchy avoids raw scene/prefab YAML, with incomplete nested scene prefab hierarchy. Existing schema 2 PROJECT_INDEX is preserved, v3 snapshot manifest records lineage and raw/meta hashes via indexes and changes.
5. Secret masking is enabled by default, known sensitive config payloads omitted. Scan preview paths before export if desired; SECRET_SCAN.json records findings only. Review all output before sharing. Local completed migration receipts are included only for matching scoped after hashes; no dependency on migration package. Exact hashing and verification can take time.

See Documentation~/RELEASE_ACCEPTANCE.md for full test matrix and limitations. Use Tools > Project Dumper > Run built-in self checks. RC has not been compiled in Unity by the package authoring environment.
