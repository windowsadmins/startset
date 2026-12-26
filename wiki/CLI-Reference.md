# CLI reference

The command-line tool is `managedstatekeeper.exe`, installed at
`C:\Program Files\StartSet\managedstatekeeper.exe` and added to the machine `PATH` by the
installers. (The root command declares itself as `startset` in help text; the file on disk is
`managedstatekeeper.exe`.)

Elevation is not requested by the manifest (`asInvoker`). Anything that touches
`C:\ProgramData\ManagedState` or runs an elevated payload needs an elevated shell.

```powershell
managedstatekeeper <command> [arguments] [options]
```

## Global options

| Option | Alias | Effect |
|---|---|---|
| `--version` | `-V` | Print the version as `Major.MM.DD.HHMM` and exit. Only honoured when it is the **sole** argument |
| `--verbose` | `-v` | Log this run at Debug level |
| `--debug` | `-d` | Log this run at Debug level |
| `--help` | `-h`, `-?` | Command help, from System.CommandLine |

`--verbose` and `--debug` raise that run to Debug unless `log_level` is set, which still wins. See
[Configuration](Configuration).

## Payload type tokens

Commands that take a payload type accept these, case-insensitively, with `_` treated as `-`
(so `boot_once` is equivalent to `boot-once`):

```text
boot-once
boot-every
login-window
login-once
login-every
login-privileged-once
login-privileged-every
on-demand
on-demand-privileged
```

`process` additionally accepts `ondemand-privileged` as a spelling of `on-demand-privileged`.
Anything else prints `Unknown payload type` and exits 1.

## Execution commands

### `boot`

Runs `boot-once` then `boot-every`, with no username. It waits for the network unless `--skip-network`
is given, whatever `wait_for_network` says.

| Option | Alias | Effect |
|---|---|---|
| `--skip-network` | — | Skip the network wait |

```powershell
managedstatekeeper boot --skip-network
```

### `login`

Runs `login-once` then `login-every` for a user. No network wait.

These are user-context payloads, which only `LocalSystem` can launch into a user's session. Run from
any other account, even an elevated one, they wait up to 60 seconds and are deferred. To run them
through the service instead, create a `.startset.login` trigger file.

| Option | Alias | Default | Effect |
|---|---|---|---|
| `--user` | `-u` | current user | Username used for run-once tracking and the `ignored_users` check |

```powershell
managedstatekeeper login --user jsmith
```

### `login-window`

Runs `login-window` payloads. No options, no username, no network wait. The service runs them itself
when it starts with nobody signed in at the console and after a console sign-out.

```powershell
managedstatekeeper login-window
```

### `login-privileged`

Runs `login-privileged-once` then `login-privileged-every`. Takes `--user` / `-u` as `login`
does. `login-privileged-once` is recorded for that user — see
[Payload Directories](Payload-Directories). Releases up to v2026.11.19.1459 record it once for the machine.

```powershell
managedstatekeeper login-privileged
```

### `on-demand`

Runs `on-demand` payloads. Like `login`, this can launch them only when it runs as `LocalSystem`;
otherwise they are deferred. To run them in your own session, create a `.startset.ondemand` trigger
file or use the Run tab in Managed State Keeper. `--privileged` runs in the calling context, so it
needs an elevated shell. With nobody signed in at the console it runs nothing and exits 1, as does
`process on-demand-privileged`; releases up to v2026.11.19.1459 run the payloads anyway. The `ignored_users`
list does not apply to on-demand runs.

On-demand files are deleted once they have run, pass or fail.

| Option | Alias | Effect |
|---|---|---|
| `--privileged` | `-p` | Run `on-demand-privileged` instead |

```powershell
managedstatekeeper on-demand --privileged
```

### `process`

Runs exactly one payload type. This is the command to reach for when reproducing a problem.

| Argument / option | Alias | Effect |
|---|---|---|
| `<type>` | — | Payload type token (required) |
| `--user` | `-u` | Username for run-once tracking; defaults to the current user for user-context types, otherwise unset |
| `--skip-network` | — | Skip the network wait |

