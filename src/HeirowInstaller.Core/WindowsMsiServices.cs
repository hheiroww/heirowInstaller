using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace HeirowInstaller.Core;

internal static class WindowsMsiServices
{
    private const uint Machine = 4; // MSIINSTALLCONTEXT_MACHINE
    private const int InstalledLocally = 3; // INSTALLSTATE_LOCAL
    private const int OwnProcess = 0x10;
    private const int StopOnInstallOrUninstall = 0x02 | 0x20;
    private const uint NoMoreItems = 259;

    // A ServiceControl row alone can control a service owned by another product.
    // Require the same component to install the service and own its key file.
    private const string ServiceQuery =
        "SELECT `ServiceInstall`.`Name`, `ServiceInstall`.`ServiceType`, `ServiceControl`.`Event`, `Component`.`ComponentId` " +
        "FROM `ServiceInstall`, `ServiceControl`, `Component`, `File` " +
        "WHERE `ServiceInstall`.`Component_` = `ServiceControl`.`Component_` " +
        "  AND `ServiceInstall`.`Name` = `ServiceControl`.`Name` " +
        "  AND `ServiceInstall`.`Component_` = `Component`.`Component` " +
        "  AND `Component`.`KeyPath` = `File`.`File` " +
        "  AND `File`.`Component_` = `Component`.`Component`";

    internal static IReadOnlyList<(string Name, string Executable)> Discover(string productCode, string installDirectory)
    {
        if (!OperatingSystem.IsWindows() || !Guid.TryParse(productCode, out var id) || id == Guid.Empty ||
            string.IsNullOrWhiteSpace(installDirectory) || !Path.IsPathFullyQualified(installDirectory)) return [];

        uint database = 0, view = 0;
        try
        {
            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
            if (directory.StartsWith(@"\\", StringComparison.Ordinal) || Path.GetDirectoryName(directory) is null ||
                RunningApplicationTarget.IsSystemPath(directory) || !Directory.Exists(directory)) return [];
            PackageSafety.EnsureNoReparsePoints(directory);
            if (new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                        Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.UserProfile }
                .Any(folder => directory.Equals(Environment.GetFolderPath(folder), StringComparison.OrdinalIgnoreCase))) return [];

            var product = id.ToString("B").ToUpperInvariant();
            if (ProductProperty(product, "State") != "5") return [];
            var cache = ProductProperty(product, "LocalPackage");
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (string.IsNullOrEmpty(cache) || windows.Length == 0 || !cache.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetDirectoryName(cache), Path.Combine(windows, "Installer"), StringComparison.OrdinalIgnoreCase)) return [];
            PackageSafety.EnsureNoReparsePoints(cache);
            if (!Guid.TryParse(WindowsIntegration.GetMsiProperty(cache, "ProductCode"), out var cachedId) || cachedId != id ||
                MsiOpenDatabaseW(cache, IntPtr.Zero, out database) != 0 ||
                MsiDatabaseOpenViewW(database, ServiceQuery, out view) != 0 || MsiViewExecute(view, 0) != 0) return [];

            var services = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            for (var count = 0; ; count++)
            {
                var status = MsiViewFetch(view, out var row);
                if (status == NoMoreItems) break;
                if (status != 0) return [];
                try
                {
                    if (count >= 256) return [];
                    var name = Field(row, 1);
                    if (string.IsNullOrWhiteSpace(name) || name.Trim() != name ||
                        name.IndexOfAny(['[', ']', '/', '\\']) >= 0 || name.Any(char.IsControl)) continue;
                    if (!services.TryAdd(name, null))
                    {
                        services[name] = null; // Duplicate names are ambiguous even across components.
                        continue;
                    }
                    var events = MsiRecordGetInteger(row, 3);
                    if (MsiRecordGetInteger(row, 2) != OwnProcess || events < 0 || (events & StopOnInstallOrUninstall) == 0 ||
                        !Guid.TryParse(Field(row, 4), out var component) || component == Guid.Empty) continue;
                    services[name] = ResolveKeyFile(product, component, directory);
                }
                finally { MsiCloseHandle(row); }
            }
            return services.Where(entry => entry.Value is not null).Select(entry => (entry.Key, entry.Value!)).ToArray();
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or
            Win32Exception or InvalidDataException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
        {
            return [];
        }
        finally
        {
            if (view != 0) MsiCloseHandle(view);
            if (database != 0) MsiCloseHandle(database);
        }
    }

    private static string? ResolveKeyFile(string product, Guid component, string directory)
    {
        var path = new StringBuilder(32768);
        uint length = (uint)path.Capacity;
        if (MsiGetComponentPathExW(product, component.ToString("B").ToUpperInvariant(), null, Machine, path, ref length) != InstalledLocally)
            return null;
        var file = path.ToString();
        if (!file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !RunningApplicationTarget.IsWithin(file, directory)) return null;
        var resolved = PackageSafety.UnderRoot(directory, Path.GetRelativePath(directory, file));
        return resolved.Equals(file, StringComparison.OrdinalIgnoreCase) && File.Exists(resolved) ? resolved : null;
    }

    private static string? ProductProperty(string product, string property)
    {
        var value = new StringBuilder(32768);
        uint length = (uint)value.Capacity;
        return MsiGetProductInfoExW(product, null, Machine, property, value, ref length) == 0 ? value.ToString() : null;
    }

    private static string? Field(uint row, uint column)
    {
        var value = new StringBuilder(257);
        uint length = (uint)value.Capacity;
        return MsiRecordGetStringW(row, column, value, ref length) == 0 ? value.ToString() : null;
    }

    [DllImport("msi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint MsiGetProductInfoExW(string product, string? sid, uint context, string property, StringBuilder value, ref uint length);
    [DllImport("msi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MsiGetComponentPathExW(string product, string component, string? sid, uint context, StringBuilder path, ref uint length);
    [DllImport("msi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint MsiOpenDatabaseW(string path, IntPtr persist, out uint database);
    [DllImport("msi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint MsiDatabaseOpenViewW(uint database, string query, out uint view);
    [DllImport("msi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint MsiRecordGetStringW(uint row, uint column, StringBuilder value, ref uint length);
    [DllImport("msi.dll")] private static extern int MsiRecordGetInteger(uint row, uint column);
    [DllImport("msi.dll")] private static extern uint MsiViewExecute(uint view, uint row);
    [DllImport("msi.dll")] private static extern uint MsiViewFetch(uint view, out uint row);
    [DllImport("msi.dll")] private static extern uint MsiCloseHandle(uint handle);
}
