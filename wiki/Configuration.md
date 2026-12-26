# Configuration

Each setting is read from the first of these that sets it:

1. A command-line flag for this run (`--verbose`, `--debug`).
2. Policy: `HKLM\SOFTWARE\Policies\StartSet`, for Group Policy or MDM.
3. Machine settings: `HKLM\SOFTWARE\StartSet\Settings`, written by the ignored-user and override
   commands and by Managed State Keeper.
4. The legacy file `C:\ProgramData\ManagedState\Config.yaml`.
5. The built-in default.

Environment variables are not a source. `Config.yaml` is ignored if a non-administrator can write
it. A missing or unparseable file is not an error.

In the registry the value name is the setting's name without underscores (`WaitForNetwork`,
`NetworkTimeout`, `LogLevel` and so on), and the `Config.yaml` key name is accepted as an alias. Use
`REG_DWORD` for booleans and numbers and `REG_MULTI_SZ` for lists. One name differs:
`IgnoreNetworkFailure` in the registry is `ignored_network_failure` in YAML.

To set a value by policy from an elevated shell:

```powershell
New-Item -Path 'HKLM:\SOFTWARE\Policies\StartSet' -Force | Out-Null
Set-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\StartSet' -Name NetworkTimeout -Value 60 -Type DWord
```

The repository ships an administrative template, `resources\StartSet.admx` with
`resources\en-US\StartSet.adml`, for Group Policy or Intune (imported administrative templates).

Keys in `Config.yaml` are snake_case. Unknown keys are ignored silently, so a typo does not error —
it just does nothing. Check the effective value in the Prefs tab of Managed State Keeper or in the
registry keys above.

## Keys

