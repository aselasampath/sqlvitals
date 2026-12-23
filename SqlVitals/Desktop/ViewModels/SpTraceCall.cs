using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using SqlVitals.Engine.Filtering;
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

    // What the grid's cells show, joined; built when a filter first asks, and again after a change.
    private string? _rowText;

    /// <summary>Every column's text, as the grid shows it.</summary>
    internal string RowText => _rowText ??= BuildRowText();

    /// <summary>Each of the words typed is in one of its columns, or in its whole statement.</summary>
    internal bool Matches(IReadOnlyList<string> terms)
    {
        foreach (var term in terms)
            if (!RowText.Contains(term, StringComparison.OrdinalIgnoreCase)
                && Event.Statement?.Contains(term, StringComparison.OrdinalIgnoreCase) != true)
                return false;
        return true;
    }

    // What the grid's bindings format with: an element's Language, en-US unless it is set, and not
    // the PC's own formats.
    private static readonly CultureInfo GridCulture = CultureInfo.GetCultureInfo("en-US");

    private string BuildRowText()
    {
        static string Cell(object? value, string? format = null) => RowFilter.CellText(value, format, GridCulture);
        return RowFilter.RowText(
        [
            Cell(Event.EventTime, "HH:mm:ss.fff"), Cell(Event.ProcedureText), Cell(Event.ParametersText),
            Cell(Event.DurationMs, "N0"), Cell(Event.CpuTimeMs, "N0"), Cell(Event.LogicalReads, "N0"), Cell(Event.PhysicalReads, "N0"),
            Cell(Event.Writes, "N0"), Cell(Event.RowsReturned, "N0"), Cell(Event.Result), Cell(CalledBy), Cell(Level),
            Cell(Event.DatabaseName), Cell(Event.SessionId), Cell(Event.LoginName), Cell(Event.ClientAppName), Cell(Event.ClientHostName), Cell(Event.EventName),
        ]);
    }

    /// <summary>The events it was made of.</summary>
    internal IReadOnlyList<SpTraceEvent> Sources => _call.Sources;

    /// <summary>The errors raised in it that nothing caught.</summary>
    internal IReadOnlyList<SpTraceEvent> Errors => _call.Errors;

    /// <summary>What its events say now; raised as one change of every property, when it is one.</summary>
    /// <returns>Whether it is.</returns>
    internal bool Update(TraceCall call)
    {
        var same = call.Nesting == _call.Nesting && call.Sources.Count == _call.Sources.Count
                   && call.Event.Result == _call.Event.Result && call.Event.ObjectName == _call.Event.ObjectName
                   && call.Event.ParametersText == _call.Event.ParametersText;
        _call = call;
        _rowText = null;
        if (!same)
            OnPropertyChanged(string.Empty);
        return !same;
    }
}
