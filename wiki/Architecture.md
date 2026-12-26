# Architecture

StartSet is three executables over six assemblies. The service and the CLI are thin hosts around
one execution engine. The third executable, the Managed State Keeper GUI, starts runs through the
service or the CLI and does not host the engine itself. User-context payloads can only be launched
by the service, because only `LocalSystem` can obtain the signed-in user's token.

## Assemblies

| Project | Namespace | Responsibility |
|---|---|---|
| `src/Core` | `StartSet.Core` | Path constants, `PayloadType` / `TriggerType` / `ExecutionStatus` enums, models |
| `src/Infrastructure` | `StartSet.Infrastructure` | Preferences, logging and session logging, run-once tracking, checksums, file trust and script signing, network monitor, GUI support |
| `src/Engine` | `StartSet.Engine` | `ExecutionEngine`, the four payload processors, the user-session launcher |
| `src/CLI` | `StartSet.CLI` | System.CommandLine surface → `managedstatekeeper.exe` |
| `src/Service` | `StartSet.Service` | Generic Host with three background workers → `StartSetService.exe` |
| `src/App` | `StartSet.App` | WinUI 3 GUI → `Managed State Keeper.exe` |

Everything targets .NET 10 on Windows and is published self-contained for `win-x64` and
`win-arm64`. The CLI and service are single files; the GUI is published as a folder.

## Components and flow

```mermaid
flowchart TD
    subgraph svc["StartSetService.exe — LocalSystem, session 0"]
        BW["BootWorker<br/>runs once at service start"]
        LW["LogonEventWorker<br/>Security 4624, types 2/10/11, and 4647"]
        TW["TriggerWatcherWorker<br/>FileSystemWatcher .startset.*"]
    end

    CLI["managedstatekeeper.exe"]

    ENG["ExecutionEngine"]

    subgraph proc["Processors"]
        PS[".ps1 — pwsh / powershell"]
        BAT[".cmd .bat — cmd.exe"]
        EXE[".exe — direct"]
        PKG[".msi msiexec / .msix Add-AppxPackage"]
    end

    USL["UserSessionLauncher<br/>CreateProcessAsUser"]

    subgraph state["C:\\ProgramData\\ManagedState"]
        DIRS["payload directories"]
        SHARE["share\\runonce-*.json<br/>share\\checksums.yaml"]
        LOGS["logs\\ and reports\\"]
    end

    BW --> ENG
    LW --> ENG
    TW --> ENG
    CLI --> ENG
    ENG --> proc
    proc -->|"login-once, login-every, on-demand"| USL
    ENG --> DIRS
    ENG --> SHARE
    ENG --> LOGS
```

## The service

`StartSetService.exe` is a .NET Generic Host registered as the Windows service `StartSet`,
running as `LocalSystem` with automatic start. Before it reads anything it locks down
`C:\ProgramData\ManagedState` (see [Payload Directories](Payload-Directories)). It hosts three `BackgroundService` workers,
registered in this order: `TriggerWatcherWorker`, `LogonEventWorker`, `BootWorker`.

### BootWorker

Runs once when the service starts, then completes — it does not loop. It waits one second, runs
`boot-once` and `boot-every` (honouring `wait_for_network`), then runs `login-window` if nobody was
signed in at the console when it started, then closes its session log. Releases up to v2026.11.19.1459
run `login-window` at every start.

Because it fires at *service start* rather than at OS boot specifically, restarting the service
re-runs `boot-every`. This is the supported way to test a boot payload:

```powershell
Restart-Service StartSet
```

### LogonEventWorker

Subscribes to the Security event log with an `EventLogWatcher` and this query: event ID 4624
with `LogonType` 2, 10 or 11.

| Logon type | Meaning | Watched |
|---|---|---|
| 2 | Interactive — console sign-in with uncached credentials | yes |
| 10 | RemoteInteractive — RDP | yes |
| 11 | CachedInteractive — console sign-in against cached credentials | yes |
| others | Network, service, batch, unlock, etc. | no |

Type 11 matters: on a domain-joined or Entra-joined machine, a user's *first* sign-in is type 2
and every sign-in after that is type 11 once credentials are cached. Watching only 2 and 10 would
make login payloads fire once per user per machine and then silently never again.

Accounts filtered out before anything runs: `SYSTEM`, `LOCAL SERVICE`, `NETWORK SERVICE`,
`ANONYMOUS LOGON`, anything matching `^(DWM|UMFD)-\d+$`, and any name ending in `$` (computer
accounts). The `DWM-n` / `UMFD-n` pattern is a regex rather than a fixed list because the number is
the session id and grows without bound on a machine that accumulates sessions.

