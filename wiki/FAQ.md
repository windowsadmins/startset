# FAQ

### Is this actually outset, or just inspired by it?

It is a port: the same directory names, the same once/every split, the same ignored-users,
overrides and checksum concepts, the same trigger-file pattern. The execution model underneath is
entirely Windows — one `LocalSystem` service instead of a LaunchDaemon plus a LaunchAgent — and
that difference is where the behavioural divergences come from. See
[Coming From Outset](Coming-From-Outset).

### Why is the CLI called `managedstatekeeper.exe` and the data directory `ManagedState`?

The project is StartSet; the shipped CLI binary is renamed to `managedstatekeeper.exe` at publish
time and the payload tree lives at `C:\ProgramData\ManagedState`. Only the binaries live under
`C:\Program Files\StartSet`. Anything that invokes the CLI by path must use
`managedstatekeeper.exe`.

### Can I write payloads in Python, VBScript or as `.reg` files?

Not directly. There is no shebang mechanism and the extension chooses the processor. Supported
extensions are `.ps1`, `.cmd`, `.bat`, `.exe`, `.msi` and `.msix`. Adding an extension to
`allowed_extensions` makes it discoverable but there is no processor for it, so it fails with
`UnsupportedType`. Wrap the thing you want to run in a `.ps1` or `.cmd`.

### Why did my script in `login-every\MyApp\Setup.ps1` never run?

Discovery is top level only — subdirectories are never walked, and nothing reports the file as
missing. Put payloads flat in the directory.

### Do login payloads run when a user unlocks the screen?

No. StartSet watches logon events (Security 4624, types 2, 10 and 11). Unlock is type 7 and is not
watched.

### Will payloads run over RDP?

Yes — logon type 10 is watched, and user-context payloads run in the session that signed in,
including a Remote Desktop session. On-demand runs, which have no sign-in to follow, use the
physical console. If the user's session cannot be reached, the payload is deferred rather than run
in the wrong place.

### My login script writes to `HKCU` and nothing happens. Why?

Either it is in a privileged directory, or it is a package. `login-privileged-*`, `boot-*` and
`on-demand-privileged` payloads run as `LocalSystem` in session 0, where `HKCU` is SYSTEM's hive
and desktop APIs do nothing. `.msi` and `.msix` payloads are never routed into the user's session
either. Per-user work belongs in `login-once`, `login-every` or `on-demand`, as a script. See
[Windows Session Model](Windows-Session-Model).

### How do I get elevation *and* the user's hive in one payload?

You cannot, and no configuration changes that. Split the work: a privileged payload computes and
stages what it needs into a readable location such as
`C:\ProgramData\ManagedState\share`, and a `login-every` payload consumes it as the user.

### What does `Deferred` mean, and should I alert on it?

It means the payload did **not run**, because the target user's session could not be reached or the
login batch budget was already spent — not that it failed. In `reports\items.json` it appears as `Pending`. Treat it as a state to watch
rather than an incident: the next sign-in retries. Alert on a payload that stays `Pending` across
many sessions and many machines, not on a single occurrence.

### Why did my `login-privileged-once` payload only run for the first user on the machine?

Releases up to v2026.11.19.1459 track it in `runonce-system.json`, once for the machine, and run it only
when `.startset.login-privileged` exists. Later code runs it at each user's first sign-in, and an
entry already recorded for the machine still counts as done.

### How do I make a `*-once` payload run again?

For `login-once` and `login-privileged-once`, rename it, add it to `overrides` (runs once more) or
clear the ledger entry. Editing it is not enough. For `boot-once`, deliver the file again. Releases up
to v2026.11.19.1459 re-run an edited payload, and run an overridden one every time.

```powershell
managedstatekeeper remove-override MyPayload.ps1 --clear-runonce --user jsmith
```