| Key | Type | Default | Effect |
|---|---|---|---|
| `wait_for_network` | bool | `true` | Wait for network connectivity before running boot payloads |
| `network_timeout` | int (seconds) | `180` | How long to wait for the network |
| `ignored_network_failure` | bool | `false` | Continue anyway when the network wait times out |
| `verbose` | bool | `false` | Raise the log level to Debug |
| `debug` | bool | `false` | Raise the log level to Debug |
| `log_level` | string | unset | Explicit level; overrides `verbose`/`debug` |
| `checksum_validation` | bool | `false` | Validate payloads against `share\checksums.yaml` before running |
| `allowed_extensions` | list | `.ps1 .cmd .bat .exe .msi .msix` | Which files in a payload directory count as payloads |
| `script_timeout` | int (seconds) | `3600` | Per-payload timeout for service-context payloads; the process tree is killed on expiry |
| `login_script_timeout` | int (seconds) | `120` | Per-payload timeout for `login-once`, `login-every` and `on-demand`; the process tree is killed on expiry |
| `login_batch_budget` | int (seconds) | `300` | Total time for one of those directories; payloads not started when it is spent are deferred |
| `shell_ready_timeout` | int (seconds) | `180` | How long to wait for Explorer before running login payloads anyway |
| `shell_settle_delay` | int (seconds) | `10` | How long Explorer must have been running before payloads start |
| `logon_catch_up_grace` | int (seconds) | `20` | How long the service waits after start-up for a logon event before running login payloads for the signed-in console user |
| `manifest_signing_key` | string | unset | Policy only. Require signed scripts; see [Script signing](#script-signing) |
| `parallel_execution` | bool | `false` | **Not implemented.** Setting it logs a warning; execution stays sequential |
| `login_delay` | int (seconds) | `0` | Pause after a logon event before running login payloads |
| `log_script_output` | bool | `true` | Fold payload stdout/stderr into the session log |
| `ignored_users` | list of strings | `[]` | Usernames whose login payloads are skipped entirely |
| `overrides` | list of strings | `[]` | Once payloads to run once more even though the ledger records them |

### `ignored_network_failure`

Note the key name. It is `ignored_network_failure`, not `ignore_network_failure` — the YAML alias
in the model has the `-ed`. The mis-spelled form is an unmatched property and is ignored, leaving
the default `false` in place, which means a boot run aborts when the network never arrives.

### `log_level`

Accepted values, case-insensitive:

| Value | Serilog level |
|---|---|
| `debug`, `verbose` | Debug |
| `information`, `info` | Information |
| `warning`, `warn` | Warning |
| `error` | Error |
| `fatal` | Fatal |

Anything unrecognised falls back to Information. With `log_level` unset, `debug: true` or
`verbose: true` both yield Debug; otherwise the level is Information.

### `allowed_extensions`

Setting this key **replaces** the default list rather than adding to it. If you want to restrict
payloads to PowerShell only, list just `.ps1`; if you want to add an extension you must re-list
the defaults you still want. An extension with no registered processor is discovered but fails
with `UnsupportedType`, so this list cannot be used to add support for new file types.

### `ignored_users`

Matched case-insensitively against the username passed into the engine — the `TargetUserName`
from the logon event, or the `--user` value, or `Environment.UserName` — and, for a logon event,
also against the name the desktop session reports. A short-name entry such as `jsmith` also
matches `jsmith@domain` or `DOMAIN\jsmith`, and a qualified entry matches the short name. A UPN
entry never matches a different UPN. StartSet reads the UPN from what Windows holds on the machine;
where it holds none, a UPN entry matches a short name only when that equals the part before the
`@`. The check short-circuits the entire run for that user: nothing in
`login-once`, `login-every` or the privileged login directories executes, including in a run started
by a login trigger file. On-demand runs do not check the list.

`add-ignored-user` lowercases what you give it and stores the list in
`HKLM\SOFTWARE\StartSet\Settings`.

### `overrides`

Matched on filename, case-insensitively. A plain name means `login-once` (or `boot-once`);
`login-privileged-once\name.ps1` targets the privileged folder, and any other path is reduced to its
filename. An entry runs a recorded payload once more; it does not clear the ledger. `add-override`
stores the time with the name (`name.ps1|2026-03-01T08:00:00.000Z`), and the payload runs again only if
its record is older than that. To remove the entry and the record together, use
`remove-override <name> --clear-runonce`, with `--user` for a per-user record. Releases up to
v2026.11.19.1459 run an overridden payload every time.

### `checksum_validation`

When on, every discovered payload is checked against `share\checksums.yaml` before execution. A
payload with **no** recorded checksum passes — absence is not a failure. A payload whose hash no
longer matches its recorded value is skipped with `Checksum validation failed`.

Record checksums with `managedstatekeeper checksum all --record`, or `add … --checksum` when
staging a script. See [CLI Reference](CLI-Reference).

## Worked example

```yaml
wait_for_network: true
network_timeout: 300
ignored_network_failure: true

log_level: information
log_script_output: true

script_timeout: 1800
login_delay: 15

checksum_validation: false

allowed_extensions:
  - .ps1
  - .cmd
  - .bat
  - .exe
  - .msi
  - .msix

ignored_users:
  - kioskuser
  - svc_backup

overrides:
  - Set-DefaultAppAssociations.ps1
  - Map-DepartmentDrives.ps1

parallel_execution: false
verbose: false
debug: false
```

## Reloading

The CLI reads settings at start-up. The service reads them at start-up and again on every logon and
every trigger file, so login and trigger runs pick up changes immediately. Restart the service for
changes to boot behaviour, the log level or `logon_catch_up_grace`:

```powershell
Restart-Service StartSet
```

Commands that write settings (`add-ignored-user`, `remove-ignored-user`, `add-override`,
`remove-override`) write to `HKLM\SOFTWARE\StartSet\Settings` and leave `Config.yaml` untouched.
They need an elevated shell and cannot change a value set by policy.

## Script signing

Setting `ManifestSigningKey` under `HKLM\SOFTWARE\Policies\StartSet` to a base64 Ed25519 public key
(the raw 32 bytes) makes StartSet run only scripts that carry a valid signature. The setting is read
from policy only; a value from anywhere else is ignored.

While it is set, these are refused and reported as `Error` in `items.json`:

- a script with no signature, or one changed after signing (line endings included);
- an `.exe`, `.msi` or `.msix`, which cannot carry a signature;
- every payload, if the policy value is not a valid key.

The signature is one line in the script, `# ed25519: <base64>` in a `.ps1` or `REM ed25519: <base64>`
in a `.cmd` or `.bat`. Keep the private key out of source control, and sign after the last edit.
Create a key pair:

```powershell
managedstatekeeper generate-keypair
```

With the private key in the `STARTSET_SIGNING_KEY` environment variable, sign a script:

```powershell
managedstatekeeper sign .\Map-DepartmentDrives.ps1
```

See [CLI Reference](CLI-Reference) for `verify` and the other key options.

## Managed State Keeper

`Managed State Keeper.exe` is the graphical companion, installed beside the CLI with a Start Menu
shortcut by the packaged installer. It runs unelevated and has three tabs:

- **Prefs** shows each setting's effective value and where it came from. Values set by policy are
  grayed out. Saving writes to `HKLM\SOFTWARE\StartSet\Settings` and asks for administrator
  approval.
- **Run** starts an on-demand run through the service, or a privileged on-demand or
  login-privileged run after elevation.
- **Logs** shows past sessions.

## Checksum file format

`share\checksums.yaml` is written by the checksum commands. Entries are keyed by the path of the
payload exactly as it was given when recorded, so always pass a full path to `checksum --record`.

```yaml
version: 1
last_modified: 2026-03-01T18:22:04.0000000+00:00
checksums:
  C:\ProgramData\ManagedState\login-every\Map-DepartmentDrives.ps1:
    sha256: 3b1f9a0c8e6d4f2a1b7c5d9e0f3a6b8c2d4e6f8a0b1c3d5e7f9a1b3c5d7e9f01
    size: 2048
    recorded_at: 2026-03-01T18:22:04.0000000+00:00
    comment: Recorded via CLI at 03/01/2026 10:22:04
```

Because the key is a full path, a recorded checksum does not follow a payload moved to a different
directory — the entry simply stops matching anything and the moved payload validates by absence.
