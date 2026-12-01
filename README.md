<img src="src/DupRemover.App/Assets/AppIcon.png" width="64" alt="Duplicate File Remover icon" align="right" />

# Duplicate File Remover

**English** · [Español](README.es.md)

A Windows desktop app that finds duplicate files and safely removes the extra copies.
Built with C# / .NET 10 and WinUI 3 (Windows App SDK 2.7), unpackaged and self-contained.

## Features

- **Choose what to scan** — a folder tree with tri-state checkboxes: special folders (Desktop, Documents, Downloads, Pictures — their real locations, OneDrive redirection included), fixed drives, then removable drives. Every checked folder is a source; unchecking a subfolder excludes it. Drives plugged in or removed appear and disappear on their own.
- **Match on what matters** — any combination of file name, extension, size and content (SHA-1, 160-bit). Content is hashed only for files that already match on everything else.
- **Comparison scope** — compare across all sources, or only within each source.
- **Filters** — minimum / maximum size, include / exclude extensions, skip hidden and system files.
- **Background scan** — progress, cancel, and a sound when it finishes (can be muted). Files that couldn't be compared (locked, access denied, cloud-only, links, hard links…) are listed with the reason in the *Skipped files* tab. Long paths are supported.
- **Results** — duplicate groups with path, size, modified date and SHA-1; open the containing folder or copy a path from the right-click menu.
- **Merge into BASE** — pick one BASE folder as the single source of truth and number the other folders (2, 3, … N):
  - a file already in BASE (same SHA-1, anywhere in BASE) is deleted from the other folder;
  - a file not yet in BASE is moved into BASE at the same relative path (renamed `name (2).ext` if a different file already has that name);
  - each numbered folder is removed once it's empty.

  Folders can be outside BASE or inside it (e.g. BASE `D:\Music` and folder `D:\Music\Music`). A flow diagram and a presence matrix show what goes where, and **Preview** counts new files and copies already in BASE before anything changes.
- **English and Spanish** — switch at any time with the **English | Español** button in the title bar. The choice is remembered; on first launch the app follows the Windows display language. Numbers, dates and the merge log follow the language.
- **Desktop shortcut** — on start-up the app offers to create a desktop shortcut to itself (with a "Don't ask again" option).

## Safety

- Nothing outside the merged folders is ever deleted or overwritten. BASE itself, folders that contain BASE, and drive roots can't be merged.
- Deleted files go to the **Recycle Bin**. Files that can't go there (removable or FAT/exFAT drives, Recycle Bin turned off, file too large, path ≥ 260 characters) are listed separately and are only deleted permanently after a second confirmation.
- Every file is **re-checked right before it is deleted**: it must still exist, still match its BASE copy (size and SHA-1), not be the same physical file, and not be hard-linked or a symbolic link.
- Moves to another drive copy the file, verify the copy's SHA-1, and only then remove the original.
- Every moved, deleted, skipped and failed file is written to a log (`DupRemover_<date>_<time>.txt`) in the app's folder. If that folder isn't writable, merging is blocked.

## Download

Get `DupRemover-<version>-win-x64.zip` from the [Releases](https://github.com/marianoliceaga/RemoveFilesDups/releases) page. It's a portable version: unzip it into a folder your account can write to (not `Program Files`) and run `DupRemover.exe`. Nothing gets installed. A `.sha256` file next to each zip lets you check the download:

```powershell
(Get-FileHash .\DupRemover-1.0.0-win-x64.zip -Algorithm SHA256).Hash
```

## Requirements

- Windows 10 version 1809 or later, or Windows 11 (x64).
- To build: the [.NET 10 SDK](https://dotnet.microsoft.com/download). The published app is self-contained — no .NET or Windows App SDK runtime needs to be installed.

## Build, test, run

```powershell
dotnet build DupRemover.slnx
```

```powershell
dotnet test tests\DupRemover.Core.Tests
```

```powershell
.\src\DupRemover.App\bin\Debug\net10.0-windows10.0.19041.0\win-x64\DupRemover.exe
```

To produce a folder you can copy anywhere (about 230 MB, self-contained):

```powershell
dotnet publish src\DupRemover.App -c Release -o publish
```

Put the published folder somewhere your account can write to (not `Program Files`): the app keeps `settings.json` and its merge logs next to `DupRemover.exe`.

## Making a release

The [Release workflow](.github/workflows/release.yml) runs the tests, publishes the portable version with the version stamped into `DupRemover.exe` (Explorer > Properties > Details), zips it, computes its SHA-256 and publishes a GitHub Release with both files and notes generated from the commits. Start it by pushing a tag:

```powershell
git tag v1.0.0
```

```powershell
git push origin v1.0.0
```

or from **Actions > Release > Run workflow**, typing the version (e.g. `1.0.0`); the tag is then created on the commit that was built. Versions must look like `1.2.3`.

The repository's `nuget.config` points at nuget.org, so the restore works even if your machine has no NuGet sources configured.

## Project layout

| Path | Contents |
| --- | --- |
| `src/DupRemover.App` | WinUI 3 app: main window, merge screen, title bar, XAML translation helper (`Tr`) |
| `src/DupRemover.Core` | Scanning, duplicate finding, BASE merge engine, Recycle Bin policy, re-checks, settings, shortcuts, translations (`Localization/`) |
| `tests/DupRemover.Core.Tests` | xUnit tests for the core library |
| `tools/make-icon.ps1` | Regenerates `Assets/DupRemover.ico` and `AppIcon.png` (run with Windows PowerShell 5.1) |

## Adding or changing texts

All user-visible texts live in `src/DupRemover.Core/Localization/Strings.cs`, each with an English and a Spanish version. Code uses `Loc.T("Key")` / `Loc.F("Key", args)`; XAML uses `local:Tr.Text="Key"` (also `Tr.Content`, `Tr.Placeholder`, `Tr.Tip`). The tests fail if a key used in the code is missing a translation, if a translation is unused, or if the two languages use different placeholders.

## License

[MIT](LICENSE)