A 4624 event is not enough on its own, because scheduled tasks, services, `runas` and elevation
prompts write interactive-type logons too. The worker ignores a logon that is in session 0, whose
logon session has already ended, or whose account is not the user signed in to that desktop
session, and it runs the login payloads only once per desktop sign-in.

For a qualifying sign-in the worker reloads settings, waits for Explorer to be running in that
session (up to `shell_ready_timeout`, then `shell_settle_delay`), waits `login_delay` seconds, and
then runs, in order:

1. `login-once` and `login-every`, with the event's `TargetUserName`, in the session that signed in
2. `login-privileged-once` and `login-privileged-every`, as SYSTEM — no trigger file needed

Releases up to v2026.11.19.1459 run `login-privileged-every` here, and `login-privileged-once` only when
`.startset.login-privileged` exists.

The worker also watches event 4647, a user-initiated sign-out. Once the console reaches the sign-in
screen it runs `login-window`, unless a shutdown or restart is under way. Releases up to
v2026.11.19.1459 do not.

A sign-in that happened before the watcher started is never delivered as an event. If no logon event
arrives within `logon_catch_up_grace` seconds of start-up and a user is signed in at the console,
the worker runs the login payloads for that user. This means `Restart-Service StartSet` also re-runs
`login-every` and `login-privileged-every` for the signed-in console user.

If the Security log cannot be read the worker logs
`Insufficient permissions to monitor Security event log` and logon events never trigger login
payloads.

### TriggerWatcherWorker

Ensures the directory tree exists, then watches `C:\ProgramData\ManagedState` and
`C:\ProgramData\ManagedState\triggers` with a `FileSystemWatcher` filtered to `.startset.*` on
`FileName` and `CreationTime` notifications. On creation it waits 100 ms for the write to settle,
maps the filename to payload types, reloads settings, runs them, then deletes the trigger file.
Existing trigger files are processed once at start-up, so a trigger dropped while the service was
stopped is not lost. With nobody signed in at the console, `.startset.ondemand-privileged` is left in
place and its payloads run at the next sign-in (releases up to v2026.11.19.1459 run them at once).

