# Linux and macOS

The installer desktop and updater use `ProjectZ.Linux` or `ProjectZ.macOS` on
MonoGame DesktopGL. The Windows builds continue to use `ProjectZ`. All tools use
.NET 11; recipients of a self-contained build do not need the SDK or runtime.
Supported release RIDs are `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`,
`osx-x64`, and `osx-arm64`. The legacy Windows release script remains x64.

```sh
dotnet build src/HeirowInstaller.App -c Release
dotnet build src/HeirowUpdater -c Release
dotnet run --project tests/HeirowInstaller.CrossPlatform.Tests -c Release
```

An explicit `-r linux-x64` or `-r osx-arm64` also selects the correct desktop
framework and Project-Z package when cross-compiling from Windows. Build each
RID into its own output directory. `-p:InstallerDesktopPlatform=Linux` or
`-p:InstallerDesktopPlatform=macOS` selects a portable desktop build without a RID.

On Linux, a desktop session and OpenGL driver are required. File browsing uses
`zenity`; package and output paths can also be typed into the editor. macOS uses
its system file chooser. Unicode text, clipboard and fonts follow the selected
[Project-Z platform runtime](https://github.com/hheiroww/Project-Z/blob/master/docs/DESKTOPGL.md).

## Native packages

Declare the platform and, for native applications, its architecture in the signed
manifest. An omitted `targetPlatform` retains the Windows default. The engine
rejects mismatched hosts before creating installation state.

```json
{
  "formatVersion": 4,
  "id": "example.application",
  "name": "Example",
  "publisher": "Example publisher",
  "version": "1.0.0",
  "targetPlatform": "linux",
  "targetRuntime": "linux-x64",
  "entryPoint": "Example",
  "scope": "user",
  "payload": [
    { "source": "Example", "path": "Example", "unixMode": 493 }
  ],
  "shortcuts": [
    { "name": "Example", "target": "Example", "location": "startMenu", "argumentList": [] }
  ]
}
```

Supply the application's actual legal documents as described in
[legal-documents.md](legal-documents.md). Use `targetPlatform: "macos"` and an
`osx-*` runtime for a Mac. `targetRuntime` is optional for architecture-neutral
payloads. Format 4 prevents older engines from ignoring signed runtime and Unix
permission requirements. Windows packages without these new fields retain their
existing package format.

`unixMode` is a decimal permissions mask: 493 is `0755`, 420 is `0644`. Only owner
read/write/execute and group/other read/execute bits are accepted. Packing on Unix
captures these bits from the source; when packing Unix files on Windows, the
entry point and updater default to 0755 and other files to 0644. Explicitly mark
additional executable tools. Extraction, transactions, backups, repair and
signed `.hupd` updates preserve the permissions. Symlinks are rejected; stage
real files when a source application bundle contains links.

| Location | Linux | macOS |
| --- | --- | --- |
| User applications | `$XDG_DATA_HOME/Programs/<id>` or `~/.local/share/Programs/<id>` | `~/Applications/<id>` |
| User receipts | `$XDG_STATE_HOME/SocketJack/heirowInstaller/state` or `~/.local/state/SocketJack/heirowInstaller/state` | `~/Library/Application Support/SocketJack/heirowInstaller/state` |
| Machine applications | `/opt/<id>` | `/Applications/<id>` |
| Machine receipts | `/var/lib/heirowInstaller/state` | `/Library/Application Support/SocketJack/heirowInstaller/state` |

`{Home}` and `{UserData}` are available in authored installation paths. Machine
operations require root and a state namespace with root-owned ancestors without
shared write permissions. Use the CLI with `sudo`; the desktop elevation worker
continues to use Windows UAC only.

Linux shortcuts are `.desktop` entries. macOS shortcuts are local `.app` launchers
with a quoted executable and explicit working directory. Portable shortcuts use
`argumentList`, with each item passed as one literal argument. Uninstall restores
previous launcher files and preserves unowned application data.

## VST3 packages

Use `pack-vst3` with the native build's complete `.vst3` directory. Supply the
product ID, name, publisher, version, target platform, target runtime, and legal
documents in the manifest. The command builds the signed payload list and
component root from the bundle. Leave `payload`, `installationRoots`,
`entryPoint`, and `shortcuts` empty for this command.

```sh
heirowInstaller.Cli pack-vst3 linux-x64.json --source ./heirowGranulizer.vst3 \
  --output ./heirowGranulizer-linux-x64.hinst --sign-key /path/to/publisher-key.pem
heirowInstaller.Cli install ./heirowGranulizer-linux-x64.hinst \
  --trust-key "$publisher_fingerprint"
```

Use `linux-x64` or `linux-arm64` with `targetPlatform: "linux"`, and
`osx-x64` or `osx-arm64` with `targetPlatform: "macos"`. Package each
runtime separately. macOS bundles include `Contents/Info.plist`, the executable
module in `Contents/MacOS`, and any signing files from the native build. Linux
bundles include the shared module with the same base name as the bundle under
`Contents/x86_64-linux` or `Contents/aarch64-linux`.

| Scope | Linux | macOS |
| --- | --- | --- |
| User (default) | `~/.vst3/` | `~/Library/Audio/Plug-Ins/VST3/` |
| Machine | `/usr/local/lib/vst3/` | `/Library/Audio/Plug-Ins/VST3/` |

The installer tracks ownership of the files inside each bundle for repair,
signed updates, and uninstall. Close the DAW before maintenance and rescan its
VST3 folders after installation. Use the installed desktop application's package
picker or the CLI to open the signed package. Package signing verifies delivery
through heirowInstaller. Complete any Developer ID signing and notarization for
the macOS plug-in before packaging it.

## Build native setups

Use a matching self-contained heirowInstaller launcher. The build computer can
run a different OS or architecture from the launcher and application:

```sh
heirowInstaller.Cli build installer.json --source ./publish/linux-x64 \
  --runtime linux-x64 --launcher ./launchers/linux-x64/heirowInstaller \
  --output ./dist/Example-Setup-linux-x64.run
heirowInstaller.Cli build installer.json --source ./publish/osx-arm64 \
  --runtime osx-arm64 --launcher ./launchers/osx-arm64/heirowInstaller \
  --output ./dist/Example-Setup-osx-arm64.app.tar
```

Use `bundle <package.hinst> --launcher <path> --output <setup>` to wrap an
existing package with an exact `targetRuntime`. This preserves the signed update
package bytes. For a signed plug-in package, use `pack-vst3` and then `bundle`.
Run `verify <setup> --require-signature --trust-key <publisher-hash>` to check
the embedded payload against the expected publisher.

In the desktop workspace, choose a manifest with `targetRuntime` and use
**Launcher** to select the executable for a different target. The CLI also
looks for launchers under `launchers/<runtime>/` beside the builder. To publish
a launcher from source, use `dotnet publish src/HeirowInstaller.App -c Release
-r <runtime> --self-contained true -p:PublishSingleFile=true
-p:IncludeNativeLibrariesForSelfExtract=true -p:IncludeAllContentForSelfExtract=true
-p:EnableCompressionInSingleFile=true`.

Linux recipients mark the downloaded `.run` executable with `chmod +x` and run
it. macOS recipients extract `.app.tar` and open the enclosed Setup app. The
Mac package stores the application payload inside the app's Resources folder,
which preserves the Mach-O executable layout. For distribution with Apple
Gatekeeper, build the app on macOS with `--macos-signing-identity` and complete
Apple notarization for the final app. Without an identity, a native macOS
build uses an ad-hoc signature.

To build a setup for heirowInstaller itself, run PowerShell 7 on the
target OS:

```sh
pwsh -File scripts/Build-Portable.ps1 -Runtime linux-x64
pwsh -File scripts/Build-Portable.ps1 -Runtime osx-arm64
```

Each build produces a native setup, a separate `.hinst` for update publishing,
and SHA-256 sums under `artifacts/portable/<version>/<rid>`.

The [Portable installer workflow](https://github.com/hheiroww/heirowInstaller/actions/workflows/portable.yml)
provides native setups with checksums for Linux x64 and ARM64, Intel Macs, and
Apple Silicon Macs after the corresponding native setup checks pass.

`scripts/Build.ps1` remains the Windows signed release path.

## Updates and platform boundaries

Use `executablePath: "heirowUpdater"` for a portable companion. Signed shared
runtimes and exact-base file updates use the same package verification and
receipt ownership as Windows. The portable archive builder enables automatic
updates only when both `-UpdateUrl` and `-SigningKey` are supplied. Use a dedicated
platform/architecture feed; publishing an archive does not configure a hosted feed.

The native updater prompts run on the main UI thread on Linux and macOS. Stop and
prompt cancellation use application-scoped files instead of Windows named events.
Running native application images must exit before maintenance; portable prompts
require manual closure. Windows Restart Manager plugin/resource discovery,
automatic close/force-close controls, live credential relay to an already running
observer, and Task Scheduler remain Windows integrations. Close the existing
portable updater before changing its application login. The portable companion
uses the session supplied by the application. DPAPI remembered publisher accounts
are available on Windows.

MSI, imported EXE backends, registry/environment/service modules, prerequisites,
native Windows migration, Windows known-folder roots, and affected plugin
resources are Windows integrations. Native CI tests portable installation,
execution, repair, signed updates, launchers, and removal.
