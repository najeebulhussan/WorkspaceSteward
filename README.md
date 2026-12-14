# Workspace Steward

A Windows desktop app and command-line scanner for people who keep multiple copies of code, experiment with coding agents and run local AI models.

**0.1.0 preview · Windows x64 · local analysis**

Find the one migration that exists only in a backup. Check whether two equal-size files actually match. See where dependencies and build output are growing. Export unique work or make a verified recovery archive before deciding what to do next.

## Use the desktop

1. Launch **WorkspaceSteward.exe** and choose one or more folders. Start with a parent folder containing a few projects. Rescan to measure growth against the previous complete scan.
2. In **Projects**, Ctrl-click two rows and choose **Compare two**. Possible groups come from similar folder names or matching sets of relative source paths. Review the actual paths even if the names look identical.
3. In **Compare**, inspect changes and select **Only left** or **Only right** rows to **Export unique**. Choose a trusted parent outside both projects. The app creates a fresh directory and verifies the file contents. You can also double-click a row to open the containing folder.
4. In **Storage plan**, enter a goal in decimal GB and choose **Plan GB**. Clear the number and repeat to show all generated folders. Select an eligible folder to archive. Choose another drive if your current drive is nearly full. **Restore archive** creates a separate verified copy from a trusted Steward ZIP.
5. **Models & data** lists model candidates, archives, partial downloads and potentially private files. **Diagnostics** includes missing Windows virtual environment interpreters, conflicting JavaScript lockfiles, possibly missing dependencies and skipped paths.

The app leaves originals in place. Archives and exports use additional disk space. This preview does not delete files, run package installs, change the registry, execute repository scripts or contact AI services.

## CLI

From the package directory in PowerShell, use the CLI under **cli**.

~~~powershell
.\cli\steward.exe scan "D:\Projects" "E:\Experiments" --json --no-history
.\cli\steward.exe compare "D:\Projects\Atlas" "D:\Projects\Atlas - final"
.\cli\steward.exe plan "D:\Projects" --drive D --goal 15GB --json
~~~

All commands accept **--json**. Reports contain local paths and filenames. Review them before sharing. Exit codes are 0 for success, 1 for errors, 2 for partial scans or unreadable comparisons and 130 for cancellation. Use Ctrl+C to cancel. The desktop also accepts folder paths as launch arguments.

## What the numbers mean

- **Logical size** sums file lengths. Projects own their direct tree excluding nested projects discovered by manifest or Git markers. Logical totals include hard-linked names. The scanner skips offline and linked entries, reports the skipped count and displays up to 100 skipped paths.
- **Generated** covers folders identified by name and, for ambiguous build folders, nearby project markers. Examples include node_modules, .venv, .next, __pycache__, Cargo target and .NET bin and obj. These folders can contain valuable changes.
- **For review** uses Windows file allocation sizes for those folders. It excludes multi-link files and withholds folders with inaccessible entries, links, Git markers or recognized sensitive file types. This is an estimate of space worth reviewing. It cannot account for every storage feature or prove an item can be rebuilt. The planner takes the largest eligible folders first and shows any shortfall.
- **Growth** compares total logical bytes per project path. Complete scans store a SHA-256 digest of the path and its latest byte count in %LOCALAPPDATA%\WorkspaceSteward\history.db. To reset, close the app and remove that database. CLI scans support **--no-history**. Plans and comparisons do not update history.

## Boundaries

- Choose local, stable directories. Close active builds and writers first. Scans are not filesystem snapshots. Links and offline entries can prevent a full comparison or backup. A canceled scan must be restarted.
- Comparison uses relative file paths and SHA-256 for same-size pairs. It omits Git metadata, node_modules, .venv, __pycache__, .next and .gradle. Other output may appear. Identical rows refer to file contents, never complete repository state. A Git link can indicate a worktree or submodule. Branch reachability, stashes, dirty state and remote backups are not checked.
- Recovery archives contain numbered file payloads and a JSON receipt. Restore checks the receipt, paths and SHA-256 digests before publishing a new directory. Archives are unencrypted and unsigned. Only restore your own trusted archives. A hash checks integrity, not authorship. Recovery covers regular file contents and relative paths, excluding empty directories, attributes, permissions, alternate streams and link relationships. Receipts are limited to 16 MiB. Failed or canceled copies can leave .partial files or directories for inspection.
- Model recognition is extension-based. Provider-specific usage, deduplication, Docker and WSL internals, automatic repairs, deletion and Store packaging remain future work.

## Build and test

Use a Windows x64 machine with the .NET 10 SDK. From the repository root run the following commands.

~~~powershell
dotnet build WorkspaceSteward.slnx -c Release
dotnet run --project Checks -c Release --no-build
dotnet run --project Desktop -c Release --no-build
~~~

Run **.\Package.ps1** for a self-contained desktop and CLI build. It creates a new local ZIP under **artifacts**. No administrator privileges are required. The checks run on disposable local fixtures and require a volume that supports hard links.

The **Core** project owns scanning, comparison, planning, history and recovery. **Desktop** is a WPF client. **Cli** exposes read-only workspace commands. **Checks** exercises the engine against generated test data.
