# DiskLens

A fast Windows disk-usage analyser (C# / .NET 9 WinForms) in the style of WinDirStat, with AI explanations, live "is it in use?" detection, and deletion that only a human can do, with a typed confirmation.

## Download
Get the latest version from **[Releases](https://github.com/programmer007007/DiskLens/releases/latest)**:
- `DiskLens-Setup-x.y.z.exe`: the installer (recommended).
- `DiskLens-x.y.z-portable-win-x64.zip`: no install needed; unzip and run `DiskLens.exe`.

Requirements: Windows 10 (1809+) or Windows 11, x64. No .NET installation is needed because the runtime is bundled.
The builds are not code-signed yet, so Windows SmartScreen may say "Windows protected your PC". Click **More info › Run anyway**.

## Install
`DiskLens-Setup-x.y.z.exe` is self-contained: it bundles the .NET runtime, so users need nothing else.
- Interactive: it asks whether to install for all users (Program Files, needs admin) or just the current user (no admin).
  Optional tasks: a desktop icon, and "Analyze with DiskLens" on the folder/drive right-click menu.
- Uninstall: Settings › Apps, or `unins000.exe` in the install folder.
  Interactive uninstall asks whether to also remove settings and API keys.

### Silent install / uninstall
```
DiskLens-Setup-x.y.z.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART                 # all users (run elevated)
DiskLens-Setup-x.y.z.exe /VERYSILENT /SUPPRESSMSGBOXES /CURRENTUSER               # per user, no admin
  optional: /DIR="E:\Apps\DiskLens"  /TASKS="desktopicon,contextmenu"  /NOICONS  /LOG="setup.log"
"<install dir>\unins000.exe" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART             # silent uninstall
  add /PURGE=1 to also delete settings, API keys and saved scans
```
- Exit code 0 means success.
- A running DiskLens is detected (AppMutex) and closed via Restart Manager.
- The uninstall entry also exposes a `QuietUninstallString` for deployment tools.

## Build
`.\build.ps1 [-Version 1.2.0]` publishes a self-contained ReadyToRun build to `dist\app`, then compiles `installer\DiskLens.iss` with Inno Setup 7 (`E:\tools\InnoSetup7\ISCC.exe`).
Self-test (headless, no UI): `DiskLens.exe --selftest <path> <outDir>`

## Features
- **Select** all local drives, individual drives, or a folder (with recent folders).
- **Fast scan**: 2×CPU threads, `FindFirstFileEx(FindExInfoBasic, LARGE_FETCH)`, long paths, junctions not followed.
  Measured: 5.36 M files / 832 k folders / 566 GB in 18.7 s.
- **Tree list**: Subtree %, %, Size, Items, Files, Subdirs, Last change, Attributes. Sortable, multi-select (Ctrl/Shift).
- **Extension list**: bytes, %, file count, Windows type name; click one to outline its files in the treemap.
- **Cushion treemap**: click to select, double-click to zoom, Treemap menu to zoom in/out, save as PNG.
- **Export**: text tree, CSV (folders or folders+files), JSON, HTML report, extension CSV, treemap PNG. Depth, minimum-size and scope options.
- **Usage check** (Ctrl+U): running processes, open file handles (Restart Manager), services, startup entries, installed programs, PATH.
- **Built-in knowledge** of common space hogs (node_modules, .gradle, .m2, .nuget, Docker, temp, caches…).
- **AI** (Options › AI settings): Claude (official Anthropic SDK), OpenRouter, DeepSeek, OpenAI, Ollama, LM Studio, or any OpenAI-compatible endpoint.
  - Explain (Ctrl+I): what is this, who owns it, is it in use, is it safe to delete.
  - Classify subfolders (Ctrl+Shift+I): a verdict table for every child folder.
  - Chat with your scan (Ctrl+K).
- **Delete**: select one or more items, press Del (Recycle Bin) or Shift+Del (permanent). A dialog lists every item with its usage check, and you must **type `DELETE`** (paste is blocked). Permanent delete also needs a tick-box. Drive roots, Windows, Program Files, profile folders, pagefile and similar are refused.

## Scan cache
- Every finished scan is saved to `cache\` next to the exe when that folder is writable (per-user installs). Otherwise, e.g. under Program Files, it goes to `%LOCALAPPDATA%\DiskLens\cache`.
- File › Scan cache folder… moves it anywhere, e.g. to a drive with more space.
- The format is 8 MB Brotli chunks, compressed and decompressed in parallel.
- On startup the last scan reopens instantly. Measured for 5.36 M files: about 2.2 s to load and 2.4 s to save, giving a 79 MB file. A rescan takes 19–55 s.
- **Refresh** (Ctrl+F5) rescans in the background while the old results stay usable, then swaps in the new data, keeping expanded folders, selection and zoom.
- If a cached scan is older than 12 h (`CacheRefreshHours` in settings.json, 0 = never), it refreshes in the background automatically.
- Deletes and folder rescans update the cache a few seconds later. File › "Clear scan cache" and the "Use scan cache" toggle are in the File menu.

## Model lists
- Options › AI settings fetches the provider's live model list when you paste a key, or when you click **Load models**. Type in the box to filter.
  - Claude uses the SDK Models API.
  - Other providers use `GET {base}/models`. OpenRouter returned 464 models in testing.
- The list is cached per provider and refreshed after 24 h. The Chat window also has a model dropdown for quick switching.

## AI safety model
- The AI only gets a **text snapshot** of metadata: paths, names, sizes, dates and usage evidence. It never sees file contents.
- **No tools or function calling are sent to any provider.** No code path lets the model trigger an action. Deletion exists only behind the human-typed `DELETE` dialog.
- API keys are stored per provider in `%APPDATA%\DiskLens\settings.json`, encrypted with Windows DPAPI (CurrentUser).
- For fully local use, choose Ollama or LM Studio.

## Layout
- `src/Core`: Scanner, Model, Treemap, UsageInspector, FolderKnowledge, AiService, AppSettings, Native (P/Invoke)
- `src/UI`: MainForm, dialogs (drive select, settings, delete, export), chat and AI forms
