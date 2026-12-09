# Unity Project Dumper

Editor-only Markdown and JSON exporter. Install via Unity Package Manager using the Git URL of the repository containing this package.json. Git must be available on PATH. Unity 2022.3 is a provisional minimum; compilation has not been tested.

Open **Tools > Project Dumper > Open**. Use runtime defaults or create a settings asset in Assets and edit its groups in the Inspector. Export Markdown Audit Dump. Default output is _ProjectMarkdownExports in the project root. Review all files for secrets before sharing. Add the output directory to your project .gitignore.

PROJECT_INDEX.json schema 2 includes files[] with path and raw-byte SHA-256, C# name hints, prefab summaries, scene build metadata, ScriptableObject property names and other indexed files. PROJECT_CONTEXT.md describes scope and limitations. Markdown groups retain source and YAML according to settings. Chunk limits are soft; individual sections may exceed them. Only discovered matching files are indexed by default. Package cache sources are not automatically scanned. Save changes before export; hashes are not an atomic snapshot.

For migrations, export migration-context.md from Refactor Migration separately. This package does not depend on the migrator. No migration execution is performed.
