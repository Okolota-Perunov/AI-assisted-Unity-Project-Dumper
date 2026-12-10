# Changelog

## 1.0.0-rc.1
- Scoped snapshots and exact hash delta export; meta/GUID moves, explicit parent, local receipt summaries.
- Targeted dependency filtering, optional semantic indexes and compact hierarchies.
- Heuristic secret preview/masking, sensitive-config omission, findings report.
- Non-overwriting exports, incomplete marker, final fingerprint verification, lower peak output packing memory and QA checks.

## 0.6.0
- Per-category output splitting by target count or UTF-8 size, with cached estimates and intact source sections.

## 0.5.0
- Deferred hierarchy edits; apply once to refresh preview.
- Tri-state folder selection at every depth; recursive exclusions with more-specific inclusion overrides.
- Cached folder statistics during edits.

## 0.4.1
- Use typed IMGUI TreeView API on Unity 6.2 and newer; retain legacy API on older editors.

## 0.4.0
- Virtualized category folder hierarchy with cached aggregate statistics and path filtering.

## 0.3.0
- Expandable category folder selection, auto-detection and automatic preview refresh.
- Empty explicit folder selections export no category files.

## 0.2.0
- Simplified profile-based window, category toggles, scan preview, searchable paths and actual export totals.
- Optional advanced settings and reusable profile assets.

# Changelog

## 0.1.0
- Universal defaults, independent project context, SHA-256 index, smaller Markdown chunks, Editor-only UPM packaging.

## 0.7.0
- Independent asset index count/size and project JSON index count controls.
- Merge optional overview into PROJECT_CONTEXT.md. JSON shards retain schema 2 and local summaries.
