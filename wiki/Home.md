# StartSet

StartSet is the Windows port of [macadmins/outset](https://github.com/macadmins/outset). It runs
scripts and installs packages at boot, at the login window, at user logon, and on demand, from
well-known directories under `C:\ProgramData\ManagedState`, with per-user "once" tracking.

A LocalSystem Windows service (`StartSet`) watches for the events that fire payloads; a CLI
(`managedstatekeeper.exe`) runs the same execution engine by hand and manages the directories,
the ignored-user list, overrides and checksums. Payloads can be `.ps1`, `.cmd`, `.bat`, `.exe`,
`.msi` or `.msix`.

The important design difference from outset: on Windows a service lives in session 0, so a
"login" payload that runs as SYSTEM cannot touch the signed-in user's registry hive or desktop.
StartSet therefore launches user-context payloads into the session that signed in with
`CreateProcessAsUser` (on-demand runs use the physical console), and if it cannot get there it records the payload as **Deferred** rather
than reporting a success it did not achieve. See [Windows Session Model](Windows-Session-Model).

## Quick start

Releases carry an MSI per architecture, `StartSet-<version>-<arch>.msi`, whose postinstall registers
and starts the service. To install by hand instead, download `startset-x64.zip` from the [releases page](https://github.com/windowsadmins/startset/releases),
extract the whole zip (CLI, service and Managed State Keeper) to `C:\Program Files\StartSet`, then register and start the service from
an elevated prompt.

```powershell
sc.exe create StartSet binPath="C:\Program Files\StartSet\StartSetService.exe" start=auto
sc.exe start StartSet
```

The service creates every payload directory on first start. Drop a script into `login-every` and
sign out and back in:

```powershell
Copy-Item .\Set-Wallpaper.ps1 'C:\ProgramData\ManagedState\login-every\'
```

Or run the login payloads immediately, through the service, without waiting for a logon event.
Running them with the CLI would defer them, because only the service can launch into a user's
session.

```powershell
New-Item -ItemType File 'C:\ProgramData\ManagedState\triggers\.startset.login' -Force
```

List what is staged and which run-once payloads have already fired:

```powershell
& 'C:\Program Files\StartSet\managedstatekeeper.exe' list --show-executed
```

Release artifacts are built **unsigned**. Sign them with your own code-signing certificate before
fleet deployment — see [Installation](Installation).

## Where things live

| Thing | Path |
|---|---|
| Binaries | `C:\Program Files\StartSet` |
| Payload directories, config, state | `C:\ProgramData\ManagedState` |
| Configuration | `HKLM\SOFTWARE\Policies\StartSet`, `HKLM\SOFTWARE\StartSet\Settings`, legacy `C:\ProgramData\ManagedState\Config.yaml` |
| Run-once ledgers | `C:\ProgramData\ManagedState\share\runonce-*.json` |
| Session logs | `C:\ProgramData\ManagedState\logs\YYYY-MM-DD\HHMM-<runtype>\` |
| Machine-readable reports | `C:\ProgramData\ManagedState\reports\` |

## Contents

| Page | What it covers |
|---|---|
| [Installation](Installation) | Supported platforms, MSI/nupkg/zip/source, verification, uninstall |
| [Payload Directories](Payload-Directories) | Every payload type, its directory, context, elevation and once-semantics |
| [Configuration](Configuration) | Policy, machine settings and `Config.yaml` keys, script signing, Managed State Keeper |
| [CLI Reference](CLI-Reference) | Every command, flag, argument and exit code |
| [Architecture](Architecture) | Service workers, execution engine, processors, ordering |
| [Windows Session Model](Windows-Session-Model) | Logon types that fire payloads, session 0, HKCU, deferral |
| [Package Delivery](Package-Delivery) | Getting payloads into the directories from a managed installer |
| [Logging and Reporting](Logging-and-Reporting) | Session log layout, `events.jsonl`, `items.json`, retention |
| [Coming From Outset](Coming-From-Outset) | Concept, directory and flag mapping, and where behaviour differs |
| [Troubleshooting](Troubleshooting) | Symptom → cause → fix |
| [Development](Development) | Repo layout, build, tests, release process |
| [FAQ](FAQ) | Questions a Windows admin arriving from outset asks |
