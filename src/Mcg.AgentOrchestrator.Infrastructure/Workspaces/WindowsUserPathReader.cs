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
            if (environment is null) return UserPathReading.Available(string.Empty);

            var value = environment.GetValue("PATH", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value is null) return UserPathReading.Available(string.Empty);
            if (value is not string path) return UserPathReading.Unavailable("user-path-invalid-value");

            return environment.GetValueKind("PATH") switch
            {
                RegistryValueKind.String => UserPathReading.Available(path, UserPathValueKind.String),
                RegistryValueKind.ExpandString => UserPathReading.Available(path, UserPathValueKind.ExpandString),
                _ => UserPathReading.Unavailable("user-path-invalid-value")
            };
        }
        catch (Exception exception)
        {
            return UserPathReading.Unavailable($"user-path-error:{exception.GetType().Name}");
        }
    }
}
