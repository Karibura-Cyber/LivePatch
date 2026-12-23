# Changelog

## [0.3.0] - 2026-12-23

### Added
- Methods and properties of generic classes, and generic methods, now reload without a domain reload.
- A Full Reload is used when a change affects more than 100 files, because that is faster.

### Fixed
- Undoing a failed edit now clears its error from the Status window.
- When a save touches several assemblies and one of them fails, patches for the others are no longer lost.
- Files that only use a changed constant or signature no longer slow down later saves.

## [0.2.0] - 2026-12-23

### Changed
- Renamed from Instant Reload to LivePatch. The package ID is now `com.karibura-cyber.livepatch` and the namespace is `LivePatch`.
- Remove the old `com.instantreload.editor` package before installing this one.

## [0.1.1] - 2026-12-23

### Changed
- All messages, menus and documentation are now in English.
- Documented installation from a Git URL.

## [0.1.0] - 2026-12-23

### Added
- First version: hot reload for C# scripts and Inspector fields without a domain reload.