The network wait only applies to `boot-once` here; every other type is processed without waiting
regardless of the flag.

`login-once`, `login-every` and `on-demand` are deferred unless the command runs as `LocalSystem`.

```powershell
managedstatekeeper process boot-every
```

### `cleanup`

Deletes the five trigger files, in the data root and in `triggers\`.

| Option | Alias | Effect |
|---|---|---|
| `--all` | `-a` | Also delete **every file** in `on-demand` and `on-demand-privileged` |

`--all` deletes on-demand payloads outright, whether or not they have run. It is a purge, not a
tidy-up.

```powershell
managedstatekeeper cleanup --all
```

## Staging commands

### `add`

Copies a file into a payload directory, overwriting an existing file of the same name.

| Argument / option | Alias | Effect |
|---|---|---|
| `<script>` | — | Path to the source file (required, must exist) |
| `--type` | `-t` | Payload type token (**required**) |
| `--checksum` | `-c` | Record the SHA256 into `share\checksums.yaml` and print it |

```powershell
managedstatekeeper add .\Map-DepartmentDrives.ps1 --type login-every --checksum
```

`add` does not validate the extension against `allowed_extensions`; a file it copies in may still
be ignored at run time.

### `remove`

Deletes a file from a payload directory by name.

| Argument / option | Alias | Effect |
|---|---|---|
| `<script>` | — | Filename to remove (required) |
| `--type` | `-t` | Payload type token (**required**) |
| `--clear-runonce` | — | Also clear the run-once entry, from **both** the system ledger and the current user's ledgers |

A missing file prints `Script not found` and still exits 0. `--clear-runonce` only does anything
for run-once payload types.

```powershell
managedstatekeeper remove Map-DepartmentDrives.ps1 --type login-once --clear-runonce
```

### `list`

Lists payloads, grouped by payload type.

| Option | Alias | Effect |
|---|---|---|
| `--type` | `-t` | Restrict to one payload type; omit for all |
| `--show-executed` | `-e` | Add an `Executed` column for run-once types |
| `--json` | `-j` | Emit JSON instead of a table |

`--show-executed` asks the ledger by filename, so an edited `login-once` or `login-privileged-once`
script still shows as executed, and a pending override is not reflected. Only `boot-once` compares
checksums, against entries an earlier release recorded. Releases up to v2026.11.19.1459 show any changed script
as not executed. For
`login-once` and `login-privileged-once` it consults the ledger of the **user running the command**.

JSON records carry `PayloadType`, `FileName`, `FilePath`, `Size` and, with `--show-executed`,
`Executed`.

```powershell
managedstatekeeper list --type login-once --show-executed
```

```powershell
managedstatekeeper list --json
```

## Ignored users

Manage the `ignored_users` list. The add and remove commands write `IgnoredUsers` to
`HKLM\SOFTWARE\StartSet\Settings`, never to `Config.yaml`. They need an elevated shell, and they
fail if policy manages the setting.

| Command | Arguments | Notes |
|---|---|---|
| `add-ignored-user` | one or more usernames | Lowercased before storing; already-present names are reported and skipped |
| `remove-ignored-user` | one or more usernames | Case-insensitive match; names not present are reported |
| `list-ignored-users` | — | Prints the list sorted |

```powershell
managedstatekeeper add-ignored-user kioskuser svc_backup
```

```powershell
managedstatekeeper remove-ignored-user kioskuser
```

## Overrides

Manage the `overrides` list — recorded payloads that are to run once more. The add and remove commands write `Overrides` to `HKLM\SOFTWARE\StartSet\Settings`
(elevated shell required) and cannot change a value set by policy.

| Command | Arguments / options | Notes |
|---|---|---|
| `add-override` | one or more script paths or filenames | Stored as the lowercased filename and the time added, keeping a `login-privileged-once\` prefix. Adding again runs it once more |
| `remove-override` | one or more script paths or filenames | See options below |
| `list-overrides` | — | Prints the list sorted |

`remove-override` options:

| Option | Alias | Effect |
|---|---|---|
| `--clear-runonce` | `-c` | Also delete the run-once ledger entry for the script |
| `--user` | `-u` | The account, by name or SID, whose `login-once` and `login-privileged-once` entries `--clear-runonce` clears; omit for the system ledger |

```powershell
managedstatekeeper add-override Set-DefaultAppAssociations.ps1
```

```powershell
managedstatekeeper remove-override Set-DefaultAppAssociations.ps1 --clear-runonce --user jsmith
```

A plain filename means `login-once` (or `boot-once`). To override a privileged payload, give its
folder:

```powershell
managedstatekeeper add-override login-privileged-once\Set-Power.ps1
```

With `--user`, a plain filename clears both of that account's once entries, and a
`login-privileged-once\` name clears only the privileged one. An account that cannot be found gets a
warning, and only records kept under that name are cleared.

Releases up to v2026.11.19.1459 run an overridden payload every time, and `--user` takes only the name in
`runonce-<name>.json`.

## Checksums

### `checksum`

| Argument / option | Alias | Effect |
|---|---|---|
| `<file>` | — | Path to a file, or the literal `all` |
| `--record` | `-r` | Write the checksum(s) into `share\checksums.yaml` |
| `--comment` | `-c` | Comment stored with the recorded entry |

Always pass a full path with `--record`. The path is stored exactly as typed, so an entry recorded
from a relative path is never enforced.

With a path, prints `<sha256>  <filename>`. With `all`, walks every payload directory, filters to
`allowed_extensions`, and prints `<sha256>  <fullpath>` per file with `#`-prefixed header and
total lines.

