using System.Globalization;
using SqlVitals.Engine.Scripting;

namespace SqlVitals.Engine.Tracing;

/// <summary>A parameter of a captured call (#308), as the trace has it.</summary>
/// <param name="Name"><c>@CustId</c>; null when the call passed it by position.</param>
/// <param name="Text">The value as T-SQL writes it, <c>8812</c> or <c>N'O''Brien'</c>; or, when it isn't
/// a value, the expression as written, <c>@CustId</c>.</param>
/// <param name="IsValue">False when the trace has only what was written, not what it held.</param>
/// <param name="IsOutput">Passed as OUTPUT.</param>
public sealed record CallParameter(string? Name, string Text, bool IsValue, bool IsOutput = false)
{
    /// <summary><c>@CustId=8812</c>, or <c>@Id=@CustId (variable)</c>: a name is never shown as if it were a value.</summary>
    public override string ToString() =>
        (Name is null ? "" : Name + "=") + Text + (IsValue ? "" : " (variable)") + (IsOutput ? " OUTPUT" : "");
}

/// <summary>A procedure a captured text calls, and what it passes.</summary>
/// <param name="Procedure"><c>dbo.usp_GetOrders</c>, without brackets; null when it is named by a variable.</param>
public sealed record ProcedureCall(string? Procedure, IReadOnlyList<CallParameter> Parameters);

/// <summary>
/// What a captured statement says (#308), read by <see cref="CallTextReader"/>: the procedures it
/// calls with their values, or the query it runs with its own.
/// </summary>
/// <param name="Query">The SQL sent as text; for <c>sp_executesql</c>, the query inside it. Null for a
/// procedure called directly, and for a prepared statement run by its handle.</param>
/// <param name="Values">The query's parameters.</param>
/// <param name="Calls">The procedures it calls, in the order written; not those in dynamic SQL it builds.</param>
/// <param name="IsOneCall">It does nothing but call one procedure, so its cost is that call's.</param>
/// <param name="Handle">A prepared statement run by its handle (<c>sp_execute</c>): the trace doesn't have its text.</param>
/// <param name="RunsEveryCall">Each of its calls runs, once and in this order: none is in an IF, a loop or a TRY.</param>
public sealed record CallText(
    string?                       Query,
    IReadOnlyList<CallParameter>  Values,
    IReadOnlyList<ProcedureCall>  Calls,
    bool                          IsOneCall,
    string?                       Handle = null,
    bool                          RunsEveryCall = false)
{
    /// <summary>Longest parameter list a grid cell is given; the drawer lists every value whole.</summary>
    public const int MaxLineLength = SqlPreview.MaxLineLength;

    /// <summary>The parameters to list in the drawer: the one call's, or the query's.</summary>
    public IReadOnlyList<CallParameter> Parameters => IsOneCall ? Calls[0].Parameters : Values;

    /// <summary>The Parameters / SQL column: the call's parameters, or the query on one line, then its values.</summary>
    public string Line
    {
        get
        {
            if (IsOneCall)
                return List(Calls[0].Parameters);
            var sql = Handle is null ? SqlPreview.Line(Query) : string.Create(CultureInfo.InvariantCulture, $"(prepared statement {Handle})");
            return Values.Count == 0 ? sql : $"{sql} · {List(Values)}";
        }
    }

    // Line breaks inside a value become spaces: a row stays one line high.
    private static string List(IReadOnlyList<CallParameter> parameters)
    {
        var line = string.Join(", ", parameters).ReplaceLineEndings(" ");
        return line.Length <= MaxLineLength ? line : string.Concat(line.AsSpan(0, MaxLineLength), "…");
    }
}
