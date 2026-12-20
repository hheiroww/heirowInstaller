using System.Text.Json;
using System.Text.Json.Serialization;

namespace HeirowInstaller.Core;

public static class InstallerJson
{
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };
}

public sealed class PackageManifest
{
    public int FormatVersion { get; set; } = 1;
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "1.0.0";
    public string Publisher { get; set; } = "";
    public string Description { get; set; } = "";
    public string EntryPoint { get; set; } = "";
    /// <summary>Signed application target. Omission retains the legacy Windows default.</summary>
    public string TargetPlatform { get; set; } = "windows";
    public string? TargetRuntime { get; set; }
    public string? LaunchWorkingDirectory { get; set; }
    public string InstallDirectory { get; set; } = "";
    public string Scope { get; set; } = "user";
    /// <summary>Signed setup requirement. This does not elevate normal application launches.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequiresAdministrator { get; set; }
    public string? UpdateUrl { get; set; }
    public string? Homepage { get; set; }
    public string? LicenseFile { get; set; }
    public PackageLegalDocuments? LegalDocuments { get; set; }
    public List<PackageFeature> Features { get; set; } = [];
    public List<PayloadFile> Payload { get; set; } = [];
    public List<RegistryDefinition> Registry { get; set; } = [];
    public List<ShortcutDefinition> Shortcuts { get; set; } = [];
    public List<EnvironmentDefinition> Environment { get; set; } = [];
    public List<ServiceDefinition> Services { get; set; } = [];
    public List<PrerequisiteDefinition> Prerequisites { get; set; } = [];
    public List<AffectedResourceDefinition> AffectedResources { get; set; } = [];
    public LegacyMsiDefinition? LegacyMsi { get; set; }
    public LegacyExecutableDefinition? LegacyExecutable { get; set; }
    /// <summary>Optional signed authorization for retiring one recorded MSI or Burn baseline before native installation.</summary>
    public NativeMigrationDefinition? NativeMigration { get; set; }
    public UpdateCompanionDefinition? UpdateCompanion { get; set; }
    public Dictionary<string, JsonElement> Modules { get; set; } = [];
    public List<InstallationRootDefinition>? InstallationRoots { get; set; }
    /// <summary>Exact signed, scope-wide dependency packages provisioned before installation completes.</summary>
    public List<SharedPackageDefinition>? SharedPackages { get; set; }
    public ApplicationLaunchDefinition? ApplicationLaunch { get; set; }
}

/// <summary>Signed local application host and exact shared runtime/probing dependencies, provisioned during setup.</summary>
public sealed class ApplicationLaunchDefinition
{
    /// <summary>Explicit privilege requirement of the actual application executable.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequiresAdministrator { get; set; }
    public string ExecutablePath { get; set; } = "";
    public string RuntimeConfigPath { get; set; } = "";
    public string RuntimePackageId { get; set; } = "";
    public List<string> ProbingPackageIds { get; set; } = [];
}

public sealed class InstallationRootDefinition
{
    public string Id { get; set; } = "";
    public string KnownFolder { get; set; } = "";
    public string RelativeDirectory { get; set; } = "";
}

public sealed class UpdateCompanionDefinition
{
    public string Feature { get; set; } = "updates";
    public string ExecutablePath { get; set; } = "heirowUpdater.exe";
    public string ConfigurationPath { get; set; } = "heirowUpdater.json";
    public string Mode { get; set; } = "after-exit";
    public string CredentialOrigin { get; set; } = "https://socketjack.com";
    public string? AuthApplication { get; set; }
    public string? CookieEnvironmentVariable { get; set; }
    public string? TokenEnvironmentVariable { get; set; }
    /// <summary>Omitted by legacy signed packages; new packages explicitly select the shared runtime.</summary>
    public string? RuntimeMode { get; set; }
    public string? UpdateMode { get; set; }
    /// <summary>Format-5 dependency containing the standalone updater host; the host is excluded from application payload.</summary>
    public string? SharedPackageId { get; set; }
    public string? UpdateProtocol { get; set; }
}

