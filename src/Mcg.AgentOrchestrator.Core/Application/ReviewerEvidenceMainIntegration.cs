namespace Mcg.AgentOrchestrator.Core;

public static class ReviewerEvidenceMainIntegration
{
    private static Func<string, string, string, string, bool>? _isMainIntegration;

    public static void Register(Func<string, string, string, string, bool> isMainIntegration)
    {
        ArgumentNullException.ThrowIfNull(isMainIntegration);
        if (Interlocked.CompareExchange(ref _isMainIntegration, isMainIntegration, null) is not null)
            throw new InvalidOperationException("Reviewer evidence main integration is already registered.");
    }

    internal static Func<string, string, bool> Bind(TaskDispatchRecord dispatch, Func<string, string, bool>? perCall = null)
    {
        var registered = _isMainIntegration;
        return (expected, reviewed) =>
        {
            try
            {
                return perCall is not null ? perCall(expected, reviewed) :
                    dispatch.ReviewerIntegrationBranch is { } integrationBranch &&
                    registered?.Invoke(dispatch.WorkingDirectory, expected, reviewed, integrationBranch) == true;
            }
            catch (Exception)
            {
                return false;
            }
        };
    }
}
