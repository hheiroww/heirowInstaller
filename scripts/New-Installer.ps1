#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Manifest,
    [string]$SourceDirectory,
    [string]$ApplicationProject,
    [Parameter(Mandatory)][string]$Output,
    [string]$Launcher,
    [string]$SigningKey,
    [string]$LegalDocuments,
    [string]$Updater,
    [switch]$UpdaterDefaultSelected,
    [ValidateSet('win-x64','win-arm64','linux-x64','linux-arm64','osx-x64','osx-arm64')][string]$Runtime,
    [string]$Framework,
    [string]$Cli,
    [string]$MacOSSigningIdentity
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
if (-not $Cli) {
    $name = if ($IsWindows) { 'heirowInstaller.Cli.exe' } else { 'heirowInstaller.Cli' }
    $Cli = Join-Path $projectRoot "src/HeirowInstaller.Cli/bin/Release/net11.0/$name"
}
if (-not (Test-Path -LiteralPath $Cli)) { throw 'Build the CLI first or pass -Cli with the published executable.' }
$Output = [IO.Path]::GetFullPath($Output)
if ([bool]$SourceDirectory -eq [bool]$ApplicationProject) { throw 'Select either -SourceDirectory with complete published files or -ApplicationProject to publish its runtime.' }
if (-not $Runtime) {
    $Runtime = (Get-Content -LiteralPath $Manifest -Raw | ConvertFrom-Json).targetRuntime
    if (-not $Runtime) {
        $prefix = if ($IsWindows) { 'win' } elseif ($IsMacOS) { 'osx' } else { 'linux' }
        $Runtime = "$prefix-$([Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToLowerInvariant())"
    }
}
if ($Output -match '(\.exe|\.run|\.app\.tar)$') {
    $arguments = @('build',[IO.Path]::GetFullPath($Manifest),'--output',$Output,'--runtime',$Runtime)
    if ($SourceDirectory) { $arguments += @('--source',[IO.Path]::GetFullPath($SourceDirectory)) }
    if ($ApplicationProject) { $arguments += @('--project',[IO.Path]::GetFullPath($ApplicationProject)) }
    if ($Launcher) { $arguments += @('--launcher',[IO.Path]::GetFullPath($Launcher)) }
    if ($SigningKey) { $arguments += @('--sign-key',[IO.Path]::GetFullPath($SigningKey)) }
    if ($LegalDocuments) { $arguments += @('--legal-documents',[IO.Path]::GetFullPath($LegalDocuments)) }
    if ($Updater) { $arguments += @('--updater',[IO.Path]::GetFullPath($Updater)) }
    if ($UpdaterDefaultSelected) { $arguments += '--updater-default' }
    if ($Framework) { $arguments += @('--framework',$Framework) }
    if ($MacOSSigningIdentity) { $arguments += @('--macos-signing-identity',$MacOSSigningIdentity) }
    & $Cli @arguments
    if ($LASTEXITCODE -ne 0) { throw 'Standalone installer build failed.' }
    & $Cli verify $Output
    if ($LASTEXITCODE -ne 0) { throw 'Standalone installer verification failed.' }
    Get-FileHash -LiteralPath $Output -Algorithm SHA256
    return
}
if ($ApplicationProject -or $Updater -or $MacOSSigningIdentity) { throw 'Application publication, updater injection and macOS signing require a standalone setup output.' }
if ([IO.Path]::GetExtension($Output) -ne '.hinst') { throw 'Output must end in .exe, .run, .app.tar or .hinst.' }
$arguments = @('pack',[IO.Path]::GetFullPath($Manifest),'--source',[IO.Path]::GetFullPath($SourceDirectory),'--output',$Output)
if ($SigningKey) { $arguments += @('--sign-key',[IO.Path]::GetFullPath($SigningKey)) }
if ($LegalDocuments) { $arguments += @('--legal-documents',[IO.Path]::GetFullPath($LegalDocuments)) }
& $Cli @arguments
if ($LASTEXITCODE -ne 0) { throw 'Package build failed.' }
& $Cli verify $Output
if ($LASTEXITCODE -ne 0) { throw 'Installer verification failed.' }
Get-FileHash -LiteralPath $Output -Algorithm SHA256
