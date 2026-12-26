# Installation

## Supported platforms

| Item | Value |
|---|---|
| Operating system | Windows 10 / Windows 11 (`supportedOS` GUID `{8e0f7a12-…}` in both app manifests) |
| Architectures | x64 and ARM64 (`win-x64`, `win-arm64` runtime identifiers) |
| .NET runtime | None required at run time — everything is published self-contained |
| Privileges | Installation and service registration require elevation; the service runs as `LocalSystem` |

Nothing in the repo declares a minimum Windows build beyond the Windows 10/11 compatibility GUID.
The service reads the **Security** event log, which is only readable by `LocalSystem` and
administrators — see [Windows Session Model](Windows-Session-Model).

## What gets installed

| File | Role |
|---|---|
| `C:\Program Files\StartSet\managedstatekeeper.exe` | CLI and execution engine |
| `C:\Program Files\StartSet\StartSetService.exe` | Windows service host (`StartSet`) |
| `C:\Program Files\StartSet\Managed State Keeper.exe` | GUI, with the rest of its publish folder beside it |

The packaged install scripts add the install directory to the machine `PATH`, so
`managedstatekeeper` is callable by name in new shells. They also create a Start Menu shortcut for
Managed State Keeper and a `startset.exe` link to `managedstatekeeper.exe`.

The install scripts create `C:\ProgramData\ManagedState` and its folders, and the service and CLI
create any that are missing at run time. The installer and the service make the folder writable only
by Administrators and SYSTEM (see [Payload Directories](Payload-Directories)).

## Install methods

### GitHub releases

Every tagged release publishes `StartSet-<version>-x64.msi` and `StartSet-<version>-arm64.msi`,
installed as described under [Packages](#packages-msi-nupkg-pkg-intunewin), and
`startset-x64.zip` and `startset-arm64.zip` containing the CLI, the
service and the whole Managed State Keeper folder, all **unsigned**.

To install from a zip, extract everything to the install directory:

```powershell
Expand-Archive .\startset-x64.zip -DestinationPath 'C:\Program Files\StartSet' -Force
```

Register and start the service:

```powershell
sc.exe create StartSet binPath="C:\Program Files\StartSet\StartSetService.exe" start=auto
sc.exe description StartSet "StartSet - Script automation at boot, login, and on-demand"
sc.exe start StartSet
```

Register the event log source so warnings and errors land in the Application log under a
recognised source:

```powershell
New-EventLog -LogName Application -Source StartSet
```

### Packages (`.msi`, `.nupkg`, `.pkg`, `.intunewin`)

`build.ps1` builds every package with `cimipkg` from one staged project: the CLI, service and Managed
State Keeper, plus `scripts\preinstall.ps1` and `scripts\postinstall.ps1`. `.msi`, `.nupkg` and
`.pkg` are built by default and `-IntuneWin` adds the `.intunewin`, which wraps the MSI. Packages are
named `StartSet-<version>-<arch>.<ext>`.

`preinstall.ps1` stops a running service. `postinstall.ps1` creates the directories and locks them
down, sets `PATH`, adds the shortcut and the `startset.exe` link, deletes any existing `StartSet`
service, recreates it as automatic-start, and starts it.

Install an MSI silently:

```powershell
msiexec.exe /i StartSet-<version>-x64.msi /qn /l*v "$env:TEMP\startset_install.log"
```

### Build from source

See [Development](Development).

## Signing

GitHub Actions builds and publishes **unsigned** binaries (`build.ps1 -NoSign -Binaries`). Sign
them with your organisation's certificate before distributing to a fleet.

```powershell
$cert = "Your Certificate Name"
$timestampUrl = "http://timestamp.digicert.com"
Get-ChildItem -Recurse -Include *.exe,*.dll | ForEach-Object {
    signtool sign /fd SHA256 /tr $timestampUrl /td SHA256 /n $cert $_.FullName
}
```

Sign MSIs separately, after the binaries inside them have been signed and the package rebuilt:

```powershell
Get-ChildItem -Filter "StartSet-*.msi" | ForEach-Object {
    signtool sign /fd SHA256 /tr $timestampUrl /td SHA256 /n $cert $_.FullName
}
```

`build.ps1` will also sign during the build when a certificate is available — see
[Development](Development) for `-Sign`, `-Thumbprint`, `-SignMSI` and the `STARTSET_CERT_CN` /
`STARTSET_CERT_SUBJECT` environment variables.

## Verification

Check the version. The CLI prints `Major.MM.DD.HHMM`, derived from the assembly version that
`build.ps1` stamps as `yyyy.MM.dd.HHmm`:

```powershell
managedstatekeeper --version
```

Confirm the service is registered as `LocalSystem` and running:

```powershell
Get-CimInstance Win32_Service -Filter "Name='StartSet'" | Select-Object State, StartMode, StartName
```

Confirm the payload tree exists:

```powershell
Get-ChildItem C:\ProgramData\ManagedState
```

Exercise the engine end to end without a reboot or logon:

```powershell
managedstatekeeper process boot-every
```

A session directory should appear under `C:\ProgramData\ManagedState\logs\<today>\<HHmm>-process\`.

## Uninstall

MSI-installed:

```powershell
msiexec.exe /x StartSet-<version>-x64.msi /qn
```

Manually installed:

```powershell
sc.exe stop StartSet
sc.exe delete StartSet
Remove-Item 'C:\Program Files\StartSet' -Recurse -Force
```

Neither route removes `C:\ProgramData\ManagedState`. Payloads, `Config.yaml`, the run-once
ledgers, logs and reports survive uninstall — deliberately, so a reinstall does not re-run the
recorded once payloads. Remove it explicitly if you want a clean slate:

```powershell
Remove-Item 'C:\ProgramData\ManagedState' -Recurse -Force
```
