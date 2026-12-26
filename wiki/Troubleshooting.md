# Troubleshooting

## Where to look first

| Question | File |
|---|---|
| What happened in the most recent run? | `C:\ProgramData\ManagedState\reports\run.log` |
| What is the state of every payload? | `C:\ProgramData\ManagedState\reports\items.json` |
| What happened in a specific run? | `C:\ProgramData\ManagedState\logs\<date>\<HHmm>-<runtype>\startset.log` |
| Structured events for a run | `...\<HHmm>-<runtype>\events.jsonl` |
| Warnings and errors, machine-wide | Application event log, source `StartSet` |
| Why did an MSI payload fail? | `C:\ProgramData\ManagedState\logs\installs\<name>_<timestamp>.log` |

```powershell
Get-Content C:\ProgramData\ManagedState\reports\items.json | ConvertFrom-Json |
    Where-Object current_status -ne 'Installed' |
    Format-Table item_name, current_status, last_error
```

Raise the service's verbosity by setting `log_level` to `debug` (see [Configuration](Configuration))
and restarting the service. For a single CLI run, add `--verbose` or `--debug`; they apply unless
`log_level` is set.

## Symptoms

### Nothing runs at all, and there are no logs

**Cause:** the service is not running, or was never registered.

```powershell
Get-Service StartSet
```

**Fix:** register and start it — see [Installation](Installation). If it starts and immediately
stops, check the Application event log for the fatal exception; the service logs
`StartSet Service failed to start` and rethrows.

### A payload is in the directory but never runs and nothing complains

**Causes, in order of likelihood:**

1. **It is in a subdirectory.** Discovery is top level only. A file at
   `login-every\MyTool\Setup.ps1` is invisible.
2. **Its extension is not in `allowed_extensions`.** `.psm1`, `.py`, `.vbs`, `.reg` and anything
   else are ignored silently. Only `.ps1`, `.cmd`, `.bat`, `.exe`, `.msi`, `.msix` by default.
3. **It is a `*-once` payload that already ran.** Check with
   `managedstatekeeper list --type <type> --show-executed`.

**Fix for 1 and 2:** move the file flat into the directory with a supported extension. **Fix for
3:** rename the script, add an override or clear the ledger entry. Releases up to v2026.11.19.1459
also re-run an edited script.

### A login payload runs once for a user and then never again

**Cause:** that is what a `*-once` payload does. On releases up to v2026.11.19.1459,
`login-privileged-once` is also once per **machine**, so a second user never gets it.

**Fix:** for work that must repeat, use `login-every` or `login-privileged-every`. See
[Coming From Outset](Coming-From-Outset).

### Login payloads never fire on sign-in, but a `.startset.login` trigger works

**Cause:** the Security event log is not being watched. The worker logs
`Insufficient permissions to monitor Security event log. Login scripts will not be triggered
automatically.` This happens when the service is not running as `LocalSystem`.

```powershell
Get-CimInstance Win32_Service -Filter "Name='StartSet'" | Select-Object StartName
```

**Fix:** the service must run as `LocalSystem`. Re-register it, or correct the account:

```powershell
sc.exe config StartSet obj= LocalSystem
```

Also confirm logon success auditing is enabled — the watcher needs 4624 events to exist:

```powershell
auditpol /get /subcategory:"Logon"
```

### Payloads run at first sign-in on a new machine and never again after that

**Cause:** this is the classic symptom of a logon watcher that only sees logon types 2 and 10.
StartSet watches 2, 10 **and 11** precisely for this reason, so if you see it, the running binary
is older than that fix.

**Fix:** update to a current build. Confirm the running version:

```powershell
& 'C:\Program Files\StartSet\managedstatekeeper.exe' --version
```

### A user-context payload reports success but had no effect

**Cause:** it ran as SYSTEM in session 0 — `HKCU` went to SYSTEM's hive, `user32` calls did
nothing, or a "skip administrators" guard matched SYSTEM and the script exited 0.

