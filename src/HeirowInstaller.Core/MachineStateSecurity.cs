using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace HeirowInstaller.Core;

/// <summary>Fail-closed ownership and ACL checks for receipts, original backups, and source media consumed by elevated maintenance.</summary>
[SupportedOSPlatform("windows")]
public static class MachineStateSecurity
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier SystemAccount = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);
    private const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private const FileSystemRights MutationRights = FileSystemRights.WriteData | FileSystemRights.AppendData |
        FileSystemRights.WriteExtendedAttributes | FileSystemRights.WriteAttributes | FileSystemRights.Delete |
        FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
    private const FileSystemRights NamespaceMutationRights = FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    /// <summary>Evaluates a descriptor without changing it. A null DACL, user owner, or write grant to any other identity fails.</summary>
    public static bool HasTrustedOwnershipAndPermissions(FileSystemSecurity security, bool requireProtectedDacl = true)
    {
        var raw = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (!IsPrivileged(raw.Owner) || raw.DiscretionaryAcl is null || (requireProtectedDacl && !security.AreAccessRulesProtected)) return false;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && !IsPrivileged((SecurityIdentifier)rule.IdentityReference) &&
                (((int)rule.FileSystemRights & ((int)MutationRights | 0x50000000)) != 0)) return false;
        return true;
    }

    /// <summary>Read-only validation. Missing state is not created; unsafe existing state is never repaired automatically.</summary>
    public static void ValidateExistingRoot(string path) { using var lease = Acquire(path, create: false); }

    /// <summary>Never bootstrap machine state as a side effect of a failed worker handshake.</summary>
    public static void RecordWorkerFailure(Exception error)
    {
        var root = InstallerEngine.DefaultStateRoot("machine");
        using var lease = Acquire(root, create: false);
        if (!lease.RootExists) return;
        EnsureTrustedMutationToken();
        var directory = Path.Combine(root, ".worker-errors");
        Directory.CreateDirectory(directory);
        using var guard = OpenMetadata(directory, FileShare.Read);
        if (!HasTrustedOwnershipAndPermissions(ReadDescriptor(guard, directory), requireProtectedDacl: false))
            throw Failure(directory, "the worker diagnostic directory is not protected");
        using var writer = new StreamWriter(new FileStream(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".log"),
            FileMode.CreateNew, FileAccess.Write, FileShare.None));
        writer.Write(error);
    }

    /// <summary>Validates one selected immutable package beneath a guarded shared namespace, without scanning unrelated packages.</summary>
    public static void ValidateProtectedTreeUnderRoot(string root, string directory)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        directory = Path.GetFullPath(directory);
        if (!directory.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw Failure(directory, "the selected package must stay beneath its protected shared root");
        using var lease = Acquire(root, create: false, validateContents: false);
        if (!lease.RootExists) throw Failure(root, "the shared namespace is missing");
        var current = root;
        foreach (var part in Path.GetRelativePath(root, directory).Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            if (!Directory.Exists(current) || !IsStateObjectProtected(current)) throw Failure(current, "a selected package directory has an untrusted owner or access policy");
        }
        ValidateContents(directory);
    }

    /// <summary>Read-only descriptor check for one state object. This does not replace guarding its containing namespace.</summary>
    public static bool IsStateObjectProtected(string path)
    {
        using var handle = OpenMetadata(path, FileShare.Read | FileShare.Write | FileShare.Delete);
        return HasTrustedOwnershipAndPermissions(ReadDescriptor(handle, path), requireProtectedDacl: false);
    }

    internal static StateLease Acquire(string path, bool create, bool validateContents = true)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.GetDirectoryName(path) is null) throw Failure(path, "a drive root cannot be installer state");
        var lease = new StateLease();
        try
        {
            var paths = new Stack<string>();
            var current = path;
            while (current is not null) { paths.Push(current); current = Path.GetDirectoryName(current); }
            var defaultRoot = Path.GetFullPath(InstallerEngine.DefaultStateRoot("machine"));
            var ownContainer = Path.GetDirectoryName(defaultRoot)!;
            while (paths.TryPop(out var node))
            {
                if (!Directory.Exists(node))
                {
                    if (File.Exists(node)) throw Failure(node, "a file blocks the state directory");
                    if (!create) return lease;
                    EnsureTrustedMutationToken();
                    if (!node.Equals(path, StringComparison.OrdinalIgnoreCase) &&
                        !(path.Equals(defaultRoot, StringComparison.OrdinalIgnoreCase) && node.Equals(ownContainer, StringComparison.OrdinalIgnoreCase)))
                        throw Failure(node, "the custom state parent must already exist with a secure administrator-owned ACL");
                    CreateProtectedDirectory(node);
                }
                var isRoot = node.Equals(path, StringComparison.OrdinalIgnoreCase);
                var isContainer = path.Equals(defaultRoot, StringComparison.OrdinalIgnoreCase) && node.Equals(ownContainer, StringComparison.OrdinalIgnoreCase);
                var handle = OpenMetadata(node, isRoot || isContainer ? FileShare.Read : FileShare.Read | FileShare.Write);
                lease.Add(handle);
                var descriptor = ReadDescriptor(handle, node);
                if (isContainer && HasInheritedProgramDataAccess(descriptor))
                {
                    // Older workers could create the parent and state with the ordinary
                    // ProgramData ACL. Users can add siblings but cannot replace a
                    // protected child. Never accept that ACL on any actual state.
                    if (create)
                    {
                        EnsureTrustedMutationToken();
                        using var checkedState = Acquire(path, create: false);
                        // Work on the exact guarded directory only. Do not propagate
                        // a replacement ACL into legacy files or unrelated siblings.
                        using var writable = OpenMetadata(node, FileShare.Read, writeDacl: true);
                        if (!HasInheritedProgramDataAccess(ReadDescriptor(writable, node)) ||
                            !SetKernelObjectSecurity(writable, 0x80000004, ProtectedDescriptor()))
                            throw Failure(node, "could not protect the legacy installer directory");
                        if (!HasTrustedOwnershipAndPermissions(ReadDescriptor(handle, node)))
                            throw Failure(node, "could not verify the protected installer directory");
                    }
                    continue;
                }
                if (isRoot)
                {
                    if (path.Equals(defaultRoot, StringComparison.OrdinalIgnoreCase) &&
                        HasInheritedProgramDataAccess(descriptor) && OnlyWorkerDiagnostics(node))
                    {
                        // No receipts or maintenance data exist. Discovery must remain
                        // read-only. Preserve the entire old tree outside the new root
                        // on first elevated use, without inheriting or trusting any bytes.
                        if (!create) return lease;
                        EnsureTrustedMutationToken();
                        handle.Dispose();
                        Directory.Move(node, Path.Combine(ownContainer, ".preserved-worker-errors-" + Guid.NewGuid().ToString("N")));
                        CreateProtectedDirectory(node);
                        handle = OpenMetadata(node, FileShare.Read);
                        lease.Add(handle);
                        descriptor = ReadDescriptor(handle, node);
                    }
                    if (!HasTrustedOwnershipAndPermissions(descriptor)) throw Failure(node, "state must have an administrator or SYSTEM owner, a protected DACL, and no other write access");
                    lease.RootExists = true;
                }
                else ValidateNamespace(node, descriptor);
            }
            if (create) EnsureTrustedMutationToken();
            var sharedParent = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SocketJack");
            if (create && path.Equals(sharedParent, StringComparison.OrdinalIgnoreCase))
            {
                var info = new DirectoryInfo(path);
                var security = info.GetAccessControl();
                security.AddAccessRule(new(Users, FileSystemRights.ReadAndExecute,
                    InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
                info.SetAccessControl(security);
            }
            if (validateContents) ValidateContents(path);
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    // Only the default installer container can be a legacy ProgramData child.
    // A user-created folder, custom write ACE or grant to delete children never qualifies.
    internal static bool HasInheritedProgramDataAccess(DirectorySecurity security)
    {
        var raw = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (!IsPrivileged(raw.Owner) || raw.DiscretionaryAcl is null || security.AreAccessRulesProtected) return false;
        var found = false;
        foreach (GenericAce ace in raw.DiscretionaryAcl)
        {
            if (ace is not CommonAce { AceQualifier: AceQualifier.AccessAllowed, IsInherited: true, IsCallback: false } rule) return false;
            if (IsPrivileged(rule.SecurityIdentifier) || (rule.AceFlags & AceFlags.InheritOnly) != 0) continue;
            var mutation = rule.AccessMask & ((int)MutationRights | 0x50000000);
            if (mutation == 0) continue;
            if (!rule.SecurityIdentifier.Equals(Users) || mutation != (int)FileSystemRights.Write ||
                rule.InheritanceFlags != InheritanceFlags.ContainerInherit) return false;
            found = true;
        }
        return found;
    }

    private static bool OnlyWorkerDiagnostics(string root)
    {
        foreach (var child in Directory.EnumerateFileSystemEntries(root))
        {
            if (Path.GetFileName(child) != ".worker-errors") return false;
            using var guard = OpenMetadata(child, FileShare.Read);
            if (!HasInheritedProgramDataAccess(ReadDescriptor(guard, child)) || !Directory.Exists(child)) return false;
            foreach (var file in Directory.EnumerateFileSystemEntries(child))
            {
                if (Path.GetExtension(file) != ".log" || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out _)) return false;
                using var log = OpenMetadata(file, FileShare.Read);
                if (!HasTrustedOwnershipAndPermissions(ReadDescriptor(log, file), requireProtectedDacl: false) || !File.Exists(file)) return false;
            }
        }
        return true;
    }

    private static void ValidateContents(string root)
    {
        foreach (var node in Directory.EnumerateFileSystemEntries(root))
        {
            // Never follow a child link, even while only inspecting metadata.
            if (!IsStateObjectProtected(node))
                throw Failure(node, "a cached state object has an untrusted owner or write ACL");
            if (Directory.Exists(node)) ValidateContents(node);
        }
    }

    private static void ValidateNamespace(string path, DirectorySecurity descriptor)
    {
        var raw = new RawSecurityDescriptor(descriptor.GetSecurityDescriptorBinaryForm(), 0);
        if ((!IsPrivileged(raw.Owner) && raw.Owner?.Value != TrustedInstaller) || raw.DiscretionaryAcl is null)
            throw Failure(path, "the state namespace has an untrusted owner or null DACL");
        var commonData = Path.TrimEndingDirectorySeparator(System.Environment.GetFolderPath(System.Environment.SpecialFolder.CommonApplicationData));
        var osAnchor = path.Equals(Path.GetPathRoot(path), StringComparison.OrdinalIgnoreCase) || path.Equals(commonData, StringComparison.OrdinalIgnoreCase);
        foreach (FileSystemAccessRule rule in descriptor.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0) continue;
            var sid = (SecurityIdentifier)rule.IdentityReference;
            if (IsPrivileged(sid) || sid.Value == TrustedInstaller) continue;
            // Windows' shared anchors permit new child creation. Protected state children cannot be replaced there.
            var denied = osAnchor ? (int)NamespaceMutationRights | 0x10000000 : (int)MutationRights | 0x50000000;
            if (((int)rule.FileSystemRights & denied) != 0) throw Failure(path, "an untrusted identity can alter the state namespace");
        }
    }

    private static void EnsureTrustedMutationToken()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) && !Equals(identity.User, SystemAccount))
            throw new UnauthorizedAccessException("Machine installer state can only be created or changed by an elevated administrator or SYSTEM.");
        // New descendants inherit the protected ACL and the token's default owner. A user SID would retain implicit WRITE_DAC even with a restrictive DACL.
        if (!IsPrivileged(identity.Owner)) throw new UnauthorizedAccessException("The elevated process must use Administrators or SYSTEM as its default object owner for machine installer state.");
    }

    private static byte[] ProtectedDescriptor()
    {
        var security = new DirectorySecurity();
        security.SetOwner(Administrators);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new(Administrators, FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new(SystemAccount, FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new(Users, FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize, inheritance, PropagationFlags.None, AccessControlType.Allow));
        return security.GetSecurityDescriptorBinaryForm();
    }

    private static void CreateProtectedDirectory(string path)
    {
        var bytes = ProtectedDescriptor();
        var pointer = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, pointer, bytes.Length);
            var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), SecurityDescriptor = pointer };
            if (!CreateDirectory(path, ref attributes))
            {
                var error = Marshal.GetLastWin32Error();
                if (error != 183) throw new Win32Exception(error, "Could not create protected machine installer state.");
                // A racing precreator is not trusted: Acquire immediately checks the actual object owner and ACL.
            }
        }
        finally { Marshal.FreeHGlobal(pointer); }
    }

    private static SafeFileHandle OpenMetadata(string path, FileShare share, bool writeDacl = false)
    {
        // Managed enumeration supports long paths even when the native apphost
        // has no longPathAware manifest. Keep the subsequent Win32 ACL check
        // on that same exact path instead of silently applying MAX_PATH.
        var full = Path.GetFullPath(path);
        var native = full.StartsWith(@"\\?\", StringComparison.Ordinal) ? full
            : full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
        var handle = CreateFile(native, writeDacl ? 0x00060080u : 0x00020080u, share, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw new Win32Exception(error, "Could not guard machine installer state metadata."); }
        return handle;
    }

    private static DirectorySecurity ReadDescriptor(SafeFileHandle handle, string path)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (((FileAttributes)info.Attributes & FileAttributes.ReparsePoint) != 0) throw Failure(path, "reparse points are forbidden in machine installer state");
        var error = GetSecurityInfo(handle, 1, 0x00000005, out _, out _, out _, out _, out var descriptor);
        if (error != 0) throw new Win32Exception((int)error, "Could not read machine installer state ACL.");
        try
        {
            var length = checked((int)GetSecurityDescriptorLength(descriptor));
            var binary = new byte[length]; Marshal.Copy(descriptor, binary, 0, length);
            var security = new DirectorySecurity(); security.SetSecurityDescriptorBinaryForm(binary, AccessControlSections.Owner | AccessControlSections.Access);
            return security;
        }
        finally { LocalFree(descriptor); }
    }

    private static bool IsPrivileged(SecurityIdentifier? sid) => sid is not null && (sid.Equals(Administrators) || sid.Equals(SystemAccount));
    private static UnauthorizedAccessException Failure(string path, string reason) => new($"Unsafe machine installer state at {path}: {reason}. Existing state was not changed. Use an administrator-managed state directory.");
    internal sealed class StateLease : IDisposable
    {
        private readonly List<SafeFileHandle> handles = [];
        public bool RootExists { get; internal set; }
        public void Add(SafeFileHandle handle) => handles.Add(handle);
        public void Dispose() { foreach (var handle in handles.AsEnumerable().Reverse()) handle.Dispose(); handles.Clear(); }
    }
    [StructLayout(LayoutKind.Sequential)] private struct SecurityAttributes { public int Length; public IntPtr SecurityDescriptor; [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle; }
    [StructLayout(LayoutKind.Sequential)] private struct FileInformation
    {
        public uint Attributes; public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CreateDirectory(string path, ref SecurityAttributes attributes);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr attributes, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
    [DllImport("advapi32.dll")] private static extern uint GetSecurityInfo(SafeFileHandle handle, uint objectType, uint information, out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
    [DllImport("advapi32.dll")] private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetKernelObjectSecurity(SafeFileHandle handle, uint information, byte[] descriptor);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr pointer);
}
