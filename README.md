# Unity Project Dumper

Editor-only Markdown and JSON exporter. Install via Unity Package Manager using the Git URL of the repository containing this package.json. Git must be available on PATH. Unity 2022.3 is a provisional minimum; compilation has not been tested.

Open **Tools > Project Dumper > Open**. Choose Recommended, Code only, Full or Custom, select categories, and click Scan / Refresh Preview. Inspect estimated output size, file counts and searchable included paths. Click Export Project Context. Advanced settings allow editing and saving reusable Settings Assets; loaded profiles are copied, not edited in place. Preview uses the same discovery and matching rules as export, but output size and chunk count are heuristic estimates. Default output is _ProjectMarkdownExports in the project root. Review all files for secrets before sharing. Add the output directory to your project .gitignore.

PROJECT_INDEX.json schema 2 includes files[] with path and raw-byte SHA-256, C# name hints, prefab summaries, scene build metadata, ScriptableObject property names and other indexed files. PROJECT_CONTEXT.md describes scope and limitations. Markdown groups retain source and YAML according to settings. Chunk limits are soft; individual sections may exceed them. Only discovered matching files are indexed by default. Package cache sources are not automatically scanned. Save changes before export; hashes are not an atomic snapshot.

For migrations, export migration-context.md from Refactor Migration separately. This package does not depend on the migrator. No migration execution is performed.

### Folder selection
Expand a category to inspect recursive roots, remove roots or add a project folder. Auto-detect replaces the selection. Category totals deduplicate overlapping roots; removing a child root does not exclude it from an included parent. Full asset index may still include files outside selected categories. Preview refreshes after changes.

### Service output (0.7.0)
Asset index has independent count or soft UTF-8 size controls. Project index is split by path count into standalone schema 2 JSON documents; select 1 for the legacy filename. Read all parts for complete coverage. The optional overview is appended to PROJECT_CONTEXT.md. Preview sizes are estimates. Use a fresh output directory to avoid stale files.