Current builds do not do this: user-context payloads either run in the user's session or are
marked `Deferred`. If you see it, either the payload is in a **privileged** directory (which is
SYSTEM by design), or it is an `.msi`/`.msix` (packages are never routed into the user session), or
the binary predates the user-context dispatch.

**Fix:** move per-user work into `login-once`, `login-every` or `on-demand`, and keep it as a
script rather than a package.

### Payloads are marked `Deferred` / `Pending`

**Cause:** the target user's session could not be reached. The log line reads
`could not reach the target user's session (...)` and names the reason. Payloads left out by
`login_batch_budget` are also `Deferred`, with a message saying the budget was already spent.

Common reasons:

| Reason | Explanation |
|---|---|
| `No interactive user session selected (session N)` | Nobody is attached to the console, or there is no usable session |
| `WTSQueryUserToken failed for session N: ...` | The token did not exist yet, or the caller is not `LocalSystem` |
| `... (still unavailable after 60s, K attempts)` | The full token wait elapsed with no token |
| `... (not waiting again for this session)` | An earlier payload already waited 60 seconds for this session |

**Fix:** the condition is often transient — the next sign-in retries. If it is persistent, confirm the
service runs as `LocalSystem` and the user really is signed in. Do not run user-context payloads with
the CLI: unless it runs as `LocalSystem`, it defers them. Use a `.startset.login` or
`.startset.ondemand` trigger instead.

### `Payloads must be writable only by Administrators and SYSTEM`

**Cause:** the payload, or a folder between it and `C:\ProgramData\ManagedState`, grants write access
to another account, or is a link. This applies to every payload directory.

```powershell
icacls 'C:\ProgramData\ManagedState\boot-every\Configure-Firewall.ps1'
```

**Fix:** remove the extra write grant named in the log. For a file that has its own entries, reset it
to inherit from the locked folder:

```powershell
icacls 'C:\ProgramData\ManagedState\boot-every\Configure-Firewall.ps1' /reset
```

Restarting the service re-applies the folder permissions. This is a security control, not a bug.

### `Checksum validation failed`

**Cause:** `checksum_validation` is on and the payload's hash no longer matches
`share\checksums.yaml`.

**Fix:** re-record after an intentional edit:

```powershell
managedstatekeeper checksum "C:\ProgramData\ManagedState\login-every\Map-DepartmentDrives.ps1" --record
```

Always record with the full path: the entry is keyed by the path as typed, and a moved payload silently
stops being covered.

### Boot payloads never run because the network never arrived

**Cause:** `wait_for_network` is true, the network did not come up within `network_timeout`, and
`ignored_network_failure` is false, so the whole run aborts with
`Network not available, aborting execution`.

**Fix:** either raise `network_timeout`, or set `ignored_network_failure: true` to run anyway.
Watch the key spelling — it is `ignored_network_failure`, with the `-ed`. The mis-spelled
`ignore_network_failure` is silently ignored and leaves the default in place.

For an ad-hoc run, bypass it:

```powershell
managedstatekeeper boot --skip-network
```

Note that "network available" means a non-loopback, non-tunnel interface that is Up with an IPv4
**default gateway**. A machine on an isolated VLAN with no gateway will never satisfy it.

### A configuration change had no effect

**Causes:**

1. **Something outranks it.** Policy, then machine settings in `HKLM`, override `Config.yaml`.
2. **`Config.yaml` is writable by a non-administrator**, so it is ignored.
3. **The key is misspelled.** Unknown keys are ignored silently.
4. **It needs a restart.** Login and trigger runs reload settings, but boot behaviour and the log
   level do not change until the service restarts.

**Fix:** check the effective value in the Prefs tab of Managed State Keeper, then if needed:

```powershell
Restart-Service StartSet
```

### A payload hangs and the whole run stalls

