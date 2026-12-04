using System.Reflection;
using System.Security;
using System.Security.Cryptography;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

namespace Mcg.AgentOrchestrator.App.Orchestration;

internal sealed record AcceptanceVerifierAssemblyIdentity(
    AcceptanceVerifierAssemblyEntry App,
    AcceptanceVerifierAssemblyEntry Infrastructure)
{
    private const string Unknown = "unknown";

    internal static AcceptanceVerifierAssemblyIdentity CaptureExecuting() => Capture(
        typeof(ConductorParallelAcceptanceAttemptCoordinator).Assembly,
        typeof(GoalAcceptanceVerifier).Assembly);

    internal static AcceptanceVerifierAssemblyIdentity Capture(Assembly app, Assembly infrastructure) =>
        new(CaptureEntry(app), CaptureEntry(infrastructure));

    internal FindingEvidenceVerifierIdentity ToReceiptIdentity() => new(CopyEntry(App), CopyEntry(Infrastructure));

    private static FindingEvidenceVerifierAssembly CopyEntry(AcceptanceVerifierAssemblyEntry entry) =>
        new(entry.InformationalVersion, entry.Sha256, entry.InformationalVersionReason, entry.Sha256Reason);

    private static AcceptanceVerifierAssemblyEntry CaptureEntry(Assembly assembly)
    {
        var (version, versionReason) = ReadInformationalVersion(assembly);
        var (hash, hashReason) = ReadSha256(() => assembly.Location);
        return new(version, hash, versionReason, hashReason);
    }

    private static (string Value, string? Reason) ReadInformationalVersion(Assembly assembly)
    {
        try
        {
            var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return string.IsNullOrWhiteSpace(version)
                ? (Unknown, "Assembly informational version attribute is missing or empty.")
                : (version, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException
            or NotSupportedException or BadImageFormatException or TypeLoadException
            or CustomAttributeFormatException or AmbiguousMatchException)
        {
            return (Unknown, $"Assembly informational version could not be read ({ex.GetType().Name}).");
        }
    }

    internal static (string Value, string? Reason) ReadSha256(Func<string> getLocation)
    {
        try
        {
            var location = getLocation();
            if (string.IsNullOrWhiteSpace(location))
                return (Unknown, "Loaded assembly location is empty.");

            using var stream = new FileStream(location, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return (Convert.ToHexStringLower(SHA256.HashData(stream)), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException
            or NotSupportedException or ArgumentException or CryptographicException)
        {
            return (Unknown, $"Loaded assembly file could not be hashed ({ex.GetType().Name}).");
        }
    }
}

internal sealed record AcceptanceVerifierAssemblyEntry(
    string InformationalVersion,
    string Sha256,
    string? InformationalVersionReason,
    string? Sha256Reason);
