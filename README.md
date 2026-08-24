# DocumentLocator

Fast document-path location on NTFS volumes using the Master File Table and a Lucene index. Designed to be embedded in VSTO add-ins or any .NET application that needs instant document-path lookup without requiring the user to be an Administrator.

Inspired by [Everything by Voidtools](https://www.voidtools.com/) — same MFT-reading approach, same USN journal for incremental updates, same zero-overhead idle profile.

---

## How it works

1. A Windows Service (`DocumentLocator.Service.exe`) runs as **Local System** — the only account that can open raw NTFS volumes via `FSCTL_ENUM_USN_DATA`.
2. It crawls the MFT once to build a Lucene index of all document file paths, then saves a USN journal cursor to disk.
3. On every subsequent startup it reads only the journal delta since the last cursor — typically milliseconds.
4. It serves search queries over a named pipe to any authenticated user, so your app never needs elevation.
5. After 5 minutes of idle it stops itself. The next query restarts it on demand (~1 second cold start, since the index is already on disk).

---

## Projects

| Project | Purpose |
|---|---|
| `DocumentLocator` | Core library. `PathIndex`, `MftCrawler`, `UsnJournal`, `PipeProtocol`, `ExcludedFoldersPersistence`, `ServiceSetup`, `IdleGuard`. Reference this from your app. |
| `DocumentLocator.Client` | Named-pipe client library for unprivileged apps to communicate with the service |
| `DocumentLocator.Service` | Windows Service. Self-contained single exe (all Lucene deps embedded). Ships alongside your app. |
| `DocumentLocator.Demo` | WinForms reference app. Demonstrates full startup, install, search, and service lifecycle. Requires zero NuGet dependencies — uses only .NET 4.8 BCL. |
| `DocumentLocator.Tests` | Unit and integration tests. Must run as Administrator for service tests; idle-guard tests run unprivileged. |

---

## Service lifecycle

The service has three core operations:

### Install

Registers the service with the Windows SCM. One-time operation per machine; triggers one UAC prompt.

```
DocumentLocator.Service.exe --install
```

Called automatically by `ServiceSetup.EnsureInstalled()` if the service is not already installed.

### Stop

Stops a running service. Used before updating the executable via an external installer.

```
DocumentLocator.Service.exe --stop
```

Requires elevation. Returns immediately (does not wait for the process to fully exit). Safe to call even if the service is not running.

### Uninstall

Deregisters the service from the SCM.

```
DocumentLocator.Service.exe --uninstall
```

Requires elevation. Uninstalls the service but does not delete the index folder — that persists on disk so re-installing picks up the existing index without a full rebuild.

### Auto-stop (idle timeout)

The service monitors active pipe connections. After **5 minutes with zero active connections** it stops itself automatically to conserve RAM. The next client query restarts it on demand (~1 second cold start, since the index is on disk).

This is configurable: `IdleTimeoutMinutes` constant in `IndexService.cs`.

### External updates

To update the service exe via an external installer:

1. Run `DocumentLocator.Service.exe --stop` (elevated)
2. Replace the exe file
3. On next search, the client auto-restarts the service (no action needed)

---

Your app needs two files in its output folder:

```
YourApp.exe
DocumentLocator.dll          ← core library
DocumentLocator.Service.exe  ← self-contained service (all deps inside)
```

### First-time install (once per machine, one UAC prompt)

Call this at startup — it is a no-op if the service is already installed:

```csharp
bool ok = ServiceSetup.EnsureInstalled();
// ok = false means the user declined the UAC prompt
```

This calls `ShellExecute("runas", "DocumentLocator.Service.exe", "--install")` which:
- Prompts for elevation once
- Registers the service with the SCM as demand-start / Local System
- The user is never prompted again

To install manually from an elevated command prompt:
```
DocumentLocator.Service.exe --install
```

To uninstall:
```
DocumentLocator.Service.exe --uninstall
```

---

## Usage

```csharp
using DocumentLocator;
using DocumentLocator.Service;

// At app startup — install service if needed (one UAC prompt, first time only)
ServiceSetup.EnsureInstalled();

// Search — no elevation needed, works from VSTO or any unprivileged process
var result = await PipeClient.SearchAsync("ברכות בבלי", drive: null, ct);

if (result.Status == "ok")
{
    foreach (var path in result.Paths)
        Console.WriteLine(path);
}
else if (result.Status == "building")
{
    // Service is still building the index — show result.Message as progress
    Console.WriteLine(result.Message);  // e.g. "Crawling C:… 120,000 entries"
}
```

### Search semantics

- Space-separated words — all words must appear somewhere in the path
- Case-insensitive, matches within words (substring)
- `"ברכות בבלי"` → any path containing both `ברכות` and `בבלי`
- `"quarterly report 2025"` → any path containing all three words
- Optional drive filter: pass `drive: 'C'` to scope to one drive

### Result statuses

| Status | Meaning |
|---|---|
| `ok` | `Paths` contains all matching full paths |
| `building` | Index not ready yet — `Message` has current progress |
| `error` | Something went wrong — `Message` has details |

---

## Pipe protocol messages

The named pipe uses length-prefixed UTF-8 JSON frames. All message types are defined in `PipeProtocol.cs`; client helpers live in `ServiceBridge.cs`.

| Type | Direction | Description |
|---|---|---|
| `{"q":"…","drive":"C","limit":100}` | client → service | Search request |
| `{"status":"ok","total":N,"paths":[…]}` | service → client | Search response |
| `{"type":"status"}` | client → service | Poll index state |
| `{"type":"reindex"}` | client → service | Wipe index and rebuild from scratch |
| `{"type":"shutdown"}` | client → service | Ask service to stop |
| `{"type":"getExcludedFolders"}` | client → service | Get the current excluded folders list |
| `{"type":"getExcludedFolders","folders":[…]}` | service → client | Excluded folders response |
| `{"type":"setExcludedFolders","folders":[…]}` | client → service | Save a new excluded folders list |
| `{"type":"setExcludedFolders","status":"ok"}` | service → client | Save acknowledgement |

---

## Index details

**Location:** `AppDomain.CurrentDomain.BaseDirectory\filesystemindex`

By default, the index lives in the same folder as the service exe (or the calling application if embedded). This is typically the program folder or application data directory. Custom locations can be specified by passing `indexPath` to `new PathIndex(indexPath)`.

**Excluded folders:** User-defined folder exclusions are stored in `excluded_folders.json` **beside** the index folder, not inside it — a plain JSON array of absolute paths, written with hand-rolled helpers so the library needs no serializer dependency and the file stays hand-editable. Exclusions are applied at **search time** — matching results are stripped from the Lucene response before being sent to the client. This means changes take effect immediately on the next search without requiring an index rebuild. The file is read fresh on every search request.

The location is load-bearing. A reindex deletes the index directory **recursively**, so anything stored in there is one failed delete away from being gone: through v9.0.4 the list lived inside it and was saved/restored around the delete, and because the installer fires a reindex at the end of *every* install, a delete that threw partway (a still-mapped Lucene segment, anti-virus) wiped the user's exclusions on upgrade. Keeping the file outside the directory means a rebuild physically cannot touch it. `Save` is also atomic — it stages to a uniquely-named `.tmp` and swaps with `File.Replace`, and where `Replace` is unsupported it moves the old list aside rather than deleting it, so a failed swap can never leave the user with nothing. `Load` migrates a legacy list found inside the index directory forward on first read. Never move this file back inside `filesystemindex`.

`ExcludedFoldersPersistence` owns this feature end to end and is the **only** place the behaviour is implemented: `Load` / `Save` for storage, and `IsExcluded` / `Filter` for applying the list. `Filter` also adjusts the reported `total` for dropped entries. Every host calls it — `DocumentLocator.Service` (via the `getExcludedFolders` / `setExcludedFolders` pipe messages, which the WinForms `ExcludedFoldersForm` reaches through `ServiceBridge`) and `KitveiHakodeshService` (in-process, which also backs the Vue settings dialog). Never re-implement the prefix test in a host: an excluded folder must match itself and its descendants but *not* a sibling sharing the same name prefix (`C:\Foo` must not exclude `C:\FooBar`), and a plain `StartsWith` gets that wrong. `ExcludedFoldersTests` pins this.

**Indexed file types:** Office documents (Word, Excel, PowerPoint), PDF, and common text formats. Full list in `MftCrawler.AllowedExtensions`.

**Update strategy:**
- On first start: full MFT crawl (5–30 seconds depending on drive size)
- On subsequent starts: USN journal delta only (seconds or less)
- If the delta exceeds 20% of the index size: full rebuild is cheaper, so that runs instead
- If the journal cursor is too old (journal was recreated or wrapped): automatic full rebuild

---

## Resource footprint

| State | CPU | RAM |
|---|---|---|
| Not running (idle timeout / stopped) | 0 | 0 |
| Starting (opening existing index) | low | ~25 MB briefly |
| Building index (first run) | moderate | ~200 MB briefly |
| Idle (running, waiting for queries) | ~0.1% | ~15–25 MB (working set trimmed after build) |
| Serving a query | blip | page-fault resume ~50 ms |

The service stops itself after 5 minutes of no queries (`IdleTimeoutMinutes` in `IndexService.cs`). Zero boot impact — demand-start means Windows never starts it automatically.

---

## Building

Requires Visual Studio 2019+ or MSBuild 16+ with .NET Framework 4.8 targeting pack.

```
msbuild DocumentLocator.sln /p:Configuration=Release
```

Output: `DocumentLocator.Service\bin\Release\DocumentLocator.Service.exe` (self-contained, ~7 MB)

## Testing

**Unit tests (no elevation needed):**
```
vstest.console DocumentLocator.Tests\bin\Debug\DocumentLocator.Tests.dll /Tests:IdleGuardTests
```

Tests the idle-timeout logic in isolation — verifies that the service stops after the configured idle period and that connections reset the timer.

**Service integration tests (requires Administrator):**
```
vstest.console DocumentLocator.Tests\bin\Debug\DocumentLocator.Tests.dll /Tests:ServiceDiagnosticTests
```

Step-by-step tests that replicate the full startup chain: SCM connection, service registration, pipe connectivity, status requests, and search.

**Full pipeline test (requires Administrator, one-time UAC prompts):**
```
vstest.console DocumentLocator.Tests\bin\Debug\DocumentLocator.Tests.dll /Tests:FullPipelineTests
```

Uninstalls any existing service, installs fresh, verifies non-elevated startup and search work correctly, confirms DACL grants unprivileged client access.

---

## Architecture notes

### Why a service?

Reading the NTFS MFT requires `GENERIC_READ` on `\\.\C:` which requires Administrator. Running the entire app as Administrator is impractical for VSTO (Word runs unprivileged). A service running as Local System is the standard Windows pattern for this — identical to how Everything.exe works.

### Why named pipe?

Local, fast, no network stack overhead. The pipe grants `ReadWrite` to any authenticated user so unprivileged clients connect without issue. Each query opens a fresh connection — simple, stateless, no reconnect logic in normal operation.

### Why Lucene?

The index stores only document paths (no content). Lucene's `WildcardQuery` with `*word*` gives contains-semantics across millions of paths in milliseconds. The index is tiny (~few MB for a typical workstation).

### Why embedded resources in the service exe?

The service ships as a single file. All Lucene dependencies are embedded as resources and loaded via `AssemblyResolve` at runtime. Nothing to deploy alongside the service exe.

## Deploying

Your app needs these files in its output folder:

```
YourApp.exe
DocumentLocator.dll
DocumentLocator.Service.exe
DocumentLocator.Client.dll
```

To uninstall the service manually:
```
uninstall-service.bat
```
