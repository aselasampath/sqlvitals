using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlVitals.Engine.Tracing;

/// <summary>
/// Reads the values out of a captured statement (#308), with ScriptDom. Extended Events has no field
/// for parameters: <c>rpc_completed</c> writes the call as T-SQL, <c>exec dbo.usp_X @Id=8812</c>, with
/// a <c>declare</c> before it for an output or a table-valued parameter; <c>sql_batch_completed</c>
/// has what the client sent.
/// <para>
/// A variable is replaced by its value only when the text itself says what that is: set once, to a
/// literal, outside any IF or loop; or passed in by <c>sp_executesql</c>, as EF Core and Dapper send
/// <c>EXEC dbo.usp_X @p0</c>. Any other stays as written, marked as not a value.
/// </para>
/// <para>Pure and static. A text it can't parse gives null, and is shown as captured.</para>
/// </summary>
public static class CallTextReader
{
    /// <summary>Longer than this isn't parsed: a bulk INSERT sent as text would hold up every poll.</summary>
    internal const int MaxTextLength = 128 * 1024;

    /// <summary>What a statement calls and with what; null when it is empty, too long or can't be parsed.</summary>
    public static CallText? Read(string? statement)
    {
        if (string.IsNullOrWhiteSpace(statement))
            return null;
        return Read(statement, new(StringComparer.OrdinalIgnoreCase), insideDynamic: false);
    }

    /// <summary>
    /// The system procedures a driver sends a query through: what they run is T-SQL, not a procedure
    /// of the application's.
    /// </summary>
    public static bool IsQueryRunner(string? procedure) =>
        procedure is not null && QueryRunners.Contains(LastPart(procedure));