See [CLI Reference](CLI-Reference#overrides) for which name `--user` takes.

### What happens if a `*-once` payload fails?

A failed `login-once` or `login-privileged-once` payload is not recorded, so it is retried at the next
matching trigger. A `boot-once` payload is deleted whether it passes or fails, so it is not retried
(releases up to v2026.11.19.1459 keep and retry it).

### Which PowerShell runs my scripts?

PowerShell 7 (`pwsh.exe`) if it is installed, otherwise Windows PowerShell 5.1. Arguments are
`-NoProfile -NonInteractive -ExecutionPolicy Bypass -File`, and the working directory is the
payload directory. Test your payload the same way or you will hit differences you did not expect.

### Do I need to relax the PowerShell execution policy?

No. Payloads are invoked with `-ExecutionPolicy Bypass`.

### Can a standard user drop a script into `boot-every` and get SYSTEM execution?

No. The data folder is writable only by Administrators and SYSTEM, and every payload, user-context
ones included, is skipped unless only those accounts can write the file and each folder above it.
The one place a standard user can create files is `triggers\`, which can only ask for `on-demand` or
login payloads to run.

### Does StartSet download anything?

No. It has no repository, no update mechanism and no network client beyond a connectivity check
(interface state, IPv4 default gateway, and a WMI fallback). It executes what is already on disk.

### How do I run something right now, without a reboot or a sign-out?

For a service-context payload type, from an elevated shell:

```powershell
managedstatekeeper process boot-every
```

To go through the service — which is what you want for user-context payloads:

```powershell
New-Item -ItemType File 'C:\ProgramData\ManagedState\.startset.ondemand' -Force
```

To re-run boot payloads the way the service does:

```powershell
Restart-Service StartSet
```

### Does restarting the service re-run `boot-every`?

Yes. `BootWorker` runs at service start, not at OS boot specifically. That is the supported way to
test boot payloads — and something to remember before restarting the service on a live machine. It
also re-runs the login payloads for a user already signed in at the console.

### Can payloads run in parallel?

No. `parallel_execution` exists in the config schema but is not implemented; setting it logs a
warning and execution stays sequential in case-insensitive alphabetical order.

### How do I control ordering?

Prefix filenames. `10-`, `20-`, `90-` is the usual convention.

### Where are the logs, and how long are they kept?

Per-run directories under `C:\ProgramData\ManagedState\logs\YYYY-MM-DD\HHMM-<runtype>\`, plus aggregated
`reports\`, plus Warning-and-above in the Windows Application event log under source `StartSet`.
Retention is 30 days. Anything a payload writes loose into the `logs` directory is also aged out at
30 days, so put payload output elsewhere. See [Logging and Reporting](Logging-and-Reporting).

### Why did my `Config.yaml` change do nothing?

A policy or machine setting in `HKLM` outranks it, the file is writable by a non-administrator and
is being ignored, or the key is misspelled (unknown keys are ignored silently; watch for
`ignored_network_failure`, which has the `-ed`). Boot behaviour and the log level also need a service
restart. See [Configuration](Configuration).

### Can I trust the exit code?

Only partly. A non-zero exit means a payload ran and returned non-zero, or was refused for its
signature. Timeouts, deferrals, skipped file-permission and checksum checks, and unsupported extensions all leave the exit code at 0.
Read `reports\items.json` for the real picture.

### Are the GitHub releases signed?

No. The release workflow publishes unsigned MSIs, plus `startset-x64.zip` and
`startset-arm64.zip`, each holding the CLI, the service and Managed State Keeper. Sign them with your own certificate before fleet deployment — the
release notes include the `signtool` commands, and so does [Installation](Installation).

### Does uninstalling remove my payloads and run-once state?

No. `C:\ProgramData\ManagedState` survives both the MSI uninstall and a manual removal, so a
reinstall does not re-run the recorded once payloads. Delete it explicitly for a clean slate.

### Does StartSet work on Windows Server or in a container?

Nothing prevents it — the manifests declare Windows 10/11 compatibility and the code uses no
client-only APIs — but Server is not exercised by the repository's CI or tests. Session 0
constraints are, if anything, more pronounced in a server or container context, and user-context
payloads need a signed-in desktop session that may never exist there.
