# Development

## Repository layout

```text
startset/
├── src/
│   ├── Core/            models, enums, path constants
│   ├── Infrastructure/  preferences, logging, tracking, security, network, GUI support
│   ├── Engine/          execution engine, processors, user-session launcher
│   ├── CLI/             System.CommandLine surface -> managedstatekeeper.exe
│   ├── Service/         Generic Host workers -> StartSetService.exe
│   └── App/             WinUI 3 GUI -> Managed State Keeper.exe
├── tests/StartSet.Tests/
├── build/pkg/           build-info.yaml template
├── resources/           StartSet.admx and en-US/StartSet.adml
├── scripts/             preinstall.ps1 and postinstall.ps1
├── docs/screenshots/
├── .github/workflows/   ci.yml, release.yml
├── build.ps1
├── build-info.yaml
├── Directory.Build.props
└── StartSet.sln
```

The six projects are named `StartSet.Core`, `StartSet.Infrastructure`, `StartSet.Engine`,
`StartSet.CLI`, `StartSet.Service` and `StartSet.App` — note that the project directories are
`src/Core`, `src/Engine` and so on, without the prefix.

## Prerequisites

| Tool | Needed for |
|---|---|
| .NET 10 SDK | Building and testing |
| Windows 10/11 | The projects target .NET 10 on Windows and use Win32 APIs |
| Windows 10/11 SDK (Signing Tools) | `signtool.exe`, only for signed builds |
| Windows 10/11 SDK (`makepri.exe`) | Building the GUI, including unsigned builds |
| `cimipkg.exe` | Building `.msi`, `.nupkg`, `.pkg` and `.intunewin` artifacts via `build.ps1` |

Shared build properties live in `Directory.Build.props`: `net10.0-windows`, runtime identifiers
`win-x64;win-arm64`, `LangVersion preview`, nullable and implicit usings enabled, and
self-contained single-file ReadyToRun publishing with compression. The GUI project overrides these:
it targets `net10.0-windows10.0.19041.0` and is published as a folder.

## Building

Plain SDK build and test:

```powershell
dotnet build StartSet.sln --configuration Release
```

```powershell
dotnet test StartSet.sln --configuration Release
```

