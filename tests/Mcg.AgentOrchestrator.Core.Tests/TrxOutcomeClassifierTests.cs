using Mcg.AgentOrchestrator.Core;
using Xunit;

public sealed class TrxOutcomeClassifierTests
{
    [Theory]
    [InlineData("Failed", true, false, false)]
    [InlineData(" fAILED ", true, false, false)]
    [InlineData("Error", true, false, false)]
    [InlineData(" eRROR ", true, false, false)]
    [InlineData("Timeout", true, false, false)]
    [InlineData(" tIMEOUT ", true, false, false)]
    [InlineData("Aborted", true, false, false)]
    [InlineData(" aBORTED ", true, false, false)]
    [InlineData("NotRunnable", true, false, false)]
    [InlineData(" nOTrUNNABLE ", true, false, false)]
    [InlineData("Passed", false, true, false)]
    [InlineData(" pASSED ", false, true, false)]
    [InlineData("NotExecuted", false, false, true)]
    [InlineData(" nOTeXECUTED ", false, false, true)]
    [InlineData("Inconclusive", false, false, true)]
    [InlineData(" iNCONCLUSIVE ", false, false, true)]
    [InlineData("Pending", false, false, false)]
    [InlineData(" pENDING ", false, false, false)]
    [InlineData("", false, false, false)]
    [InlineData("   ", false, false, false)]
    [InlineData(null, false, false, false)]
    [InlineData("Skipped", false, false, false)]
    [InlineData("Unknown", false, false, false)]
    public void ClassifiesOutcome(string? outcome, bool fatal, bool passed, bool skipped)
    {
        Assert.Equal(fatal, TrxOutcomeClassifier.IsFatal(outcome));
        Assert.Equal(passed, TrxOutcomeClassifier.IsPassed(outcome));
        Assert.Equal(skipped, TrxOutcomeClassifier.IsSkipped(outcome));
    }

    [Theory]
    [InlineData("Failed", false)]
    [InlineData(" fAILED ", false)]
    [InlineData("Error", false)]
    [InlineData(" eRROR ", false)]
    [InlineData("Timeout", false)]
    [InlineData(" tIMEOUT ", false)]
    [InlineData("Aborted", false)]
    [InlineData(" aBORTED ", false)]
    [InlineData("NotRunnable", false)]
    [InlineData(" nOTrUNNABLE ", false)]
    [InlineData("Passed", false)]
    [InlineData(" pASSED ", false)]
    [InlineData("NotExecuted", true)]
    [InlineData(" nOTeXECUTED ", true)]
    [InlineData("Inconclusive", false)]
    [InlineData(" iNCONCLUSIVE ", false)]
    [InlineData("Pending", false)]
    [InlineData(" pENDING ", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    [InlineData("Skipped", true)]
    [InlineData("Unknown", false)]
    [InlineData(" sKIPPED ", true)]
    public void ClassifiesNotRun(string? outcome, bool notRun)
    {
        Assert.Equal(notRun, TrxOutcomeClassifier.IsNotRun(outcome));
    }
}
