using SqlVitals.Engine.Alerts;

namespace SqlVitals.Engine.Tests.Alerts;

/// <summary>When a maintenance window runs (#296): once and weekly, over midnight, and when the clocks change.</summary>
public sealed class MaintenanceWindowTests
{
    // Berlin: clocks go forward at 02:00 on 29 March 2026, back at 03:00 on 25 October 2026.
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    private static MaintenanceWindow Weekly(string start, double hours, params DayOfWeek[] days) =>
        new(Guid.NewGuid(), "Patching", null, null, days, TimeSpan.Parse(start, System.Globalization.CultureInfo.InvariantCulture), TimeSpan.FromHours(hours));

    private static MaintenanceWindow Once(DateOnly date, string start, double hours) =>
        Weekly(start, hours) with { Date = date };

    private static DateTime Utc(string text) =>
        DateTime.Parse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);

    [Theory]
    [InlineData("2026-12-26T20:59:59", false)]   // Saturday 21:59:59 in Berlin
    [InlineData("2026-12-26T21:00:00", true)]    // 22:00
    [InlineData("2026-12-27T00:59:59", true)]    // Sunday 01:59:59: over midnight
    [InlineData("2026-12-27T01:00:00", false)]   // 02:00: its end isn't in it
    [InlineData("2026-12-27T21:30:00", false)]   // Sunday evening isn't one of its days
    public void AWeeklyWindow_RunsOverMidnight(string now, bool running) =>
        Assert.Equal(running ? Utc("2026-12-27T01:00:00") : null, Weekly("22:00", 4, DayOfWeek.Saturday).RunningUntil(Utc(now), Berlin));

    [Fact]
    public void AWindowOnce_RunsOnThatDayOnly_ThenHasNoNextStart()
    {
        var window = Once(new DateOnly(2026, 12, 24), "23:30", 1);

        Assert.Equal(Utc("2026-12-24T22:30"), window.NextStart(Utc("2026-12-20"), Berlin));
        Assert.Equal(Utc("2026-12-24T23:30"), window.RunningUntil(Utc("2026-12-24T23:15"), Berlin));
        Assert.Null(window.RunningUntil(Utc("2026-12-31T23:15"), Berlin));
        Assert.Null(window.NextStart(Utc("2026-12-25"), Berlin));
    }

    [Fact]
    public void AStartTheClocksSkip_IsTheSameMoment_AnHourLaterOnTheClock()
    {
        // 02:30 on 29 March doesn't exist: 01:30 UTC, which the clock calls 03:30.
        var window = Weekly("02:30", 1, DayOfWeek.Sunday);

        Assert.Equal(Utc("2026-03-29T01:30"), window.NextStart(Utc("2026-03-28T12:00"), Berlin));
        Assert.Equal(Utc("2026-03-29T02:30"), window.RunningUntil(Utc("2026-03-29T02:00"), Berlin));
        Assert.Null(window.RunningUntil(Utc("2026-03-29T01:00"), Berlin));
    }

    [Fact]
    public void AStartThatHappensTwice_IsTheFirst_AndOnlyOnce()
    {
        // 02:30 on 25 October happens at 00:30 and at 01:30 UTC.
        var window = Weekly("02:30", 0.5, DayOfWeek.Sunday);

        Assert.Equal(Utc("2026-10-25T00:30"), window.NextStart(Utc("2026-10-24T12:00"), Berlin));
        Assert.NotNull(window.RunningUntil(Utc("2026-10-25T00:45"), Berlin));
        Assert.Null(window.RunningUntil(Utc("2026-10-25T01:45"), Berlin));
    }

    [Theory]
    [InlineData("2026-03-28T23:00", "2026-03-29T03:00", DayOfWeek.Sunday)]    // 00:00 to 05:00 summer time
    [InlineData("2026-10-24T22:00", "2026-10-25T02:00", DayOfWeek.Sunday)]    // 00:00 to 03:00 winter time
    public void ItsLength_IsTimeThatPasses_WhateverTheClockSays(string start, string end, DayOfWeek day)
    {
        var window = Weekly("00:00", 4, day);

        Assert.Equal(Utc(end), window.RunningUntil(Utc(start), Berlin));
        Assert.Null(window.RunningUntil(Utc(end), Berlin));
    }

    [Fact]
    public void RunsThatFollowOn_AreOneToTheUser()
    {
        // Friday and Saturday, 24 hours each: on Friday it ends on Sunday.
        var window = Weekly("00:00", 24, DayOfWeek.Friday, DayOfWeek.Saturday);

        Assert.Equal(Utc("2026-12-26T23:00"), window.RunningUntil(Utc("2026-12-25T10:00"), Berlin));
        Assert.Null(window.RunningUntil(Utc("2026-12-26T23:00"), Berlin));
    }

    [Fact]
    public void ALongWindow_StillRunsDaysLater() =>
        Assert.Equal(Utc("2026-12-28T23:00"), Weekly("00:00", 96, DayOfWeek.Friday).RunningUntil(Utc("2026-12-28T22:00"), Berlin));

    [Fact]
    public void WhatCantBeSaved_SaysWhy_AndNeverRuns()
    {
        var good = Weekly("22:00", 4, DayOfWeek.Monday);

        Assert.Null(good.Problem);
        Assert.Contains("day", (good with { Days = [] }).Problem);
        Assert.Contains("server", (good with { ConnectionIds = [] }).Problem);
        Assert.Contains("time of day", (good with { Start = TimeSpan.FromDays(1) }).Problem);
        Assert.Contains("5 minutes", (good with { Length = TimeSpan.FromMinutes(4) }).Problem);
        Assert.Contains("7 days", (good with { Length = TimeSpan.FromDays(8) }).Problem);
        // Every run lasting until the next: it would never end. A gap anywhere in the week, and it does.
        Assert.Contains("never end", (good with { Days = MaintenanceWindow.Week, Length = TimeSpan.FromHours(24) }).Problem);
        Assert.Contains("never end", (good with { Length = TimeSpan.FromDays(7) }).Problem);
        Assert.Contains("never end", (good with { Days = [DayOfWeek.Monday, DayOfWeek.Thursday], Length = TimeSpan.FromDays(4) }).Problem);
        Assert.Null((good with { Days = [DayOfWeek.Monday, DayOfWeek.Thursday], Length = TimeSpan.FromDays(3) }).Problem);
        Assert.Null((good with { Days = MaintenanceWindow.Week, Length = TimeSpan.FromHours(23) }).Problem);
        Assert.Null((good with { Date = new DateOnly(2026, 12, 24), Days = [], Length = TimeSpan.FromDays(7) }).Problem);
        Assert.Null((good with { Length = TimeSpan.Zero }).RunningUntil(Utc("2026-12-21T21:00"), Berlin));
    }

    [Fact]
    public void Schedule_SaysTheDaysFromMonday()
    {
        using var _ = new Culture("en-GB");

        Assert.Equal("Mon, Sun 22:00 for 4 h", Weekly("22:00", 4, DayOfWeek.Sunday, DayOfWeek.Monday).Schedule());
        Assert.Equal("Every day 01:30 for 90 min", Weekly("01:30", 1.5, Enum.GetValues<DayOfWeek>()).Schedule());
        Assert.Equal("24 Dec 2026 08:00 for 2 days", Once(new DateOnly(2026, 12, 24), "08:00", 48).Schedule());
    }

    private sealed class Culture : IDisposable
    {
        private readonly System.Globalization.CultureInfo _was = System.Globalization.CultureInfo.CurrentCulture;

        public Culture(string name) => System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo(name);

        public void Dispose() => System.Globalization.CultureInfo.CurrentCulture = _was;
    }
}