**Cause:** the payload is waiting on something — a prompt, a UI, a lock. Execution is sequential,
so one hung payload blocks everything after it until its timeout expires: `script_timeout` (default
one hour) for service-context payloads, `login_script_timeout` (default 120 seconds) for
user-context ones. In both cases the whole process tree is killed, including programs the script
started before it hung.

**Fix:** lower the relevant timeout, and make payloads non-interactive. PowerShell payloads are already
launched with `-NonInteractive -NoProfile`; batch payloads and executables are not protected in the
same way. A hung `msiexec` is usually another installation holding the Windows Installer mutex —
check for exit code `1618` in `logs\installs\`.

### The CLI exits 0 even though something clearly went wrong

**Cause:** only a payload that failed (ran and returned non-zero) or was refused (signature) raises
the exit code. A timeout, a deferral, a skipped file-permission or checksum check, and an unsupported
extension all leave it at 0.

**Fix:** do not gate automation on the exit code alone. Read `reports\items.json` and check for
`current_status` values other than `Installed`.

### An MSI payload fails with 1603 / 1618 / 1638

`msiexec` exit codes are mapped in the log:

| Code | Meaning |
|---|---|
| `0` | Success |
| `3010` | Success, restart required — **treated as success** |
| `1601` | Installation service not started |
| `1603` | Fatal error during installation |
| `1618` | Another installation is already in progress |
| `1619` | Installation package could not be opened |
| `1620` | Installation package path not found |
| `1625` | Installation prohibited by policy |
| `1638` | Another version of this product is already installed |

The verbose log is at `C:\ProgramData\ManagedState\logs\installs\<name>_<timestamp>.log`. Start
there; the mapped message alone is rarely enough for a 1603.

### PowerShell payload behaves differently than when you tested it

**Cause:** StartSet prefers **PowerShell 7** (`pwsh.exe`) when it is installed, falling back to
Windows PowerShell 5.1. It also runs with `-NoProfile -NonInteractive -ExecutionPolicy Bypass`, so
nothing from your profile is loaded, and the working directory is the payload directory.

**Fix:** test the payload the same way:

```powershell
pwsh.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File .\MyPayload.ps1
```

### Log files a payload wrote are disappearing

**Cause:** anything sitting loose in `C:\ProgramData\ManagedState\logs` is treated as a log and
deleted once it is 30 days old, regardless of filename.

**Fix:** write payload output somewhere else, or let StartSet capture it — payload stdout and
stderr are folded into the session log when `log_script_output` is true.

### The log stops mid-run with no error

**Cause:** the process was killed. On a machine with a scheduled restart or a forced shutdown, an
in-flight session simply ends; `session.json` stays at `"status": "running"` with no `end_time`.

**Fix:** look at what was executing at the end of `startset.log`. A long-running package payload
truncated by a reboot will be retried on the next trigger, which for a `*-once` payload means it
was never recorded and will run again.

## Reset procedures

Force every `*-once` payload to run again for one user:

Per-user ledgers are named for the SID, `runonce-<SID>.json` and `runonce-privileged-<SID>.json`.
Remove those, and any an earlier release wrote under the short name:

```powershell
Remove-Item 'C:\ProgramData\ManagedState\share\runonce-<SID>.json'
```

A `boot-once` payload runs again when the file is delivered again. To clear the machine ledger, which
holds entries earlier releases recorded:

```powershell
Remove-Item 'C:\ProgramData\ManagedState\share\runonce-system.json'
```

Clear one payload for one user without touching the rest:

```powershell
managedstatekeeper remove-override Map-DepartmentDrives.ps1 --clear-runonce --user jsmith
```

See [CLI Reference](CLI-Reference#overrides) for which name `--user` takes.

Clear stale trigger files:

```powershell
managedstatekeeper cleanup
```

Full reset of runtime state, keeping payloads:

```powershell
Stop-Service StartSet
Remove-Item 'C:\ProgramData\ManagedState\share\runonce-*.json'
Remove-Item 'C:\ProgramData\ManagedState\logs' -Recurse -Force
Start-Service StartSet
```
