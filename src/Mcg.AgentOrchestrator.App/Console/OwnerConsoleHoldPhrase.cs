using System.Text.RegularExpressions;
using Mcg.AgentOrchestrator.App.Orchestration;
using Mcg.AgentOrchestrator.Core.Conductor;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal static class OwnerConsoleHoldPhrase
{
    private static readonly IReadOnlyDictionary<string, string> Typed =
        ConductorHoldKindDescriptor.All.Where(item => item.Phrase is not null)
            .ToDictionary(item => item.Kind, item => item.Phrase!, StringComparer.Ordinal);

    internal static string For(string kind, int? queuePosition = null) =>
        TryKnown(kind, queuePosition, includeUnowned: true) ?? Plain(Slug(kind));

    internal static string? TryKnown(string kind, int? queuePosition = null, bool includeUnowned = false)
    {
        var slug = Slug(kind);
        if (Typed.TryGetValue(slug, out var phrase)) return phrase;
        if (kind.StartsWith("untyped/", StringComparison.Ordinal) &&
            Enum.TryParse<ConductorHoldOwner>(slug, out var owner) && Enum.IsDefined(owner) &&
            (includeUnowned || owner != ConductorHoldOwner.None))
            return ForOwner(owner, queuePosition);
        return null;
    }

    private static string Slug(string kind) => kind[(kind.LastIndexOf('/') + 1)..];

    internal static string ForOwner(ConductorHoldOwner owner, int? queuePosition = null) => owner switch
    {
        ConductorHoldOwner.AcceptanceQueue => "waiting for gate" +
            (queuePosition is null ? "" : $" ({Ordinal(queuePosition.Value)} in queue)"),
        ConductorHoldOwner.BackgroundAttempt => "focused tests running",
        ConductorHoldOwner.WorkerCapacity => "waiting for a free worker",
        ConductorHoldOwner.BuildCapacity => "waiting for build capacity",
        ConductorHoldOwner.DurableOutbox => "waiting for spec refinement",
        _ => Plain(owner.ToString())
    };

    internal static string Ordinal(int position) => position + (position % 100 is 11 or 12 or 13 ? "th" :
        (position % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" });

    private static string Plain(string slug) => Regex.Replace(slug.Replace('-', ' '), @"(?<=[a-z0-9])(?=[A-Z])", " ")
        .ToLowerInvariant();
}
