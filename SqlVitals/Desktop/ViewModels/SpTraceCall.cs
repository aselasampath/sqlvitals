using CommunityToolkit.Mvvm.ComponentModel;
using SqlVitals.Engine.Models;
using SqlVitals.Engine.Tracing;

namespace SqlVitals.Desktop.ViewModels;

/// <summary>
/// A row of the calls grid: a captured call, and what called it (#238). Its caller, and the client's
/// event that has its figures and result (#308), can come in a poll after it, so the row changes in place.
/// </summary>
public sealed class SpTraceCall(TraceCall call) : ObservableObject
{
    private TraceCall _call = call;

    /// <summary>The call, as far as its events have come in.</summary>
    public SpTraceEvent Event => _call.Event;

    public CallNesting Nesting => _call.Nesting;

    /// <summary>The calling procedure, "(client)" or "(T-SQL)", or null while it isn't known.</summary>
    public string? CalledBy => Nesting.CalledBy;

    /// <summary>1 for the client's call, 2 for a procedure it called, and so on; null when not known.</summary>
    public int? Level => Nesting.Level;

    /// <summary>The events it was made of.</summary>
    internal IReadOnlyList<SpTraceEvent> Sources => _call.Sources;

    /// <summary>The errors raised in it that nothing caught.</summary>
    internal IReadOnlyList<SpTraceEvent> Errors => _call.Errors;

    /// <summary>What its events say now; raised as one change of every property, when it is one.</summary>
    internal void Update(TraceCall call)
    {
        var same = call.Nesting == _call.Nesting && call.Sources.Count == _call.Sources.Count
                   && call.Event.Result == _call.Event.Result && call.Event.ObjectName == _call.Event.ObjectName
                   && call.Event.ParametersText == _call.Event.ParametersText;
        _call = call;
        if (!same)
            OnPropertyChanged(string.Empty);
    }
}
