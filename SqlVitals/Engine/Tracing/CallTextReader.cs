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
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        IList<TSqlParserToken> tokens;
        using (var reader = new StringReader(text))
            tokens = parser.GetTokenStream(reader, out _);
        if (IsTooDeep(tokens))
            return null;
        var tree = parser.Parse(tokens, out var errors);
        if (errors.Count > 0 || tree is not TSqlScript script)
            return null;

        var walk = new Walk(text, known);
        foreach (var statement in script.Batches.SelectMany(b => b.Statements))
            walk.Take(statement);

        // The driver's wrapper round a query: what matters is inside.
        if (!insideDynamic && walk.Calls is [var only] && !walk.DoesMore && IsQueryRunner(only.Call.Procedure))
            return Unwrap(only.Call, only.Execute, text);

        var calls = walk.Calls.ConvertAll(c => c.Call);
        return new CallText(text, [], calls, IsOneCall: calls.Count == 1 && !walk.DoesMore,
                            RunsEveryCall: walk.RunsEveryCall);
    }

    /// <summary>The most a text may nest, and the longest chain of operators it may have.</summary>
    internal const int MaxDepth = 100, MaxChain = 500;

    // The parser and the walk over its tree call themselves once for each level, and a stack that
    // overflows ends the app: nothing can catch it. Anyone can send the traced database such a text,
    // 10 KB of parentheses, so how deep it can go is told from its tokens, which are read in a loop.
    // a OR b OR c nests as (a OR b) OR c does, so a chain counts as levels, up to the next semicolon;
    // ELSE IF … ELSE IF nests across them.
    private static bool IsTooDeep(IList<TSqlParserToken> tokens)
    {
        int depth = 0, chain = 0, branches = 0;
        TSqlTokenType? previous = null;
        foreach (var token in tokens)
        {
            switch (token.TokenType)
            {
                case TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment:
                    continue;
                case TSqlTokenType.LeftParenthesis or TSqlTokenType.Begin or TSqlTokenType.Case:
                    depth++;
                    break;
                case TSqlTokenType.RightParenthesis or TSqlTokenType.End:
                    depth = Math.Max(0, depth - 1);
                    break;
                case TSqlTokenType.If or TSqlTokenType.While:
                    branches++;
                    break;
                case TSqlTokenType.Semicolon:
                    chain = 0;
                    break;
                case TSqlTokenType.And or TSqlTokenType.Or or TSqlTokenType.Not or TSqlTokenType.Plus or TSqlTokenType.Minus
                    or TSqlTokenType.Star or TSqlTokenType.Divide or TSqlTokenType.PercentSign or TSqlTokenType.Ampersand
                    or TSqlTokenType.VerticalLine or TSqlTokenType.Circumflex or TSqlTokenType.Tilde or TSqlTokenType.Collate
                    or TSqlTokenType.Union or TSqlTokenType.Except or TSqlTokenType.Intersect or TSqlTokenType.Join
                    or TSqlTokenType.Cross or TSqlTokenType.Outer or TSqlTokenType.Pivot or TSqlTokenType.Unpivot:
                case TSqlTokenType.Dot when previous is TSqlTokenType.RightParenthesis:   // x.f().g()
                case TSqlTokenType.Identifier when token.Text.Equals("ZONE", StringComparison.OrdinalIgnoreCase):   // AT TIME ZONE
                    chain++;
                    break;
                default:
                    break;
            }
            if (depth > MaxDepth || chain > MaxChain || branches > MaxDepth)
                return true;
            previous = token.TokenType;
        }
        return false;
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
        // The rows inserted into each table variable: a table-valued parameter's. Not there once
        // something else changed it, as an INSERT … SELECT: how many it has isn't known then.
        private readonly Dictionary<string, int> _rows = new(StringComparer.OrdinalIgnoreCase);

        // Declared with a type of the database's own, and nothing put in it yet: a table's, or a
        // scalar's other name. The text doesn't say which until rows are inserted into it.
        private readonly HashSet<string> _userTyped = new(StringComparer.OrdinalIgnoreCase);

        public List<(ProcedureCall Call, ExecuteSpecification Execute)> Calls { get; } = [];

        /// <summary>It reads or changes something besides its calls, so its cost isn't theirs alone.</summary>
        public bool DoesMore { get; private set; }

        /// <summary>No call is in a branch, a loop or a TRY, or after a GOTO or a RETURN: each runs, once.</summary>
        public bool RunsEveryCall { get; private set; } = true;

        public void Take(TSqlStatement statement)
        {
            switch (statement)
            {
                case DeclareVariableStatement declare:
                    foreach (var variable in declare.Declarations)
                    {
                        // The trace declares a table-valued parameter as a variable of its type, then inserts its rows.
                        if (variable is { DataType: UserDataTypeReference type, Value: null } && !IsSysname(type))
                            _userTyped.Add(variable.VariableName.Value);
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
                    Lose(set.Variable.Name);   // SET @i += 1
                    break;
                case InsertStatement { InsertSpecification: { Target: VariableTableReference target, InsertSource: ValuesInsertSource source, TopRowFilter: null, OutputIntoClause: null } }:
                    if (_userTyped.Remove(target.Variable.Name))
                        _rows[target.Variable.Name] = 0;
                    if (_rows.TryGetValue(target.Variable.Name, out var rows))
                        _rows[target.Variable.Name] = rows + source.RowValues.Count;
                    break;
                case ExecuteStatement { ExecuteSpecification: { ExecutableEntity: ExecutableProcedureReference } execute }:
                    Add(execute);
                    Forget(statement);
                    break;
                // The driver's way to hand an output parameter back, and SSMS's 'Return Value': no FROM, no cost.
                case SelectStatement { QueryExpression: QuerySpecification { FromClause: null, SelectElements: var elements } } when elements.All(IsBare):
                    break;
                case PredicateSetStatement or SetCommandStatement or PrintStatement or UseStatement:
                    break;
                case ReturnStatement:
                    RunsEveryCall = false;
                    break;
                default:
                    // Anything else, a branch or a loop included: a variable it sets isn't known in it or after it.
                    DoesMore = true;
                    Forget(statement);
                    var found = new Finder();
                    statement.Accept(found);
                    foreach (var execute in found.Calls)
                        Add(execute);
                    if (found.Calls.Count > 0 || statement is GoToStatement or IfStatement or WhileStatement or TryCatchStatement or BeginEndBlockStatement)
                        RunsEveryCall = false;
                    break;
            }
        }

        // SELECT @p8, SELECT 'Return Value' = @r: nothing is read.
        private static bool IsBare(SelectElement element) =>
            element is SelectScalarExpression { Expression: VariableReference or Literal };

        private static bool IsSysname(UserDataTypeReference type) =>
            type.Name?.BaseIdentifier?.Value.Equals("sysname", StringComparison.OrdinalIgnoreCase) == true;

        private void Set(string variable, ScalarExpression value)
        {
            var literal = Value(value);
            Lose(variable);
            if (literal is not null)
                known[variable] = literal;
        }

        // What it holds isn't known from here on.
        private void Lose(string variable)
        {
            known.Remove(variable);
            _rows.Remove(variable);
            _userTyped.Remove(variable);
        }

        private void Forget(TSqlFragment statement)
        {
            var assigned = new Assigned();
            statement.Accept(assigned);
            foreach (var variable in assigned.Variables)
                Lose(variable);
        }

        private void Add(ExecuteSpecification execute)
        {
            var procedure = (ExecutableProcedureReference)execute.ExecutableEntity;
            var name = procedure.ProcedureReference?.ProcedureReference?.Name;
            Calls.Add((new ProcedureCall(name is null ? null : string.Join('.', name.Identifiers.Select(i => i.Value).TakeLast(2).Where(i => i.Length > 0)),   // Db..usp_X is usp_X
                                         procedure.Parameters.Select(Parameter).ToList()), execute));
        }

        private CallParameter Parameter(ExecuteParameter parameter)
        {
            var name = parameter.Variable?.Name;
            if (parameter.ParameterValue is VariableReference variable)
            {
                if (_rows.TryGetValue(variable.Name, out var rows) && !known.ContainsKey(variable.Name))
                    return new(name, string.Create(CultureInfo.InvariantCulture, $"(table: {rows:N0} {(rows == 1 ? "row" : "rows")})"), IsValue: true);
                if (_userTyped.Contains(variable.Name))
                    return new(name, "(empty table, or NULL)", IsValue: true, parameter.IsOutput);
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
        public override void Visit(InsertSpecification node) => Table(node.Target);
        public override void Visit(MergeSpecification node) => Table(node.Target);
        public override void Visit(OutputIntoClause node) => Table(node.IntoTable);

        // DELETE t FROM @t t names it by its alias, so any it reads counts.
        public override void Visit(DeleteSpecification node)
        {
            Table(node.Target);
            foreach (var table in node.FromClause?.TableReferences ?? [])
                table.Accept(new Tables(Variables));
        }

        private void Table(TableReference? target) { if (target is VariableTableReference { Variable.Name: { } name }) Variables.Add(name); }

        public override void Visit(FetchCursorStatement node) { foreach (var v in node.IntoVariables) Variables.Add(v.Name); }
    }

    private sealed class Tables(HashSet<string> variables) : TSqlFragmentVisitor
    {
        public override void Visit(VariableTableReference node) => variables.Add(node.Variable.Name);
    }
}