Standard users can create files in `triggers\` only. Triggers that run payloads as SYSTEM are
honoured only in the data root; one placed in `triggers\` is deleted and logged.

A triggered run records its once-per-user payloads against the user at the console. With nobody
signed in there, `login-privileged-once` payloads wait for the next sign-in. Triggered login runs skip a console user
listed in `ignored_users`; on-demand runs do not check the list.

## The execution engine

`ExecutionEngine.ExecuteAsync(payloadTypes, username, waitForNetwork)` is the single entry point.
Its order is:

1. **Ignored-user check.** Unless only on-demand types were asked for, if a username was supplied and matches `ignored_users`
   case-insensitively (by short name or UPN, see
   [Configuration](Configuration#ignored_users)), return immediately with no results. Nothing runs, for any payload type in
   this call.
2. **Ensure directories.** Create any missing payload, share, log and report directories.
3. **Network wait.** If the caller asks for it, or leaves it unspecified and `wait_for_network` is
   true, poll every 2 s up to
   `network_timeout`. A network is "available" when a non-loopback, non-tunnel interface is Up and
   has an IPv4 default gateway; if that check says no, a WMI query over
   `Win32_NetworkAdapterConfiguration WHERE IPEnabled = TRUE` looking for a `DefaultIPGateway` is
   tried as a fallback. On timeout, abort the whole run unless `ignored_network_failure` is set.
4. **Per payload type**, in the order the caller listed them:
   - Discover top-level files whose extension is in `allowed_extensions`, sorted
     case-insensitively by filename.
   - Compute each file's SHA256.
   - If `checksum_validation`, validate against `share\checksums.yaml`; mismatch marks the payload
     skipped.
   - Check that only Administrators and SYSTEM can write the file and its folders; failure marks
     the payload skipped. This applies to every payload type, user-context ones included.
   - If policy sets `ManifestSigningKey`, verify the script's signature; failure refuses it.
   - For run-once types, consult the ledger; a pending override lets a recorded payload run once
     more.
   - Execute the remaining payloads sequentially. `boot-*`, `login-window`, `login-privileged-*`
     and `on-demand-privileged` payloads each get `script_timeout`. `login-once`, `login-every` and
     `on-demand` payloads each get `login_script_timeout`, and each of those directories has a
     `login_batch_budget`; payloads left when it is spent are deferred.
   - Record successful `login-once` and `login-privileged-once` runs; delete `boot-once` and
     on-demand payloads once they have run, pass or fail.
   - Record each outcome into the session's `items.json` set.
5. **Summarise.** Log succeeded / failed / skipped / deferred / refused counts, and log a second explicit
   warning if anything was deferred.

`parallel_execution` is read and warned about but not honoured.

## Processors

A processor is selected by file extension, first match wins, in registration order: PowerShell,
Batch, Executable, Package. An unmatched extension yields `UnsupportedType`.

| Processor | Extensions | Invocation |
|---|---|---|
| `PowerShellProcessor` | `.ps1` | `<pwsh-or-powershell> -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "<path>"` |
| `BatchProcessor` | `.cmd`, `.bat` | `cmd.exe /c "<path>"` |
| `ExecutableProcessor` | `.exe` | the file directly, no arguments |
| `PackageProcessor` | `.msi` | `msiexec.exe /i "<path>" /qn /norestart /l*v "<installlog>"` |
| `PackageProcessor` | `.msix` | `powershell.exe … -Command "Add-AppxPackage -Path '<path>' -ForceApplicationShutdown"` |

PowerShell selection prefers PowerShell 7: `C:\Program Files\PowerShell\7\pwsh.exe`, then the
x86 path, then `pwsh.exe` on `PATH`, falling back to
`C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe`. Scripts should therefore not assume
Windows PowerShell 5.1 semantics.

The working directory for a payload is the payload directory itself.

Every processor redirects stdout and stderr and enforces the timeout, producing
`ExecutionStatus.Timeout`. The entire process tree is killed on expiry, in the service context and
in a user session alike. MSI exit codes `0` and `3010` are success;
other codes are mapped to a human-readable message (`1603 Fatal error during installation`,
`1618 Another installation is already in progress`, and so on).

## User-context dispatch

Before running its own child process, each of the PowerShell, Batch and Executable processors
calls `UserContextExecution.TryRunAsUser`. That helper returns `null` for payload types
that belong in SYSTEM context, letting the processor proceed; for `login-once`, `login-every` and
`on-demand` it takes over completely and its result is final. There is deliberately no path that
runs a user-context payload as SYSTEM. See [Windows Session Model](Windows-Session-Model).

`.msi` and `.msix` payloads are not routed through the user session — package installation always
runs in the invoking context.

## Execution statuses

| Status | Meaning |
|---|---|
| `Success` | Ran, exit code 0 (or MSI 0/3010) |
| `Failed` | Ran, non-zero exit, or an exception was thrown |
| `Skipped` | Run-once already satisfied, checksum mismatch, or the file or a folder above it is writable by a non-administrator |
| `Deferred` | User-context payload that could not be started in the target user's session, or that the login batch budget left out — **it did not run** |
| `Timeout` | Killed after `script_timeout` or `login_script_timeout` |
| `SignatureRejected` | Refused: script signing is required and the signature did not verify |
| `NotFound`, `ChecksumMismatch`, `PermissionDenied`, `NetworkTimeout` | Defined in the enum; the engine currently reports these conditions as `Skipped` with a reason |
| `UnsupportedType` | No processor for the extension |

## State on disk

| Path | Written by | Format |
|---|---|---|
| `share\runonce-system.json` | run-once tracker (system context) | JSON, snake_case |
| `share\runonce-<SID>.json` | run-once tracker (`login-once`, per user) | JSON, snake_case |
| `share\runonce-privileged-<SID>.json` | run-once tracker (`login-privileged-once`, per user) | JSON, snake_case |
| `share\checksums.yaml` | checksum service | YAML |
| `Config.yaml` | not written by StartSet; legacy, read only | YAML |
| `logs\<date>\<HHmm>-<runtype>\` | session logger | text + JSON + JSONL |
| `reports\` | session logger | JSON + text |

A run-once ledger entry looks like this:

```json
{
  "version": 1,
  "last_modified": "2026-03-01T18:22:04.1234567+00:00",
  "entries": {
    "map-departmentdrives.ps1": {
      "script_path": "C:\\ProgramData\\ManagedState\\login-once\\Map-DepartmentDrives.ps1",
      "checksum": "3b1f9a0c8e6d4f2a1b7c5d9e0f3a6b8c2d4e6f8a0b1c3d5e7f9a1b3c5d7e9f01",
      "executed_at": "2026-03-01T18:22:04.0000000+00:00",
      "payload_type": "LoginOnce",
      "exit_code": 0,
      "success": true,
      "username": "SYSTEM",
      "notes": null
    }
  }
}
```

The map key is the lowercased filename. `username` records the account of the **process that did
the recording** — `SYSTEM` when the service ran the payload — not the user the payload was run
for. The user identity is carried by which ledger file the entry is in.

A per-user ledger is named for the account's SID, or for its short name when no SID can be read.
Entries under the account's short name or UPN still count, as do `login-privileged-once` entries
in `runonce-system.json`. Releases up to v2026.11.19.1459 name per-user ledgers for the short name.
