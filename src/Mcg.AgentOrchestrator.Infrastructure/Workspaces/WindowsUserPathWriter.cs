using Microsoft.Win32;

namespace Mcg.AgentOrchestrator.Infrastructure;

internal sealed class WindowsUserPathWriter : IUserPathWriter
{
    public UserPathWriteResult Write(string value, UserPathValueKind kind)
    {
        if (!OperatingSystem.IsWindows()) return new(false, "unsupported-platform");
        try
        {
            using var environment = Registry.CurrentUser.OpenSubKey("Environment", writable: true);
            if (environment is null) return new(false, "user-environment-key-missing");

            var registryKind = kind switch
            {
                UserPathValueKind.String => RegistryValueKind.String,
                UserPathValueKind.ExpandString => RegistryValueKind.ExpandString,
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
            environment.SetValue("PATH", value, registryKind);
            return new(true, null);
        }
        catch (Exception exception)
        {
            return new(false, $"user-path-write-error:{exception.GetType().Name}");
        }
    }
}
