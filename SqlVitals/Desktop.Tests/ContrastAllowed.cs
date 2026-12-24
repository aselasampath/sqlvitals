namespace SqlVitals.Desktop.Tests;

/// <summary>The texts <see cref="ContrastProbe"/> lets stay below the minimum, each with the reason.</summary>
internal static class ContrastAllowed
{
    /// <param name="Picture">Where it is, as the picture's name starts; empty for any. Every such picture must still need the entry.</param>
    internal sealed record Allowed(string Section, string Picture, Func<ContrastProbe.Reading, bool> Is, string Why);

    // ── PR 3 of #320 (control templates) ─────────────────────────────────
    // Only its templates fix these. EMPTY THIS SECTION once it is merged.
    private static readonly string[] Toggles = ["BtnPause", "BtnAutoScroll", "BtnTrace", "BtnAutoRefresh"];
    private static readonly Allowed[] UntilPr3 =
    [
        new("PR3", "", r => r.In.Contains("ComboBox"), "Windows' own light box, with the theme's text"),
        new("PR3", "", r => r.In.Contains("TabItem"), "Windows' own light tab header"),
        new("PR3", "", r => Toggles.Any(name => r.In.Contains("ToggleButton:" + name)), "Windows' own light button once it is on"),
        new("PR3", "", r => r.In.Contains("DataGridColumnHeader"), "the header's background is drawn twice"),
        new("PR3", "", r => r.In.Contains("DataGridCell selected"), "Windows' own light selected cell"),
    ];

    private static readonly Allowed[] ForGood =
    [
        new("switcher", "quick-switcher/", r => r.Text == "a filter", "the page under the switcher, dimmed on purpose while it is open"),
        new("switcher", "quick-switcher/3-unavailable", r => r.Text is "Agent" or "Jobs", "a page this server doesn't have: it can't be opened, so it is faint as a disabled control is"),
    ];

    public static Allowed? Entry(ContrastProbe.Reading reading) =>
        UntilPr3.Concat(ForGood).FirstOrDefault(a => reading.Picture.StartsWith(a.Picture, StringComparison.Ordinal) && a.Is(reading));

    /// <summary>The entries of this picture that no text in it needs any more.</summary>
    public static IEnumerable<string> Stale(string picture, IReadOnlyList<ContrastProbe.Reading> readings) =>
        ForGood.Where(a => picture.StartsWith(a.Picture, StringComparison.Ordinal) && !readings.Any(r => r.IsBelow && a.Is(r))).Select(a => $"{a.Picture}: {a.Why}");
}
