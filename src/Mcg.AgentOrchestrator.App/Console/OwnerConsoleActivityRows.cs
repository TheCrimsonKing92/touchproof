using System.Globalization;

namespace Mcg.AgentOrchestrator.App.OwnerConsole;

internal sealed record OwnerConsoleActivityRow(string Text, int? ItemIndex, OwnerConsoleActivityKey Key);

internal static class OwnerConsoleActivityRows
{
    internal static IReadOnlyList<OwnerConsoleActivityRow> Build(IReadOnlyList<OwnerConsoleActivityItem> items,
        string? filter = null, OwnerConsoleActivityView view = default)
    {
        if (OwnerConsoleActivityFilter.Normalize(filter) is { } normalized)
            return OwnerConsoleActivityFilter.Rows(items, normalized);
        var keys = OwnerConsoleActivityFollow.Keys(items);
        var rows = new List<OwnerConsoleActivityRow>();
        DateOnly? previous = null;
        var multipleDays = false;
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (!view.AllEvents && OwnerConsoleActivityView.IsRoutine(item)) continue;
            var date = DateOnly.FromDateTime(item.Timestamp.ToLocalTime().DateTime);
            if (previous is { } previousDate && date != previousDate)
            {
                if (!multipleDays)
                {
                    rows.Insert(0, DayRow(previousDate));
                    multipleDays = true;
                }
                rows.Add(DayRow(date));
            }
            rows.Add(new(OwnerActivityLinePresentation.Line(item), index, keys[index]));
            previous = date;
        }
        return rows;
    }

    private static OwnerConsoleActivityRow DayRow(DateOnly date)
    {
        var text = Separator(date);
        return new(text, null, new(default, "day-separator", "", text, null, 0));
    }

    internal static string Separator(DateOnly date) =>
        "-- " + date.ToString("ddd yyyy-MM-dd", CultureInfo.InvariantCulture) + " --";
}
