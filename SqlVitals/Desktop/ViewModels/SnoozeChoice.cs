namespace SqlVitals.Desktop.ViewModels;

/// <summary>One choice of an alert's snooze menu (#296); null among them is a separator.</summary>
/// <param name="Choose">What it does; null for one that opens <paramref name="More"/> or can't be chosen.</param>
/// <param name="More">The choices under it.</param>
public sealed record SnoozeChoice(string Header, string? ToolTip, Action? Choose, IReadOnlyList<SnoozeChoice>? More = null)
{
    public bool IsEnabled => Choose is not null || More is not null;
}