```powershell
managedstatekeeper checksum "C:\ProgramData\ManagedState\boot-every\Configure-Firewall.ps1"
```

```powershell
managedstatekeeper checksum all --record --comment "Baseline for spring image"
```

Recording checksums does nothing on its own — turn on `checksum_validation` to have them enforced.

## Signing

These three commands work only on the files you name and open no session log. See
[Script signing](Configuration#script-signing).

| Command | Arguments / options | Notes |
|---|---|---|
| `sign` | one or more `.ps1`, `.cmd` or `.bat` files; `--key-env <name>` or `--key-file <path>` | Embeds a signature in place. The private key is read from `STARTSET_SIGNING_KEY` unless another source is given |
| `verify` | one or more files; `--public-key <base64>` | Checks against the given key, or the `ManifestSigningKey` policy value. Exits 1 if any file fails |
| `generate-keypair` | — | Prints a new base64 Ed25519 public and private key |

```powershell
managedstatekeeper sign .\Map-DepartmentDrives.ps1
```

## Exit codes

| Code | Meaning |
|---|---|
| `0` | Success |
| `1` | A payload failed, an argument was invalid, an operation errored, or an unhandled exception was caught |

Only a payload that failed (ran and returned non-zero) or was refused (signature) feeds the
non-zero exit code from an execution command. A payload that **timed out**, was **deferred** because the user
session could not be reached, was skipped for a failed file-permission or checksum check, or had an
unsupported extension, does not raise the exit code. Do not use the exit code as your only health
signal; read `reports\items.json`, which distinguishes these. See
[Logging and Reporting](Logging-and-Reporting).

An MSI payload returning `3010` (restart required) is treated as success.

## Recipes

Re-run a login-once payload for one user without editing it:

```powershell
managedstatekeeper remove-override Set-Wallpaper.ps1 --clear-runonce --user jsmith
```

On releases up to v2026.11.19.1459, pass the short name.

Trigger on-demand payloads through the service rather than the CLI, so they run in the signed-in
user's session. A standard user creates the same file name in `triggers\` instead:

```powershell
New-Item -ItemType File 'C:\ProgramData\ManagedState\.startset.ondemand' -Force
```

Run the `login-privileged-once` and `login-privileged-every` payloads now, as SYSTEM. This file is
honoured only in the data root:

```powershell
New-Item -ItemType File 'C:\ProgramData\ManagedState\.startset.login-privileged' -Force
```

Take a checksum baseline after staging a set of payloads:

```powershell
managedstatekeeper checksum all --record
```
