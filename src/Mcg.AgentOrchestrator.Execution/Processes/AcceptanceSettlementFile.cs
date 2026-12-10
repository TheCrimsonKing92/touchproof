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
            catch (IOException ex) when (attempt < MaxAttempts && (ex.HResult & 0xFFFF) is 32 or 33)
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(10 * attempt));
            }
        }
    }
}
