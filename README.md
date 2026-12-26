# StartSet

**Windows port of [macadmins/outset](https://github.com/macadmins/outset)** - Script automation at boot, login, and on-demand for Windows enterprise environments.

## Overview

StartSet provides a robust framework for running scripts at various points during the Windows lifecycle:

- **Boot scripts**: Run when the service starts, normally at system startup
- **Login scripts**: Run when users log in (user or privileged context)
- **On-demand scripts**: Run when triggered manually or via trigger files

Automatic user-context login scripts run in the desktop session that signed in,
including Remote Desktop sessions. Desktop readiness checks and process launch use
that same session. If its user token is unavailable, scripts are deferred rather
than run in another user's console session. On-demand runs without a target
session continue to use the physical console.

## Features

- Full parity with macadmins/outset functionality
- Run-once tracking, and checksum validation of payloads
- Network connectivity wait before boot scripts
- PowerShell, batch, executable, and package (MSI/MSIX) support
- YAML-based configuration
- Windows Service for automatic trigger detection
- Event log integration
- Per-run log files, kept for 30 days
- Dual architecture support (x64 and ARM64)
- Code signing support

## Directory Structure

```
C:\ProgramData\ManagedState\
├── boot-once\              # Scripts run at boot, then deleted
├── boot-every\             # Scripts run every boot
├── login-window\           # Scripts run at the sign-in screen
├── login-once\             # Scripts run once per user at login
├── login-every\            # Scripts run every login
├── login-privileged-once\  # Elevated scripts run once per user
├── login-privileged-every\ # Elevated scripts run every login
├── on-demand\              # User-context on-demand scripts, deleted once run
├── on-demand-privileged\   # Elevated on-demand scripts, deleted once run
├── share\                  # Shared data directory
├── triggers\               # Trigger files; the only folder users may create files in
├── Config.yaml             # Legacy configuration file
└── logs\                   # Log files, one folder per run
    └── YYYY-MM-DD\HHMM-<run type>\startset.log

C:\Program Files\StartSet\
├── managedstatekeeper.exe    # CLI / execution engine
├── StartSetService.exe       # Windows Service
└── Managed State Keeper.exe  # GUI
```

## When each folder runs

The folders behave as they do in outset.

| Folder | Runs | As | How often |
|---|---|---|---|
| `boot-once` | when the service starts | SYSTEM | once: the file is deleted after it runs, whether or not it succeeded |
| `boot-every` | when the service starts | SYSTEM | every time |
| `login-window` | at the sign-in screen: at start-up with nobody signed in, and after a console sign-out | SYSTEM | every time |
| `login-once` | at sign-in | the user | once per user |
| `login-every` | at sign-in | the user | every time |
| `login-privileged-once` | at sign-in | SYSTEM | once per user |
| `login-privileged-every` | at sign-in | SYSTEM | every time |
| `on-demand` | when triggered | the user | the file is deleted after it runs |
| `on-demand-privileged` | when triggered and someone is signed in at the console | SYSTEM | the file is deleted after it runs |

A `login-once` or `login-privileged-once` script counts as run once it succeeds; one that fails runs again at the next sign-in. The record is kept by file name, so changing a script's content does not run it again: rename it, or use an override. `ignored_users` applies to the four login folders.

An override runs a recorded script once more. `add-override setup.ps1` means `login-once` (or `boot-once`); name the folder for the privileged one:

```powershell
managedstatekeeper add-override login-privileged-once\setup.ps1
```

## Installation

### Manual Installation

1. Copy `managedstatekeeper.exe` and `StartSetService.exe` to `C:\Program Files\StartSet\`
2. Register the Windows Service:
   ```powershell
   sc.exe create StartSet binPath= "C:\Program Files\StartSet\StartSetService.exe" start= auto
   sc.exe description StartSet "StartSet - Script automation at boot, login, and on-demand"
   sc.exe start StartSet
   ```

### Via Intune/MDM

Deploy the MSI or .intunewin package through your MDM solution.

## CLI Usage

```powershell
# Run boot scripts
managedstatekeeper boot

# Run login scripts for current user
managedstatekeeper login

# Run on-demand scripts
managedstatekeeper on-demand

# Run privileged on-demand scripts
managedstatekeeper on-demand --privileged

# List all scripts
managedstatekeeper list

# List scripts with execution status
managedstatekeeper list --show-executed

# Add a script to boot-every
managedstatekeeper add myscript.ps1 --type boot-every

# Remove a script
managedstatekeeper remove myscript.ps1 --type boot-every

# Manage ignored users (matching outset)
managedstatekeeper add-ignored-user bob jane
managedstatekeeper remove-ignored-user bob
managedstatekeeper list-ignored-users

# Manage script overrides (run a run-once script once more)
managedstatekeeper add-override myscript.ps1
managedstatekeeper remove-override myscript.ps1 --clear-runonce --user jsmith
managedstatekeeper list-overrides

# Compute checksums (matching outset)
managedstatekeeper checksum myscript.ps1
managedstatekeeper checksum all --record

# Sign and verify scripts (matching outset); see Script Signing
managedstatekeeper sign myscript.ps1
managedstatekeeper verify myscript.ps1 --public-key <base64>
managedstatekeeper generate-keypair

# Show version
managedstatekeeper --version
```

## Configuration

Each setting is read from the first of these that sets it:

1. A one-off flag for this run (`--verbose`, `--debug`).
2. Policy: `HKLM\SOFTWARE\Policies\StartSet`, for Group Policy or MDM.
3. Machine settings: `HKLM\SOFTWARE\StartSet\Settings`, written by `managedstatekeeper add-ignored-user` and the other settings commands, or from the Prefs tab in Managed State Keeper, which asks for administrator approval when you save.
4. The legacy `C:\ProgramData\ManagedState\Config.yaml`.
5. The built-in default.

Environment variables are not a source. Both registry keys are read in the 64-bit view.

Every setting except `ManifestSigningKey`, which only policy can set, can be set at every level. In the registry the value name is the setting's name below, with booleans and numbers as `REG_DWORD` and lists as `REG_MULTI_SZ`; the Config.yaml name (`wait_for_network`) is accepted as an alias.

| Setting | Config.yaml | Default |
|---|---|---|
| `WaitForNetwork` | `wait_for_network` | `1` |
| `NetworkTimeout` | `network_timeout` | `180` seconds |
| `IgnoreNetworkFailure` | `ignored_network_failure` | `0` |
| `Verbose` | `verbose` | `0` |
| `Debug` | `debug` | `0` |
| `LogLevel` | `log_level` | unset |
| `ChecksumValidation` | `checksum_validation` | `0` |
| `AllowedExtensions` | `allowed_extensions` | `.ps1 .cmd .bat .exe .msi .msix` |
| `ScriptTimeout` | `script_timeout` | `3600` seconds |
| `LoginScriptTimeout` | `login_script_timeout` | `120` seconds |
| `LoginBatchBudget` | `login_batch_budget` | `300` seconds |
| `ParallelExecution` | `parallel_execution` | `0` |
| `LoginDelay` | `login_delay` | `0` seconds |
| `ShellReadyTimeout` | `shell_ready_timeout` | `180` seconds |
| `ShellSettleDelay` | `shell_settle_delay` | `10` seconds |
| `LogonCatchUpGrace` | `logon_catch_up_grace` | `20` seconds |
| `LogScriptOutput` | `log_script_output` | `1` |
| `IgnoredUsers` | `ignored_users` | empty |
| `Overrides` | `overrides` | empty |
| `ManifestSigningKey` | policy only | unset; see [Script Signing](#script-signing) |

An `ignored_users` entry can be a short name or a UPN. StartSet reads the UPN from what Windows holds on the machine, so where Windows holds none, a UPN entry matches a short name only when that equals the part before the `@`.

`resources/StartSet.admx` with `resources/en-US/StartSet.adml` is an administrative template for every setting above, for Group Policy (copy them to `C:\Windows\PolicyDefinitions` or the central store) or Intune (Imported Administrative templates). Each policy writes the value of the same name under `HKLM\SOFTWARE\Policies\StartSet`, and Managed State Keeper shows that field grayed out, under one line saying gray settings are configured by a policy. The template's Security category also carries `ManifestSigningKey`, which StartSet reads from policy only and does not show on the Prefs tab.

To set a timeout by policy without the template:

```powershell
New-Item -Path 'HKLM:\SOFTWARE\Policies\StartSet' -Force | Out-Null
Set-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\StartSet' -Name NetworkTimeout -Value 60 -Type DWord
```

## Permissions

The service runs as SYSTEM and executes what is under `C:\ProgramData\ManagedState`, so the installer makes that folder writable only by Administrators and SYSTEM (Users can read it), with inheritance from ProgramData turned off. The service applies the same ACL each time it starts.

Once the folder is locked, only an administrator can create a file in it, so a file there counts as written by an administrator whichever account owns it. A payload or `Config.yaml` is used when:

- every folder from the file up to `C:\ProgramData\ManagedState` is locked, so only SYSTEM, Administrators or TrustedInstaller can create, delete or change permissions there;
- no one else has write, delete, change-permissions or take-ownership rights on the file itself;
- and it is not a link.

Otherwise it is skipped, and the run log says why.

An owner always holds the right to change a file's permissions, so the service gives any file owned by an individual account to the Administrators group.

The first time the service locks a folder that was open before, any file in it whose owner is not an administrator could have come from a standard user. The service moves each such file to `C:\ProgramData\ManagedState\quarantine\<timestamp>\` and logs it; nothing is deleted. After that first lock, files are only given to Administrators.

## Script Signing

StartSet can require every payload to be signed, the way outset does on the Mac with `manifest_signing_key`. Set an Ed25519 public key, base64 of the raw 32 bytes, as the `ManifestSigningKey` string value under `HKLM\SOFTWARE\Policies\StartSet`. Only policy can set it: a value in machine settings, `Config.yaml` or on the command line is ignored and logged.

While it is set, a script runs only if it carries a valid signature line made with the matching private key. Anything else is refused, not run, logged as an error and reported in `items.json` as an error with the reason:

- a script with no signature, or one changed after signing (line endings included);
- an `.exe`, `.msi` or `.msix`, which cannot carry a signature;
- every payload, when the policy value is not a valid key.

The signature is one line in the script: `# ed25519: <base64>` in a `.ps1`, `REM ed25519: <base64>` in a `.cmd` or `.bat`. It covers the file's bytes with that line removed (split on LF, rejoined with LF, a leading UTF-8 BOM kept), so for an LF PowerShell script it is the same signature outset makes and checks, and one key can sign for both.

Generate a keypair, and keep the private key out of source control:

```powershell
managedstatekeeper generate-keypair
```

Sign scripts in place. The private key comes from an environment variable, `STARTSET_SIGNING_KEY` unless `--key-env` names another, or from `--key-file`; it is never taken as an argument:

```powershell
managedstatekeeper sign .\login-every\Wallpaper.ps1 .\boot-every\Setup.cmd
```

Check signatures, against the policy key or one you pass. The exit code is 1 if any file fails:

```powershell
managedstatekeeper verify .\login-every\Wallpaper.ps1 --public-key <base64>
```

Sign after the last edit: any change, including a line-ending conversion by git, breaks the signature.

## Trigger Files

Create one of these files to run payloads now. The service watches `C:\ProgramData\ManagedState\triggers`, the one folder a standard user may create files in, and the data root itself:

- `.startset.ondemand` - Triggers on-demand scripts
- `.startset.login` - Runs the login scripts now, in the signed-in user's session
- `.startset.ondemand-privileged` - Triggers privileged on-demand scripts; with nobody signed in at the console, the file is kept until someone is
- `.startset.login-privileged` - Runs the login-privileged scripts now, as SYSTEM; the once-per-user ones only when someone is signed in at the console
- `.startset.cleanup` - Triggers cleanup of trigger files

A triggered run of the login folders skips a console user listed in `ignored_users`.

The first two are honoured in either folder. The others run payloads as SYSTEM, so they are honoured only in the data root, which only administrators can write. One left in `triggers` is deleted and logged.

```powershell
New-Item -ItemType File 'C:\ProgramData\ManagedState\triggers\.startset.ondemand'
```

## Building from Source

### Prerequisites

- .NET 10 SDK
- Windows SDK (for code signing)
- Code signing certificate (for production builds)
- `cimipkg` from [cimian-pkg](https://github.com/windowsadmins/cimian-pkg) on `PATH` (for packages)

### Build Commands

```powershell
# Full build with signing
.\build.ps1

# Development build (unsigned)
.\build.ps1 -NoSign

# Build specific architecture
.\build.ps1 -Architecture x64

# Clean build
.\build.ps1 -Clean

# Build with specific certificate
.\build.ps1 -Thumbprint "YOUR_CERT_THUMBPRINT"
```

## Project Structure

```
startset/
├── src/
│   ├── App/                     # GUI (Managed State Keeper)
│   ├── Core/                    # Models, enums, constants
│   ├── Infrastructure/          # Logging, config, network, validation
│   ├── Engine/                  # Script execution engine
│   ├── CLI/                     # Command-line interface
│   └── Service/                 # Windows Service
├── build.ps1                    # Build script
├── Directory.Build.props        # Shared build properties
└── StartSet.sln                 # Solution file
```

## Documentation

The [wiki](https://github.com/windowsadmins/startset/wiki) is published from the [`wiki/`](wiki) folder. Change a page there by pull request; edits made directly on the wiki are overwritten.

## License

MIT License - See LICENSE file for details.

## Credits

- Inspired by [macadmins/outset](https://github.com/macadmins/outset)
- Part of the [windowsadmins](https://github.com/windowsadmins) ecosystem
