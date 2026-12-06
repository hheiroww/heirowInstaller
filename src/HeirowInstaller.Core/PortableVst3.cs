namespace HeirowInstaller.Core;

internal static class PortableVst3
{
    public const string KnownFolder = "vst3";

    public static string KnownFolderPath(string scope)
    {
        if (scope == "user" && !Path.IsPathFullyQualified(InstallerPlatform.UserHome))
            throw new InvalidDataException("The user's home directory is unavailable.");
        return (InstallerPlatform.Current, scope) switch
        {
            ("macos", "user") => Path.Combine(InstallerPlatform.UserHome, "Library", "Audio", "Plug-Ins", "VST3"),
            ("macos", "machine") => "/Library/Audio/Plug-Ins/VST3",
            ("linux", "user") => Path.Combine(InstallerPlatform.UserHome, ".vst3"),
            ("linux", "machine") => "/usr/local/lib/vst3",
            _ => throw new PlatformNotSupportedException("Portable VST3 folders require macOS or Linux.")
        };
    }

    public static void ValidateRoot(PackageManifest manifest, InstallationRootDefinition root)
    {
        var bundle = root.RelativeDirectory;
        if (bundle.Contains('/') || !bundle.EndsWith(".vst3", StringComparison.Ordinal) || bundle.Length == ".vst3".Length)
            throw new InvalidDataException("A VST3 component root must name one .vst3 bundle.");
        var prefix = root.Id + "/";
        var files = manifest.Payload.Where(file => string.Equals(file.TargetRoot, root.Id, StringComparison.OrdinalIgnoreCase)).ToArray();
        // Install the entire signed bundle together, including its resources and any macOS code signature.
        if (files.Length == 0 || files.Any(file => file.Feature is not null || !file.Path.StartsWith(prefix, StringComparison.Ordinal)))
            throw new InvalidDataException("A VST3 component must declare its bundle files together without optional files.");

        var moduleName = Path.GetFileNameWithoutExtension(bundle) + ".so";
        var linuxBinary = manifest.TargetRuntime switch
        {
            "linux-x64" => "Contents/x86_64-linux/" + moduleName,
            "linux-arm64" => "Contents/aarch64-linux/" + moduleName,
            _ => null
        };
        if (manifest.TargetPlatform == "linux" && linuxBinary is not null)
        {
            if (!files.Any(file => file.Path == prefix + linuxBinary))
                throw new InvalidDataException("The VST3 bundle is missing the Linux module for its target runtime.");
        }
        else if (manifest.TargetPlatform == "macos" && manifest.TargetRuntime is "osx-x64" or "osx-arm64")
        {
            if (!files.Any(file => file.Path == prefix + "Contents/Info.plist") ||
                !files.Any(file => IsMacModule(file.Path[prefix.Length..]) && (file.UnixMode.GetValueOrDefault() & 0x40) != 0))
                throw new InvalidDataException("A macOS VST3 bundle requires Contents/Info.plist and an executable module in Contents/MacOS.");
        }
        else throw new InvalidDataException("A VST3 component requires a matching macOS or Linux target runtime.");
    }

    public static bool IsMacModule(string path) =>
        path.StartsWith("Contents/MacOS/", StringComparison.Ordinal) && !path["Contents/MacOS/".Length..].Contains('/');
}
