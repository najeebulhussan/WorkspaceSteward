# Workspace Steward

A Windows desktop app and command-line scanner for people who keep multiple copies of code, experiment with coding agents and run local AI models.

**0.3.0 · Windows x64 · C: Space Maker, local analysis and reviewed cleanup**

Find the one migration that exists only in a backup. Check whether two equal-size files actually match. See where dependencies and build output are growing. Export unique work or make a verified recovery archive before deciding what to do next.

## C: Space Maker

Launch **WorkspaceSteward.exe** and select **C: Space Maker**, or start it with **--space**. The free-space meter refreshes every five seconds. Its change since opening includes other programs. Storage results are snapshots. Run a fresh scan after changing settings or using another cleanup utility.

1. Enter a target amount of **free space** in decimal GB. If the goal is 20 GB and 5 GB is free, the gap is 15 GB. The remaining gap assumes every eligible file can be processed. It excludes Windows-managed storage, shared allocations and unsupported files. Drive readings and estimates use binary GiB and MiB.
2. Select **Scan C:**. The targeted scan checks known caches, developer tools, virtual disks, app installations and Windows locations. **Deep scan** adds read-only size analysis of additional drive and current-user directories. It may take several minutes. Inaccessible paths, links and offline data are skipped. Logical size can count shared data more than once. The results do not account for every byte on the volume.
3. Select **Review cache** for recognized browser cache payloads, shader caches, NuGet HTTP data or old npm debug logs. Close the owning app. The default threshold is seven days since creation and modification. npm logs always require at least 30 days. Select specific rows or use **Select to goal** to choose the largest visible candidates within this category. Review the final paths. **Permanently clear** bypasses the Recycle Bin with no backup. Cache data may be downloaded again. Cookies, sign-in stores and browser history are outside these rules.
4. Select **Review move** for eligible top-level installers, archives, media, old temporary files or crash dumps. Large downloads and recordings require 25 MiB and seven days. Stale temporary logs and .tmp files require 30 days. Crash dumps require at least 14 days. Choose a private folder on another fixed NTFS volume. The app creates a new directory with a receipt and ordinary files, validates SHA-256 and the Zone.Identifier stream when present, then releases the original through its checked file handle. Other named streams, hard links and busy files are withheld. Destination folder permissions apply. Existing shortcuts may break. To undo, move the files back using the original paths in the receipt. Failed or interrupted transfers may leave a copy or .partial file. Verify both locations before retrying.
5. Check Windows-managed items separately through [Windows storage settings](https://learn.microsoft.com/en-us/windows/apps/develop/launch/launch-settings) or [Disk Cleanup](https://learn.microsoft.com/en-us/windows-server/administration/windows-commands/cleanmgr). The app does not remove operating system files, change hibernation settings or empty the Recycle Bin. **Check local Docker usage** requests [docker system df](https://docs.docker.com/reference/cli/docker/system/df/) from the local named pipe only. Reclaimable space inside Docker may differ from host free space. Use Docker Desktop to manage the virtual disk.

Space Maker requires a fresh in-memory review before each operation. Confirmation expires after ten minutes. Cancellation stops further changes. Cache operation logs are under %LOCALAPPDATA%\WorkspaceSteward\Receipts. Transfer receipts are beside the new files. They contain local paths. The separate project cleanup workflow below retains its ZIP backup.

## Use the desktop

1. Launch **WorkspaceSteward.exe** and choose one or more folders. Start with a parent folder containing a few projects. Rescan to measure growth against the previous complete scan.
2. In **Projects**, Ctrl-click two rows and choose **Compare two**. Possible groups come from similar folder names or matching sets of relative source paths. Review the actual paths even if the names look identical.
3. In **Compare**, inspect changes and select **Only left** or **Only right** rows to **Export unique**. Choose a trusted parent outside both projects. The app creates a fresh directory and verifies the file contents. You can also double-click a row to open the containing folder.
4. Open **Storage explorer** from Projects to drill into subfolders. Direct files is the size of files directly in that folder. The total includes all descendants. The largest file is shown below the list.
5. In **Storage plan**, choose a drive and enter a goal in decimal GB. Select **Plan GB** for the largest cache candidates. Clear the number and repeat to show all generated folders. **Archive only** keeps originals. **Back up + clean** opens a separate review after creating a verified ZIP. Choose another drive if your current drive is nearly full.
6. **Tool storage** previews detected local stores before scanning. **Models & data** lists model candidates, virtual disks, archives, partial downloads and potentially private files. **Verify model copies** checks same-size candidates with SHA-256. Matching content does not imply a file can be removed.
7. **Diagnostics** shows Git evidence, Python environment issues, conflicting JavaScript package managers, npm dependency mismatches, install hooks, possibly missing dependencies and skipped paths.

## Cleanup and recovery

Close running projects first. Review the exact source and destination. Stage the unencrypted backup in a trusted location. Each operation covers one folder. The first step backs up the entire selected folder, including unrelated regular files. The second step can release a narrow subset of recognized cache files. Check the relative paths carefully, including whether a project tracks any of them in version control.

- Candidates include Python bytecode, pytest and mypy caches, Next.js webpack packs, selected node_modules cache files, .NET intermediate caches, Rust incremental indexes and Turbo cache packs. Dependency trees, projects, model weights and virtual disks are never removed wholesale.
- The review expires after ten minutes. Removal **bypasses the Recycle Bin**. Keep the ZIP. The engine checks the archive digest, locks each file exclusively and rechecks its final path, identity, time, content and storage attributes. It skips shared, changed, locked and multi-stream files. Empty folders remain. No cleanup is allowed when the estimated net gain is nonpositive.
- A JSON Lines receipt beside the ZIP records the source, archive digest, outcomes and observed drive free-space change. Other processes can affect that number. Cancellation stops further removal. An interrupted receipt can be incomplete. Inspect the originals and restore the ZIP into a fresh location before resuming work.
- **Restore archive** creates a separate verified copy from a trusted Steward ZIP. Restore file contents as needed. Never delete the recovery archive until you have checked the result.

## Repairs

For **Python**, select the affected environment and choose a trusted installed base python.exe. The app runs that executable with -I -S -m venv --without-pip in a fresh sibling directory. It checks interpreter files and base metadata, keeping the original environment. Select the new interpreter in your editor. Dependency installation and application testing are separate steps.

For **npm lock**, choose a trusted donor project. The app requires an identical package.json, matching root dependency declarations in the donor lock and an absent destination lock. It copies only the missing package-lock.json. Confirm the project is standalone and review the donor first. This check cannot authenticate transitive dependencies. No package scripts or installers run.

## CLI

From the package directory in PowerShell, use **steward.exe** alongside the desktop app. The CLI never applies a space plan. The space report omits individual candidate filenames.

~~~powershell
.\steward.exe space --drive C --free 20GB --days 7 --deep --json
.\steward.exe scan "D:\Projects" "E:\Experiments" --json --no-history
.\steward.exe compare "D:\Projects\Atlas" "D:\Projects\Atlas - final"
.\steward.exe plan "D:\Projects" --drive D --goal 15GB --json
.\steward.exe plan "D:\Projects" --goal 5GB --cleanup-only --json
.\steward.exe tree "D:\Projects" --json
.\steward.exe models "E:\Models" --verify --json
.\steward.exe tools --json
.\steward.exe doctor "D:\Projects" --json
.\steward.exe verify "E:\Backups\cache.zip" --json
~~~

All commands accept **--json**. Reports contain local paths and filenames. Review them before sharing. Exit codes are 0 for success, 1 for errors, 2 for partial scans or unreadable comparisons and 130 for cancellation. Use Ctrl+C to cancel. The desktop also accepts folder paths as launch arguments.

## What the numbers mean

- **Logical size** sums file lengths. Projects own their direct tree excluding nested projects discovered by manifest or Git markers. Logical totals include hard-linked names. The scanner skips offline and linked entries, reports the skipped count and displays up to 100 skipped paths.
- **Generated** covers folders identified by name and, for ambiguous build folders, nearby project markers. Examples include node_modules, .venv, .next, __pycache__, Cargo target and .NET bin and obj. These folders can contain valuable changes.
- **Exclusive** uses Windows file allocations and excludes known hard links. Folders containing inaccessible entries, links, Git markers or recognized sensitive types are withheld. **Cache** is the narrower estimate used by the desktop goal planner and CLI --cleanup-only. Actual gains depend on locked files, final validation and backup location. The planner takes the largest candidates first and shows the shortfall.
- **Growth** compares total logical bytes per project path. Complete scans store a SHA-256 digest of the path and its latest byte count in %LOCALAPPDATA%\WorkspaceSteward\history.db. To reset, close the app and remove that database. CLI scans support **--no-history**. Plans and comparisons do not update history.

## Boundaries

- Choose local, stable directories. Close active builds and writers first. Scans are not filesystem snapshots. Links and offline entries can prevent a full comparison or backup. A canceled scan must be restarted.
- Comparison uses relative file paths and SHA-256 for same-size pairs. It omits Git metadata, node_modules, .venv, __pycache__, .next and .gradle. Other output may appear. Identical rows refer to file contents, never complete repository state. A Git link can indicate a worktree or submodule. Branch reachability, stashes, dirty state and remote backups are not checked.
- Recovery archives contain numbered file payloads and a JSON receipt. Restore checks the receipt, paths and SHA-256 digests before publishing a new directory. Archives are unencrypted and unsigned. Only restore your own trusted archives. A hash checks integrity, not authorship. Recovery covers regular file contents and relative paths, excluding empty directories, attributes, permissions, alternate streams and link relationships. Receipts are limited to 16 MiB. Failed or canceled copies can leave .partial files or directories for inspection.
- Worktree registration checks require the owning repository in the selected scope. Git metadata is read locally without invoking Git. The scanner does not certify whether files are tracked, modified, staged or safely pushed.
- Local inventory recognizes common LM Studio and Hugging Face layouts, Ollama blob references in readable manifests, Codex worktrees, npm, pip and NuGet caches and Docker or WSL virtual disks. Tool storage checks common Windows locations. Choose custom folders manually. Model runtime activity, completeness of references and guest filesystem usage remain unknown. These stores are for inspection only.
- No unattended cleanup, container pruning, Windows servicing, Store submission or application signing is included.

## Build and test

Use a Windows x64 machine with the .NET 10 SDK. From the repository root run the following commands.

~~~powershell
dotnet build WorkspaceSteward.slnx -c Release
dotnet run --project Checks -c Release --no-build
dotnet run --project Desktop -c Release --no-build
~~~

Run **.\Package.ps1** for a self-contained desktop and CLI build. It creates a new local ZIP under **artifacts**. No administrator privileges are required. The checks run on disposable local fixtures and require a volume that supports hard links.

The **Core** project owns scanning, comparison, cleanup, diagnostics, history and recovery. **Desktop** is a WPF client. **Cli** exposes read-only workspace commands. **Checks** exercises the engine against generated test data. To include the optional interpreter test, run dotnet run --project Checks -- --python "C:\Path\To\Trusted\python.exe".
