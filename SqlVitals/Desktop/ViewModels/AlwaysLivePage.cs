namespace SqlVitals.Desktop.ViewModels;

/// <summary>A page set to always show live data (#257), as Settings → Cache lists it.</summary>
/// <param name="Tag">The page's tag in the sidebar.</param>
/// <param name="Name">What the sidebar calls it: "Index Health".</param>
public sealed record AlwaysLivePage(string Tag, string Name);
