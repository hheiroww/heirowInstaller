using System.Diagnostics;
using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace HeirowInstaller.Core;

// A macOS setup ships as a standard TAR containing one executable app bundle.
// The package stays in Resources so neither bundling nor inspection changes the Mach-O image.
internal static class MacSetupArchive
{
    private const string ExecutableName = "heirowInstaller";
    private const string Launcher = "Contents/MacOS/" + ExecutableName;
    private const string Package = "Contents/Resources/Application.hinst";
    private const string Info = "Contents/Info.plist";
    private const string CodeSignature = "Contents/_CodeSignature/CodeResources";
    private const string StapledTicket = "Contents/CodeResources";
    private const string BundleSuffix = " Setup.app";
    private const long MaximumPackageLength = 16L * 1024 * 1024 * 1024;
    private static readonly HashSet<string> PaxAttributes = new(StringComparer.Ordinal)
    {
        "path", "size", "mtime", "atime", "ctime", "uid", "gid", "uname", "gname"
    };

    internal readonly record struct Payload(long Offset, long Length, string Runtime, string ProductId);

    internal static void Build(string launcherPath, string packagePath, string outputPath, string productName,
        string productId, string productVersion, string? signingIdentity = null)
    {
        PackageSafety.ValidateId(productId);
        var bundleName = productId + BundleSuffix;
        var version = productVersion.Split('-', '+')[0].Split('.').Take(3);
        var bundleId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(productId))).ToLowerInvariant()[..16];
        var plist = Plist(
            new("key", "CFBundleExecutable"), new("string", ExecutableName),
            new("key", "CFBundleIdentifier"), new("string", "com.socketjack.heirowinstaller.setup." + bundleId),
            new("key", "CFBundleName"), new("string", productName + " Setup"),
            new("key", "CFBundleDisplayName"), new("string", productName + " Setup"),
            new("key", "CFBundlePackageType"), new("string", "APPL"),
            new("key", "CFBundleVersion"), new("string", string.Join('.', version)),
            new("key", "NSHighResolutionCapable"), new("true"));

        if (!OperatingSystem.IsMacOS() && signingIdentity is not null)
            throw new PlatformNotSupportedException("Signing a macOS setup with Developer ID requires macOS.");

        PackageSafety.EnsureNoReparsePoints(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var temporary = outputPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var package = BundleBuilder.OpenPackageStream(packagePath))
            {
                if (OperatingSystem.IsMacOS())
                    WriteSignedArchive(temporary, bundleName, launcherPath, package, plist, signingIdentity);
                else
                    WriteArchive(temporary, bundleName, launcherPath, package, plist);
            }
            using (var verify = PackageReader.Open(temporary)) verify.VerifyAsync().GetAwaiter().GetResult();
            PackageSafety.EnsureNoReparsePoints(outputPath);
            File.Move(temporary, outputPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("macos")]
    private static void WriteSignedArchive(string outputPath, string bundleName, string launcherPath, Stream payload,
        byte[] plist, string? signingIdentity)
    {
        var work = Directory.CreateTempSubdirectory("heirowInstaller-macos-").FullName;
        try
        {
            var app = Path.Combine(work, bundleName);
            var launcher = Path.Combine(app, Launcher);
            var package = Path.Combine(app, Package);
            Directory.CreateDirectory(Path.GetDirectoryName(launcher)!);
            Directory.CreateDirectory(Path.GetDirectoryName(package)!);
            File.Copy(launcherPath, launcher);
            File.SetUnixFileMode(launcher, (UnixFileMode)493);
            using (var copy = File.OpenWrite(package)) payload.CopyTo(copy);
            File.WriteAllBytes(Path.Combine(app, Info), plist);

            if (signingIdentity is null)
                RunCodeSign("--force", "--sign", "-", app);
            else
            {
                var entitlements = Path.Combine(work, "entitlements.plist");
                File.WriteAllBytes(entitlements, Plist(
                    new("key", "com.apple.security.cs.allow-jit"), new("true"),
                    new("key", "com.apple.security.cs.disable-library-validation"), new("true")));
                RunCodeSign("--force", "--sign", signingIdentity, "--options", "runtime", "--timestamp",
                    "--entitlements", entitlements, app);
            }
            RunCodeSign("--verify", "--strict", app);
            using var signedPayload = File.OpenRead(package);
            WriteArchive(outputPath, bundleName, launcher, signedPayload, plist, Path.Combine(app, CodeSignature));
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static byte[] Plist(params XElement[] values) =>
        Encoding.UTF8.GetBytes(new XElement("plist", new XAttribute("version", "1.0"), new XElement("dict", values))
            .ToString(SaveOptions.DisableFormatting));

    private static void RunCodeSign(params string[] arguments)
    {
        var start = new ProcessStartInfo("/usr/bin/codesign")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("macOS code signing did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new IOException($"macOS code signing failed: {stderr.GetAwaiter().GetResult().Trim()} {stdout.GetAwaiter().GetResult().Trim()}");
    }

    private static void WriteArchive(string path, string bundleName, string launcherPath, Stream package,
        byte[] plist, string? codeSignaturePath = null)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var tar = new TarWriter(output, TarEntryFormat.Pax);
        void Write(string name, TarEntryType type, UnixFileMode mode, Stream? data = null)
        {
            var entry = new PaxTarEntry(type, name)
            {
                Mode = mode,
                ModificationTime = DateTimeOffset.UnixEpoch
            };
            if (data is not null)
                entry.DataStream = data;
            tar.WriteEntry(entry);
        }
        void DirectoryEntry(string name) => Write(name, TarEntryType.Directory, (UnixFileMode)493);
        void FileEntry(string name, Stream data, int mode = 420) => Write(bundleName + "/" + name, TarEntryType.RegularFile, (UnixFileMode)mode, data);

        DirectoryEntry(bundleName);
        DirectoryEntry(bundleName + "/Contents");
        DirectoryEntry(bundleName + "/Contents/MacOS");
        DirectoryEntry(bundleName + "/Contents/Resources");
        using (var info = new MemoryStream(plist)) FileEntry(Info, info);
        using (var launcher = File.OpenRead(launcherPath)) FileEntry(Launcher, launcher, 493);
        FileEntry(Package, package);
        if (codeSignaturePath is not null)
        {
            DirectoryEntry(bundleName + "/Contents/_CodeSignature");
            using var signature = File.OpenRead(codeSignaturePath);
            FileEntry(CodeSignature, signature);
        }
    }

    internal static bool TryGetPayload(Stream input, out Payload payload)
    {
        payload = default;
        if (input.Length < 512)
            return false;
        input.Position = 257;
        Span<byte> magic = stackalloc byte[5];
        input.ReadExactly(magic);
        if (!magic.SequenceEqual("ustar"u8))
            return false;
        input.Position = 0;
        using var tar = new TarReader(input, leaveOpen: true);
        string? bundle = null, runtime = null;
        long packageOffset = 0, packageLength = 0;
        var plistVerified = false;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (tar.GetNextEntry(copyData: false) is { } entry)
        {
            if (entry is PaxTarEntry pax && pax.ExtendedAttributes.Keys.Any(key => !PaxAttributes.Contains(key)))
                throw InvalidArchive();
            var directory = entry.EntryType == TarEntryType.Directory;
            var name = directory && entry.Name.EndsWith('/') ? entry.Name[..^1] : entry.Name;
            if (!names.Add(name))
                throw InvalidArchive();
            var slash = name.IndexOf('/');
            var root = slash < 0 ? name : name[..slash];
            if (!root.EndsWith(BundleSuffix, StringComparison.Ordinal) || bundle is not null && root != bundle)
                throw InvalidArchive();
            bundle ??= root;
            var relative = slash < 0 ? "" : name[(slash + 1)..];
            if (directory)
            {
                if (relative is not ("" or "Contents" or "Contents/MacOS" or "Contents/Resources" or "Contents/_CodeSignature") ||
                    (entry.Mode & (UnixFileMode.UserRead | UnixFileMode.UserExecute)) != (UnixFileMode.UserRead | UnixFileMode.UserExecute))
                    throw InvalidArchive();
                continue;
            }
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.DataStream is not { } data ||
                entry.DataOffset < 0 || entry.Length < 1 || entry.Length > input.Length - entry.DataOffset ||
                (entry.Mode & UnixFileMode.UserRead) == 0 ||
                (entry.Mode & (UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.StickyBit)) != 0)
                throw InvalidArchive();
            switch (relative)
            {
                case Info when entry.Length <= 64 * 1024:
                    ValidatePlist(data);
                    plistVerified = true;
                    break;
                case Launcher when (entry.Mode & UnixFileMode.UserExecute) != 0:
                    runtime = StandaloneRuntimeInspector.ReadTargetRuntime(data);
                    if (runtime is not ("osx-x64" or "osx-arm64"))
                        throw InvalidArchive();
                    StandaloneRuntimeInspector.RequireEmbeddedRuntime(data);
                    break;
                case Package when entry.Length <= MaximumPackageLength:
                    packageOffset = entry.DataOffset;
                    packageLength = entry.Length;
                    break;
                case CodeSignature or StapledTicket when entry.Length <= 4 * 1024 * 1024:
                    break;
                default:
                    throw InvalidArchive();
            }
        }
        if (bundle is null || runtime is null || !plistVerified || packageLength == 0)
            throw InvalidArchive();

        // A TAR may have zero padding after its end records. Reject concatenated archives and trailing nonzero data.
        if (input.Length - input.Position > 64 * 1024)
            throw InvalidArchive();
        Span<byte> padding = stackalloc byte[512];
        while (input.Position < input.Length)
        {
            var remainder = padding[..(int)Math.Min(padding.Length, input.Length - input.Position)];
            input.ReadExactly(remainder);
            if (remainder.ContainsAnyExcept((byte)0))
                throw InvalidArchive();
        }
        var productId = bundle[..^BundleSuffix.Length];
        PackageSafety.ValidateId(productId);
        payload = new(packageOffset, packageLength, runtime, productId);
        return true;
    }

    private static void ValidatePlist(Stream data)
    {
        using var reader = XmlReader.Create(data, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
        var plist = XDocument.Load(reader);
        var items = plist.Root?.Element("dict")?.Elements().ToArray();
        if (plist.Root?.Name != "plist" || items is null || items.Length % 2 != 0)
            throw InvalidArchive();
        var values = new Dictionary<string, XElement>(StringComparer.Ordinal);
        for (var i = 0; i < items.Length; i += 2)
        {
            var key = items[i].Value;
            if (items[i].Name != "key" || key is not ("CFBundleExecutable" or "CFBundleIdentifier" or "CFBundleName" or
                "CFBundleDisplayName" or "CFBundlePackageType" or "CFBundleVersion" or "NSHighResolutionCapable") ||
                !values.TryAdd(key, items[i + 1]))
                throw InvalidArchive();
        }
        if (!values.TryGetValue("CFBundleExecutable", out var executable) || executable.Name != "string" || executable.Value != ExecutableName ||
            !values.TryGetValue("CFBundlePackageType", out var type) || type.Name != "string" || type.Value != "APPL")
            throw InvalidArchive();
    }

    private static InvalidDataException InvalidArchive() => new("The macOS setup must contain one valid executable app bundle and its payload.");
}
