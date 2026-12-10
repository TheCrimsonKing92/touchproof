namespace Mcg.AgentOrchestrator.Infrastructure;

internal static class AcceptanceSettlementFile
{
    private const int MaxAttempts = 8;

    internal static string ReadAllText(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
            catch (IOException ex) when (attempt < MaxAttempts && IsSharingViolation(ex))
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(10 * attempt));
            }
            catch (IOException ex) when (attempt == MaxAttempts && IsSharingViolation(ex))
            {
                throw CreateDiagnosedFailure(path, ex);
            }
        }
    }

    private static bool IsSharingViolation(IOException failure) => (failure.HResult & 0xFFFF) is 32 or 33;

    private static IOException CreateDiagnosedFailure(string path, IOException failure)
    {
        var holderDescription = "holder is unknown";
        try
        {
            var attribution = LockAttribution.Attribute(path, phase: "acceptance-settlement-read", operation: "read");
            if (attribution.Holders.Count > 0)
            {
                var holders = attribution.Holders.Select(holder =>
                {
                    var pid = holder.ProcessId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
                    var name = string.IsNullOrWhiteSpace(holder.ProcessName) ? "unknown" : holder.ProcessName;
                    return $"pid={pid} name={name}";
                });
                holderDescription = $"holders: {string.Join(", ", holders)}";
            }
        }
        catch (Exception)
        {
            // Preserve the read failure if holder attribution cannot complete.
        }

        return new IOException(
            $"Acceptance settlement file read failed after {MaxAttempts} attempts with a sharing violation at '{path}'; {holderDescription}.",
            failure)
        {
            HResult = failure.HResult,
        };
    }
}