/// <summary>An exact installed file whose users must exit before application maintenance.</summary>
public sealed class AffectedResourceDefinition
{
    public string Path { get; set; } = "";
    public string? Feature { get; set; }
}

/// <summary>Small per-application configuration. Credential values are never stored here.</summary>
public sealed class UpdateCompanionConfiguration
{
    /// <summary>Runtime-only identities derived from the verified installed package, never from writable profile data.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> VerifiedOwnedApplicationImages { get; set; } = [];
    /// <summary>Runtime-only inspection files rebound to the verified signed installed payload.</summary>
    [JsonIgnore]
    public IReadOnlyList<string>? VerifiedInspectionResourceFiles { get; set; }
    /// <summary>Installed machine MSI, rebound from signed metadata for the pre-elevation application check.</summary>
    [JsonIgnore]
    public string? VerifiedMachineMsiProductCode { get; set; }
    public int FormatVersion { get; set; } = 1;
    public string ProductId { get; set; } = "";
    public string Name { get; set; } = "";
    public string CurrentVersion { get; set; } = "";
    public string FeedUrl { get; set; } = "";
    public string InstallDirectory { get; set; } = "";
    public string StateRoot { get; set; } = "";
    public string Scope { get; set; } = "user";
    public string PublisherKeySha256 { get; set; } = "";
    public List<string> Features { get; set; } = [];
    public string EntryPoint { get; set; } = "";
    public string? LaunchWorkingDirectory { get; set; }
    public string Mode { get; set; } = "after-exit";
    public bool Isolated { get; set; }
    public string CredentialOrigin { get; set; } = "https://socketjack.com";
    public string? AuthApplication { get; set; }
    public string? CookieEnvironmentVariable { get; set; }
    public string? TokenEnvironmentVariable { get; set; }
    public List<string> AffectedResourceFiles { get; set; } = [];
    public SharedUpdaterRuntimeReference? SharedRuntime { get; set; }
    public string? UpdateMode { get; set; }
    public string? UpdateProtocol { get; set; }
}

public sealed class PackageFeature
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public bool Required { get; set; }
    public bool Default { get; set; } = true;
}

