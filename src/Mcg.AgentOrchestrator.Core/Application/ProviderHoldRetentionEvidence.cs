namespace Mcg.AgentOrchestrator.Core;

using BindingKey = SubscriptionLimitEvidence.ProviderBindingKey;

internal sealed record ProviderHoldRetentionEvidence(ProviderHoldFactRow Row, ProviderHoldRetentionEvidence.Input InputState)
{
    internal static ProviderHoldRetentionEvidence Read(Goal goal, ProviderHoldRetentionEvidence? previous = null)
    {
        var row = ProviderHoldFactHoldLookup.Read(goal);
        return previous is not null && previous.Row.SameAs(row) ? previous : new(row, new(row.Facts));
    }

    internal sealed class Input
    {
        private readonly HashSet<BindingKey> _dispatches = [];
        private readonly HashSet<BindingKey> _scopedMarkers = [];
        private readonly HashSet<string> _legacyMarkers = new(StringComparer.OrdinalIgnoreCase);

        internal IReadOnlyCollection<string> Groups { get; }
        internal IReadOnlyCollection<ProviderHoldBinding> Exhaustions { get; }

        internal Input(ProviderHoldFacts facts)
        {
            Exhaustions = ProviderHoldFactExtractor.MergeBindings([facts]).ToArray();
            foreach (var dispatch in facts.Schedule.Dispatches)
            {
                _dispatches.Add(dispatch.Binding.ScopedKey);
                if (dispatch.Model is { } model)
                    _dispatches.Add((dispatch.Binding with { Model = model }).ScopedKey);
            }

            foreach (var note in facts.Schedule.Notes)
            {
                if (note.Scope is { } scope)
                    _scopedMarkers.Add(ProviderHoldBinding.Identity(note.BindingKey, scope, note.Model));
                else
                    _legacyMarkers.Add(note.BindingKey);
            }

            // Display keys can collide across identities. Legacy markers resolve
            // against evidence for all identities that share their display key.
            Groups = _dispatches.Concat(_scopedMarkers).Select(binding => binding.RenderedKey)
                .Concat(_legacyMarkers).Concat(Exhaustions.Select(binding => binding.Key))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        internal bool HasDispatch(BindingKey key) => _dispatches.Contains(key);
        internal bool HasMarker(BindingKey key) => _scopedMarkers.Contains(key) || _legacyMarkers.Contains(key.RenderedKey);
    }
}
