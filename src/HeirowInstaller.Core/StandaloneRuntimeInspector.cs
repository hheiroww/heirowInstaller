using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;

namespace HeirowInstaller.Core;

/// <summary>Checks the .NET single-file manifest for an embedded runtime rather than assuming that any .exe is self-contained.</summary>
public static class StandaloneRuntimeInspector
{
    public static void RequireTarget(string path, string runtime)
    {
        using var stream = File.OpenRead(path);
        if (!PackagePlatform.SupportedRuntimes.Contains(runtime) || ReadTargetRuntime(stream) != runtime)
            throw new InvalidDataException("The supplied launcher does not match the selected target runtime.");
    }

    internal static string ReadTargetRuntime(Stream stream)
    {
        stream.Position = 0;
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var magic = reader.ReadUInt32();
        string platform; string architecture;
        if ((magic & 0xffff) == 0x5a4d)
        {
            stream.Position = 0; using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            platform = "win"; architecture = pe.PEHeaders.CoffHeader.Machine switch { Machine.Amd64 => "x64", Machine.Arm64 => "arm64", _ => "unsupported" };
        }
        else if (magic == 0x464c457f)
        {
            if (reader.ReadByte() != 2 || reader.ReadByte() != 1) throw new InvalidDataException("A 64-bit little-endian ELF host is required.");
            stream.Position = 18; platform = "linux"; architecture = reader.ReadUInt16() switch { 62 => "x64", 183 => "arm64", _ => "unsupported" };
        }
        else if (magic == 0xfeedfacf)
        {
            platform = "osx"; architecture = reader.ReadUInt32() switch { 0x01000007 => "x64", 0x0100000c => "arm64", _ => "unsupported" };
        }
        else throw new InvalidDataException("Unsupported native executable header.");
        return platform + "-" + architecture;
    }

    // Format: https://github.com/dotnet/runtime/tree/main/src/installer/managed/Microsoft.NET.HostModel/Bundle
    private static readonly byte[] BundleSignature = Convert.FromHexString("8B1202B96A612038727B930214D7A03213F5B9E6EFAE3318EE3B2DCE24B36AAE");
    public static void RequireEmbeddedRuntime(string path)
    {
        using var stream = File.OpenRead(path);
        RequireEmbeddedRuntime(stream);
    }

    internal static void RequireEmbeddedRuntime(Stream stream)
    {
        stream.Position = 0;
        if (stream.Length < 64) throw new InvalidDataException("A published self-contained single-file executable is required.");
        var magic = new byte[4]; stream.ReadExactly(magic);
        var isWindows = magic[0] == 'M' && magic[1] == 'Z';
        if (!isWindows && !magic.AsSpan().SequenceEqual(new byte[] { 127, 69, 76, 70 }) && BitConverter.ToUInt32(magic) != 0xfeedfacf)
            throw new InvalidDataException("The executable is not a supported PE, ELF or Mach-O apphost.");
        stream.Position = 0;
        var buffer = new byte[128 * 1024]; var carried = 0; long scanned = 0; long marker = -1;
        var scanLimit = Math.Min(stream.Length, 64L * 1024 * 1024);
        while (scanned < scanLimit)
        {
            var read = stream.Read(buffer, carried, (int)Math.Min(buffer.Length - carried, scanLimit - scanned));
            if (read == 0) break;
            var total = carried + read;
            var found = buffer.AsSpan(0, total).IndexOf(BundleSignature);
            if (found >= 0) { marker = scanned - carried + found; break; }
            scanned += read;
            // Retain signature-length overlap when the marker straddles two reads.
            carried = Math.Min(BundleSignature.Length - 1, total);
            Buffer.BlockCopy(buffer, total - carried, buffer, 0, carried);
        }
        if (marker < 8) throw new InvalidDataException("The executable is not a .NET single-file apphost with an embedded runtime.");
        stream.Position = marker - 8; var pointer = new byte[8]; stream.ReadExactly(pointer);
        var header = BitConverter.ToInt64(pointer);
        if (header <= 0 || header > stream.Length - 24) throw new InvalidDataException("The executable has no valid single-file bundle manifest.");
        stream.Position = header; using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var major = reader.ReadUInt32(); var minor = reader.ReadUInt32(); var count = reader.ReadInt32();
        if ((major is not (2 or 6)) || minor != 0 || count is < 1 or > 50000) throw new InvalidDataException("Unsupported .NET single-file bundle manifest.");
        string ReadName()
        {
            var length = reader.Read7BitEncodedInt();
            if (length is < 1 or > 32768 || length > stream.Length - stream.Position) throw new InvalidDataException("Invalid bundle entry name.");
            return Encoding.UTF8.GetString(reader.ReadBytes(length));
        }
        _ = ReadName(); _ = reader.ReadInt64(); _ = reader.ReadInt64();
        var configurationOffset = reader.ReadInt64(); var configurationSize = reader.ReadInt64(); _ = reader.ReadUInt64();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < count; i++)
        {
            var offset = reader.ReadInt64(); var size = reader.ReadInt64(); var compressed = major >= 6 ? reader.ReadInt64() : 0;
            _ = reader.ReadByte(); var name = ReadName();
            if (offset < 0 || size < 0 || compressed < 0 || offset > header || (compressed > 0 ? compressed : size) > header - offset || !names.Add(name))
                throw new InvalidDataException("Invalid single-file bundle entry.");
        }
        if (!names.Contains("System.Private.CoreLib.dll") || (!names.Contains("coreclr.dll") && !names.Contains("libcoreclr.so") && !names.Contains("libcoreclr.dylib") && !(isWindows ? HasEmbeddedRuntimeExport(stream) : NativeRuntimeExports.ContainsRuntimeContract(stream))) || configurationSize is < 1 or > 4 * 1024 * 1024 ||
            configurationOffset < 0 || configurationOffset > header || configurationSize > header - configurationOffset)
            throw new InvalidDataException("The executable omits its .NET runtime. Publish with --self-contained true and IncludeNativeLibrariesForSelfExtract=true.");
        stream.Position = configurationOffset; var json = new byte[(int)configurationSize]; stream.ReadExactly(json);
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("runtimeOptions", out var runtime) || !runtime.TryGetProperty("includedFrameworks", out _) || runtime.TryGetProperty("framework", out _) || runtime.TryGetProperty("frameworks", out _))
            throw new InvalidDataException("The executable still requires an installed .NET framework.");
    }

    private static bool HasEmbeddedRuntimeExport(Stream stream)
    {
        // Newer .NET Windows single-file hosts can statically include CoreCLR instead of a coreclr.dll bundle entry.
        stream.Position = 0; using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        var directory = pe.PEHeaders.PEHeader?.ExportTableDirectory;
        if (directory is null || directory.Value.Size < 40 || directory.Value.RelativeVirtualAddress <= 0) return false;
        var exports = pe.GetSectionData(directory.Value.RelativeVirtualAddress).GetReader(); exports.Offset = 24;
        var count = exports.ReadInt32(); _ = exports.ReadInt32(); var nameTable = exports.ReadInt32();
        if (count is < 1 or > 65536 || nameTable <= 0) return false;
        var names = pe.GetSectionData(nameTable).GetReader();
        for (var i = 0; i < count; i++)
        {
            var name = pe.GetSectionData(names.ReadInt32()).GetReader(); var text = new StringBuilder();
            for (var j = 0; j < 128; j++) { var character = name.ReadByte(); if (character == 0) break; text.Append((char)character); }
            if (text.ToString() is "DotNetRuntimeInfo" or "DotNetRuntimeContractDescriptor" or "coreclr_initialize") return true;
        }
        return false;
    }
}
