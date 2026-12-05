using Microsoft.Win32;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class WindowsUserPathReader : IUserPathReader
{
    public UserPathReading Read()
    {
        if (!OperatingSystem.IsWindows()) return UserPathReading.Unavailable("unsupported-platform");
        try
        {
            // The user-scoped Environment API expands REG_EXPAND_SZ values.
            using var environment = Registry.CurrentUser.OpenSubKey("Environment", writable: false);
            var value = environment?.GetValue("PATH", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            return value switch
            {
                null => UserPathReading.Available(string.Empty),
                string path => UserPathReading.Available(path),
                _ => UserPathReading.Unavailable("user-path-invalid-value")
            };
        }
        catch (Exception exception)
        {
            return UserPathReading.Unavailable($"user-path-error:{exception.GetType().Name}");
        }
    }
}