public sealed class PayloadFile
{
    public string Source { get; set; } = "";
    public string Path { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
    public string? Feature { get; set; }
    public string? TargetRoot { get; set; }
    /// <summary>Signed Unix permissions (ordinary rwx bits only). Decimal 493 is octal 0755.</summary>
    public int? UnixMode { get; set; }
}

public sealed class RegistryDefinition
{
    public string Hive { get; set; } = "user";
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "string";
    public string Value { get; set; } = "";
    public string? Feature { get; set; }
}

public sealed class ShortcutDefinition
{
    public string Name { get; set; } = "";
    public string Location { get; set; } = "startMenu";
    public string Target { get; set; } = "";
    public string Arguments { get; set; } = "";
    public List<string>? ArgumentList { get; set; }
    public string? WorkingDirectory { get; set; }
    public string? Icon { get; set; }
    public string? Feature { get; set; }
}

public sealed class EnvironmentDefinition
{
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
    public bool Append { get; set; }
    public string? Feature { get; set; }
}

public sealed class ServiceDefinition
{
    public string Name { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Executable { get; set; } = "";
    public List<string> Arguments { get; set; } = [];
    public string Start { get; set; } = "auto";
    public bool StartAfterInstall { get; set; } = true;
    public string? Feature { get; set; }
}

public sealed class PrerequisiteDefinition
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequiresAdministrator { get; set; }
    public string? DetectFile { get; set; }
    public string? Executable { get; set; }
    public string? DownloadUrl { get; set; }
    public string? Sha256 { get; set; }
    public List<string> Arguments { get; set; } = [];
    public List<int> SuccessExitCodes { get; set; } = [0, 3010, 1641];
    public string? Feature { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PrerequisiteDetectionDefinition? Detection { get; set; }
}

/// <summary>Matches an already recorded, signed legacy installation; never authorizes discovering or adopting an unknown installation.</summary>
public sealed class NativeMigrationDefinition
{
    public List<NativeMigrationBaselineDefinition> Baselines { get; set; } = [];
}

public sealed class NativeMigrationBaselineDefinition
{
    public string FromVersion { get; set; } = "";
    public string FromManifestSha256 { get; set; } = "";
    public string Backend { get; set; } = "";
    public string Scope { get; set; } = "";
    public string? MsiProductCode { get; set; }
    public BackendRegistrationDefinition? BurnRegistration { get; set; }
    /// <summary>All application MSI children of this Burn bundle. An explicit empty list declares a chain with no MSI children.</summary>
    public List<string>? BurnMsiProductCodes { get; set; }
    /// <summary>Exact Inno identity; generated execution media must already be attested by the original signed package.</summary>
    public InnoMigrationDefinition? Inno { get; set; }
    /// <summary>Complete same-publisher ownership attestation for a bounded Inno footprint, inline in the signed target.</summary>
    public InnoOwnedFootprintCatalog? OwnedFootprint { get; set; }
}

public sealed class InnoMigrationDefinition
{
    public string AppId { get; set; } = "";
    public BackendRegistrationDefinition Registration { get; set; } = new();
}

/// <summary>
/// An original publisher's declaration of the complete generated uninstall media for one exact root.
/// A repair, registry command or a new hash of live files cannot create this authority retroactively.
/// </summary>
public sealed class InnoUninstallMediaDefinition
{
    public string Provenance { get; set; } = "";
    public string AppId { get; set; } = "";
    public string SetupVersion { get; set; } = "";
    public string InstallDirectory { get; set; } = "";
    public string ExecutablePath { get; set; } = "";
    public string DataPath { get; set; } = "";
    public string? MessagesPath { get; set; }
}

public sealed class LegacyMsiDefinition
{
    public string PayloadPath { get; set; } = "";
    public string? ProductCode { get; set; }
    public string InstallDirectoryProperty { get; set; } = "INSTALLFOLDER";
    public List<string> Arguments { get; set; } = [];
}

public sealed class LegacyExecutableDefinition
{
    public string PayloadPath { get; set; } = "";
    public List<string> InstallArguments { get; set; } = [];
    public List<string>? SilentInstallArguments { get; set; }
    public string? InstallDirectoryArgument { get; set; }
    public List<string> RepairArguments { get; set; } = [];
    public string? UninstallExecutable { get; set; }
    public List<string> UninstallArguments { get; set; } = [];
    public List<int> SuccessExitCodes { get; set; } = [0, 3010, 1641];
    public BackendRegistrationDefinition? MaintenanceRegistration { get; set; }
    public InnoUninstallMediaDefinition? InnoUninstallMedia { get; set; }
}

public sealed class BackendRegistrationDefinition
{
    public string Hive { get; set; } = "user";
    public string View { get; set; } = "registry64";
    public string? UninstallKey { get; set; }
    public string? BundleUpgradeCode { get; set; }
}

public sealed class PackageBuildOptions
{
    public string? SigningKeyPath { get; set; }
    public PackageLegalDocuments? LegalDocuments { get; set; }
}

public sealed class InstallOptions
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? PreparedSharedPackageDirectory { get; set; }
    /// <summary>Runtime-only coordinator state after separately completing privileged prerequisites. Never accepted from package data or CLI.</summary>
    [JsonIgnore]
    public bool AdministratorRequirementsHandled { get; set; }
    /// <summary>Optional credential-aware transport. Each shared-package request remains restricted to the signed application origin.</summary>
    [JsonIgnore]
    public IUpdateTransport? SharedPackageTransport { get; set; }
    public string? TargetDirectory { get; set; }
    public string? StateRoot { get; set; }
    public string? Scope { get; set; }
    public List<string>? Features { get; set; }
    public bool AllowDowngrade { get; set; }
    public bool RegisterProduct { get; set; } = true;
    public bool Silent { get; set; } = true;
    public bool Launch { get; set; }
    public string? LogPath { get; set; }
    public string? InstallerPath { get; set; }
    /// <summary>Companion updates reuse the installed product's verified maintenance host, never a sibling apphost.</summary>
    [JsonIgnore]
    public bool RetainInstalledMaintenanceHost { get; set; }
    public List<string> LegacyArguments { get; set; } = [];
    public bool RequireSignature { get; set; }
    public string? TrustedPublisherKeySha256 { get; set; }
    /// <summary>A verified staged helper already stopped its owning watcher and still observes its cancellation event.</summary>
    public bool CompanionStopAlreadyHandled { get; set; }
    /// <summary>Explicit interactive consent. Without a callback, running applications fail immediately and are never closed.</summary>
    [JsonIgnore]
    public Func<RunningApplicationsRequest, CancellationToken, Task<RunningApplicationsChoice>>? RunningApplicationsPrompt { get; set; }
    [JsonIgnore]
    public FileTransactionRecoveryContext? FileRecoveryContext { get; set; }
    /// <summary>Disables OS-wide integrations for isolated package validation. Never use for production installation.</summary>
    public bool Isolated { get; set; }
}

public sealed class InstallPlan
{
    public PackageManifest Manifest { get; set; } = new();
    public string InstallDirectory { get; set; } = "";
    public string Scope { get; set; } = "user";
    public List<string> Features { get; set; } = [];
    public List<PayloadFile> Files { get; set; } = [];
    public long TotalBytes { get; set; }
    public bool IsUpgrade { get; set; }
    public string? PreviousVersion { get; set; }
    public bool RequiresElevation { get; set; }
    public bool UseOriginalInstallDirectory { get; set; }
    public bool UpdateCompanionEnabled { get; set; }
    public List<string> Operations { get; set; } = [];
}

public sealed record InstallProgress(string Phase, string Message, int Completed, int Total)
{
    public double Fraction => Total <= 0 ? 0 : Math.Clamp((double)Completed / Total, 0, 1);
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? CompletedBytes { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? TotalBytes { get; init; }
}

public sealed class InstallResult
{
    public bool Success { get; set; } = true;
    public string ProductId { get; set; } = "";
    public string Version { get; set; } = "";
    public string InstallDirectory { get; set; } = "";
    public bool RebootRequired { get; set; }
    public string ReceiptPath { get; set; } = "";
}

public sealed class InstalledProduct
{
    public int ReceiptVersion { get; set; } = 1;
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string InstallDirectory { get; set; } = "";
    public string Scope { get; set; } = "user";
    public DateTimeOffset InstalledAt { get; set; }
    public string? UpdateUrl { get; set; }
    public string? PublisherKeySha256 { get; set; }
    public string PackagePath { get; set; } = "";
    public string ReceiptPath { get; set; } = "";
    public string? UninstallerPath { get; set; }
    public bool RegisteredProduct { get; set; }
    public bool Isolated { get; set; }
    public bool IsMsi { get; set; }
    public bool IsExecutable { get; set; }
    public bool UseOriginalInstallDirectory { get; set; }
    public string? MsiProductCode { get; set; }
    public string? LegacySourceDirectory { get; set; }
    public List<string> Features { get; set; } = [];
    public List<InstalledFile> Files { get; set; } = [];
    public List<ModuleSnapshot> Modules { get; set; } = [];
    public List<ModuleSnapshot> BackendRegistrations { get; set; } = [];
}

public sealed class InstalledFile
{
    public string Path { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string? OriginalBackup { get; set; }
    public string? TargetRoot { get; set; }
}

public sealed class ModuleSnapshot
{
    public string Kind { get; set; } = "";
    public string Key { get; set; } = "";
    public Dictionary<string, string?> Values { get; set; } = [];
}

public sealed class UpdateFeed
{
    public string ProductId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string Version { get; set; } = "";
    public string InstallerUrl { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
    public string PackageType { get; set; } = "hinst";
    public string ReleaseNotes { get; set; } = "";
    public List<string> Arguments { get; set; } = [];
    public string? BaseVersion { get; set; }
    public string? BaseManifestSha256 { get; set; }
    public string? TargetManifestSha256 { get; set; }
    public string? ManifestUrl { get; set; }
    public string? FilesUrl { get; set; }
}

public sealed class UpdateCheckResult
{
    public bool Available { get; set; }
    public string CurrentVersion { get; set; } = "";
    public UpdateFeed Feed { get; set; } = new();
}