    internal static readonly IReadOnlySet<string> QueryRunners = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "sp_executesql", "sp_prepexec", "sp_execute", "sp_prepare", "sp_unprepare",
        "sp_cursoropen", "sp_cursorprepexec", "sp_cursorexecute", "sp_cursorprepare", "sp_cursorfetch", "sp_cursorclose", "sp_cursorunprepare",
    };

    private static string LastPart(string name) => name[(name.LastIndexOf('.') + 1)..].Trim('[', ']', '"', ' ');

    private static CallText? Read(string text, Dictionary<string, string> known, bool insideDynamic)
    {
        if (text.Length > MaxTextLength)
            return null;
        TSqlFragment tree;
        IList<ParseError> errors;
        using (var reader = new StringReader(text))
            tree = new TSql170Parser(initialQuotedIdentifiers: true).Parse(reader, out errors);
        if (errors.Count > 0 || tree is not TSqlScript script)
            return null;

        var walk = new Walk(text, known);
        foreach (var statement in script.Batches.SelectMany(b => b.Statements))
            walk.Take(statement);

        // The driver's wrapper round a query: what matters is inside.
        if (!insideDynamic && walk.Calls is [var only] && !walk.DoesMore && IsQueryRunner(only.Call.Procedure))
            return Unwrap(only.Call, only.Execute, text);

        var calls = walk.Calls.ConvertAll(c => c.Call);
        return new CallText(text, [], calls, IsOneCall: calls.Count == 1 && !walk.DoesMore);
    }

    // sp_executesql N'query', N'@p0 int', @p0=77; sp_prepexec @handle output, N'@p0 int', N'query', @p0=77;
    // sp_execute handle, @p0=77.
    private static CallText? Unwrap(ProcedureCall call, ExecuteSpecification execute, string text)
    {
        var name = LastPart(call.Procedure!);
        var arguments = ((ExecutableProcedureReference)execute.ExecutableEntity).Parameters;
        if (name.Equals("sp_execute", StringComparison.OrdinalIgnoreCase) && call.Parameters.Count > 0)
            return new CallText(null, call.Parameters.Skip(1).ToList(), [], IsOneCall: false, Handle: call.Parameters[0].Text);

        var (queryAt, namesAt, valuesFrom) = name.ToUpperInvariant() switch
        {
            "SP_EXECUTESQL" => (0, 1, 2),
            "SP_PREPEXEC"   => (2, 1, 3),
            _               => (-1, -1, -1),
        };
        if (queryAt < 0 || arguments.Count <= queryAt || arguments[queryAt].ParameterValue is not StringLiteral query)
            return new CallText(text, [], [call], IsOneCall: false);

        // By position, a value takes its name from the parameter list.
        var names = arguments.Count > namesAt && arguments[namesAt].ParameterValue is StringLiteral list ? DefinedNames(list.Value) : [];
        var values = call.Parameters.Skip(valuesFrom).Select((p, i) => p.Name is null && i < names.Count ? p with { Name = names[i] } : p).ToList();

        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values)
            if (value is { Name: { } parameter, IsValue: true })
                known[parameter] = value.Text;
        return Read(query.Value, known, insideDynamic: true) is { } inside
            ? inside with { Values = values }
            : new CallText(query.Value, values, [], IsOneCall: false);
    }

    // "@p0 nvarchar(6),@p1 decimal(12,2)" → @p0, @p1.
    private static List<string> DefinedNames(string definitions)
    {
        using var reader = new StringReader(definitions);
        var tokens = new TSql170Parser(initialQuotedIdentifiers: true).GetTokenStream(reader, out _);
        return tokens.Where(t => t.TokenType == TSqlTokenType.Variable).Select(t => t.Text).ToList();
    }

    // The statements in order: what each variable is known to hold, the procedures called with it,
    // and whether anything but calling them was done.
    private sealed class Walk(string text, Dictionary<string, string> known)
    {
        // The rows inserted into each table variable: a table-valued parameter's.
        private readonly Dictionary<string, int> _rows = new(StringComparer.OrdinalIgnoreCase);

        public List<(ProcedureCall Call, ExecuteSpecification Execute)> Calls { get; } = [];

        /// <summary>It reads or changes something besides its calls, so its cost isn't theirs alone.</summary>
        public bool DoesMore { get; private set; }

        public void Take(TSqlStatement statement)
        {
            switch (statement)
            {
                case DeclareVariableStatement declare:
                    foreach (var variable in declare.Declarations)
                    {
                        // The trace declares a table-valued parameter as a variable of its type, then inserts its rows.
                        if (variable is { DataType: UserDataTypeReference, Value: null })
                            _rows[variable.VariableName.Value] = 0;
                        else
                            Set(variable.VariableName.Value, variable.Value ?? new NullLiteral { Value = "NULL" });
                    }
                    break;
                case DeclareTableVariableStatement table:
                    _rows[table.Body.VariableName.Value] = 0;
                    break;
                case SetVariableStatement { AssignmentKind: AssignmentKind.Equals, Identifier: null, CursorDefinition: null, FunctionCallExists: false } set:
                    Set(set.Variable.Name, set.Expression);
                    break;
                case SetVariableStatement { FunctionCallExists: false } set:
                    known.Remove(set.Variable.Name);   // SET @i += 1
                    break;
                case InsertStatement { InsertSpecification: { Target: VariableTableReference target, InsertSource: ValuesInsertSource source } }:
                    _rows[target.Variable.Name] = _rows.GetValueOrDefault(target.Variable.Name) + source.RowValues.Count;
                    break;
                case ExecuteStatement { ExecuteSpecification: { ExecutableEntity: ExecutableProcedureReference } execute }:
                    Add(execute);
                    Forget(statement);
                    break;
                // The driver's way to hand an output parameter back, and SSMS's 'Return Value': no FROM, no cost.
                case SelectStatement { QueryExpression: QuerySpecification { FromClause: null, SelectElements: var elements } } when elements.All(IsBare):
                    break;
                case PredicateSetStatement or SetCommandStatement or PrintStatement or UseStatement or ReturnStatement:
                    break;
                default:
                    // Anything else, a branch or a loop included: a variable it sets isn't known in it or after it.
                    DoesMore = true;
                    Forget(statement);
                    var found = new Finder();
                    statement.Accept(found);
                    foreach (var execute in found.Calls)
                        Add(execute);
                    break;
            }
        }

        // SELECT @p8, SELECT 'Return Value' = @r: nothing is read.
        private static bool IsBare(SelectElement element) =>
            element is SelectScalarExpression { Expression: VariableReference or Literal };

        private void Set(string variable, ScalarExpression value)
        {
            if (Value(value) is { } literal)
                known[variable] = literal;
            else
                known.Remove(variable);
        }

        private void Forget(TSqlFragment statement)
        {
            var assigned = new Assigned();
            statement.Accept(assigned);
            foreach (var variable in assigned.Variables)
                known.Remove(variable);
        }

        private void Add(ExecuteSpecification execute)
        {
            var procedure = (ExecutableProcedureReference)execute.ExecutableEntity;
            var name = procedure.ProcedureReference?.ProcedureReference?.Name;
            Calls.Add((new ProcedureCall(name is null ? null : string.Join('.', name.Identifiers.Select(i => i.Value).Where(i => i.Length > 0).TakeLast(2)),
                                         procedure.Parameters.Select(Parameter).ToList()), execute));
        }

        private CallParameter Parameter(ExecuteParameter parameter)
        {
            var name = parameter.Variable?.Name;
            if (parameter.ParameterValue is VariableReference variable)
            {
                if (_rows.TryGetValue(variable.Name, out var rows) && !known.ContainsKey(variable.Name))
                    return new(name, string.Create(CultureInfo.InvariantCulture, $"(table: {rows:N0} {(rows == 1 ? "row" : "rows")})"), IsValue: true);
                return known.TryGetValue(variable.Name, out var value)
                    ? new(name, value, IsValue: true, parameter.IsOutput)
                    : new(name, variable.Name, IsValue: false, parameter.IsOutput);
            }
            return Value(parameter.ParameterValue) is { } literal
                ? new(name, literal, IsValue: true, parameter.IsOutput)
                : new(name, Text(parameter.ParameterValue), IsValue: false, parameter.IsOutput);
        }

        // A literal as written, -3 and DEFAULT included; a variable whose value is known; else null.
        private string? Value(ScalarExpression? expression) => expression switch
        {
            NullLiteral                                                        => "NULL",
            Literal literal                                                    => Text(literal),
            UnaryExpression { Expression: Literal } signed                      => Text(signed),
            VariableReference variable when known.TryGetValue(variable.Name, out var value) => value,
            _                                                                  => null,
        };

        private string Text(TSqlFragment? fragment) =>
            fragment is null || fragment.StartOffset < 0 ? "" : text.Substring(fragment.StartOffset, fragment.FragmentLength);
    }

    // Every procedure call in a statement, one in INSERT … EXEC, IF, WHILE or TRY included.
    private sealed class Finder : TSqlFragmentVisitor
    {
        public List<ExecuteSpecification> Calls { get; } = [];

        public override void Visit(ExecuteSpecification node)
        {
            if (node.ExecutableEntity is ExecutableProcedureReference)
                Calls.Add(node);
        }

        // CREATE PROCEDURE … AS EXEC dbo.X defines the call, it doesn't make it.
        public override void ExplicitVisit(CreateProcedureStatement node) { }
        public override void ExplicitVisit(AlterProcedureStatement node) { }
        public override void ExplicitVisit(CreateOrAlterProcedureStatement node) { }
        public override void ExplicitVisit(CreateTriggerStatement node) { }
        public override void ExplicitVisit(AlterTriggerStatement node) { }
        public override void ExplicitVisit(CreateOrAlterTriggerStatement node) { }
    }

    // Every variable a statement may change.
    private sealed class Assigned : TSqlFragmentVisitor
    {
        public HashSet<string> Variables { get; } = new(StringComparer.OrdinalIgnoreCase);

        public override void Visit(SetVariableStatement node) => Variables.Add(node.Variable.Name);
        public override void Visit(SelectSetVariable node) => Variables.Add(node.Variable.Name);
        public override void Visit(DeclareVariableElement node) => Variables.Add(node.VariableName.Value);
        public override void Visit(AssignmentSetClause node) { if (node.Variable is not null) Variables.Add(node.Variable.Name); }
        public override void Visit(ExecuteSpecification node) { if (node.Variable is not null) Variables.Add(node.Variable.Name); }
        public override void Visit(ExecuteParameter node) { if (node.IsOutput && node.ParameterValue is VariableReference v) Variables.Add(v.Name); }
        public override void Visit(FetchCursorStatement node) { foreach (var v in node.IntoVariables) Variables.Add(v.Name); }
    }
}
