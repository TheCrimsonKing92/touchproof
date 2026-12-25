namespace Mcg.AgentOrchestrator.App.Orchestration;

internal static class SoloHoldNextAction
{
    internal static (string Mechanism, string Owner, string NextAction) For(string reason, bool escalatedAttribution = false,
        bool focusedAttribution = false)
    {
        if (reason.Contains(SoloHoldReasons.DuplicateTestRow, StringComparison.Ordinal))
            return ("solo acceptance failure reproduction", "Developer", "route the Developer because the failure reproduced");

        if (new[] { SoloHoldReasons.EvidenceInvalid, SoloHoldReasons.CandidateNotIntroduced, SoloHoldReasons.CaptureUnavailable }
            .Any(head => reason == head || reason.StartsWith(head + ":", StringComparison.Ordinal)))
            return ("solo evidence validation", "operator", "inspect the solo failure evidence named in the hold");

        return reason switch
        {
            SoloHoldReasons.RepairPending when focusedAttribution =>
                ("solo baseline repair", "conductor",
                    "Run the failing tests once on the goal's merge base to decide between a candidate finding and a baseline repair."),
            SoloHoldReasons.RepairPending =>
                ("solo baseline repair", "conductor", "The background attempt must complete the repair or revision-bound check by the recorded deadline."),
            SoloHoldReasons.RepairEvidenceRequired when escalatedAttribution =>
                ("solo baseline repair", "operator",
                    "Run resolve-attribution <goal-prefix> <inherited|introduced|retired> --text-file <path> --evidence <reference>. " +
                    "Each listed finding needs its own resolution. Each run resolves the next open finding, and you can resolve them all in one sitting."),
            SoloHoldReasons.RepairEvidenceRequired =>
                ("solo baseline repair", "operator", "Resolve the evidence or ownership item named in the hold."),
            SoloHoldReasons.RepairOwnerActionRequired =>
                ("solo baseline repair", "repair owner", "Resolve the reproduced failure on this repair goal."),
            SoloHoldReasons.RepairValidated =>
                ("solo baseline repair", "conductor", "Run normal acceptance on the current candidate and validated baseline."),
            SoloHoldReasons.AwaitingConsumption =>
                ("solo evidence consumption", "conductor", "wait for the next tick"),
            SoloHoldReasons.RetryCap =>
                ("solo acceptance correction retry cap", "operator", "review the solo acceptance correction evidence"),
            AbortedDispatchStartRecovery.RepeatedReason =>
                ("retry admission failed twice in a row with the same failure text; the unstarted dispatch was discarded each time", "operator",
                 "read the failure text in the task note, then run adjudicate --goal <goal-prefix> <task-number> route --cause <cause> --text-file <note> --evidence <reference>"),
            SoloHoldReasons.CorrectionCeiling =>
                ("solo acceptance correction ceiling", "operator",
                 "run adjudicate --goal <goal-prefix> <task-number> reopen-regate --text-file <note> --evidence <reference> " +
                 "or acceptance-retry <goal-prefix> <reason> --confirm-acceptance-retry"),
            SoloHoldReasons.FreshGateUnavailable =>
                ("solo fresh gate admission", "operator", "resolve incomplete tasks or unavailable candidate identity, then re-gate"),
            SoloHoldReasons.CurrentIdentityUnavailable or SoloHoldReasons.WorkerStillRunning =>
                ("solo correction readiness", "conductor", "re-evaluate on the next tick"),
            SoloHoldReasons.ReceiptAbsent or SoloHoldReasons.RevisionMismatch =>
                ("solo attempt evidence recovery", "operator", "inspect the named attempt's results and re-gate the current candidate"),
            SoloHoldReasons.ReceiptAbsentInherited =>
                ("solo inherited failure", "operator", "review the baseline failure on main"),
            SoloHoldReasons.StartClaimedReconciliationRequired =>
                ("solo Developer start reconciliation", "operator", "confirm whether the claimed Developer start ran"),
            SoloHoldReasons.NoAttributedFailure or SoloHoldReasons.UnrepresentableFailingTests or
            SoloHoldReasons.CandidateMismatch or SoloHoldReasons.ClassifiedAcceptanceFailure or
            SoloHoldReasons.NoCommittedDeveloper or SoloHoldReasons.AlreadyRouted =>
                ("solo Developer route admission", "operator", "review the named evidence and route or re-gate manually"),
            SoloHoldReasons.GoalOrAttemptMismatch or SoloHoldReasons.ProofIdentityMismatch or
            SoloHoldReasons.BaselineUnavailable or SoloHoldReasons.CheckMismatch or
            SoloHoldReasons.AuthoritativeAttributionMismatch or SoloHoldReasons.TestBindingMismatch or
            SoloHoldReasons.BaselineCheckMismatch or SoloHoldReasons.BaselineResultMismatch or
            SoloHoldReasons.SourceAbsenceInvalid or SoloHoldReasons.BaselineApparatusOrUnknown or
            SoloHoldReasons.BaselineInheritedOrUncovered or SoloHoldReasons.BaselineGreenUncovered or
            SoloHoldReasons.DataCaseAmbiguous or SoloHoldReasons.CandidateRerunUnconfirmed or SoloHoldReasons.FailingTestsAbsent =>
                ("solo evidence validation", "operator", "inspect the solo failure evidence named in the hold"),
            _ => ("unmapped", "unmapped", "unmapped")
        };
    }
}