`build.ps1` is the full pipeline. With no arguments it builds binaries for both architectures,
signs them if a certificate is found, and produces MSI, NuGet and `.pkg` artifacts into `release\`.

```powershell
.\build.ps1
```

Binaries only, unsigned — the fastest useful loop and what CI uses for releases:

```powershell
.\build.ps1 -NoSign -Binaries
```

Development mode stops the `StartSet` service and any running processes first, builds Debug, and
skips signing:

```powershell
.\build.ps1 -Dev -Install
```

### `build.ps1` parameters

| Parameter | Effect |
|---|---|
| `-Sign` | Sign binaries with a code-signing certificate |
| `-NoSign` | Skip signing |
| `-Thumbprint <hex>` | Use a specific certificate thumbprint |
| `-Binaries` | Build binaries only, then exit |
| `-Install` | Install the built MSI for the current architecture (requires elevation) |
| `-IntuneWin` | Also build `.intunewin` packages with `cimipkg` |
| `-BuildVersion <yyyy.MM.dd.HHmm>` | Stamp this version instead of the current time |
| `-Dev` | Stop services, build Debug, skip signing |
| `-SignMSI` | Sign existing MSIs in `release\` and exit; cannot be combined with other build flags |
| `-SkipMSI` | Skip MSI packaging |
| `-PackageOnly` | Package existing binaries (MSI, NuGet and `.pkg`), skip the build |
| `-NupkgOnly` | NuGet packages only |
| `-MsiOnly` | MSI packages only |
| `-PkgOnly` | `.pkg` packages only; cannot be combined with `-MsiOnly` or `-NupkgOnly` |
| `-Clean` | Remove `release\` and every `bin`/`obj` under `src\` first |
| `-Test` | Run `dotnet test` after building |
| `-Configuration <Debug\|Release>` | Build configuration; default `Release` |
| `-Architecture <x64\|arm64\|both>` | Target architecture; default `both` |

Output lands in `release\<arch>\` for binaries (the GUI in `release\<arch>\gui\`) and `release\` for
packages, named `StartSet-<version>-<arch>.<ext>`.

### Executable renaming

The CLI and service publish under their assembly names and are then renamed. The GUI project's
assembly name is already `Managed State Keeper`.

| Published | Shipped |
|---|---|
| `StartSet.CLI.exe` | `managedstatekeeper.exe` |
| `StartSet.Service.exe` | `StartSetService.exe` |

Anything that references the CLI by path must use `managedstatekeeper.exe`.

### Versioning

`build.ps1` derives the version from the build time, or from `-BuildVersion`. It stamps the binaries
and names the packages with it:

| Form | Pattern | Example |
|---|---|---|
| Full — assembly version | `yyyy.MM.dd.HHmm` | `2026.03.01.1030` |

The CLI prints the assembly version as `Major.MM.DD.HHMM`.

### Signing configuration

`build.ps1` loads a `.env` from the repo root if present (it is gitignored). The certificate is
selected from these environment variables, in order:

| Variable | Purpose |
|---|---|
| `STARTSET_CERT_CN` / `CIMIAN_CERT_CN` / `SIGNING_CERT_CN` | Certificate common name |
| `STARTSET_CERT_SUBJECT` / `CIMIAN_CERT_SUBJECT` | Subject substring used to find the certificate in the store |

The script searches `Cert:\CurrentUser\My` then `Cert:\LocalMachine\My` for a certificate with a
private key whose subject matches, newest expiry first. `signtool.exe` is located on `PATH`, then
under the Windows Kits `bin` tree, then via `HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots`
— always preferring an x64 build. Signing retries up to four times across three timestamp
authorities (DigiCert, Sectigo, Entrust).

If no certificate is found the build continues and warns; it does not fail.

## Tests

xUnit, under `tests/StartSet.Tests`:

| Area | Covers |
|---|---|
| `Core/` | `ExecutionResult`, `Paths`, `PayloadType` extensions, `ScriptPayload`, preferences model |
| `Engine/` | Processor routing and execution, script output formatting, user-context deferral, login gate, logon catch-up, session tokens |
| `Infrastructure/` | Checksum service, items report, file trust, script signing, preferences service and precedence, policy template, GUI support, installed services, permission validator, run-once tracker, session directories and retention |
| `Integration/` | Engine integration, run-once lifecycle, signing enforcement, user-session routing |

```powershell
dotnet test StartSet.sln --configuration Release
```

`ExecutionEngine` takes an optional `payloadRoot` constructor argument that redirects discovery to
a directory the test controls. This is not a convenience — without it, any test exercising
discovery reads the **live** payload directories of whatever machine it runs on, and on a machine
with StartSet installed would execute real login payloads for effect before failing its assertion.
Always pass a temporary root in tests that touch discovery; `tests/StartSet.Tests/Helpers/TempDirectory.cs`
exists for this.

## Continuous integration

`.github/workflows/ci.yml` runs on pull requests to `main` and pushes to `main`, on
`windows-latest`, with a 45-minute timeout and in-progress cancellation per ref:

1. Checkout, set up .NET 10, restore NuGet from cache
2. `dotnet restore StartSet.sln`
3. `dotnet build StartSet.sln --configuration Release --no-restore`
4. `dotnet test StartSet.sln --configuration Release --no-restore` with a TRX logger
5. Upload `TestResults/*.trx` as an artifact, always

## Releases

`.github/workflows/release.yml` triggers on a pushed tag matching `v*`. There is no manual
dispatch and no branch trigger — **a merge to `main` ships nothing**.

```powershell
git tag v2026.03.01.1030
git push origin v2026.03.01.1030
```

The workflow runs on `windows-latest` in two jobs. The build job has a read-only token:

1. Checks out and sets up .NET 10
2. Derives the version by stripping the leading `v` from the tag name
3. Runs `.\build.ps1 -NoSign -Binaries -BuildVersion <version>` — **binaries only, unsigned**
4. Checks that the CLI, service and GUI file versions match the tag and are not below the workflow's
   `MINIMUM_FILE_VERSION`
5. Downloads a pinned `cimipkg` release from `cimian-pkg`, checks its SHA-256, and runs
   `.\build.ps1 -NoSign -MsiOnly`, failing the run if either architecture's MSI is missing
6. Copies any `.msi`, `.nupkg`, `.pkg`, `.intunewin` or `.zip` from `release\` into `release-out\`
7. Builds `startset-x64.zip` and `startset-arm64.zip`, each holding the CLI, the service and the whole
   application publish folder of Managed State Keeper, failing the run if either executable, the GUI
   or its `resources.pri` is missing

The publish job, the only one with `contents: write`, then writes release notes from the generated
change list, strips the contributor attributions and the "New Contributors" section, wraps them
with a build-info preamble and signing instructions, and creates the GitHub release with
`gh release create`.

**The published release contains the two MSIs and the two zips, all unsigned.** Consumers sign
them with their own certificate, per the instructions the workflow embeds in the release notes.

The release body always states that artifacts are unsigned and links back to the workflow run and
the commit that produced them.

## Conventions

- **Comments explain why, not what.** The codebase's comments are unusually long and are load
  bearing: they record the failure that motivated the current behaviour (why there is no SYSTEM
  fallback for user-context payloads, why logon type 11 is watched, why `DWM-n` is a regex and not
  a list, why the retention sweep is not recursive). Preserve that reasoning when changing the
  code around it.
- **A silent success is a bug.** `Deferred` exists because a login payload that did nothing looked
  identical to one that worked. When adding a new failure mode, give it a status that says what is
  true rather than folding it into `Success` or `Failed`.
- **Payload-type behaviour belongs in the enum extensions.** `IsRunOnce`, `RequiresElevation`,
  `IsUserContext` and `DeleteAfterExecution` on `PayloadTypeExtensions` are the single source of
  truth. `UserContextExecution` was extracted from the PowerShell processor precisely because the
  user-session decision is a property of the payload type, not the file extension — `.bat`, `.cmd`
  and `.exe` payloads had been running as SYSTEM in session 0 while `.ps1` did the right thing.
- **Pure functions where a test would otherwise need a machine.** `FormatOutputLines`,
  `BuildItemRecord`, `CountRecentFailures` and `SweepExpiredFiles` are deliberately static and
  side-effect-light so they can be tested without a session on disk.
- No `Co-Authored-By` trailers, and no machine, user or organisation identifiers in the repository
  — it is public.
