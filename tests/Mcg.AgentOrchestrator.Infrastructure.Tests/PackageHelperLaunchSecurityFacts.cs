using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

[SupportedOSPlatform("windows")]
internal static class PackageHelperLaunchSecurityFacts
{
    private const int TokenUser = 1;
    private const int TokenStatistics = 10;
    private const int TokenIntegrityLevel = 25;
    private const uint TokenQuery = 0x0008;
    private const int KernelObject = 6;
    private const uint OwnerGroupDacl = 0x07;
    private const uint Sacl = 0x08;
    private const uint Label = 0x10;

    internal static string ResolvePowerShellPath(string fileName, string? childPath)
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        // Match the bare-name CreateProcess search used by the launcher.
        string?[] directories =
        [
            Path.GetDirectoryName(Environment.ProcessPath),
            Environment.CurrentDirectory,
            Environment.SystemDirectory,
            Path.Combine(windows, "System"),
            windows,
        ];
        foreach (var directory in directories.Concat(childPath?.Split(';', StringSplitOptions.RemoveEmptyEntries) ?? []))
        {
            if (string.IsNullOrEmpty(directory)) continue;
            var candidate = Path.Combine(directory.Trim('"'), fileName);
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }

        throw new FileNotFoundException("Could not resolve the package helper PowerShell executable.", fileName);
    }

    internal static string Render(EventWaitHandle release, string eventName, string powerShellPath) =>
        "launchSecurityFacts " +
        Field("parentIntegrity", () => ReadTokenField(TokenIntegrityLevel, ReadSid)) + " " +
        Field("parentUser", () => ReadTokenField(TokenUser, ReadSid)) + " " +
        // TOKEN_STATISTICS starts with TokenId followed by AuthenticationId, both LUIDs.
        Field("parentLogonSession", () => ReadTokenField(TokenStatistics, data => $"0x{Marshal.ReadInt64(data, sizeof(long)):X16}")) + " " +
        Field("powershellPath", () => powerShellPath) + " " +
        Field("eventName", () => eventName) + " " +
        Field("eventOwner", () => release.GetAccessControl().GetOwner(typeof(SecurityIdentifier))?.Value
            ?? throw new InvalidOperationException("The release event has no owner SID.")) + " " +
        Field("eventSddl", () => ReadEventSddl(release.SafeWaitHandle));

    private static string Field(string name, Func<string> read)
    {
        string value;
        try { value = read(); }
        catch (Exception error) { value = $"unavailable({error.GetType().Name}: {error.Message})"; }
        return $"{name}={JsonSerializer.Serialize(value)}";
    }

    private static string ReadSid(IntPtr data) => new SecurityIdentifier(Marshal.ReadIntPtr(data)).Value;

    private static string ReadTokenField(int informationClass, Func<IntPtr, string> read)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        using (token)
        {
            GetTokenInformation(token, informationClass, IntPtr.Zero, 0, out var length);
            if (length == 0) throw new Win32Exception(Marshal.GetLastWin32Error());

            var data = Marshal.AllocHGlobal(length);
            try
            {
                if (!GetTokenInformation(token, informationClass, data, length, out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                return read(data);
            }
            finally { Marshal.FreeHGlobal(data); }
        }
    }

    private static string ReadEventSddl(SafeWaitHandle handle)
    {
        var status = GetSecurityInfo(handle, KernelObject, OwnerGroupDacl | Label,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var descriptor);
        if (status != 0) throw new Win32Exception(status);

        try
        {
            // The queried mandatory label is stored in the descriptor's SACL.
            if (!ConvertSecurityDescriptorToStringSecurityDescriptor(descriptor, 1, OwnerGroupDacl | Sacl, out var sddl, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            try
            {
                return Marshal.PtrToStringUni(sddl)
                    ?? throw new InvalidOperationException("The release event descriptor did not produce SDDL.");
            }
            finally { LocalFree(sddl); }
        }
        finally { LocalFree(descriptor); }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass,
        IntPtr data, int length, out int returnedLength);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int GetSecurityInfo(SafeWaitHandle handle, int objectType, uint information,
        IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr descriptor);

    [DllImport("advapi32.dll", EntryPoint = "ConvertSecurityDescriptorToStringSecurityDescriptorW", ExactSpelling = true, SetLastError = true)]
    private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptor(IntPtr descriptor, uint revision,
        uint information, out IntPtr sddl, IntPtr sddlLength);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr memory);
}
