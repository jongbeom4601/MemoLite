namespace MemoLite.Core;

/// <summary>Groups memos by the local day they were created, for the calendar pane.</summary>
public static class MemoCalendar
{
    public const int CellCount = 42;

    /// <summary>Six Sunday-first weeks that contain the whole month.</summary>
    public static List<DateOnly> Cells(int year, int month)
    {
        var first = new DateOnly(year, month, 1);
        var start = first.AddDays(-(int)first.DayOfWeek);
        return Enumerable.Range(0, CellCount).Select(start.AddDays).ToList();
    }

    public static DateOnly CreatedOn(MemoRecord memo, TimeZoneInfo? zone = null) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(memo.CreatedUtc, DateTimeKind.Utc), zone ?? TimeZoneInfo.Local));

    public static Dictionary<DateOnly, int> CountByDay(IEnumerable<MemoRecord> memos, TimeZoneInfo? zone = null) =>
        memos.Where(memo => !memo.IsDeleted).GroupBy(memo => CreatedOn(memo, zone)).ToDictionary(group => group.Key, group => group.Count());

    /// <summary>One day's memos, latest first.</summary>
    public static List<MemoRecord> OnDay(IEnumerable<MemoRecord> memos, DateOnly day, TimeZoneInfo? zone = null) =>
        memos.Where(memo => !memo.IsDeleted && CreatedOn(memo, zone) == day).OrderByDescending(memo => memo.CreatedUtc).ToList();
}
