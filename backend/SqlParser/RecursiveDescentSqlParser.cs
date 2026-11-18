using System.Globalization;
using System.Text;
using Specter.Daemon.Contracts;

namespace Specter.Daemon.SqlParser;

#region Parse Diagnostics & Results

/// <summary>
/// Exception thrown by strict <see cref="RecursiveDescentSqlParser.Parse"/> when SQL contains syntax errors.
/// </summary>
public sealed class SqlParseException : Exception
{
    public int Line { get; }
    public int Column { get; }
    public int StartOffset { get; }
    public int Length { get; }
    public IReadOnlyList<SqlParseDiagnostic> Diagnostics { get; }

    public SqlParseException(
        string message,
        int line,
        int column,
        int startOffset = 0,
        int length = 0,
        IReadOnlyList<SqlParseDiagnostic>? diagnostics = null)
        : base($"SQL syntax error at line {line}, column {column}: {message}")
    {
        Line = line;
        Column = column;
        StartOffset = startOffset;
        Length = length;
        Diagnostics = diagnostics ?? [new SqlParseDiagnostic(message, line, column, startOffset, length)];
    }
}

/// <summary>
/// Combined AST and diagnostic output from resilient SQL parsing.
/// </summary>
public sealed record SqlParseResult(
    SqlScript Script,
    IReadOnlyList<SqlParseDiagnostic> Diagnostics)
{
    public bool Success => !HasErrors;
    public bool HasErrors => Diagnostics.Any(d => d.Severity == SqlDiagnosticSeverity.Error);
}

#endregion

#region Analysis Helper Models

/// <summary>
/// Extracted SQL bind parameter occurrence (e.g. @Status, :OrderId, $1) with source location.
/// </summary>
public sealed record ParameterReference(
    string Name,
    string RawText,
    char Prefix,
    int Line,
    int Column,
    int StartOffset,
    int Length);

/// <summary>
/// Resolved table or subquery binding for an alias or table identifier in scope.
/// </summary>
public sealed record TableAliasTarget(
    string Alias,
    string? SchemaName,
    string TableName,
    bool HasExplicitAlias,
    bool IsCte,
    bool IsSubquery,
    SqlSourceSpan Span)
{
    public string FullTableName => string.IsNullOrEmpty(SchemaName)
        ? TableName
        : $"{SchemaName}.{TableName}";
}

/// <summary>
/// Resolved projected column metadata from a SELECT list item.
/// </summary>
public sealed record ProjectedColumnInfo(
    string OutputName,
    string? ExplicitAlias,
    string? SourceTableName,
    string? SourceTableAlias,
    string? SourceColumnName,
    bool IsWildcard,
    bool IsComputedExpression,
    SqlExpression Expression,
    SqlSourceSpan Span);

public enum PredicateClauseOrigin
{
    Where = 0,
    JoinOn = 1
}

/// <summary>
/// Column reference inside a WHERE or JOIN ON predicate, resolved through table aliases.
/// </summary>
public sealed record PredicateColumnReference(
    string? TableName,
    string? SchemaName,
    string ColumnName,
    string? TableAlias,
    PredicateClauseOrigin Origin,
    bool IsResolved,
    bool IsCteColumn,
    SqlSourceSpan Span)
{
    public string QualifiedName => string.IsNullOrEmpty(TableName)
        ? ColumnName
        : $"{TableName}.{ColumnName}";

    public string SchemaQualifiedName => string.IsNullOrEmpty(TableName)
        ? ColumnName
        : string.IsNullOrEmpty(SchemaName)
            ? $"{TableName}.{ColumnName}"
            : $"{SchemaName}.{TableName}.{ColumnName}";
}

#endregion

#region Expressions

public abstract record SqlExpression(SqlSourceSpan Span);

public enum SqlLiteralKind
{
    String = 0,
    Number = 1,
    Boolean = 2,
    Null = 3
}

public sealed record ColumnRefExpression(
    string? SchemaName,
    string? TableQualifier,
    string ColumnName,
    SqlSourceSpan Span) : SqlExpression(Span)
{
    public ColumnRefExpression(string? tableQualifier, string columnName, SqlSourceSpan span)
        : this(null, tableQualifier, columnName, span)
    {
    }
}

public sealed record ParameterExpression(
    string RawText,
    string Name,
    char Prefix,
    SqlSourceSpan Span) : SqlExpression(Span);

public sealed record LiteralExpression(
    SqlLiteralKind Kind,
    string RawText,
    object? Value,
    SqlSourceSpan Span) : SqlExpression(Span);

public sealed record BinaryExpression(
    SqlExpression Left,
    string Operator,
    SqlExpression Right,
    SqlSourceSpan Span) : SqlExpression(Span);

public sealed record UnaryExpression(
    string Operator,
    SqlExpression Operand,
    SqlSourceSpan Span) : SqlExpression(Span);

public sealed record WindowSpecification(
    IReadOnlyList<SqlExpression> PartitionBy,
    IReadOnlyList<OrderByItem> OrderBy,
    SqlSourceSpan Span,
    IReadOnlyList<SqlExpression>? FrameExpressions = null,
    string? WindowName = null);

public sealed record FunctionCallExpression(
    string? SchemaName,
    string FunctionName,
    IReadOnlyList<SqlExpression> Arguments,
    bool IsDistinct,
    bool IsStarArgument,
    SqlExpression? FilterWhere,
    WindowSpecification? OverClause,
    SqlSourceSpan Span,
    IReadOnlyList<OrderByItem>? OrderBy = null) : SqlExpression(Span)
{
    public FunctionCallExpression(
        string functionName,
        IReadOnlyList<SqlExpression> arguments,
        bool isDistinct,
        bool isStarArgument,
        SqlSourceSpan span)
        : this(null, functionName, arguments, isDistinct, isStarArgument, null, null, span, null)
    {
    }
}

public sealed record CaseWhenBranch(
    SqlExpression Condition,
    SqlExpression Result,
    SqlSourceSpan Span);

public sealed record CaseWhenExpression(
    SqlExpression? InputExpression,
    IReadOnlyList<CaseWhenBranch> Branches,
    SqlExpression? ElseExpression,
    SqlSourceSpan Span) : SqlExpression(Span);

public sealed record SubqueryExpression(
    SelectStatement Query,
    SqlSourceSpan Span) : SqlExpression(Span);

public sealed record InExpression(
    SqlExpression Expression,
    bool IsNegated,
    SelectStatement? Subquery,
    IReadOnlyList<SqlExpression> Values,
    SqlSourceSpan Span) : SqlExpression(Span);

public sealed record IsNullExpression(
    SqlExpression Expression,
    bool IsNegated,
    SqlSourceSpan Span) : SqlExpression(Span);

public sealed record BetweenExpression(
    SqlExpression Expression,
    bool IsNegated,
    SqlExpression Lower,
    SqlExpression Upper,
    SqlSourceSpan Span) : SqlExpression(Span);

public sealed record CastExpression(
    SqlExpression Expression,
    string TargetType,
    bool IsPostgresDoubleColon,
    SqlSourceSpan Span) : SqlExpression(Span);

public sealed record StarExpression(
    string? TableQualifier,
    SqlSourceSpan Span) : SqlExpression(Span);

public sealed record ExistsExpression(
    SelectStatement Subquery,
    bool IsNegated,
    SqlSourceSpan Span) : SqlExpression(Span);

public sealed record QuantifiedComparisonExpression(
    SqlExpression Left,
    string Operator,
    string Quantifier,
    SqlExpression Right,
    SqlSourceSpan Span) : SqlExpression(Span);

public sealed record TupleExpression(
    IReadOnlyList<SqlExpression> Items,
    SqlSourceSpan Span) : SqlExpression(Span);

public sealed record ArrayLiteralExpression(
    IReadOnlyList<SqlExpression> Elements,
    SqlSourceSpan Span) : SqlExpression(Span);

#endregion

#region Query Clauses & Statements

public sealed record WithCteClause(
    string Name,
    IReadOnlyList<string> ColumnNames,
    SelectStatement Query,
    bool IsRecursive,
    SqlSourceSpan Span);

public sealed record SelectProjection(
    SqlExpression Expression,
    string? Alias,
    bool HasExplicitAs,
    SqlSourceSpan Span)
{
    public bool IsStar => Expression is StarExpression;

    public string? ResolvedColumnName =>
        !string.IsNullOrEmpty(Alias)
            ? Alias
            : Expression switch
            {
                ColumnRefExpression col => col.ColumnName,
                _ => null
            };
}

public abstract record TableSource(string? Alias, bool HasExplicitAs, SqlSourceSpan Span);

public sealed record NamedTableSource(
    string? SchemaName,
    string TableName,
    string? Alias,
    bool HasExplicitAs,
    SqlSourceSpan Span) : TableSource(Alias, HasExplicitAs, Span)
{
    public string FullTableName => string.IsNullOrEmpty(SchemaName)
        ? TableName
        : $"{SchemaName}.{TableName}";
}

public sealed record SubqueryTableSource(
    SelectStatement Subquery,
    string? Alias,
    bool HasExplicitAs,
    IReadOnlyList<string> ColumnAliases,
    SqlSourceSpan Span) : TableSource(Alias, HasExplicitAs, Span);

public sealed record TableValuedFunctionSource(
    string? SchemaName,
    string FunctionName,
    IReadOnlyList<SqlExpression> Arguments,
    string? Alias,
    bool HasExplicitAs,
    SqlSourceSpan Span) : TableSource(Alias, HasExplicitAs, Span);

public enum JoinKind
{
    Inner = 0,
    Left = 1,
    Right = 2,
    Full = 3,
    Cross = 4,
    Natural = 5
}

public sealed record JoinClause(
    JoinKind Kind,
    TableSource Target,
    SqlExpression? OnCondition,
    IReadOnlyList<string> UsingColumns,
    SqlSourceSpan Span);

public enum SortDirection
{
    Ascending = 0,
    Descending = 1
}

public enum NullsOrder
{
    Default = 0,
    NullsFirst = 1,
    NullsLast = 2
}

public sealed record OrderByItem(
    SqlExpression Expression,
    SortDirection Direction,
    NullsOrder NullsOrder,
    SqlSourceSpan Span);

public enum SetOperationKind
{
    Union = 0,
    UnionAll = 1,
    Intersect = 2,
    Except = 3
}

public sealed record SetOperationClause(
    SetOperationKind Kind,
    SelectStatement Select,
    SqlSourceSpan Span);

public sealed record SetOpTrailingClause(
    IReadOnlyList<OrderByItem>? OrderBy,
    SqlExpression? Limit,
    SqlExpression? Offset);

public sealed record SetAssignment(
    string? Qualifier,
    string ColumnName,
    SqlExpression Value,
    SqlSourceSpan Span);

public sealed record OnConflictClause(
    IReadOnlyList<string> ConflictColumns,
    bool DoNothing,
    IReadOnlyList<SetAssignment> DoUpdateAssignments,
    SqlExpression? Where,
    SqlSourceSpan Span);

public sealed record ForeignKeyReference(
    string? ReferencedSchema,
    string ReferencedTable,
    string? ReferencedColumn,
    string? OnDeleteAction,
    string? OnUpdateAction);

public sealed record ColumnDefinition(
    string Name,
    string DataType,
    bool IsNullable,
    bool HasExplicitNullability,
    bool IsPrimaryKey,
    bool IsUnique,
    bool IsAutoIncrement,
    SqlExpression? DefaultValue,
    ForeignKeyReference? References,
    SqlExpression? CheckExpression,
    SqlSourceSpan Span);

public enum TableConstraintKind
{
    PrimaryKey = 0,
    Unique = 1,
    ForeignKey = 2,
    Check = 3
}

public sealed record TableConstraintDefinition(
    string? ConstraintName,
    TableConstraintKind Kind,
    IReadOnlyList<string> Columns,
    string? ReferencedSchema,
    string? ReferencedTable,
    IReadOnlyList<string> ReferencedColumns,
    SqlExpression? CheckExpression,
    SqlSourceSpan Span);

public sealed record IndexedColumn(
    string ColumnName,
    SortDirection Direction,
    NullsOrder NullsOrder,
    SqlExpression? Expression);

public abstract record SqlStatement(SqlSourceSpan Span)
{
    /// <summary>
    /// Collects all parameter occurrences (@Param, :Param, $1) referenced anywhere in this statement,
    /// including nested CTEs, subqueries, and UNION branches.
    /// </summary>
    public IReadOnlyList<ParameterReference> GetReferencedParameters() =>
        SqlAstAnalyzer.CollectParameters(this);

    /// <summary>
    /// Collects distinct parameter names (preserving first-seen casing and order).
    /// </summary>
    public IReadOnlyList<string> GetDistinctParameterNames() =>
        SqlAstAnalyzer.CollectParameters(this)
            .Select(p => p.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    /// <summary>
    /// Returns the immediate table alias bindings for this statement (alias or unaliased table name -> target).
    /// </summary>
    public IReadOnlyDictionary<string, TableAliasTarget> GetResolvedTableAliases() =>
        SqlAstAnalyzer.BuildScopeAliases(this, parentAliases: null, externalCtes: null);

    /// <summary>
    /// Collects predicate column references in WHERE and JOIN ON clauses, resolved through table aliases.
    /// </summary>
    public IReadOnlyList<PredicateColumnReference> GetPredicateColumnReferences(
        SqlSchemaCatalog? catalog = null,
        bool includeNested = true) =>
        SqlAstAnalyzer.CollectPredicateColumns(this, catalog, includeNested);

    /// <summary>
    /// Collects table names referenced by this statement (excluding CTE aliases unless <paramref name="includeCtes"/> is true).
    /// </summary>
    public IReadOnlyList<string> GetReferencedTableNames(bool includeCtes = false) =>
        SqlAstAnalyzer.CollectTableNames(this, includeCtes);
}

public sealed record SelectStatement(
    IReadOnlyList<WithCteClause> WithCtes,
    bool Distinct,
    SqlExpression? TopCount,
    bool TopPercent,
    IReadOnlyList<SelectProjection> Projections,
    TableSource? FromClause,
    IReadOnlyList<TableSource> AdditionalFromSources,
    IReadOnlyList<JoinClause> Joins,
    SqlExpression? Where,
    IReadOnlyList<SqlExpression> GroupBy,
    SqlExpression? Having,
    IReadOnlyList<OrderByItem> OrderBy,
    SqlExpression? Limit,
    SqlExpression? Offset,
    SetOperationClause? Union,
    SqlSourceSpan Span,
    IReadOnlyList<WindowSpecification>? WindowDefinitions = null,
    IReadOnlyList<OrderByItem>? SetOpOrderBy = null,
    SqlExpression? SetOpLimit = null,
    SqlExpression? SetOpOffset = null,
    IReadOnlyList<SetOpTrailingClause>? ExtraSetOpClauses = null) : SqlStatement(Span)
{
    /// <summary>
    /// Resolves projected columns (output name, alias, and source table/column resolved through FROM/JOIN aliases).
    /// When <paramref name="catalog"/> is provided, wildcard projections (* or alias.*) are expanded when possible.
    /// </summary>
    public IReadOnlyList<ProjectedColumnInfo> GetProjectedColumns(SqlSchemaCatalog? catalog = null) =>
        SqlAstAnalyzer.ResolveProjectedColumns(this, catalog);

    /// <summary>
    /// Returns resolved output column names from the SELECT list.
    /// </summary>
    public IReadOnlyList<string> GetResolvedProjectedColumnNames(SqlSchemaCatalog? catalog = null) =>
        GetProjectedColumns(catalog)
            .Select(c => c.OutputName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToArray();
}

public sealed record InsertStatement(
    IReadOnlyList<WithCteClause> WithCtes,
    NamedTableSource TargetTable,
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<SqlExpression>> ValuesRows,
    SelectStatement? SelectSource,
    bool DefaultValues,
    OnConflictClause? OnConflict,
    IReadOnlyList<SelectProjection> ReturningColumns,
    IReadOnlyList<SelectProjection> OutputColumns,
    SqlSourceSpan Span) : SqlStatement(Span);

public sealed record UpdateStatement(
    IReadOnlyList<WithCteClause> WithCtes,
    NamedTableSource TargetTable,
    IReadOnlyList<SetAssignment> Assignments,
    TableSource? FromClause,
    IReadOnlyList<TableSource> AdditionalFromSources,
    IReadOnlyList<JoinClause> Joins,
    SqlExpression? Where,
    IReadOnlyList<SelectProjection> ReturningColumns,
    IReadOnlyList<SelectProjection> OutputColumns,
    SqlSourceSpan Span) : SqlStatement(Span);

public sealed record DeleteStatement(
    IReadOnlyList<WithCteClause> WithCtes,
    NamedTableSource TargetTable,
    TableSource? UsingClause,
    IReadOnlyList<JoinClause> Joins,
    SqlExpression? Where,
    IReadOnlyList<SelectProjection> ReturningColumns,
    IReadOnlyList<SelectProjection> OutputColumns,
    SqlSourceSpan Span,
    IReadOnlyList<TableSource>? AdditionalUsingSources = null) : SqlStatement(Span);

public sealed record MergeStatement(
    IReadOnlyList<WithCteClause> WithCtes,
    NamedTableSource TargetTable,
    TableSource UsingSource,
    SqlExpression? OnCondition,
    IReadOnlyList<SqlExpression> ActionExpressions,
    IReadOnlyList<SelectProjection> OutputColumns,
    SqlSourceSpan Span) : SqlStatement(Span);

public sealed record CreateTableStatement(
    string? SchemaName,
    string TableName,
    bool IfNotExists,
    bool IsTemporary,
    IReadOnlyList<ColumnDefinition> Columns,
    IReadOnlyList<TableConstraintDefinition> Constraints,
    SqlSourceSpan Span) : SqlStatement(Span)
{
    public string FullTableName => string.IsNullOrEmpty(SchemaName) ? TableName : $"{SchemaName}.{TableName}";
}

public sealed record CreateIndexStatement(
    string IndexName,
    string? SchemaName,
    string TableName,
    bool IsUnique,
    bool IfNotExists,
    bool IsConcurrently,
    bool? IsClustered,
    string? UsingMethod,
    IReadOnlyList<IndexedColumn> Columns,
    IReadOnlyList<string> IncludeColumns,
    SqlExpression? WherePredicate,
    SqlSourceSpan Span) : SqlStatement(Span)
{
    public string FullTableName => string.IsNullOrEmpty(SchemaName) ? TableName : $"{SchemaName}.{TableName}";
}

public sealed record AlterTableAddConstraintStatement(
    string? SchemaName,
    string TableName,
    TableConstraintDefinition Constraint,
    SqlSourceSpan Span) : SqlStatement(Span)
{
    public string FullTableName => string.IsNullOrEmpty(SchemaName) ? TableName : $"{SchemaName}.{TableName}";
}

/// <summary>
/// Root AST node representing one or more SQL statements parsed from a script or query string.
/// </summary>
public sealed record SqlScript(
    IReadOnlyList<SqlStatement> Statements,
    IReadOnlyList<SqlParseDiagnostic> Diagnostics,
    SqlSourceSpan Span)
{
    public bool HasErrors => Diagnostics.Any(d => d.Severity == SqlDiagnosticSeverity.Error);

    public IReadOnlyList<ParameterReference> GetReferencedParameters() =>
        Statements.SelectMany(s => s.GetReferencedParameters()).ToArray();

    public IReadOnlyList<string> GetDistinctParameterNames() =>
        GetReferencedParameters()
            .Select(p => p.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public IReadOnlyList<PredicateColumnReference> GetPredicateColumnReferences(
        SqlSchemaCatalog? catalog = null,
        bool includeNested = true) =>
        Statements.SelectMany(s => s.GetPredicateColumnReferences(catalog, includeNested)).ToArray();

    public IReadOnlyList<string> GetReferencedTableNames(bool includeCtes = false) =>
        Statements
            .SelectMany(s => s.GetReferencedTableNames(includeCtes))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}

#endregion

#region AST Analysis Helpers

internal static class SqlAstAnalyzer
{
    public static IReadOnlyList<ParameterReference> CollectParameters(SqlStatement statement)
    {
        var results = new List<ParameterReference>();
        VisitStatementForParameters(statement, results);
        return results;
    }

    private static void VisitStatementForParameters(SqlStatement statement, List<ParameterReference> results)
    {
        switch (statement)
        {
            case SelectStatement sel:
            {
                var branch = sel;
                while (branch is not null)
                {
                    foreach (var cte in branch.WithCtes)
                    {
                        VisitStatementForParameters(cte.Query, results);
                    }

                    if (branch.TopCount is not null)
                    {
                        VisitExpressionForParameters(branch.TopCount, results);
                    }

                    foreach (var proj in branch.Projections)
                    {
                        VisitExpressionForParameters(proj.Expression, results);
                    }

                    VisitTableSourceForParameters(branch.FromClause, results);
                    foreach (var src in branch.AdditionalFromSources)
                    {
                        VisitTableSourceForParameters(src, results);
                    }

                    foreach (var join in branch.Joins)
                    {
                        VisitTableSourceForParameters(join.Target, results);
                        if (join.OnCondition is not null)
                        {
                            VisitExpressionForParameters(join.OnCondition, results);
                        }
                    }

                    if (branch.Where is not null)
                    {
                        VisitExpressionForParameters(branch.Where, results);
                    }

                    foreach (var g in branch.GroupBy)
                    {
                        VisitExpressionForParameters(g, results);
                    }

                    if (branch.Having is not null)
                    {
                        VisitExpressionForParameters(branch.Having, results);
                    }

                    if (branch.WindowDefinitions is not null)
                    {
                        foreach (var win in branch.WindowDefinitions)
                        {
                            VisitWindowSpecificationForParameters(win, results);
                        }
                    }

                    foreach (var ord in branch.OrderBy)
                    {
                        VisitExpressionForParameters(ord.Expression, results);
                    }

                    if (branch.Limit is not null)
                    {
                        VisitExpressionForParameters(branch.Limit, results);
                    }

                    if (branch.Offset is not null)
                    {
                        VisitExpressionForParameters(branch.Offset, results);
                    }

                    if (branch.SetOpOrderBy is not null)
                    {
                        foreach (var ord in branch.SetOpOrderBy)
                        {
                            VisitExpressionForParameters(ord.Expression, results);
                        }
                    }

                    if (branch.SetOpLimit is not null)
                    {
                        VisitExpressionForParameters(branch.SetOpLimit, results);
                    }

                    if (branch.SetOpOffset is not null)
                    {
                        VisitExpressionForParameters(branch.SetOpOffset, results);
                    }

                    if (branch.ExtraSetOpClauses is not null)
                    {
                        foreach (var extraSetOp in branch.ExtraSetOpClauses)
                        {
                            if (extraSetOp.OrderBy is not null)
                            {
                                foreach (var ord in extraSetOp.OrderBy)
                                {
                                    VisitExpressionForParameters(ord.Expression, results);
                                }
                            }

                            if (extraSetOp.Limit is not null)
                            {
                                VisitExpressionForParameters(extraSetOp.Limit, results);
                            }

                            if (extraSetOp.Offset is not null)
                            {
                                VisitExpressionForParameters(extraSetOp.Offset, results);
                            }
                        }
                    }

                    branch = branch.Union?.Select;
                }
                break;
            }

            case InsertStatement ins:
                foreach (var cte in ins.WithCtes)
                {
                    VisitStatementForParameters(cte.Query, results);
                }

                foreach (var row in ins.ValuesRows)
                {
                    foreach (var expr in row)
                    {
                        VisitExpressionForParameters(expr, results);
                    }
                }

                if (ins.SelectSource is not null)
                {
                    VisitStatementForParameters(ins.SelectSource, results);
                }

                if (ins.OnConflict is not null)
                {
                    foreach (var assign in ins.OnConflict.DoUpdateAssignments)
                    {
                        VisitExpressionForParameters(assign.Value, results);
                    }

                    if (ins.OnConflict.Where is not null)
                    {
                        VisitExpressionForParameters(ins.OnConflict.Where, results);
                    }
                }

                foreach (var ret in ins.ReturningColumns)
                {
                    VisitExpressionForParameters(ret.Expression, results);
                }

                foreach (var outCol in ins.OutputColumns)
                {
                    VisitExpressionForParameters(outCol.Expression, results);
                }
                break;

            case UpdateStatement upd:
                foreach (var cte in upd.WithCtes)
                {
                    VisitStatementForParameters(cte.Query, results);
                }

                foreach (var assign in upd.Assignments)
                {
                    VisitExpressionForParameters(assign.Value, results);
                }

                VisitTableSourceForParameters(upd.FromClause, results);
                foreach (var src in upd.AdditionalFromSources)
                {
                    VisitTableSourceForParameters(src, results);
                }

                foreach (var join in upd.Joins)
                {
                    VisitTableSourceForParameters(join.Target, results);
                    if (join.OnCondition is not null)
                    {
                        VisitExpressionForParameters(join.OnCondition, results);
                    }
                }

                if (upd.Where is not null)
                {
                    VisitExpressionForParameters(upd.Where, results);
                }

                foreach (var ret in upd.ReturningColumns)
                {
                    VisitExpressionForParameters(ret.Expression, results);
                }

                foreach (var outCol in upd.OutputColumns)
                {
                    VisitExpressionForParameters(outCol.Expression, results);
                }
                break;

            case DeleteStatement del:
                foreach (var cte in del.WithCtes)
                {
                    VisitStatementForParameters(cte.Query, results);
                }

                VisitTableSourceForParameters(del.UsingClause, results);
                if (del.AdditionalUsingSources is not null)
                {
                    foreach (var src in del.AdditionalUsingSources)
                    {
                        VisitTableSourceForParameters(src, results);
                    }
                }
                foreach (var join in del.Joins)
                {
                    VisitTableSourceForParameters(join.Target, results);
                    if (join.OnCondition is not null)
                    {
                        VisitExpressionForParameters(join.OnCondition, results);
                    }
                }

                if (del.Where is not null)
                {
                    VisitExpressionForParameters(del.Where, results);
                }

                foreach (var ret in del.ReturningColumns)
                {
                    VisitExpressionForParameters(ret.Expression, results);
                }

                foreach (var outCol in del.OutputColumns)
                {
                    VisitExpressionForParameters(outCol.Expression, results);
                }
                break;

            case MergeStatement mrg:
                foreach (var cte in mrg.WithCtes)
                {
                    VisitStatementForParameters(cte.Query, results);
                }

                VisitTableSourceForParameters(mrg.UsingSource, results);
                if (mrg.OnCondition is not null)
                {
                    VisitExpressionForParameters(mrg.OnCondition, results);
                }

                foreach (var actExpr in mrg.ActionExpressions)
                {
                    VisitExpressionForParameters(actExpr, results);
                }

                foreach (var outCol in mrg.OutputColumns)
                {
                    VisitExpressionForParameters(outCol.Expression, results);
                }
                break;

            case CreateIndexStatement idx:
                if (idx.WherePredicate is not null)
                {
                    VisitExpressionForParameters(idx.WherePredicate, results);
                }
                break;
        }
    }

    private static void VisitWindowSpecificationForParameters(WindowSpecification win, List<ParameterReference> results)
    {
        foreach (var p in win.PartitionBy)
        {
            VisitExpressionForParameters(p, results);
        }

        foreach (var o in win.OrderBy)
        {
            VisitExpressionForParameters(o.Expression, results);
        }

        if (win.FrameExpressions is not null)
        {
            foreach (var f in win.FrameExpressions)
            {
                VisitExpressionForParameters(f, results);
            }
        }
    }

    private static void VisitTableSourceForParameters(TableSource? source, List<ParameterReference> results)
    {
        switch (source)
        {
            case SubqueryTableSource sub:
                VisitStatementForParameters(sub.Subquery, results);
                break;
            case TableValuedFunctionSource tvf:
                foreach (var arg in tvf.Arguments)
                {
                    VisitExpressionForParameters(arg, results);
                }
                break;
        }
    }

    private static void VisitExpressionForParameters(SqlExpression root, List<ParameterReference> results)
    {
        var stack = new Stack<SqlExpression>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var expr = stack.Pop();
            switch (expr)
            {
                case ParameterExpression p:
                    results.Add(new ParameterReference(
                        p.Name,
                        p.RawText,
                        p.Prefix,
                        p.Span.Line,
                        p.Span.Column,
                        p.Span.StartOffset,
                        p.Span.Length));
                    break;

                case BinaryExpression bin:
                    stack.Push(bin.Right);
                    stack.Push(bin.Left);
                    break;

                case UnaryExpression un:
                    stack.Push(un.Operand);
                    break;

                case FunctionCallExpression fn:
                    if (fn.OverClause is not null)
                    {
                        if (fn.OverClause.FrameExpressions is not null)
                        {
                            for (var i = fn.OverClause.FrameExpressions.Count - 1; i >= 0; i--)
                            {
                                stack.Push(fn.OverClause.FrameExpressions[i]);
                            }
                        }
                        for (var i = fn.OverClause.OrderBy.Count - 1; i >= 0; i--)
                        {
                            stack.Push(fn.OverClause.OrderBy[i].Expression);
                        }
                        for (var i = fn.OverClause.PartitionBy.Count - 1; i >= 0; i--)
                        {
                            stack.Push(fn.OverClause.PartitionBy[i]);
                        }
                    }

                    if (fn.OrderBy is not null)
                    {
                        for (var i = fn.OrderBy.Count - 1; i >= 0; i--)
                        {
                            stack.Push(fn.OrderBy[i].Expression);
                        }
                    }

                    if (fn.FilterWhere is not null)
                    {
                        stack.Push(fn.FilterWhere);
                    }

                    for (var i = fn.Arguments.Count - 1; i >= 0; i--)
                    {
                        stack.Push(fn.Arguments[i]);
                    }
                    break;

                case CaseWhenExpression cw:
                    if (cw.ElseExpression is not null)
                    {
                        stack.Push(cw.ElseExpression);
                    }

                    for (var i = cw.Branches.Count - 1; i >= 0; i--)
                    {
                        stack.Push(cw.Branches[i].Result);
                        stack.Push(cw.Branches[i].Condition);
                    }

                    if (cw.InputExpression is not null)
                    {
                        stack.Push(cw.InputExpression);
                    }
                    break;

                case SubqueryExpression sub:
                    VisitStatementForParameters(sub.Query, results);
                    break;

                case ExistsExpression ex:
                    VisitStatementForParameters(ex.Subquery, results);
                    break;

                case InExpression @in:
                    for (var i = @in.Values.Count - 1; i >= 0; i--)
                    {
                        stack.Push(@in.Values[i]);
                    }
                    if (@in.Subquery is not null)
                    {
                        VisitStatementForParameters(@in.Subquery, results);
                    }
                    stack.Push(@in.Expression);
                    break;

                case IsNullExpression isNull:
                    stack.Push(isNull.Expression);
                    break;

                case BetweenExpression bet:
                    stack.Push(bet.Upper);
                    stack.Push(bet.Lower);
                    stack.Push(bet.Expression);
                    break;

                case CastExpression cast:
                    stack.Push(cast.Expression);
                    break;

                case QuantifiedComparisonExpression qc:
                    stack.Push(qc.Right);
                    stack.Push(qc.Left);
                    break;

                case TupleExpression tup:
                    for (var i = tup.Items.Count - 1; i >= 0; i--)
                    {
                        stack.Push(tup.Items[i]);
                    }
                    break;

                case ArrayLiteralExpression arr:
                    for (var i = arr.Elements.Count - 1; i >= 0; i--)
                    {
                        stack.Push(arr.Elements[i]);
                    }
                    break;
            }
        }
    }

    public static Dictionary<string, string> CollectAllTableAliases(SqlStatement statement)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        CollectAliasesRecursive(statement, map);
        return map;
    }

    private static void CollectAliasesRecursive(SqlStatement rootStatement, Dictionary<string, string> map)
    {
        var stmtStack = new Stack<SqlStatement>();
        var exprStack = new Stack<SqlExpression>();
        stmtStack.Push(rootStatement);

        void PushTableSource(TableSource? src)
        {
            if (src is SubqueryTableSource sub)
            {
                stmtStack.Push(sub.Subquery);
            }
        }

        void DrainExpressions()
        {
            while (exprStack.Count > 0)
            {
                var expr = exprStack.Pop();
                switch (expr)
                {
                    case SubqueryExpression sub:
                        stmtStack.Push(sub.Query);
                        break;
                    case ExistsExpression ex:
                        stmtStack.Push(ex.Subquery);
                        break;
                    case InExpression @in:
                        for (var i = @in.Values.Count - 1; i >= 0; i--)
                        {
                            exprStack.Push(@in.Values[i]);
                        }
                        if (@in.Subquery is not null)
                        {
                            stmtStack.Push(@in.Subquery);
                        }
                        exprStack.Push(@in.Expression);
                        break;
                    case BinaryExpression bin:
                        exprStack.Push(bin.Right);
                        exprStack.Push(bin.Left);
                        break;
                    case UnaryExpression un:
                        exprStack.Push(un.Operand);
                        break;
                    case FunctionCallExpression fn:
                        if (fn.OrderBy is not null)
                        {
                            for (var i = fn.OrderBy.Count - 1; i >= 0; i--)
                            {
                                exprStack.Push(fn.OrderBy[i].Expression);
                            }
                        }
                        if (fn.FilterWhere is not null)
                        {
                            exprStack.Push(fn.FilterWhere);
                        }
                        for (var i = fn.Arguments.Count - 1; i >= 0; i--)
                        {
                            exprStack.Push(fn.Arguments[i]);
                        }
                        break;
                    case CaseWhenExpression cw:
                        if (cw.ElseExpression is not null)
                        {
                            exprStack.Push(cw.ElseExpression);
                        }
                        for (var i = cw.Branches.Count - 1; i >= 0; i--)
                        {
                            exprStack.Push(cw.Branches[i].Result);
                            exprStack.Push(cw.Branches[i].Condition);
                        }
                        if (cw.InputExpression is not null)
                        {
                            exprStack.Push(cw.InputExpression);
                        }
                        break;
                    case CastExpression cast:
                        exprStack.Push(cast.Expression);
                        break;
                    case BetweenExpression bet:
                        exprStack.Push(bet.Upper);
                        exprStack.Push(bet.Lower);
                        exprStack.Push(bet.Expression);
                        break;
                    case IsNullExpression isNull:
                        exprStack.Push(isNull.Expression);
                        break;
                    case QuantifiedComparisonExpression qc:
                        exprStack.Push(qc.Right);
                        exprStack.Push(qc.Left);
                        break;
                    case TupleExpression tup:
                        for (var i = tup.Items.Count - 1; i >= 0; i--)
                        {
                            exprStack.Push(tup.Items[i]);
                        }
                        break;
                    case ArrayLiteralExpression arr:
                        for (var i = arr.Elements.Count - 1; i >= 0; i--)
                        {
                            exprStack.Push(arr.Elements[i]);
                        }
                        break;
                }
            }
        }

        while (stmtStack.Count > 0)
        {
            var statement = stmtStack.Pop();
            var immediate = BuildScopeAliases(statement, parentAliases: null, externalCtes: null);
            foreach (var kv in immediate)
            {
                if (!kv.Value.IsSubquery)
                {
                    map.TryAdd(kv.Key, kv.Value.FullTableName);
                }
            }

            switch (statement)
            {
                case SelectStatement sel:
                    foreach (var cte in sel.WithCtes)
                    {
                        stmtStack.Push(cte.Query);
                    }
                    PushTableSource(sel.FromClause);
                    foreach (var s in sel.AdditionalFromSources)
                    {
                        PushTableSource(s);
                    }
                    foreach (var j in sel.Joins)
                    {
                        PushTableSource(j.Target);
                        if (j.OnCondition is not null)
                        {
                            exprStack.Push(j.OnCondition);
                        }
                    }
                    foreach (var p in sel.Projections)
                    {
                        exprStack.Push(p.Expression);
                    }
                    if (sel.Where is not null)
                    {
                        exprStack.Push(sel.Where);
                    }
                    if (sel.Union is not null)
                    {
                        stmtStack.Push(sel.Union.Select);
                    }
                    break;

                case InsertStatement ins:
                    foreach (var cte in ins.WithCtes)
                    {
                        stmtStack.Push(cte.Query);
                    }
                    if (ins.SelectSource is not null)
                    {
                        stmtStack.Push(ins.SelectSource);
                    }
                    break;

                case UpdateStatement upd:
                    foreach (var cte in upd.WithCtes)
                    {
                        stmtStack.Push(cte.Query);
                    }
                    PushTableSource(upd.FromClause);
                    foreach (var s in upd.AdditionalFromSources)
                    {
                        PushTableSource(s);
                    }
                    foreach (var j in upd.Joins)
                    {
                        PushTableSource(j.Target);
                        if (j.OnCondition is not null)
                        {
                            exprStack.Push(j.OnCondition);
                        }
                    }
                    if (upd.Where is not null)
                    {
                        exprStack.Push(upd.Where);
                    }
                    break;

                case DeleteStatement del:
                    foreach (var cte in del.WithCtes)
                    {
                        stmtStack.Push(cte.Query);
                    }
                    PushTableSource(del.UsingClause);
                    if (del.AdditionalUsingSources is not null)
                    {
                        foreach (var s in del.AdditionalUsingSources)
                        {
                            PushTableSource(s);
                        }
                    }
                    foreach (var j in del.Joins)
                    {
                        PushTableSource(j.Target);
                        if (j.OnCondition is not null)
                        {
                            exprStack.Push(j.OnCondition);
                        }
                    }
                    if (del.Where is not null)
                    {
                        exprStack.Push(del.Where);
                    }
                    break;

                case MergeStatement mrg:
                    foreach (var cte in mrg.WithCtes)
                    {
                        stmtStack.Push(cte.Query);
                    }
                    PushTableSource(mrg.UsingSource);
                    if (mrg.OnCondition is not null)
                    {
                        exprStack.Push(mrg.OnCondition);
                    }
                    foreach (var actExpr in mrg.ActionExpressions)
                    {
                        exprStack.Push(actExpr);
                    }
                    break;
            }

            DrainExpressions();
        }
    }

    public static IReadOnlyDictionary<string, TableAliasTarget> BuildScopeAliases(
        SqlStatement statement,
        IReadOnlyDictionary<string, TableAliasTarget>? parentAliases,
        HashSet<string>? externalCtes)
    {
        var map = new Dictionary<string, TableAliasTarget>(StringComparer.OrdinalIgnoreCase);
        var ctes = externalCtes is not null
            ? new HashSet<string>(externalCtes, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void RegisterCtes(IReadOnlyList<WithCteClause> cteList)
        {
            foreach (var cte in cteList)
            {
                ctes.Add(cte.Name);
            }
        }

        void AddSource(TableSource? source)
        {
            if (source is null)
            {
                return;
            }

            switch (source)
            {
                case NamedTableSource named:
                {
                    var isCte = ctes.Contains(named.TableName) && string.IsNullOrEmpty(named.SchemaName);
                    var hasExplicitAlias = !string.IsNullOrWhiteSpace(named.Alias);
                    var key = hasExplicitAlias
                        ? named.Alias!
                        : (!string.IsNullOrWhiteSpace(named.SchemaName)
                            ? $"{named.SchemaName}.{named.TableName}"
                            : named.TableName);
                    map[key] = new TableAliasTarget(
                        key,
                        named.SchemaName,
                        named.TableName,
                        hasExplicitAlias,
                        isCte,
                        IsSubquery: false,
                        named.Span);
                    break;
                }
                case SubqueryTableSource sub:
                {
                    var key = !string.IsNullOrWhiteSpace(sub.Alias) ? sub.Alias! : $"__subquery_{map.Count + 1}";
                    map[key] = new TableAliasTarget(
                        key,
                        null,
                        key,
                        !string.IsNullOrWhiteSpace(sub.Alias),
                        IsCte: false,
                        IsSubquery: true,
                        sub.Span);
                    break;
                }
                case TableValuedFunctionSource tvf:
                {
                    var key = !string.IsNullOrWhiteSpace(tvf.Alias) ? tvf.Alias! : tvf.FunctionName;
                    map[key] = new TableAliasTarget(
                        key,
                        tvf.SchemaName,
                        tvf.FunctionName,
                        !string.IsNullOrWhiteSpace(tvf.Alias),
                        IsCte: false,
                        IsSubquery: false,
                        tvf.Span);
                    break;
                }
            }
        }

        switch (statement)
        {
            case SelectStatement sel:
                RegisterCtes(sel.WithCtes);
                AddSource(sel.FromClause);
                foreach (var extra in sel.AdditionalFromSources)
                {
                    AddSource(extra);
                }
                foreach (var join in sel.Joins)
                {
                    AddSource(join.Target);
                }
                break;

            case UpdateStatement upd:
                RegisterCtes(upd.WithCtes);
                AddSource(upd.TargetTable);
                AddSource(upd.FromClause);
                foreach (var extra in upd.AdditionalFromSources)
                {
                    AddSource(extra);
                }
                foreach (var join in upd.Joins)
                {
                    AddSource(join.Target);
                }
                break;

            case DeleteStatement del:
                RegisterCtes(del.WithCtes);
                AddSource(del.TargetTable);
                AddSource(del.UsingClause);
                if (del.AdditionalUsingSources is not null)
                {
                    foreach (var extra in del.AdditionalUsingSources)
                    {
                        AddSource(extra);
                    }
                }
                foreach (var join in del.Joins)
                {
                    AddSource(join.Target);
                }
                break;

            case MergeStatement mrg:
                RegisterCtes(mrg.WithCtes);
                AddSource(mrg.TargetTable);
                AddSource(mrg.UsingSource);
                break;

            case InsertStatement ins:
                RegisterCtes(ins.WithCtes);
                AddSource(ins.TargetTable);
                break;
        }

        return map;
    }

    public static IReadOnlyList<ProjectedColumnInfo> ResolveProjectedColumns(
        SelectStatement select,
        SqlSchemaCatalog? catalog)
    {
        var ctes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cte in select.WithCtes)
        {
            ctes.Add(cte.Name);
        }

        var scopeAliases = BuildScopeAliases(select, parentAliases: null, externalCtes: ctes);
        return ResolveProjectionList(select.Projections, scopeAliases, catalog);
    }

    public static IReadOnlyList<ProjectedColumnInfo> ResolveProjectionList(
        IReadOnlyList<SelectProjection> projections,
        IReadOnlyDictionary<string, TableAliasTarget> scopeAliases,
        SqlSchemaCatalog? catalog)
    {
        var results = new List<ProjectedColumnInfo>();

        foreach (var proj in projections)
        {
            if (proj.Expression is StarExpression star)
            {
                if (catalog is not null && TryExpandStar(star, scopeAliases, catalog, out var expanded))
                {
                    results.AddRange(expanded);
                    continue;
                }

                var starOutput = string.IsNullOrEmpty(star.TableQualifier)
                    ? "*"
                    : $"{star.TableQualifier}.*";
                string? starTable = null;
                if (!string.IsNullOrEmpty(star.TableQualifier) &&
                    TryResolveQualifier(star.TableQualifier, scopeAliases, null, out var target))
                {
                    starTable = target.TableName;
                }
                else if (scopeAliases.Count == 1)
                {
                    starTable = scopeAliases.Values.First().TableName;
                }

                results.Add(new ProjectedColumnInfo(
                    starOutput,
                    proj.Alias,
                    starTable,
                    star.TableQualifier,
                    "*",
                    IsWildcard: true,
                    IsComputedExpression: false,
                    proj.Expression,
                    proj.Span));
                continue;
            }

            if (proj.Expression is ColumnRefExpression colRef)
            {
                var resolved = ResolveColumnTarget(colRef, scopeAliases, parentAliases: null, catalog);
                var outputName = !string.IsNullOrEmpty(proj.Alias)
                    ? proj.Alias!
                    : colRef.ColumnName;

                results.Add(new ProjectedColumnInfo(
                    outputName,
                    proj.Alias,
                    resolved?.TableName,
                    colRef.TableQualifier,
                    colRef.ColumnName,
                    IsWildcard: false,
                    IsComputedExpression: false,
                    proj.Expression,
                    proj.Span));
                continue;
            }

            var computedOutput = proj.Alias ?? string.Empty;
            results.Add(new ProjectedColumnInfo(
                computedOutput,
                proj.Alias,
                SourceTableName: null,
                SourceTableAlias: null,
                SourceColumnName: null,
                IsWildcard: false,
                IsComputedExpression: true,
                proj.Expression,
                proj.Span));
        }

        return results;
    }

    private static bool TryExpandStar(
        StarExpression star,
        IReadOnlyDictionary<string, TableAliasTarget> scopeAliases,
        SqlSchemaCatalog catalog,
        out List<ProjectedColumnInfo> expanded)
    {
        expanded = [];

        if (!string.IsNullOrEmpty(star.TableQualifier))
        {
            if (!TryResolveQualifier(star.TableQualifier, scopeAliases, null, out var target) ||
                target.IsCte || target.IsSubquery)
            {
                return false;
            }

            var table = catalog.FindTable(target.TableName, target.SchemaName);
            if (table is null)
            {
                return false;
            }

            foreach (var col in table.Columns)
            {
                expanded.Add(new ProjectedColumnInfo(
                    col.Name,
                    null,
                    table.Name,
                    star.TableQualifier,
                    col.Name,
                    IsWildcard: true,
                    IsComputedExpression: false,
                    star,
                    star.Span));
            }
            return true;
        }

        var concreteTables = scopeAliases.Values
            .Where(t => !t.IsCte && !t.IsSubquery)
            .ToList();
        if (concreteTables.Count == 0 || concreteTables.Count != scopeAliases.Count)
        {
            return false;
        }

        foreach (var target in concreteTables)
        {
            var table = catalog.FindTable(target.TableName, target.SchemaName);
            if (table is null)
            {
                expanded.Clear();
                return false;
            }

            foreach (var col in table.Columns)
            {
                expanded.Add(new ProjectedColumnInfo(
                    col.Name,
                    null,
                    table.Name,
                    target.Alias,
                    col.Name,
                    IsWildcard: true,
                    IsComputedExpression: false,
                    star,
                    star.Span));
            }
        }

        return expanded.Count > 0;
    }

    public static IReadOnlyList<PredicateColumnReference> CollectPredicateColumns(
        SqlStatement statement,
        SqlSchemaCatalog? catalog,
        bool includeNested)
    {
        var results = new List<PredicateColumnReference>();
        var ctes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        VisitStatementPredicates(statement, parentAliases: null, ctes, catalog, includeNested, results);
        return results;
    }

    private static void VisitStatementPredicates(
        SqlStatement statement,
        IReadOnlyDictionary<string, TableAliasTarget>? parentAliases,
        HashSet<string> knownCtes,
        SqlSchemaCatalog? catalog,
        bool includeNested,
        List<PredicateColumnReference> results)
    {
        var localCtes = new HashSet<string>(knownCtes, StringComparer.OrdinalIgnoreCase);
        if (statement is SelectStatement s)
        {
            foreach (var cte in s.WithCtes)
            {
                localCtes.Add(cte.Name);
            }
        }
        else if (statement is InsertStatement ins)
        {
            foreach (var cte in ins.WithCtes)
            {
                localCtes.Add(cte.Name);
            }
        }
        else if (statement is UpdateStatement upd)
        {
            foreach (var cte in upd.WithCtes)
            {
                localCtes.Add(cte.Name);
            }
        }
        else if (statement is DeleteStatement del)
        {
            foreach (var cte in del.WithCtes)
            {
                localCtes.Add(cte.Name);
            }
        }

        var scopeAliases = BuildScopeAliases(statement, parentAliases, localCtes);

        switch (statement)
        {
            case SelectStatement sel:
            {
                var branch = sel;
                while (branch is not null)
                {
                    var branchCtes = ReferenceEquals(branch, sel)
                        ? localCtes
                        : new HashSet<string>(localCtes, StringComparer.OrdinalIgnoreCase);
                    foreach (var cte in branch.WithCtes)
                    {
                        branchCtes.Add(cte.Name);
                    }
                    var branchScope = ReferenceEquals(branch, sel)
                        ? scopeAliases
                        : BuildScopeAliases(branch, parentAliases, branchCtes);

                    if (includeNested)
                    {
                        foreach (var cte in branch.WithCtes)
                        {
                            VisitStatementPredicates(cte.Query, parentAliases: null, branchCtes, catalog, includeNested, results);
                        }

                        foreach (var proj in branch.Projections)
                        {
                            VisitNestedQueriesInExpression(proj.Expression, branchScope, branchCtes, catalog, results);
                        }

                        VisitTableSourceSubqueries(branch.FromClause, branchScope, branchCtes, catalog, results);
                        foreach (var src in branch.AdditionalFromSources)
                        {
                            VisitTableSourceSubqueries(src, branchScope, branchCtes, catalog, results);
                        }
                    }

                    foreach (var join in branch.Joins)
                    {
                        if (includeNested)
                        {
                            VisitTableSourceSubqueries(join.Target, branchScope, branchCtes, catalog, results);
                        }

                        if (join.OnCondition is not null)
                        {
                            ExtractPredicateColumns(
                                join.OnCondition,
                                PredicateClauseOrigin.JoinOn,
                                branchScope,
                                parentAliases,
                                catalog,
                                branchCtes,
                                includeNested,
                                results);
                        }
                    }

                    if (branch.Where is not null)
                    {
                        ExtractPredicateColumns(
                            branch.Where,
                            PredicateClauseOrigin.Where,
                            branchScope,
                            parentAliases,
                            catalog,
                            branchCtes,
                            includeNested,
                            results);
                    }

                    if (!includeNested)
                    {
                        break;
                    }

                    branch = branch.Union?.Select;
                }
                break;
            }

            case UpdateStatement upd:
                if (includeNested)
                {
                    foreach (var cte in upd.WithCtes)
                    {
                        VisitStatementPredicates(cte.Query, parentAliases: null, localCtes, catalog, includeNested, results);
                    }

                    VisitTableSourceSubqueries(upd.FromClause, scopeAliases, localCtes, catalog, results);
                    foreach (var src in upd.AdditionalFromSources)
                    {
                        VisitTableSourceSubqueries(src, scopeAliases, localCtes, catalog, results);
                    }
                }

                foreach (var join in upd.Joins)
                {
                    if (includeNested)
                    {
                        VisitTableSourceSubqueries(join.Target, scopeAliases, localCtes, catalog, results);
                    }

                    if (join.OnCondition is not null)
                    {
                        ExtractPredicateColumns(
                            join.OnCondition,
                            PredicateClauseOrigin.JoinOn,
                            scopeAliases,
                            parentAliases,
                            catalog,
                            localCtes,
                            includeNested,
                            results);
                    }
                }

                if (upd.Where is not null)
                {
                    ExtractPredicateColumns(
                        upd.Where,
                        PredicateClauseOrigin.Where,
                        scopeAliases,
                        parentAliases,
                        catalog,
                        localCtes,
                        includeNested,
                        results);
                }
                break;

            case DeleteStatement del:
                if (includeNested)
                {
                    foreach (var cte in del.WithCtes)
                    {
                        VisitStatementPredicates(cte.Query, parentAliases: null, localCtes, catalog, includeNested, results);
                    }

                    VisitTableSourceSubqueries(del.UsingClause, scopeAliases, localCtes, catalog, results);
                    if (del.AdditionalUsingSources is not null)
                    {
                        foreach (var src in del.AdditionalUsingSources)
                        {
                            VisitTableSourceSubqueries(src, scopeAliases, localCtes, catalog, results);
                        }
                    }
                }

                foreach (var join in del.Joins)
                {
                    if (includeNested)
                    {
                        VisitTableSourceSubqueries(join.Target, scopeAliases, localCtes, catalog, results);
                    }

                    if (join.OnCondition is not null)
                    {
                        ExtractPredicateColumns(
                            join.OnCondition,
                            PredicateClauseOrigin.JoinOn,
                            scopeAliases,
                            parentAliases,
                            catalog,
                            localCtes,
                            includeNested,
                            results);
                    }
                }

                if (del.Where is not null)
                {
                    ExtractPredicateColumns(
                        del.Where,
                        PredicateClauseOrigin.Where,
                        scopeAliases,
                        parentAliases,
                        catalog,
                        localCtes,
                        includeNested,
                        results);
                }
                break;

            case MergeStatement mrg:
                if (includeNested)
                {
                    foreach (var cte in mrg.WithCtes)
                    {
                        VisitStatementPredicates(cte.Query, parentAliases: null, localCtes, catalog, includeNested, results);
                    }
                    VisitTableSourceSubqueries(mrg.UsingSource, scopeAliases, localCtes, catalog, results);
                }
                if (mrg.OnCondition is not null)
                {
                    ExtractPredicateColumns(
                        mrg.OnCondition,
                        PredicateClauseOrigin.JoinOn,
                        scopeAliases,
                        parentAliases,
                        catalog,
                        localCtes,
                        includeNested,
                        results);
                }
                if (includeNested)
                {
                    foreach (var actExpr in mrg.ActionExpressions)
                    {
                        VisitNestedQueriesInExpression(actExpr, scopeAliases, localCtes, catalog, results);
                    }
                }
                break;

            case InsertStatement ins when includeNested:
                foreach (var cte in ins.WithCtes)
                {
                    VisitStatementPredicates(cte.Query, parentAliases: null, localCtes, catalog, includeNested, results);
                }

                if (ins.SelectSource is not null)
                {
                    VisitStatementPredicates(ins.SelectSource, parentAliases, localCtes, catalog, includeNested, results);
                }
                break;
        }
    }

    private static void VisitTableSourceSubqueries(
        TableSource? source,
        IReadOnlyDictionary<string, TableAliasTarget> scopeAliases,
        HashSet<string> knownCtes,
        SqlSchemaCatalog? catalog,
        List<PredicateColumnReference> results)
    {
        if (source is SubqueryTableSource sub)
        {
            VisitStatementPredicates(sub.Subquery, scopeAliases, knownCtes, catalog, includeNested: true, results);
        }
    }

    private static void VisitNestedQueriesInExpression(
        SqlExpression root,
        IReadOnlyDictionary<string, TableAliasTarget> scopeAliases,
        HashSet<string> knownCtes,
        SqlSchemaCatalog? catalog,
        List<PredicateColumnReference> results)
    {
        var stack = new Stack<SqlExpression>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var expr = stack.Pop();
            switch (expr)
            {
                case SubqueryExpression sub:
                    VisitStatementPredicates(sub.Query, scopeAliases, knownCtes, catalog, includeNested: true, results);
                    break;
                case ExistsExpression ex:
                    VisitStatementPredicates(ex.Subquery, scopeAliases, knownCtes, catalog, includeNested: true, results);
                    break;
                case InExpression @in:
                    if (@in.Subquery is not null)
                    {
                        VisitStatementPredicates(@in.Subquery, scopeAliases, knownCtes, catalog, includeNested: true, results);
                    }
                    stack.Push(@in.Expression);
                    break;
                case BinaryExpression bin:
                    stack.Push(bin.Right);
                    stack.Push(bin.Left);
                    break;
                case UnaryExpression un:
                    stack.Push(un.Operand);
                    break;
                case FunctionCallExpression fn:
                    if (fn.OrderBy is not null)
                    {
                        for (var i = fn.OrderBy.Count - 1; i >= 0; i--)
                        {
                            stack.Push(fn.OrderBy[i].Expression);
                        }
                    }
                    if (fn.FilterWhere is not null)
                    {
                        stack.Push(fn.FilterWhere);
                    }
                    for (var i = fn.Arguments.Count - 1; i >= 0; i--)
                    {
                        stack.Push(fn.Arguments[i]);
                    }
                    break;
                case CaseWhenExpression cw:
                    if (cw.ElseExpression is not null)
                    {
                        stack.Push(cw.ElseExpression);
                    }
                    for (var i = cw.Branches.Count - 1; i >= 0; i--)
                    {
                        stack.Push(cw.Branches[i].Result);
                        stack.Push(cw.Branches[i].Condition);
                    }
                    if (cw.InputExpression is not null)
                    {
                        stack.Push(cw.InputExpression);
                    }
                    break;
                case CastExpression cast:
                    stack.Push(cast.Expression);
                    break;
                case IsNullExpression isNull:
                    stack.Push(isNull.Expression);
                    break;
                case BetweenExpression bet:
                    stack.Push(bet.Upper);
                    stack.Push(bet.Lower);
                    stack.Push(bet.Expression);
                    break;
                case QuantifiedComparisonExpression qc:
                    stack.Push(qc.Right);
                    stack.Push(qc.Left);
                    break;
                case TupleExpression tup:
                    for (var i = tup.Items.Count - 1; i >= 0; i--)
                    {
                        stack.Push(tup.Items[i]);
                    }
                    break;
                case ArrayLiteralExpression arr:
                    for (var i = arr.Elements.Count - 1; i >= 0; i--)
                    {
                        stack.Push(arr.Elements[i]);
                    }
                    break;
            }
        }
    }

    private static void ExtractPredicateColumns(
        SqlExpression root,
        PredicateClauseOrigin origin,
        IReadOnlyDictionary<string, TableAliasTarget> scopeAliases,
        IReadOnlyDictionary<string, TableAliasTarget>? parentAliases,
        SqlSchemaCatalog? catalog,
        HashSet<string> knownCtes,
        bool includeNested,
        List<PredicateColumnReference> results)
    {
        var stack = new Stack<SqlExpression>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var expr = stack.Pop();
            switch (expr)
            {
                case ColumnRefExpression colRef:
                {
                    var target = ResolveColumnTarget(colRef, scopeAliases, parentAliases, catalog);
                    results.Add(new PredicateColumnReference(
                        target?.TableName,
                        target?.SchemaName ?? colRef.SchemaName,
                        colRef.ColumnName,
                        colRef.TableQualifier ?? target?.Alias,
                        origin,
                        IsResolved: target is not null,
                        IsCteColumn: target?.IsCte ?? false,
                        colRef.Span));
                    break;
                }

                case BinaryExpression bin:
                    stack.Push(bin.Right);
                    stack.Push(bin.Left);
                    break;

                case UnaryExpression un:
                    stack.Push(un.Operand);
                    break;

                case FunctionCallExpression fn:
                    if (fn.OrderBy is not null)
                    {
                        for (var i = fn.OrderBy.Count - 1; i >= 0; i--)
                        {
                            stack.Push(fn.OrderBy[i].Expression);
                        }
                    }
                    if (fn.FilterWhere is not null)
                    {
                        stack.Push(fn.FilterWhere);
                    }
                    for (var i = fn.Arguments.Count - 1; i >= 0; i--)
                    {
                        stack.Push(fn.Arguments[i]);
                    }
                    break;

                case CaseWhenExpression cw:
                    if (cw.ElseExpression is not null)
                    {
                        stack.Push(cw.ElseExpression);
                    }
                    for (var i = cw.Branches.Count - 1; i >= 0; i--)
                    {
                        stack.Push(cw.Branches[i].Result);
                        stack.Push(cw.Branches[i].Condition);
                    }
                    if (cw.InputExpression is not null)
                    {
                        stack.Push(cw.InputExpression);
                    }
                    break;

                case InExpression @in:
                    for (var i = @in.Values.Count - 1; i >= 0; i--)
                    {
                        stack.Push(@in.Values[i]);
                    }
                    if (includeNested && @in.Subquery is not null)
                    {
                        VisitStatementPredicates(@in.Subquery, scopeAliases, knownCtes, catalog, includeNested: true, results);
                    }
                    stack.Push(@in.Expression);
                    break;

                case IsNullExpression isNull:
                    stack.Push(isNull.Expression);
                    break;

                case BetweenExpression bet:
                    stack.Push(bet.Upper);
                    stack.Push(bet.Lower);
                    stack.Push(bet.Expression);
                    break;

                case CastExpression cast:
                    stack.Push(cast.Expression);
                    break;

                case QuantifiedComparisonExpression qc:
                    stack.Push(qc.Right);
                    stack.Push(qc.Left);
                    break;

                case SubqueryExpression sub when includeNested:
                    VisitStatementPredicates(sub.Query, scopeAliases, knownCtes, catalog, includeNested: true, results);
                    break;

                case ExistsExpression ex when includeNested:
                    VisitStatementPredicates(ex.Subquery, scopeAliases, knownCtes, catalog, includeNested: true, results);
                    break;

                case TupleExpression tup:
                    for (var i = tup.Items.Count - 1; i >= 0; i--)
                    {
                        stack.Push(tup.Items[i]);
                    }
                    break;

                case ArrayLiteralExpression arr:
                    for (var i = arr.Elements.Count - 1; i >= 0; i--)
                    {
                        stack.Push(arr.Elements[i]);
                    }
                    break;
            }
        }
    }

    private static TableAliasTarget? ResolveColumnTarget(
        ColumnRefExpression colRef,
        IReadOnlyDictionary<string, TableAliasTarget> scopeAliases,
        IReadOnlyDictionary<string, TableAliasTarget>? parentAliases,
        SqlSchemaCatalog? catalog)
    {
        if (!string.IsNullOrEmpty(colRef.SchemaName) && !string.IsNullOrEmpty(colRef.TableQualifier))
        {
            var qualifiedKey = $"{colRef.SchemaName}.{colRef.TableQualifier}";
            if (TryResolveQualifier(qualifiedKey, scopeAliases, parentAliases, out var schemaTarget))
            {
                return schemaTarget;
            }
        }

        if (!string.IsNullOrEmpty(colRef.TableQualifier))
        {
            if (TryResolveQualifier(colRef.TableQualifier, scopeAliases, parentAliases, out var direct))
            {
                return direct;
            }

            var byTable = scopeAliases.Values
                .Where(v =>
                    string.Equals(v.TableName, colRef.TableQualifier, StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrEmpty(colRef.SchemaName) || string.Equals(v.SchemaName, colRef.SchemaName, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (byTable.Count == 1)
            {
                return byTable[0];
            }

            return null;
        }

        if (scopeAliases.Count == 1)
        {
            return scopeAliases.Values.First();
        }

        if (catalog is not null)
        {
            var matchingTargets = scopeAliases.Values
                .Where(t => !t.IsCte && !t.IsSubquery)
                .Where(t => catalog.FindTable(t.TableName, t.SchemaName)?.FindColumn(colRef.ColumnName) is not null)
                .ToList();

            if (matchingTargets.Count == 1)
            {
                return matchingTargets[0];
            }
        }

        return null;
    }

    private static bool TryResolveQualifier(
        string qualifier,
        IReadOnlyDictionary<string, TableAliasTarget> scopeAliases,
        IReadOnlyDictionary<string, TableAliasTarget>? parentAliases,
        out TableAliasTarget target)
    {
        if (scopeAliases.TryGetValue(qualifier, out var local))
        {
            target = local;
            return true;
        }

        if (parentAliases is not null && parentAliases.TryGetValue(qualifier, out var parent))
        {
            target = parent;
            return true;
        }

        var dotIdx = qualifier.LastIndexOf('.');
        if (dotIdx > 0 && dotIdx < qualifier.Length - 1)
        {
            var qSchema = qualifier[..dotIdx];
            var qTable = qualifier[(dotIdx + 1)..];

            var matched = scopeAliases.Values.FirstOrDefault(v =>
                !v.HasExplicitAlias &&
                string.Equals(v.SchemaName, qSchema, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(v.TableName, qTable, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                target = matched;
                return true;
            }

            if (parentAliases is not null)
            {
                matched = parentAliases.Values.FirstOrDefault(v =>
                    !v.HasExplicitAlias &&
                    string.Equals(v.SchemaName, qSchema, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(v.TableName, qTable, StringComparison.OrdinalIgnoreCase));
                if (matched is not null)
                {
                    target = matched;
                    return true;
                }
            }
        }
        else if (dotIdx < 0)
        {
            var localMatches = scopeAliases.Values
                .Where(v => !v.HasExplicitAlias && string.Equals(v.TableName, qualifier, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (localMatches.Count == 1)
            {
                target = localMatches[0];
                return true;
            }
            if (localMatches.Count > 1)
            {
                target = default!;
                return false;
            }

            if (parentAliases is not null)
            {
                var parentMatches = parentAliases.Values
                    .Where(v => !v.HasExplicitAlias && string.Equals(v.TableName, qualifier, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (parentMatches.Count == 1)
                {
                    target = parentMatches[0];
                    return true;
                }
            }
        }

        target = null!;
        return false;
    }

    public static IReadOnlyList<string> CollectTableNames(SqlStatement statement, bool includeCtes)
    {
        var tables = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ctes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        VisitStatementTables(statement, ctes, includeCtes, tables, seen);
        return tables;
    }

    private static void VisitStatementTables(
        SqlStatement statement,
        HashSet<string> knownCtes,
        bool includeCtes,
        List<string> tables,
        HashSet<string> seen)
    {
        var localCtes = new HashSet<string>(knownCtes, StringComparer.OrdinalIgnoreCase);

        void AddTableName(string? schema, string name)
        {
            if (!includeCtes && string.IsNullOrEmpty(schema) && localCtes.Contains(name))
            {
                return;
            }

            var full = string.IsNullOrEmpty(schema) ? name : $"{schema}.{name}";
            if (seen.Add(full))
            {
                tables.Add(full);
            }
        }

        void VisitSource(TableSource? src)
        {
            switch (src)
            {
                case NamedTableSource named:
                    AddTableName(named.SchemaName, named.TableName);
                    break;
                case SubqueryTableSource sub:
                    VisitStatementTables(sub.Subquery, localCtes, includeCtes, tables, seen);
                    break;
            }
        }

        switch (statement)
        {
            case SelectStatement sel:
            {
                var branch = sel;
                while (branch is not null)
                {
                    foreach (var cte in branch.WithCtes)
                    {
                        localCtes.Add(cte.Name);
                        VisitStatementTables(cte.Query, localCtes, includeCtes, tables, seen);
                    }

                    VisitSource(branch.FromClause);
                    foreach (var extra in branch.AdditionalFromSources)
                    {
                        VisitSource(extra);
                    }
                    foreach (var join in branch.Joins)
                    {
                        VisitSource(join.Target);
                    }

                    foreach (var proj in branch.Projections)
                    {
                        VisitExpressionTables(proj.Expression, localCtes, includeCtes, tables, seen);
                    }
                    if (branch.Where is not null)
                    {
                        VisitExpressionTables(branch.Where, localCtes, includeCtes, tables, seen);
                    }
                    branch = branch.Union?.Select;
                }
                break;
            }

            case InsertStatement ins:
                foreach (var cte in ins.WithCtes)
                {
                    localCtes.Add(cte.Name);
                    VisitStatementTables(cte.Query, localCtes, includeCtes, tables, seen);
                }
                AddTableName(ins.TargetTable.SchemaName, ins.TargetTable.TableName);
                if (ins.SelectSource is not null)
                {
                    VisitStatementTables(ins.SelectSource, localCtes, includeCtes, tables, seen);
                }
                break;

            case UpdateStatement upd:
                foreach (var cte in upd.WithCtes)
                {
                    localCtes.Add(cte.Name);
                    VisitStatementTables(cte.Query, localCtes, includeCtes, tables, seen);
                }
                if (upd.FromClause is null)
                {
                    AddTableName(upd.TargetTable.SchemaName, upd.TargetTable.TableName);
                }
                else
                {
                    VisitSource(upd.FromClause);
                    foreach (var extra in upd.AdditionalFromSources)
                    {
                        VisitSource(extra);
                    }
                    var isAliasInFrom =
                        (upd.FromClause.Alias is not null && string.Equals(upd.FromClause.Alias, upd.TargetTable.TableName, StringComparison.OrdinalIgnoreCase)) ||
                        upd.Joins.Any(j => j.Target.Alias is not null && string.Equals(j.Target.Alias, upd.TargetTable.TableName, StringComparison.OrdinalIgnoreCase));
                    if (!isAliasInFrom)
                    {
                        AddTableName(upd.TargetTable.SchemaName, upd.TargetTable.TableName);
                    }
                }
                foreach (var join in upd.Joins)
                {
                    VisitSource(join.Target);
                }
                if (upd.Where is not null)
                {
                    VisitExpressionTables(upd.Where, localCtes, includeCtes, tables, seen);
                }
                break;

            case DeleteStatement del:
                foreach (var cte in del.WithCtes)
                {
                    localCtes.Add(cte.Name);
                    VisitStatementTables(cte.Query, localCtes, includeCtes, tables, seen);
                }
                AddTableName(del.TargetTable.SchemaName, del.TargetTable.TableName);
                VisitSource(del.UsingClause);
                if (del.AdditionalUsingSources is not null)
                {
                    foreach (var extra in del.AdditionalUsingSources)
                    {
                        VisitSource(extra);
                    }
                }
                foreach (var join in del.Joins)
                {
                    VisitSource(join.Target);
                }
                if (del.Where is not null)
                {
                    VisitExpressionTables(del.Where, localCtes, includeCtes, tables, seen);
                }
                break;

            case MergeStatement mrg:
                foreach (var cte in mrg.WithCtes)
                {
                    localCtes.Add(cte.Name);
                    VisitStatementTables(cte.Query, localCtes, includeCtes, tables, seen);
                }
                AddTableName(mrg.TargetTable.SchemaName, mrg.TargetTable.TableName);
                VisitSource(mrg.UsingSource);
                if (mrg.OnCondition is not null)
                {
                    VisitExpressionTables(mrg.OnCondition, localCtes, includeCtes, tables, seen);
                }
                foreach (var actExpr in mrg.ActionExpressions)
                {
                    VisitExpressionTables(actExpr, localCtes, includeCtes, tables, seen);
                }
                break;

            case CreateTableStatement ct:
                AddTableName(ct.SchemaName, ct.TableName);
                break;

            case CreateIndexStatement ci:
                AddTableName(ci.SchemaName, ci.TableName);
                break;
        }
    }

    private static void VisitExpressionTables(
        SqlExpression root,
        HashSet<string> knownCtes,
        bool includeCtes,
        List<string> tables,
        HashSet<string> seen)
    {
        var stack = new Stack<SqlExpression>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var expr = stack.Pop();
            switch (expr)
            {
                case SubqueryExpression sub:
                    VisitStatementTables(sub.Query, knownCtes, includeCtes, tables, seen);
                    break;
                case ExistsExpression ex:
                    VisitStatementTables(ex.Subquery, knownCtes, includeCtes, tables, seen);
                    break;
                case InExpression @in:
                    for (var i = @in.Values.Count - 1; i >= 0; i--)
                    {
                        stack.Push(@in.Values[i]);
                    }
                    if (@in.Subquery is not null)
                    {
                        VisitStatementTables(@in.Subquery, knownCtes, includeCtes, tables, seen);
                    }
                    stack.Push(@in.Expression);
                    break;
                case BinaryExpression bin:
                    stack.Push(bin.Right);
                    stack.Push(bin.Left);
                    break;
                case UnaryExpression un:
                    stack.Push(un.Operand);
                    break;
                case FunctionCallExpression fn:
                    if (fn.OrderBy is not null)
                    {
                        for (var i = fn.OrderBy.Count - 1; i >= 0; i--)
                        {
                            stack.Push(fn.OrderBy[i].Expression);
                        }
                    }
                    if (fn.FilterWhere is not null)
                    {
                        stack.Push(fn.FilterWhere);
                    }
                    for (var i = fn.Arguments.Count - 1; i >= 0; i--)
                    {
                        stack.Push(fn.Arguments[i]);
                    }
                    break;
                case CaseWhenExpression cw:
                    if (cw.ElseExpression is not null)
                    {
                        stack.Push(cw.ElseExpression);
                    }
                    for (var i = cw.Branches.Count - 1; i >= 0; i--)
                    {
                        stack.Push(cw.Branches[i].Result);
                        stack.Push(cw.Branches[i].Condition);
                    }
                    if (cw.InputExpression is not null)
                    {
                        stack.Push(cw.InputExpression);
                    }
                    break;
                case CastExpression cast:
                    stack.Push(cast.Expression);
                    break;
                case IsNullExpression isNull:
                    stack.Push(isNull.Expression);
                    break;
                case BetweenExpression bet:
                    stack.Push(bet.Upper);
                    stack.Push(bet.Lower);
                    stack.Push(bet.Expression);
                    break;
                case QuantifiedComparisonExpression qc:
                    stack.Push(qc.Right);
                    stack.Push(qc.Left);
                    break;
                case TupleExpression tup:
                    for (var i = tup.Items.Count - 1; i >= 0; i--)
                    {
                        stack.Push(tup.Items[i]);
                    }
                    break;
                case ArrayLiteralExpression arr:
                    for (var i = arr.Elements.Count - 1; i >= 0; i--)
                    {
                        stack.Push(arr.Elements[i]);
                    }
                    break;
            }
        }
    }

    public static string FormatExpression(SqlExpression root)
    {
        var sb = new StringBuilder();
        var stack = new Stack<object>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var item = stack.Pop();
            if (item is string text)
            {
                sb.Append(text);
                continue;
            }

            switch ((SqlExpression)item)
            {
                case ColumnRefExpression col:
                    sb.Append(string.IsNullOrEmpty(col.SchemaName)
                        ? (string.IsNullOrEmpty(col.TableQualifier) ? col.ColumnName : $"{col.TableQualifier}.{col.ColumnName}")
                        : $"{col.SchemaName}.{col.TableQualifier}.{col.ColumnName}");
                    break;
                case StarExpression star:
                    sb.Append(string.IsNullOrEmpty(star.TableQualifier) ? "*" : $"{star.TableQualifier}.*");
                    break;
                case LiteralExpression lit:
                    sb.Append(lit.RawText);
                    break;
                case ParameterExpression param:
                    sb.Append(param.RawText);
                    break;
                case UnaryExpression un:
                    stack.Push(un.Operand);
                    stack.Push(un.Operator.Equals("NOT", StringComparison.OrdinalIgnoreCase) ? "NOT " : un.Operator);
                    break;
                case BinaryExpression bin:
                    stack.Push(bin.Right);
                    stack.Push($" {bin.Operator} ");
                    stack.Push(bin.Left);
                    break;
                case FunctionCallExpression fn:
                {
                    var prefix = string.IsNullOrEmpty(fn.SchemaName) ? fn.FunctionName : $"{fn.SchemaName}.{fn.FunctionName}";
                    var distinct = fn.IsDistinct ? "DISTINCT " : string.Empty;
                    stack.Push(")");
                    if (fn.IsStarArgument)
                    {
                        stack.Push("*");
                    }
                    else
                    {
                        for (var i = fn.Arguments.Count - 1; i >= 0; i--)
                        {
                            if (i < fn.Arguments.Count - 1)
                            {
                                stack.Push(", ");
                            }
                            stack.Push(fn.Arguments[i]);
                        }
                    }
                    stack.Push($"{prefix}({distinct}");
                    break;
                }
                case CastExpression cast:
                    if (cast.IsPostgresDoubleColon)
                    {
                        stack.Push($"::{cast.TargetType}");
                        stack.Push(cast.Expression);
                    }
                    else
                    {
                        stack.Push(")");
                        stack.Push($" AS {cast.TargetType}");
                        stack.Push(cast.Expression);
                        stack.Push("CAST(");
                    }
                    break;
                case CaseWhenExpression cw:
                    stack.Push(" END");
                    if (cw.ElseExpression is not null)
                    {
                        stack.Push(cw.ElseExpression);
                        stack.Push(" ELSE ");
                    }
                    for (var i = cw.Branches.Count - 1; i >= 0; i--)
                    {
                        stack.Push(cw.Branches[i].Result);
                        stack.Push(" THEN ");
                        stack.Push(cw.Branches[i].Condition);
                        stack.Push(" WHEN ");
                    }
                    if (cw.InputExpression is not null)
                    {
                        stack.Push(cw.InputExpression);
                        stack.Push(" ");
                    }
                    stack.Push("CASE");
                    break;
                case IsNullExpression isNull:
                    stack.Push(isNull.IsNegated ? " IS NOT NULL" : " IS NULL");
                    stack.Push(isNull.Expression);
                    break;
                case BetweenExpression bet:
                    stack.Push(bet.Upper);
                    stack.Push(" AND ");
                    stack.Push(bet.Lower);
                    stack.Push(bet.IsNegated ? " NOT BETWEEN " : " BETWEEN ");
                    stack.Push(bet.Expression);
                    break;
                case InExpression @in:
                    if (@in.Subquery is not null)
                    {
                        stack.Push(@in.IsNegated ? " NOT IN (SELECT ...)" : " IN (SELECT ...)");
                        stack.Push(@in.Expression);
                    }
                    else
                    {
                        stack.Push(")");
                        for (var i = @in.Values.Count - 1; i >= 0; i--)
                        {
                            if (i < @in.Values.Count - 1)
                            {
                                stack.Push(", ");
                            }
                            stack.Push(@in.Values[i]);
                        }
                        stack.Push(@in.IsNegated ? " NOT IN (" : " IN (");
                        stack.Push(@in.Expression);
                    }
                    break;
                case SubqueryExpression:
                    sb.Append("(SELECT ...)");
                    break;
                case ExistsExpression ex:
                    sb.Append($"{(ex.IsNegated ? "NOT " : "")}EXISTS (SELECT ...)");
                    break;
                case TupleExpression tup:
                    stack.Push(")");
                    for (var i = tup.Items.Count - 1; i >= 0; i--)
                    {
                        if (i < tup.Items.Count - 1)
                        {
                            stack.Push(", ");
                        }
                        stack.Push(tup.Items[i]);
                    }
                    stack.Push("(");
                    break;
                case ArrayLiteralExpression arr:
                    stack.Push("]");
                    for (var i = arr.Elements.Count - 1; i >= 0; i--)
                    {
                        if (i < arr.Elements.Count - 1)
                        {
                            stack.Push(", ");
                        }
                        stack.Push(arr.Elements[i]);
                    }
                    stack.Push("ARRAY[");
                    break;
                default:
                    sb.Append(item.ToString());
                    break;
            }
        }

        return sb.ToString();
    }
}

#endregion

#region DDL Schema Catalog

public sealed record ColumnSchema(
    string Name,
    string DataType,
    bool IsNullable,
    bool IsPrimaryKey,
    bool IsUnique,
    bool IsAutoIncrement,
    string? DefaultValue,
    string? ReferencesTable,
    string? ReferencesColumn,
    int Line,
    int Column);

public sealed record IndexSchema(
    string Name,
    string TableName,
    string? SchemaName,
    IReadOnlyList<string> Columns,
    IReadOnlyList<string> IncludeColumns,
    bool IsUnique,
    bool IsPrimaryKey,
    bool IsAutoCreated,
    string? UsingMethod,
    string? FilterPredicateSql,
    int Line,
    int Column);

public sealed record ForeignKeySchema(
    string? ConstraintName,
    IReadOnlyList<string> Columns,
    string ReferencedTable,
    string? ReferencedSchema,
    IReadOnlyList<string> ReferencedColumns);

/// <summary>
/// Parsed DDL schema representation for a single SQL table, including columns, constraints, and covering indexes.
/// </summary>
public sealed class TableSchema
{
    private readonly Dictionary<string, ColumnSchema> _columnsByName;

    public string? SchemaName { get; }
    public string Name { get; }
    public string FullName => string.IsNullOrEmpty(SchemaName) ? Name : $"{SchemaName}.{Name}";
    public string? SourceFilePath { get; }
    public int Line { get; }
    public int Column { get; }
    public IReadOnlyList<ColumnSchema> Columns { get; }
    public IReadOnlyList<IndexSchema> Indexes { get; }
    public IReadOnlyList<string> PrimaryKeyColumns { get; }
    public IReadOnlyList<ForeignKeySchema> ForeignKeys { get; }

    public TableSchema(
        string? schemaName,
        string name,
        IReadOnlyList<ColumnSchema> columns,
        IReadOnlyList<IndexSchema> indexes,
        IReadOnlyList<string> primaryKeyColumns,
        IReadOnlyList<ForeignKeySchema> foreignKeys,
        string? sourceFilePath = null,
        int line = 1,
        int column = 1)
    {
        SchemaName = schemaName;
        Name = name;
        Columns = columns;
        Indexes = indexes;
        PrimaryKeyColumns = primaryKeyColumns;
        ForeignKeys = foreignKeys;
        SourceFilePath = sourceFilePath;
        Line = line;
        Column = column;

        _columnsByName = new Dictionary<string, ColumnSchema>(StringComparer.OrdinalIgnoreCase);
        foreach (var col in columns)
        {
            _columnsByName[col.Name] = col;
        }
    }

    public ColumnSchema? FindColumn(string columnName) =>
        _columnsByName.TryGetValue(columnName, out var col) ? col : null;

    public bool TryGetColumn(string columnName, out ColumnSchema column) =>
        _columnsByName.TryGetValue(columnName, out column!);

    /// <summary>
    /// Returns true when <paramref name="columnName"/> is the leading column of at least one index
    /// (explicit CREATE INDEX, auto-indexed PRIMARY KEY, or auto-indexed UNIQUE constraint).
    /// </summary>
    public bool IsColumnIndexed(string columnName)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            return false;
        }

        foreach (var idx in Indexes)
        {
            if (idx.Columns.Count > 0 &&
                string.Equals(idx.Columns[0], columnName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Static catalog of SQL tables, columns, and indexes extracted from DDL migration scripts.
/// </summary>
public sealed class SqlSchemaCatalog
{
    private readonly Dictionary<string, TableSchema> _tablesByFullName;
    private readonly Dictionary<string, List<TableSchema>> _tablesByShortName;

    public IReadOnlyList<TableSchema> Tables { get; }
    public IReadOnlyList<IndexSchema> Indexes { get; }
    public IReadOnlyList<SqlParseDiagnostic> Diagnostics { get; }

    public SqlSchemaCatalog(
        IReadOnlyList<TableSchema> tables,
        IReadOnlyList<IndexSchema> indexes,
        IReadOnlyList<SqlParseDiagnostic>? diagnostics = null)
    {
        Tables = tables;
        Indexes = indexes;
        Diagnostics = diagnostics ?? [];

        _tablesByFullName = new Dictionary<string, TableSchema>(StringComparer.OrdinalIgnoreCase);
        _tablesByShortName = new Dictionary<string, List<TableSchema>>(StringComparer.OrdinalIgnoreCase);

        foreach (var table in tables)
        {
            _tablesByFullName[table.FullName] = table;
            if (!_tablesByShortName.TryGetValue(table.Name, out var list))
            {
                list = [];
                _tablesByShortName[table.Name] = list;
            }
            list.Add(table);
        }
    }

    public static SqlSchemaCatalog Empty { get; } = new([], []);

    public TableSchema? FindTable(string tableName, string? schemaName = null)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(schemaName))
        {
            return _tablesByFullName.TryGetValue($"{schemaName}.{tableName}", out var exact)
                ? exact
                : null;
        }

        if (_tablesByFullName.TryGetValue(tableName, out var direct))
        {
            return direct;
        }

        var dotIdx = tableName.LastIndexOf('.');
        if (dotIdx > 0 && dotIdx < tableName.Length - 1)
        {
            var shortName = tableName[(dotIdx + 1)..];
            if (_tablesByShortName.TryGetValue(shortName, out var shortMatches) && shortMatches.Count == 1)
            {
                return shortMatches[0];
            }
        }

        if (_tablesByShortName.TryGetValue(tableName, out var matches) && matches.Count > 0)
        {
            return matches[0];
        }

        return null;
    }

    public bool TryGetTable(string tableName, out TableSchema table)
    {
        var found = FindTable(tableName);
        if (found is not null)
        {
            table = found;
            return true;
        }

        table = null!;
        return false;
    }

    public bool TryGetTable(string? schemaName, string tableName, out TableSchema table)
    {
        var found = FindTable(tableName, schemaName);
        if (found is not null)
        {
            table = found;
            return true;
        }

        table = null!;
        return false;
    }

    public bool IsColumnIndexed(string tableName, string columnName, string? schemaName = null)
    {
        var table = FindTable(tableName, schemaName);
        return table is not null && table.IsColumnIndexed(columnName);
    }
}

/// <summary>
/// Builds a <see cref="SqlSchemaCatalog"/> from one or more SQL DDL scripts or `.sql` files,
/// automatically indexing PRIMARY KEY and UNIQUE columns alongside explicit CREATE INDEX statements.
/// </summary>
public sealed class SqlDdlCatalogBuilder
{
    private sealed class MutableTableEntry
    {
        public string? SchemaName;
        public string TableName = string.Empty;
        public string? SourceFilePath;
        public int Line;
        public int Column;
        public List<ColumnDefinition> Columns = [];
        public List<TableConstraintDefinition> Constraints = [];
    }

    private readonly List<MutableTableEntry> _tableEntries = [];
    private readonly List<CreateIndexStatement> _explicitIndexes = [];
    private readonly List<SqlParseDiagnostic> _diagnostics = [];

    public static SqlSchemaCatalog FromSql(string sql, string? filePath = null)
    {
        var builder = new SqlDdlCatalogBuilder();
        builder.AddSql(sql, filePath);
        return builder.Build();
    }

    public static SqlSchemaCatalog FromFiles(IEnumerable<string> filePaths)
    {
        var builder = new SqlDdlCatalogBuilder();
        builder.AddFiles(filePaths);
        return builder.Build();
    }

    public SqlDdlCatalogBuilder AddFile(string filePath)
    {
        var sql = File.ReadAllText(filePath);
        return AddSql(sql, filePath);
    }

    public SqlDdlCatalogBuilder AddFiles(IEnumerable<string> filePaths)
    {
        foreach (var path in filePaths)
        {
            AddFile(path);
        }

        return this;
    }

    public SqlDdlCatalogBuilder AddSql(string sql, string? filePath = null)
    {
        var parser = new RecursiveDescentSqlParser();
        parser.TryParse(sql, out var script, out var diagnostics);
        _diagnostics.AddRange(diagnostics);
        return AddScript(script, filePath);
    }

    public SqlDdlCatalogBuilder AddScript(SqlScript script, string? filePath = null)
    {
        foreach (var diag in script.Diagnostics)
        {
            if (!_diagnostics.Contains(diag))
            {
                _diagnostics.Add(diag);
            }
        }

        foreach (var stmt in script.Statements)
        {
            switch (stmt)
            {
                case CreateTableStatement ct:
                {
                    var existing = FindEntry(ct.SchemaName, ct.TableName);
                    if (existing is null)
                    {
                        _tableEntries.Add(new MutableTableEntry
                        {
                            SchemaName = ct.SchemaName,
                            TableName = ct.TableName,
                            SourceFilePath = filePath,
                            Line = ct.Span.Line,
                            Column = ct.Span.Column,
                            Columns = [.. ct.Columns],
                            Constraints = [.. ct.Constraints]
                        });
                    }
                    else
                    {
                        existing.Columns = [.. ct.Columns];
                        existing.Constraints = [.. ct.Constraints];
                        existing.SourceFilePath = filePath ?? existing.SourceFilePath;
                    }
                    break;
                }

                case CreateIndexStatement ci:
                    _explicitIndexes.Add(ci);
                    break;

                case AlterTableAddConstraintStatement alter:
                {
                    var entry = FindEntry(alter.SchemaName, alter.TableName);
                    if (entry is not null)
                    {
                        entry.Constraints.Add(alter.Constraint);
                    }
                    break;
                }
            }
        }

        return this;
    }

    public SqlSchemaCatalog Build()
    {
        var allIndexes = new List<IndexSchema>();
        var tableIndexesMap = new Dictionary<MutableTableEntry, List<IndexSchema>>();

        foreach (var entry in _tableEntries)
        {
            tableIndexesMap[entry] = [];
        }

        var builtTables = new List<TableSchema>();

        foreach (var entry in _tableEntries)
        {
            var pkCols = new List<string>();
            var pkSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var uniqueSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var foreignKeys = new List<ForeignKeySchema>();
            var indexes = tableIndexesMap[entry];

            foreach (var constraint in entry.Constraints)
            {
                switch (constraint.Kind)
                {
                    case TableConstraintKind.PrimaryKey:
                        foreach (var c in constraint.Columns)
                        {
                            if (pkSet.Add(c))
                            {
                                pkCols.Add(c);
                            }
                        }

                        if (constraint.Columns.Count > 0)
                        {
                            var pkIdx = new IndexSchema(
                                constraint.ConstraintName ?? $"PK_{entry.TableName}",
                                entry.TableName,
                                entry.SchemaName,
                                constraint.Columns,
                                [],
                                IsUnique: true,
                                IsPrimaryKey: true,
                                IsAutoCreated: true,
                                UsingMethod: null,
                                FilterPredicateSql: null,
                                constraint.Span.Line,
                                constraint.Span.Column);
                            indexes.Add(pkIdx);
                            allIndexes.Add(pkIdx);
                        }
                        break;

                    case TableConstraintKind.Unique:
                        if (constraint.Columns.Count == 1)
                        {
                            uniqueSet.Add(constraint.Columns[0]);
                        }

                        if (constraint.Columns.Count > 0)
                        {
                            var uqIdx = new IndexSchema(
                                constraint.ConstraintName ?? $"UQ_{entry.TableName}_{string.Join("_", constraint.Columns)}",
                                entry.TableName,
                                entry.SchemaName,
                                constraint.Columns,
                                [],
                                IsUnique: true,
                                IsPrimaryKey: false,
                                IsAutoCreated: true,
                                UsingMethod: null,
                                FilterPredicateSql: null,
                                constraint.Span.Line,
                                constraint.Span.Column);
                            indexes.Add(uqIdx);
                            allIndexes.Add(uqIdx);
                        }
                        break;

                    case TableConstraintKind.ForeignKey:
                        if (!string.IsNullOrEmpty(constraint.ReferencedTable))
                        {
                            foreignKeys.Add(new ForeignKeySchema(
                                constraint.ConstraintName,
                                constraint.Columns,
                                constraint.ReferencedTable,
                                constraint.ReferencedSchema,
                                constraint.ReferencedColumns));
                        }
                        break;
                }
            }

            var builtColumns = new List<ColumnSchema>(entry.Columns.Count);
            foreach (var col in entry.Columns)
            {
                var isPk = col.IsPrimaryKey || pkSet.Contains(col.Name);
                var isUnique = col.IsUnique || uniqueSet.Contains(col.Name);
                var isNullable = isPk ? false : col.IsNullable;

                if (col.IsPrimaryKey && pkSet.Add(col.Name))
                {
                    pkCols.Add(col.Name);
                    var pkIdx = new IndexSchema(
                        $"PK_{entry.TableName}_{col.Name}",
                        entry.TableName,
                        entry.SchemaName,
                        [col.Name],
                        [],
                        IsUnique: true,
                        IsPrimaryKey: true,
                        IsAutoCreated: true,
                        UsingMethod: null,
                        FilterPredicateSql: null,
                        col.Span.Line,
                        col.Span.Column);
                    indexes.Add(pkIdx);
                    allIndexes.Add(pkIdx);
                }

                if (col.IsUnique && !isPk)
                {
                    var uqIdx = new IndexSchema(
                        $"UQ_{entry.TableName}_{col.Name}",
                        entry.TableName,
                        entry.SchemaName,
                        [col.Name],
                        [],
                        IsUnique: true,
                        IsPrimaryKey: false,
                        IsAutoCreated: true,
                        UsingMethod: null,
                        FilterPredicateSql: null,
                        col.Span.Line,
                        col.Span.Column);
                    indexes.Add(uqIdx);
                    allIndexes.Add(uqIdx);
                }

                if (col.References is not null)
                {
                    foreignKeys.Add(new ForeignKeySchema(
                        null,
                        [col.Name],
                        col.References.ReferencedTable,
                        col.References.ReferencedSchema,
                        col.References.ReferencedColumn is not null ? [col.References.ReferencedColumn] : []));
                }

                builtColumns.Add(new ColumnSchema(
                    col.Name,
                    col.DataType,
                    isNullable,
                    isPk,
                    isUnique,
                    col.IsAutoIncrement,
                    FormatDefaultExpression(col.DefaultValue),
                    col.References?.ReferencedTable,
                    col.References?.ReferencedColumn,
                    col.Span.Line,
                    col.Span.Column));
            }

            foreach (var ci in _explicitIndexes)
            {
                if (!TableMatches(entry, ci.SchemaName, ci.TableName))
                {
                    continue;
                }

                var cols = ci.Columns
                    .Select(c => c.ColumnName)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .ToArray();

                var idx = new IndexSchema(
                    ci.IndexName,
                    entry.TableName,
                    ci.SchemaName ?? entry.SchemaName,
                    cols,
                    ci.IncludeColumns,
                    ci.IsUnique,
                    IsPrimaryKey: false,
                    IsAutoCreated: false,
                    ci.UsingMethod,
                    ci.WherePredicate?.ToString(),
                    ci.Span.Line,
                    ci.Span.Column);
                indexes.Add(idx);
                allIndexes.Add(idx);
            }

            builtTables.Add(new TableSchema(
                entry.SchemaName,
                entry.TableName,
                builtColumns,
                indexes,
                pkCols,
                foreignKeys,
                entry.SourceFilePath,
                entry.Line,
                entry.Column));
        }

        foreach (var ci in _explicitIndexes)
        {
            if (FindEntry(ci.SchemaName, ci.TableName) is null)
            {
                allIndexes.Add(new IndexSchema(
                    ci.IndexName,
                    ci.TableName,
                    ci.SchemaName,
                    ci.Columns.Select(c => c.ColumnName).Where(n => !string.IsNullOrWhiteSpace(n)).ToArray(),
                    ci.IncludeColumns,
                    ci.IsUnique,
                    IsPrimaryKey: false,
                    IsAutoCreated: false,
                    ci.UsingMethod,
                    ci.WherePredicate?.ToString(),
                    ci.Span.Line,
                    ci.Span.Column));
            }
        }

        return new SqlSchemaCatalog(builtTables, allIndexes, [.. _diagnostics]);
    }

    private MutableTableEntry? FindEntry(string? schemaName, string tableName) =>
        _tableEntries.FirstOrDefault(e => TableMatches(e, schemaName, tableName));

    private static bool TableMatches(MutableTableEntry entry, string? schemaName, string tableName)
    {
        if (!string.Equals(entry.TableName, tableName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrEmpty(schemaName) || string.IsNullOrEmpty(entry.SchemaName))
        {
            return true;
        }

        return string.Equals(entry.SchemaName, schemaName, StringComparison.OrdinalIgnoreCase);
    }

    private static string? FormatDefaultExpression(SqlExpression? expr) => expr switch
    {
        null => null,
        LiteralExpression lit => lit.RawText,
        FunctionCallExpression fn => $"{fn.FunctionName}()",
        ColumnRefExpression col => col.ColumnName,
        UnaryExpression un when un.Operand is LiteralExpression l => $"{un.Operator}{l.RawText}",
        _ => SqlAstAnalyzer.FormatExpression(expr)
    };
}

#endregion

#region Recursive-Descent SQL Parser

/// <summary>
/// Hand-written recursive-descent SQL parser supporting SELECT (with CTEs, JOINs, subqueries, UNION),
/// INSERT, UPDATE, DELETE, CREATE TABLE, CREATE INDEX, and ALTER TABLE DDL across PostgreSQL, T-SQL, and SQLite.
/// </summary>
public sealed class RecursiveDescentSqlParser
{
    private const int MaxRecursionDepth = 64;

    private IReadOnlyList<SqlToken> _tokens = [];
    private readonly List<SqlParseDiagnostic> _diagnostics = [];
    private int _index;
    private int _depth;

    #region Public Contract API

    /// <summary>
    /// Parses SQL DDL statements (CREATE TABLE, CREATE INDEX, ALTER TABLE) into flattened <see cref="SqlColumnSchema"/> entries,
    /// marking PRIMARY KEY, UNIQUE, and explicit CREATE INDEX leading columns as <c>IsIndexed = true</c>.
    /// </summary>
    public static List<SqlColumnSchema> ParseSchemaDdl(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return [];
        }

        var catalog = SqlDdlCatalogBuilder.FromSql(sql);
        var columns = new List<SqlColumnSchema>();

        foreach (var table in catalog.Tables)
        {
            foreach (var col in table.Columns)
            {
                columns.Add(new SqlColumnSchema(
                    TableName: table.FullName,
                    ColumnName: col.Name,
                    SqlType: col.DataType,
                    IsNullable: col.IsNullable,
                    IsIndexed: table.IsColumnIndexed(col.Name)));
            }
        }

        return columns;
    }

    /// <summary>
    /// Parses a single SQL statement (or primary statement in a query batch) into a <see cref="ParsedSqlStatement"/>.
    /// </summary>
    public static ParsedSqlStatement ParseStatement(string sql)
    {
        var statements = ParseStatements(sql);
        if (statements.Count == 0)
        {
            return new ParsedSqlStatement(
                "UNKNOWN",
                [],
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                [],
                [],
                []);
        }

        if (statements.Count == 1)
        {
            return statements[0];
        }

        // For multi-statement batches passed as a single command (e.g. INSERT...; SELECT SCOPE_IDENTITY();),
        // combine referenced tables, aliases, predicates, and parameters while preserving projections.
        var primary = statements.FirstOrDefault(s => s.StatementType is "SELECT" or "INSERT" or "UPDATE" or "DELETE")
            ?? statements[0];
        var tables = statements.SelectMany(s => s.ReferencedTables).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var st in statements)
        {
            foreach (var kv in st.TableAliases)
            {
                aliases.TryAdd(kv.Key, kv.Value);
            }
        }

        var projections = primary.Projections.Count > 0
            ? primary.Projections
            : (statements.FirstOrDefault(s => s.Projections.Count > 0)?.Projections ?? []);
        var whereCols = statements.SelectMany(s => s.WhereColumns).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var parameters = statements.SelectMany(s => s.Parameters).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        return new ParsedSqlStatement(
            primary.StatementType,
            tables,
            aliases,
            projections,
            whereCols,
            parameters);
    }

    /// <summary>
    /// Parses a multi-statement SQL script into a list of <see cref="ParsedSqlStatement"/> records.
    /// </summary>
    public static List<ParsedSqlStatement> ParseStatements(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return [];
        }

        var parser = new RecursiveDescentSqlParser();
        parser.TryParse(sql, out var script, out _);

        var results = new List<ParsedSqlStatement>(script.Statements.Count);
        foreach (var stmt in script.Statements)
        {
            results.Add(ToParsedSqlStatement(stmt));
        }

        return results;
    }

    public SqlScript Parse(string sql)
    {
        TryParse(sql, out var script, out var diagnostics);
        var firstError = diagnostics.FirstOrDefault(d => d.Severity == SqlDiagnosticSeverity.Error);
        if (firstError is not null)
        {
            throw new SqlParseException(
                firstError.Message,
                firstError.Line,
                firstError.Column,
                firstError.StartOffset,
                firstError.Length,
                diagnostics);
        }

        return script;
    }

    public bool TryParse(string sql, out SqlScript script, out IReadOnlyList<SqlParseDiagnostic> diagnostics)
    {
        _diagnostics.Clear();
        _index = 0;
        _depth = 0;

        _tokens = SqlLexer.Tokenize(sql ?? string.Empty, out var lexDiagnostics, includeComments: false);
        _diagnostics.AddRange(lexDiagnostics);

        var statements = new List<SqlStatement>();
        var scriptStart = _tokens.Count > 0 ? _tokens[0].Span : SqlSourceSpan.Empty;

        while (!IsAtEnd)
        {
            SkipStatementSeparators();
            if (IsAtEnd)
            {
                break;
            }

            var beforeIdx = _index;
            var stmt = ParseTopLevelStatement();
            if (stmt is not null)
            {
                statements.Add(stmt);
            }

            // Guarantee progress even on unexpected tokens
            if (_index == beforeIdx && !IsAtEnd)
            {
                Advance();
            }
        }

        var endSpan = _tokens.Count > 0 ? _tokens[^1].Span : scriptStart;
        var span = new SqlSourceSpan(
            scriptStart.Line,
            scriptStart.Column,
            scriptStart.StartOffset,
            Math.Max(0, endSpan.EndOffset - scriptStart.StartOffset));

        script = new SqlScript(statements, [.. _diagnostics], span);
        diagnostics = script.Diagnostics;
        return !script.HasErrors;
    }

    #endregion

    #region AST -> Contract Conversion

    private static ParsedSqlStatement ToParsedSqlStatement(SqlStatement stmt)
    {
        var statementType = stmt switch
        {
            SelectStatement => "SELECT",
            InsertStatement => "INSERT",
            UpdateStatement => "UPDATE",
            DeleteStatement => "DELETE",
            MergeStatement => "MERGE",
            CreateTableStatement => "CREATE_TABLE",
            CreateIndexStatement => "CREATE_INDEX",
            AlterTableAddConstraintStatement => "ALTER_TABLE",
            _ => "UNKNOWN"
        };

        var referencedTables = stmt.GetReferencedTableNames(includeCtes: false).ToList();
        var tableAliases = SqlAstAnalyzer.CollectAllTableAliases(stmt);

        var projections = new List<SqlProjectionItem>();
        if (stmt is SelectStatement sel)
        {
            foreach (var p in sel.GetProjectedColumns(catalog: null))
            {
                projections.Add(ToSqlProjectionItem(p));
            }
        }
        else if (stmt is InsertStatement ins)
        {
            var retCols = ins.ReturningColumns.Count > 0 ? ins.ReturningColumns : ins.OutputColumns;
            var aliases = SqlAstAnalyzer.BuildScopeAliases(ins, null, null);
            foreach (var p in SqlAstAnalyzer.ResolveProjectionList(retCols, aliases, null))
            {
                projections.Add(ToSqlProjectionItem(p));
            }
        }
        else if (stmt is UpdateStatement upd)
        {
            var retCols = upd.ReturningColumns.Count > 0 ? upd.ReturningColumns : upd.OutputColumns;
            var aliases = SqlAstAnalyzer.BuildScopeAliases(upd, null, null);
            foreach (var p in SqlAstAnalyzer.ResolveProjectionList(retCols, aliases, null))
            {
                projections.Add(ToSqlProjectionItem(p));
            }
        }
        else if (stmt is DeleteStatement del)
        {
            var retCols = del.ReturningColumns.Count > 0 ? del.ReturningColumns : del.OutputColumns;
            var aliases = SqlAstAnalyzer.BuildScopeAliases(del, null, null);
            foreach (var p in SqlAstAnalyzer.ResolveProjectionList(retCols, aliases, null))
            {
                projections.Add(ToSqlProjectionItem(p));
            }
        }
        else if (stmt is MergeStatement mrg && mrg.OutputColumns.Count > 0)
        {
            var aliases = SqlAstAnalyzer.BuildScopeAliases(mrg, null, null);
            foreach (var p in SqlAstAnalyzer.ResolveProjectionList(mrg.OutputColumns, aliases, null))
            {
                projections.Add(ToSqlProjectionItem(p));
            }
        }

        var ambiguousShortTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenShortTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var refTable in referencedTables)
        {
            var dotIdx = refTable.LastIndexOf('.');
            var shortName = dotIdx >= 0 && dotIdx < refTable.Length - 1
                ? refTable[(dotIdx + 1)..]
                : refTable;
            if (!seenShortTables.Add(shortName))
            {
                ambiguousShortTables.Add(shortName);
            }
        }

        var whereColumns = stmt.GetPredicateColumnReferences(catalog: null, includeNested: true)
            .Select(r => !string.IsNullOrEmpty(r.TableName) &&
                         !string.IsNullOrEmpty(r.SchemaName) &&
                         ambiguousShortTables.Contains(r.TableName)
                ? r.SchemaQualifiedName
                : r.QualifiedName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var parameters = stmt.GetDistinctParameterNames().ToList();

        return new ParsedSqlStatement(
            statementType,
            referencedTables,
            tableAliases,
            projections,
            whereColumns,
            parameters);
    }

    private static SqlProjectionItem ToSqlProjectionItem(ProjectedColumnInfo p) =>
        new(
            RawExpression: SqlAstAnalyzer.FormatExpression(p.Expression),
            SourceTableAlias: p.SourceTableAlias,
            ColumnName: p.IsWildcard ? "*" : (p.SourceColumnName ?? string.Empty),
            ExposedAlias: p.OutputName);

    #endregion

    #region Token Navigation & Diagnostics

    private SqlToken Current => _index < _tokens.Count ? _tokens[_index] : _tokens[^1];
    private bool IsAtEnd => Current.Kind == SqlTokenKind.EndOfFile;

    private SqlToken Peek(int offset = 1)
    {
        var idx = _index + offset;
        if (idx < 0)
        {
            return _tokens[0];
        }

        return idx < _tokens.Count ? _tokens[idx] : _tokens[^1];
    }

    private SqlToken Advance()
    {
        var tok = Current;
        if (!IsAtEnd)
        {
            _index++;
        }

        return tok;
    }

    private bool Check(SqlTokenKind kind) => Current.Kind == kind;
    private bool CheckKeyword(string keyword) => Current.IsKeyword(keyword);
    private bool CheckAnyKeyword(params string[] keywords) => Current.IsAnyKeyword(keywords);

    private bool Match(SqlTokenKind kind)
    {
        if (!Check(kind))
        {
            return false;
        }

        Advance();
        return true;
    }

    private bool MatchKeyword(string keyword)
    {
        if (!CheckKeyword(keyword))
        {
            return false;
        }

        Advance();
        return true;
    }

    private bool ExpectRightParen(string context)
    {
        if (Match(SqlTokenKind.RightParen))
        {
            return true;
        }

        ReportError($"Expected closing ')' in {context}.");
        return false;
    }

    private void ReportError(string message, SqlToken? token = null)
    {
        var tok = token ?? Current;
        _diagnostics.Add(new SqlParseDiagnostic(
            message,
            tok.Line,
            tok.Column,
            tok.StartOffset,
            tok.Length));
    }

    private void SkipStatementSeparators()
    {
        while (!IsAtEnd && (Check(SqlTokenKind.Semicolon) || CheckKeyword("GO")))
        {
            Advance();
        }
    }

    private void SynchronizeStatement()
    {
        while (!IsAtEnd)
        {
            if (Check(SqlTokenKind.Semicolon) || CheckKeyword("GO"))
            {
                Advance();
                return;
            }

            if (CheckAnyKeyword("SELECT", "WITH", "INSERT", "UPDATE", "DELETE", "CREATE", "ALTER", "DROP", "PRAGMA"))
            {
                return;
            }

            Advance();
        }
    }

    private void SkipUntilStatementEnd()
    {
        var parenDepth = 0;
        while (!IsAtEnd)
        {
            if (Check(SqlTokenKind.LeftParen))
            {
                parenDepth++;
            }
            else if (Check(SqlTokenKind.RightParen))
            {
                if (parenDepth == 0)
                {
                    return;
                }
                parenDepth--;
            }
            else if (parenDepth == 0 && (Check(SqlTokenKind.Semicolon) || CheckKeyword("GO")))
            {
                return;
            }

            Advance();
        }
    }

    private void SkipBalancedParens()
    {
        if (!Match(SqlTokenKind.LeftParen))
        {
            return;
        }

        var depth = 1;
        while (!IsAtEnd && depth > 0)
        {
            if (Match(SqlTokenKind.LeftParen))
            {
                depth++;
            }
            else if (Match(SqlTokenKind.RightParen))
            {
                depth--;
            }
            else
            {
                Advance();
            }
        }

        if (depth > 0)
        {
            ReportError("Expected closing ')'.");
        }
    }

    private SqlSourceSpan SpanFrom(SqlToken start)
    {
        var prev = _index > 0 ? _tokens[_index - 1] : start;
        var length = Math.Max(0, prev.EndOffset - start.StartOffset);
        return new SqlSourceSpan(start.Line, start.Column, start.StartOffset, length);
    }

    private bool EnterRecursion()
    {
        if (_depth >= MaxRecursionDepth)
        {
            ReportError("SQL expression/query nesting depth exceeded maximum limit.");
            return false;
        }

        _depth++;
        return true;
    }

    private void ExitRecursion()
    {
        if (_depth > 0)
        {
            _depth--;
        }
    }

    #endregion

    #region Top-Level Statement Parsing

    private SqlStatement? ParseTopLevelStatement()
    {
        var start = Current;

        if (CheckKeyword("WITH"))
        {
            var ctes = ParseWithCtes();
            if (CheckKeyword("SELECT") || Check(SqlTokenKind.LeftParen))
            {
                return ParseSelectQuery(ctes);
            }
            if (CheckKeyword("INSERT"))
            {
                return ParseInsertStatement(ctes);
            }
            if (CheckKeyword("UPDATE"))
            {
                return ParseUpdateStatement(ctes);
            }
            if (CheckKeyword("DELETE"))
            {
                return ParseDeleteStatement(ctes);
            }
            if (CheckKeyword("MERGE"))
            {
                return ParseMergeStatement(ctes);
            }

            ReportError("Expected SELECT, INSERT, UPDATE, DELETE, or MERGE after WITH CTE clause.");
            SynchronizeStatement();
            return null;
        }

        if (CheckKeyword("SELECT") || Check(SqlTokenKind.LeftParen))
        {
            return ParseSelectQuery([]);
        }

        if (CheckKeyword("INSERT"))
        {
            return ParseInsertStatement([]);
        }

        if (CheckKeyword("UPDATE"))
        {
            return ParseUpdateStatement([]);
        }

        if (CheckKeyword("DELETE"))
        {
            return ParseDeleteStatement([]);
        }

        if (CheckKeyword("MERGE"))
        {
            return ParseMergeStatement([]);
        }

        if (CheckKeyword("CREATE"))
        {
            return ParseCreateStatement();
        }

        if (CheckKeyword("ALTER"))
        {
            return ParseAlterStatement();
        }

        if (CheckAnyKeyword("DROP", "PRAGMA", "BEGIN", "COMMIT", "ROLLBACK", "EXPLAIN", "ANALYZE", "SET"))
        {
            SkipUntilStatementEnd();
            return null;
        }

        ReportError($"Unexpected token '{start.Text}' at start of statement.", start);
        SynchronizeStatement();
        return null;
    }

    private IReadOnlyList<WithCteClause> ParseWithCtes()
    {
        var ctes = new List<WithCteClause>();
        if (!MatchKeyword("WITH"))
        {
            return ctes;
        }

        var isRecursive = MatchKeyword("RECURSIVE");

        while (!IsAtEnd)
        {
            var cteStart = Current;
            if (!TryReadIdentifier(out var cteName, allowNonReservedKeyword: true))
            {
                ReportError("Expected CTE name after WITH.");
                break;
            }

            var columnNames = new List<string>();
            if (Match(SqlTokenKind.LeftParen))
            {
                while (!IsAtEnd && !Check(SqlTokenKind.RightParen))
                {
                    if (TryReadIdentifier(out var colName, allowNonReservedKeyword: true))
                    {
                        columnNames.Add(colName);
                    }
                    else
                    {
                        ReportError("Expected CTE column name.");
                        break;
                    }

                    if (!Match(SqlTokenKind.Comma))
                    {
                        break;
                    }
                }

                ExpectRightParen("CTE column list");
            }

            if (!MatchKeyword("AS"))
            {
                ReportError($"Expected AS in CTE '{cteName}'.");
                break;
            }

            // Optional PostgreSQL [NOT] MATERIALIZED
            if (CheckKeyword("NOT") && Peek(1).IsKeyword("MATERIALIZED"))
            {
                Advance();
                Advance();
            }
            else
            {
                MatchKeyword("MATERIALIZED");
            }

            SelectStatement cteQuery;
            if (Match(SqlTokenKind.LeftParen))
            {
                cteQuery = ParseSelectQuery([]);
                if (!Match(SqlTokenKind.RightParen))
                {
                    ReportError($"Expected closing ')' after CTE '{cteName}'.");
                }
            }
            else
            {
                ReportError($"Expected '(' starting CTE query for '{cteName}'.");
                break;
            }

            ctes.Add(new WithCteClause(
                cteName,
                columnNames,
                cteQuery,
                isRecursive,
                SpanFrom(cteStart)));

            if (!Match(SqlTokenKind.Comma))
            {
                break;
            }
        }

        return ctes;
    }

    #endregion

    #region SELECT Parsing

    private SelectStatement ParseSelectQuery(IReadOnlyList<WithCteClause> withCtes)
    {
        if (!EnterRecursion())
        {
            return CreateEmptySelect(withCtes, Current.Span);
        }

        try
        {
            if (withCtes.Count == 0 && CheckKeyword("WITH"))
            {
                withCtes = ParseWithCtes();
            }

            var isParenthesized = Check(SqlTokenKind.LeftParen);
            var left = ParseSelectCore(withCtes);

            // Handle set operations: UNION [ALL], INTERSECT [ALL], EXCEPT [ALL] in O(N)
            var unionOps = new List<(SetOperationKind Kind, SelectStatement Right, SqlSourceSpan Span)>();
            while (!IsAtEnd && CheckAnyKeyword("UNION", "INTERSECT", "EXCEPT"))
            {
                var opStart = Current;
                var opKind = SetOperationKind.Union;

                if (MatchKeyword("UNION"))
                {
                    opKind = MatchKeyword("ALL") ? SetOperationKind.UnionAll : SetOperationKind.Union;
                }
                else if (MatchKeyword("INTERSECT"))
                {
                    MatchKeyword("ALL");
                    opKind = SetOperationKind.Intersect;
                }
                else if (MatchKeyword("EXCEPT"))
                {
                    MatchKeyword("ALL");
                    opKind = SetOperationKind.Except;
                }

                var right = ParseSelectCore([]);
                unionOps.Add((opKind, right, SpanFrom(opStart)));
            }

            if (unionOps.Count > 0)
            {
                var nextUnion = new SetOperationClause(unionOps[^1].Kind, unionOps[^1].Right, unionOps[^1].Span);
                for (var i = unionOps.Count - 2; i >= 0; i--)
                {
                    var curr = unionOps[i].Right;
                    var updated = curr.Union is null
                        ? curr with { Union = nextUnion }
                        : AttachUnionTail(curr, nextUnion);
                    nextUnion = new SetOperationClause(unionOps[i].Kind, updated, unionOps[i].Span);
                }

                left = left.Union is null
                    ? left with { Union = nextUnion }
                    : AttachUnionTail(left, nextUnion);
            }

            // Handle trailing ORDER BY / LIMIT / OFFSET / FETCH after parenthesized SELECT or set-operation chain
            if (unionOps.Count > 0 || isParenthesized)
            {
                IReadOnlyList<OrderByItem>? outerOrderBy = null;
                if (CheckKeyword("ORDER"))
                {
                    outerOrderBy = ParseOrderByClause();
                }

                SqlExpression? outerLimit = null;
                SqlExpression? outerOffset = null;
                var hasOuterLimitOrOffset = CheckKeyword("LIMIT") || CheckKeyword("OFFSET") || CheckKeyword("FETCH");
                if (hasOuterLimitOrOffset)
                {
                    (outerLimit, outerOffset) = ParseLimitOffsetClause();
                }

                if (outerOrderBy is not null || hasOuterLimitOrOffset)
                {
                    var putOrderInSetOp = outerOrderBy is not null && left.OrderBy.Count > 0;
                    var putLimitInSetOp = hasOuterLimitOrOffset && (left.Limit is not null || left.Offset is not null);

                    var collidesWithExistingSetOp =
                        (putOrderInSetOp && left.SetOpOrderBy is not null) ||
                        (putLimitInSetOp && (left.SetOpLimit is not null || left.SetOpOffset is not null));

                    if (collidesWithExistingSetOp)
                    {
                        var archived = new List<SetOpTrailingClause>(left.ExtraSetOpClauses ?? []);
                        archived.Add(new SetOpTrailingClause(left.SetOpOrderBy, left.SetOpLimit, left.SetOpOffset));
                        left = left with
                        {
                            OrderBy = !putOrderInSetOp && outerOrderBy is not null ? outerOrderBy : left.OrderBy,
                            Limit = !putLimitInSetOp && hasOuterLimitOrOffset ? outerLimit : left.Limit,
                            Offset = !putLimitInSetOp && hasOuterLimitOrOffset ? outerOffset : left.Offset,
                            SetOpOrderBy = putOrderInSetOp ? outerOrderBy : null,
                            SetOpLimit = putLimitInSetOp ? outerLimit : null,
                            SetOpOffset = putLimitInSetOp ? outerOffset : null,
                            ExtraSetOpClauses = archived
                        };
                    }
                    else
                    {
                        if (outerOrderBy is not null)
                        {
                            left = left.OrderBy.Count == 0
                                ? left with { OrderBy = outerOrderBy }
                                : left with { SetOpOrderBy = outerOrderBy };
                        }

                        if (hasOuterLimitOrOffset)
                        {
                            left = left.Limit is null && left.Offset is null
                                ? left with { Limit = outerLimit, Offset = outerOffset }
                                : left with { SetOpLimit = outerLimit, SetOpOffset = outerOffset };
                        }
                    }
                }
            }

            return left;
        }
        finally
        {
            ExitRecursion();
        }
    }

    private static SelectStatement AttachUnionTail(SelectStatement head, SetOperationClause newTail)
    {
        if (head.Union is null)
        {
            return head with { Union = newTail };
        }

        var chain = new List<(SelectStatement Stmt, SetOperationClause Clause)>();
        var curr = head;
        while (curr.Union is not null)
        {
            chain.Add((curr, curr.Union));
            curr = curr.Union.Select;
        }

        var updated = curr with { Union = newTail };
        for (var i = chain.Count - 1; i >= 0; i--)
        {
            updated = chain[i].Stmt with { Union = chain[i].Clause with { Select = updated } };
        }

        return updated;
    }

    private SelectStatement ParseSelectCore(IReadOnlyList<WithCteClause> withCtes)
    {
        var start = Current;

        // Parenthesized SELECT branch, e.g. (SELECT ...) UNION (SELECT ...)
        if (Match(SqlTokenKind.LeftParen))
        {
            var inner = ParseSelectQuery(withCtes);
            if (!Match(SqlTokenKind.RightParen))
            {
                ReportError("Expected closing ')' after parenthesized SELECT.");
            }
            return inner;
        }

        if (!MatchKeyword("SELECT"))
        {
            ReportError($"Expected SELECT, found '{Current.Text}'.");
            return CreateEmptySelect(withCtes, SpanFrom(start));
        }

        var distinct = false;
        if (MatchKeyword("DISTINCT"))
        {
            distinct = true;
        }
        else
        {
            MatchKeyword("ALL");
        }

        SqlExpression? topCount = null;
        var topPercent = false;
        if (MatchKeyword("TOP"))
        {
            if (Match(SqlTokenKind.LeftParen))
            {
                topCount = ParseExpression();
                ExpectRightParen("TOP clause");
            }
            else
            {
                topCount = ParsePrimaryExpression();
            }

            topPercent = MatchKeyword("PERCENT");
            if (CheckKeyword("WITH") && Peek(1).IsKeyword("TIES"))
            {
                Advance();
                Advance();
            }
        }

        var projections = ParseProjectionList();
        if (projections.Count == 0)
        {
            ReportError("Expected at least one projection expression after SELECT.");
        }

        // Optional T-SQL SELECT ... INTO #temp
        if (MatchKeyword("INTO"))
        {
            TryReadQualifiedName(out _, out _);
        }

        TableSource? fromClause = null;
        var additionalFroms = new List<TableSource>();
        var joins = new List<JoinClause>();

        if (MatchKeyword("FROM"))
        {
            fromClause = ParseTableSource();

            while (!IsAtEnd)
            {
                if (Match(SqlTokenKind.Comma))
                {
                    additionalFroms.Add(ParseTableSource());
                    continue;
                }

                if (TryParseJoinClause(out var join))
                {
                    joins.Add(join);
                    continue;
                }

                break;
            }
        }

        SqlExpression? where = null;
        if (MatchKeyword("WHERE"))
        {
            where = ParseExpression();
        }

        var groupBy = new List<SqlExpression>();
        if (MatchKeyword("GROUP"))
        {
            MatchKeyword("BY");
            while (!IsAtEnd)
            {
                groupBy.Add(ParseExpression());
                if (!Match(SqlTokenKind.Comma))
                {
                    break;
                }
            }
        }

        SqlExpression? having = null;
        if (MatchKeyword("HAVING"))
        {
            having = ParseExpression();
        }

        IReadOnlyList<WindowSpecification>? windowDefs = null;
        if (MatchKeyword("WINDOW"))
        {
            windowDefs = ParseWindowDefinitions();
        }

        IReadOnlyList<OrderByItem> orderBy = CheckKeyword("ORDER") ? ParseOrderByClause() : [];
        var (limit, offset) = ParseLimitOffsetClause();

        // Optional FOR UPDATE / FOR SHARE [OF ...] [NOWAIT | SKIP LOCKED]
        if (CheckKeyword("FOR") && Peek(1).IsAnyKeyword("UPDATE", "SHARE", "NO"))
        {
            SkipForLockingClause();
        }

        return new SelectStatement(
            withCtes,
            distinct,
            topCount,
            topPercent,
            projections,
            fromClause,
            additionalFroms,
            joins,
            where,
            groupBy,
            having,
            orderBy,
            limit,
            offset,
            Union: null,
            SpanFrom(start),
            windowDefs);
    }

    private IReadOnlyList<SelectProjection> ParseProjectionList()
    {
        var projections = new List<SelectProjection>();
        var expectingProjectionAfterComma = false;

        while (!IsAtEnd)
        {
            if (CheckAnyKeyword("FROM", "INTO", "WHERE", "GROUP", "HAVING", "ORDER", "UNION", "INTERSECT", "EXCEPT", "LIMIT", "OFFSET", "FOR", "WINDOW") ||
                Check(SqlTokenKind.Semicolon) ||
                Check(SqlTokenKind.RightParen))
            {
                if (expectingProjectionAfterComma)
                {
                    ReportError("Expected projection expression after ',' in SELECT list.");
                    expectingProjectionAfterComma = false;
                }
                break;
            }

            if (expectingProjectionAfterComma && Check(SqlTokenKind.Comma))
            {
                ReportError("Unexpected ',' in SELECT list.");
                Advance();
                continue;
            }

            expectingProjectionAfterComma = false;
            var itemStart = Current;
            SqlExpression expr;

            if (Match(SqlTokenKind.Star))
            {
                expr = new StarExpression(null, SpanFrom(itemStart));
            }
            else
            {
                expr = ParseExpression();
            }

            var (alias, hasExplicitAs) = ParseOptionalProjectionAlias();

            projections.Add(new SelectProjection(
                expr,
                alias,
                hasExplicitAs,
                SpanFrom(itemStart)));

            if (!Match(SqlTokenKind.Comma))
            {
                break;
            }

            expectingProjectionAfterComma = true;
        }

        if (expectingProjectionAfterComma)
        {
            ReportError("Expected projection expression after ',' in SELECT list.");
        }

        return projections;
    }

    private (string? Alias, bool HasExplicitAs) ParseOptionalProjectionAlias()
    {
        if (MatchKeyword("AS"))
        {
            if (TryReadAliasName(out var explicitAlias))
            {
                return (explicitAlias, true);
            }

            ReportError("Expected alias name after AS.");
            return (null, true);
        }

        if (CanBeImplicitAlias(Current))
        {
            var tok = Advance();
            return (tok.Value, false);
        }

        return (null, false);
    }

    private (string? Alias, bool HasExplicitAs) ParseOptionalTableAlias()
    {
        if (MatchKeyword("AS"))
        {
            if (TryReadAliasName(out var explicitAlias))
            {
                return (explicitAlias, true);
            }

            ReportError("Expected table alias after AS.");
            return (null, true);
        }

        if (CanBeImplicitAlias(Current))
        {
            var tok = Advance();
            return (tok.Value, false);
        }

        return (null, false);
    }

    private TableSource ParseTableSource()
    {
        var start = Current;

        if (Match(SqlTokenKind.LeftParen))
        {
            if (CheckKeyword("SELECT") || CheckKeyword("WITH") || Check(SqlTokenKind.LeftParen))
            {
                var sub = ParseSelectQuery([]);
                if (!Match(SqlTokenKind.RightParen))
                {
                    ReportError("Expected ')' after subquery table source.");
                }

                var (subAlias, subHasAs) = ParseOptionalTableAlias();
                var colAliases = ParseOptionalDerivedColumnList();
                return new SubqueryTableSource(sub, subAlias, subHasAs, colAliases, SpanFrom(start));
            }

            // Parenthesized table source (e.g. FROM (orders o))
            var inner = ParseTableSource();
            ExpectRightParen("parenthesized table source");
            return inner;
        }

        if (!TryReadQualifiedName(out var schema, out var name))
        {
            ReportError($"Expected table name in FROM/JOIN clause, found '{Current.Text}'.");
            return new NamedTableSource(null, "__unknown", null, false, SpanFrom(start));
        }

        // Table-valued function call: fn(...)
        if (Match(SqlTokenKind.LeftParen))
        {
            var args = ParseCallArguments(out _);
            var (tvfAlias, tvfHasAs) = ParseOptionalTableAlias();
            return new TableValuedFunctionSource(schema, name, args, tvfAlias, tvfHasAs, SpanFrom(start));
        }

        // Check for T-SQL table hint WITH (NOLOCK) directly before or after alias
        if (CheckKeyword("WITH") && Peek(1).Kind == SqlTokenKind.LeftParen)
        {
            Advance();
            SkipBalancedParens();
        }

        var (alias, hasAs) = ParseOptionalTableAlias();

        if (CheckKeyword("WITH") && Peek(1).Kind == SqlTokenKind.LeftParen)
        {
            Advance();
            SkipBalancedParens();
        }

        return new NamedTableSource(schema, name, alias, hasAs, SpanFrom(start));
    }

    private IReadOnlyList<string> ParseOptionalDerivedColumnList()
    {
        if (!Check(SqlTokenKind.LeftParen))
        {
            return [];
        }

        Advance();
        var cols = new List<string>();
        while (!IsAtEnd && !Check(SqlTokenKind.RightParen))
        {
            if (TryReadIdentifier(out var col, allowNonReservedKeyword: true))
            {
                cols.Add(col);
            }
            else
            {
                break;
            }

            if (!Match(SqlTokenKind.Comma))
            {
                break;
            }
        }

        ExpectRightParen("column name list");
        return cols;
    }

    private bool TryParseJoinClause(out JoinClause join)
    {
        var start = Current;
        JoinKind kind;

        if (MatchKeyword("JOIN"))
        {
            kind = JoinKind.Inner;
        }
        else if (MatchKeyword("INNER"))
        {
            if (!MatchKeyword("JOIN"))
            {
                ReportError("Expected JOIN after INNER.");
            }
            kind = JoinKind.Inner;
        }
        else if (MatchKeyword("LEFT"))
        {
            MatchKeyword("OUTER");
            if (!MatchKeyword("JOIN"))
            {
                ReportError("Expected JOIN after LEFT.");
            }
            kind = JoinKind.Left;
        }
        else if (MatchKeyword("RIGHT"))
        {
            MatchKeyword("OUTER");
            if (!MatchKeyword("JOIN"))
            {
                ReportError("Expected JOIN after RIGHT.");
            }
            kind = JoinKind.Right;
        }
        else if (MatchKeyword("FULL"))
        {
            MatchKeyword("OUTER");
            if (!MatchKeyword("JOIN"))
            {
                ReportError("Expected JOIN after FULL.");
            }
            kind = JoinKind.Full;
        }
        else if (MatchKeyword("CROSS"))
        {
            if (!MatchKeyword("JOIN") && !(Current.IsIdentifierLike && Current.Value.Equals("APPLY", StringComparison.OrdinalIgnoreCase) && Advance() is not null))
            {
                ReportError("Expected JOIN or APPLY after CROSS.");
            }
            kind = JoinKind.Cross;
        }
        else if (MatchKeyword("OUTER") && Current.IsIdentifierLike && Current.Value.Equals("APPLY", StringComparison.OrdinalIgnoreCase))
        {
            Advance();
            kind = JoinKind.Left;
        }
        else if (MatchKeyword("NATURAL"))
        {
            if (MatchKeyword("LEFT") || MatchKeyword("RIGHT") || MatchKeyword("FULL"))
            {
                MatchKeyword("OUTER");
            }
            else
            {
                MatchKeyword("INNER");
            }
            MatchKeyword("JOIN");
            kind = JoinKind.Natural;
        }
        else
        {
            join = null!;
            return false;
        }

        var target = ParseTableSource();
        SqlExpression? onCondition = null;
        var usingCols = new List<string>();

        if (MatchKeyword("ON"))
        {
            onCondition = ParseExpression();
        }
        else if (MatchKeyword("USING"))
        {
            if (Match(SqlTokenKind.LeftParen))
            {
                while (!IsAtEnd && !Check(SqlTokenKind.RightParen))
                {
                    if (TryReadIdentifier(out var col, allowNonReservedKeyword: true))
                    {
                        usingCols.Add(col);
                    }
                    else
                    {
                        break;
                    }

                    if (!Match(SqlTokenKind.Comma))
                    {
                        break;
                    }
                }
                ExpectRightParen("CTE column list");
            }
        }

        join = new JoinClause(kind, target, onCondition, usingCols, SpanFrom(start));
        return true;
    }

    private IReadOnlyList<OrderByItem> ParseOrderByClause()
    {
        var items = new List<OrderByItem>();
        if (!MatchKeyword("ORDER"))
        {
            return items;
        }

        MatchKeyword("BY");

        while (!IsAtEnd)
        {
            var itemStart = Current;
            var expr = ParseExpression();
            var dir = SortDirection.Ascending;

            if (MatchKeyword("ASC"))
            {
                dir = SortDirection.Ascending;
            }
            else if (MatchKeyword("DESC"))
            {
                dir = SortDirection.Descending;
            }

            var nullsOrder = NullsOrder.Default;
            if (MatchKeyword("NULLS"))
            {
                if (MatchKeyword("FIRST"))
                {
                    nullsOrder = NullsOrder.NullsFirst;
                }
                else if (MatchKeyword("LAST"))
                {
                    nullsOrder = NullsOrder.NullsLast;
                }
            }

            items.Add(new OrderByItem(expr, dir, nullsOrder, SpanFrom(itemStart)));

            if (!Match(SqlTokenKind.Comma))
            {
                break;
            }
        }

        return items;
    }

    private (SqlExpression? Limit, SqlExpression? Offset) ParseLimitOffsetClause()
    {
        SqlExpression? limit = null;
        SqlExpression? offset = null;

        for (var i = 0; i < 2; i++)
        {
            if (MatchKeyword("LIMIT"))
            {
                if (MatchKeyword("ALL"))
                {
                    limit = new LiteralExpression(SqlLiteralKind.Null, "ALL", null, Current.Span);
                }
                else
                {
                    var first = ParseExpression();
                    // MySQL style: LIMIT offset, count
                    if (Match(SqlTokenKind.Comma))
                    {
                        offset = first;
                        limit = ParseExpression();
                    }
                    else
                    {
                        limit = first;
                    }
                }
            }
            else if (MatchKeyword("OFFSET"))
            {
                offset = ParseExpression();
                MatchKeyword("ROW");
                MatchKeyword("ROWS");

                if (MatchKeyword("FETCH"))
                {
                    if (!MatchKeyword("NEXT"))
                    {
                        MatchKeyword("FIRST");
                    }
                    limit = ParseExpression();
                    if (!MatchKeyword("ROW"))
                    {
                        MatchKeyword("ROWS");
                    }
                    MatchKeyword("ONLY");
                }
            }
            else if (MatchKeyword("FETCH"))
            {
                if (!MatchKeyword("NEXT"))
                {
                    MatchKeyword("FIRST");
                }
                limit = ParseExpression();
                if (!MatchKeyword("ROW"))
                {
                    MatchKeyword("ROWS");
                }
                MatchKeyword("ONLY");
            }
            else
            {
                break;
            }
        }

        return (limit, offset);
    }

    private IReadOnlyList<WindowSpecification> ParseWindowDefinitions()
    {
        var defs = new List<WindowSpecification>();
        while (!IsAtEnd)
        {
            if (!TryReadIdentifier(out var winName, allowNonReservedKeyword: true))
            {
                break;
            }
            MatchKeyword("AS");
            var spec = ParseWindowSpecification() with { WindowName = winName };
            defs.Add(spec);
            if (!Match(SqlTokenKind.Comma))
            {
                break;
            }
        }
        return defs;
    }

    private void SkipForLockingClause()
    {
        Advance(); // FOR
        while (!IsAtEnd && !Check(SqlTokenKind.Semicolon) && !CheckKeyword("GO") &&
               !CheckAnyKeyword("UNION", "INTERSECT", "EXCEPT", "LIMIT", "OFFSET", "FETCH") &&
               !Check(SqlTokenKind.RightParen))
        {
            if (Check(SqlTokenKind.LeftParen))
            {
                SkipBalancedParens();
            }
            else
            {
                Advance();
            }
        }
    }

    private static SelectStatement CreateEmptySelect(IReadOnlyList<WithCteClause> withCtes, SqlSourceSpan span) =>
        new(withCtes, false, null, false, [], null, [], [], null, [], null, [], null, null, null, span);

    #endregion

    #region DML Parsing (INSERT / UPDATE / DELETE)

    private InsertStatement ParseInsertStatement(IReadOnlyList<WithCteClause> withCtes)
    {
        var start = Current;
        MatchKeyword("INSERT");
        MatchKeyword("INTO");

        var tableStart = Current;
        if (!TryReadQualifiedName(out var schema, out var tableName))
        {
            ReportError("Expected target table name in INSERT statement.");
        }
        string? alias = null;
        var hasAs = false;
        if (MatchKeyword("AS"))
        {
            hasAs = true;
            TryReadAliasName(out alias);
        }

        var targetTable = new NamedTableSource(schema, tableName, alias, hasAs, SpanFrom(tableStart));
        var columns = new List<string>();

        if (Check(SqlTokenKind.LeftParen) && !Peek(1).IsAnyKeyword("SELECT", "WITH"))
        {
            Advance();
            while (!IsAtEnd && !Check(SqlTokenKind.RightParen))
            {
                if (TryReadIdentifier(out var col, allowNonReservedKeyword: true))
                {
                    columns.Add(col);
                }
                else
                {
                    break;
                }

                if (!Match(SqlTokenKind.Comma))
                {
                    break;
                }
            }
            ExpectRightParen("INSERT column list");
        }

        IReadOnlyList<SelectProjection> outputColumns = CheckKeyword("OUTPUT") ? ParseOutputClause() : [];
        var defaultValues = false;
        var valuesRows = new List<IReadOnlyList<SqlExpression>>();
        SelectStatement? selectSource = null;

        if (MatchKeyword("DEFAULT"))
        {
            if (!MatchKeyword("VALUES"))
            {
                ReportError("Expected VALUES after DEFAULT in INSERT statement.");
            }
            defaultValues = true;
        }
        else if (MatchKeyword("VALUES"))
        {
            while (!IsAtEnd)
            {
                if (!Match(SqlTokenKind.LeftParen))
                {
                    ReportError("Expected '(' for VALUES row.");
                    break;
                }

                var row = new List<SqlExpression>();
                while (!IsAtEnd && !Check(SqlTokenKind.RightParen))
                {
                    if (MatchKeyword("DEFAULT"))
                    {
                        row.Add(new LiteralExpression(SqlLiteralKind.Null, "DEFAULT", null, Current.Span));
                    }
                    else
                    {
                        row.Add(ParseExpression());
                    }

                    if (!Match(SqlTokenKind.Comma))
                    {
                        break;
                    }
                }
                ExpectRightParen("VALUES row");
                valuesRows.Add(row);

                if (!Match(SqlTokenKind.Comma))
                {
                    break;
                }
            }
        }
        else if (CheckKeyword("SELECT") || CheckKeyword("WITH") || Check(SqlTokenKind.LeftParen))
        {
            selectSource = ParseSelectQuery([]);
        }
        else
        {
            ReportError("Expected VALUES, SELECT, or DEFAULT VALUES in INSERT statement.");
        }

        OnConflictClause? onConflict = null;
        if (MatchKeyword("ON"))
        {
            if (MatchKeyword("CONFLICT"))
            {
                onConflict = ParseOnConflictClause();
            }
        }

        IReadOnlyList<SelectProjection> returning = CheckKeyword("RETURNING") ? ParseReturningClause() : [];

        return new InsertStatement(
            withCtes,
            targetTable,
            columns,
            valuesRows,
            selectSource,
            defaultValues,
            onConflict,
            returning,
            outputColumns,
            SpanFrom(start));
    }

    private OnConflictClause ParseOnConflictClause()
    {
        var start = Current;
        var conflictCols = new List<string>();

        if (Match(SqlTokenKind.LeftParen))
        {
            while (!IsAtEnd && !Check(SqlTokenKind.RightParen))
            {
                if (TryReadIdentifier(out var col, allowNonReservedKeyword: true))
                {
                    conflictCols.Add(col);
                }
                else
                {
                    Advance();
                }

                if (!Match(SqlTokenKind.Comma))
                {
                    break;
                }
            }
            Match(SqlTokenKind.RightParen);
        }

        // Optional ON CONFLICT ON CONSTRAINT name
        if (MatchKeyword("ON"))
        {
            MatchKeyword("CONSTRAINT");
            TryReadIdentifier(out _, allowNonReservedKeyword: true);
        }

        MatchKeyword("DO");
        if (MatchKeyword("NOTHING"))
        {
            return new OnConflictClause(conflictCols, true, [], null, SpanFrom(start));
        }

        var assignments = new List<SetAssignment>();
        SqlExpression? where = null;
        if (MatchKeyword("UPDATE"))
        {
            MatchKeyword("SET");
            assignments.AddRange(ParseSetAssignments());
            if (MatchKeyword("WHERE"))
            {
                where = ParseExpression();
            }
        }

        return new OnConflictClause(conflictCols, false, assignments, where, SpanFrom(start));
    }

    private UpdateStatement ParseUpdateStatement(IReadOnlyList<WithCteClause> withCtes)
    {
        var start = Current;
        MatchKeyword("UPDATE");

        var tableStart = Current;
        if (!TryReadQualifiedName(out var schema, out var tableName))
        {
            ReportError("Expected target table name in UPDATE statement.");
        }
        var (alias, hasAs) = ParseOptionalTableAlias();
        var targetTable = new NamedTableSource(schema, tableName, alias, hasAs, SpanFrom(tableStart));

        var assignments = new List<SetAssignment>();
        if (MatchKeyword("SET"))
        {
            assignments.AddRange(ParseSetAssignments());
        }
        else
        {
            ReportError("Expected SET clause in UPDATE statement.");
        }

        IReadOnlyList<SelectProjection> outputColumns = CheckKeyword("OUTPUT") ? ParseOutputClause() : [];

        TableSource? fromClause = null;
        var additionalFroms = new List<TableSource>();
        var joins = new List<JoinClause>();

        if (MatchKeyword("FROM"))
        {
            fromClause = ParseTableSource();
            while (!IsAtEnd)
            {
                if (Match(SqlTokenKind.Comma))
                {
                    additionalFroms.Add(ParseTableSource());
                    continue;
                }

                if (TryParseJoinClause(out var join))
                {
                    joins.Add(join);
                    continue;
                }

                break;
            }
        }

        SqlExpression? where = null;
        if (MatchKeyword("WHERE"))
        {
            where = ParseExpression();
        }

        IReadOnlyList<SelectProjection> returning = CheckKeyword("RETURNING") ? ParseReturningClause() : [];

        return new UpdateStatement(
            withCtes,
            targetTable,
            assignments,
            fromClause,
            additionalFroms,
            joins,
            where,
            returning,
            outputColumns,
            SpanFrom(start));
    }

    private IReadOnlyList<SetAssignment> ParseSetAssignments()
    {
        var list = new List<SetAssignment>();
        while (!IsAtEnd)
        {
            var itemStart = Current;
            if (!TryReadIdentifier(out var first, allowNonReservedKeyword: true))
            {
                ReportError("Expected column name in SET assignment.");
                break;
            }

            string? qualifier = null;
            var colName = first;
            if (Match(SqlTokenKind.Dot) && TryReadIdentifier(out var second, allowNonReservedKeyword: true))
            {
                qualifier = first;
                colName = second;
            }

            if (!Match(SqlTokenKind.Equal))
            {
                ReportError($"Expected '=' in SET assignment for '{colName}'.");
                break;
            }

            var value = MatchKeyword("DEFAULT")
                ? new LiteralExpression(SqlLiteralKind.Null, "DEFAULT", null, Current.Span)
                : ParseExpression();

            list.Add(new SetAssignment(qualifier, colName, value, SpanFrom(itemStart)));

            if (!Match(SqlTokenKind.Comma))
            {
                break;
            }
        }

        return list;
    }

    private DeleteStatement ParseDeleteStatement(IReadOnlyList<WithCteClause> withCtes)
    {
        var start = Current;
        MatchKeyword("DELETE");

        var hasFrom = MatchKeyword("FROM");
        var tableStart = Current;
        var hasTarget = TryReadQualifiedName(out var schema, out var tableName);

        // Support T-SQL `DELETE alias FROM table alias ...`
        if (!hasFrom && MatchKeyword("FROM"))
        {
            tableStart = Current;
            hasTarget = TryReadQualifiedName(out schema, out tableName);
        }

        if (!hasTarget)
        {
            ReportError("Expected target table name in DELETE statement.");
        }

        var (alias, hasAs) = ParseOptionalTableAlias();
        var targetTable = new NamedTableSource(schema, tableName, alias, hasAs, SpanFrom(tableStart));

        IReadOnlyList<SelectProjection> outputColumns = CheckKeyword("OUTPUT") ? ParseOutputClause() : [];

        TableSource? usingClause = null;
        var additionalUsings = new List<TableSource>();
        if (MatchKeyword("USING"))
        {
            usingClause = ParseTableSource();
            while (Match(SqlTokenKind.Comma))
            {
                additionalUsings.Add(ParseTableSource());
            }
        }

        var joins = new List<JoinClause>();
        while (!IsAtEnd && TryParseJoinClause(out var join))
        {
            joins.Add(join);
        }

        SqlExpression? where = null;
        if (MatchKeyword("WHERE"))
        {
            where = ParseExpression();
        }

        IReadOnlyList<SelectProjection> returning = CheckKeyword("RETURNING") ? ParseReturningClause() : [];

        return new DeleteStatement(
            withCtes,
            targetTable,
            usingClause,
            joins,
            where,
            returning,
            outputColumns,
            SpanFrom(start),
            additionalUsings.Count > 0 ? additionalUsings : null);
    }

    private MergeStatement ParseMergeStatement(IReadOnlyList<WithCteClause> withCtes)
    {
        var start = Current;
        MatchKeyword("MERGE");
        MatchKeyword("INTO");

        var tableStart = Current;
        if (!TryReadQualifiedName(out var schema, out var tableName))
        {
            ReportError("Expected target table name in MERGE statement.");
        }

        var (alias, hasAs) = ParseOptionalTableAlias();
        var targetTable = new NamedTableSource(schema, tableName, alias, hasAs, SpanFrom(tableStart));

        if (!MatchKeyword("USING"))
        {
            ReportError("Expected USING in MERGE statement.");
        }

        var usingSource = ParseTableSource();
        SqlExpression? onCondition = null;
        if (MatchKeyword("ON"))
        {
            onCondition = ParseExpression();
        }
        else
        {
            ReportError("Expected ON condition in MERGE statement.");
        }

        var actionExpressions = new List<SqlExpression>();
        IReadOnlyList<SelectProjection> outputColumns = [];

        while (!IsAtEnd && !Check(SqlTokenKind.Semicolon) && !CheckKeyword("GO"))
        {
            if (CheckKeyword("OUTPUT"))
            {
                outputColumns = ParseOutputClause();
                break;
            }

            if (MatchKeyword("WHEN"))
            {
                MatchKeyword("NOT");
                if (Current.IsIdentifierLike && Current.Value.Equals("MATCHED", StringComparison.OrdinalIgnoreCase))
                {
                    Advance();
                }

                if (MatchKeyword("BY") && Current.IsIdentifierLike)
                {
                    Advance(); // SOURCE / TARGET
                }

                if (MatchKeyword("AND"))
                {
                    actionExpressions.Add(ParseExpression());
                }

                MatchKeyword("THEN");

                if (MatchKeyword("UPDATE"))
                {
                    MatchKeyword("SET");
                    foreach (var assign in ParseSetAssignments())
                    {
                        actionExpressions.Add(assign.Value);
                    }
                }
                else if (MatchKeyword("DELETE"))
                {
                    // no extra expressions
                }
                else if (MatchKeyword("INSERT"))
                {
                    if (Check(SqlTokenKind.LeftParen))
                    {
                        SkipBalancedParens();
                    }

                    if (MatchKeyword("VALUES") && Match(SqlTokenKind.LeftParen))
                    {
                        while (!IsAtEnd && !Check(SqlTokenKind.RightParen))
                        {
                            if (MatchKeyword("DEFAULT"))
                            {
                                actionExpressions.Add(new LiteralExpression(SqlLiteralKind.Null, "DEFAULT", null, Current.Span));
                            }
                            else
                            {
                                actionExpressions.Add(ParseExpression());
                            }
                            if (!Match(SqlTokenKind.Comma))
                            {
                                break;
                            }
                        }
                        ExpectRightParen("MERGE INSERT VALUES");
                    }
                    else if (MatchKeyword("DEFAULT"))
                    {
                        MatchKeyword("VALUES");
                    }
                }

                continue;
            }

            break;
        }

        return new MergeStatement(
            withCtes,
            targetTable,
            usingSource,
            onCondition,
            actionExpressions,
            outputColumns,
            SpanFrom(start));
    }

    private IReadOnlyList<SelectProjection> ParseReturningClause()
    {
        MatchKeyword("RETURNING");
        return ParseProjectionList();
    }

    private IReadOnlyList<SelectProjection> ParseOutputClause()
    {
        MatchKeyword("OUTPUT");
        var list = new List<SelectProjection>();
        while (!IsAtEnd)
        {
            if (CheckAnyKeyword("INTO", "VALUES", "SELECT", "FROM", "WHERE", "SET") ||
                Check(SqlTokenKind.Semicolon))
            {
                break;
            }

            var itemStart = Current;
            var expr = Match(SqlTokenKind.Star)
                ? new StarExpression(null, SpanFrom(itemStart))
                : ParseExpression();
            var (alias, hasAs) = ParseOptionalProjectionAlias();
            list.Add(new SelectProjection(expr, alias, hasAs, SpanFrom(itemStart)));

            if (!Match(SqlTokenKind.Comma))
            {
                break;
            }
        }

        if (MatchKeyword("INTO"))
        {
            TryReadQualifiedName(out _, out _);
            if (Check(SqlTokenKind.LeftParen))
            {
                SkipBalancedParens();
            }
        }

        return list;
    }

    #endregion

    #region DDL Parsing (CREATE TABLE / CREATE INDEX / ALTER TABLE)

    private SqlStatement? ParseCreateStatement()
    {
        var start = Current;
        MatchKeyword("CREATE");

        if (MatchKeyword("OR"))
        {
            MatchKeyword("REPLACE");
        }

        var isTemporary = MatchKeyword("TEMP") || MatchKeyword("TEMPORARY");
        MatchKeyword("GLOBAL");
        MatchKeyword("LOCAL");

        if (MatchKeyword("TABLE"))
        {
            return ParseCreateTableStatement(start, isTemporary);
        }

        var isUnique = MatchKeyword("UNIQUE");
        bool? isClustered = null;
        if (MatchKeyword("CLUSTERED"))
        {
            isClustered = true;
        }
        else if (MatchKeyword("NONCLUSTERED"))
        {
            isClustered = false;
        }

        if (MatchKeyword("INDEX"))
        {
            return ParseCreateIndexStatement(start, isUnique, isClustered);
        }

        SkipUntilStatementEnd();
        return null;
    }

    private CreateTableStatement ParseCreateTableStatement(SqlToken start, bool isTemporary)
    {
        var ifNotExists = false;
        if (MatchKeyword("IF"))
        {
            MatchKeyword("NOT");
            MatchKeyword("EXISTS");
            ifNotExists = true;
        }

        if (!TryReadQualifiedName(out var schema, out var tableName))
        {
            ReportError("Expected table name in CREATE TABLE statement.");
        }

        var columns = new List<ColumnDefinition>();
        var constraints = new List<TableConstraintDefinition>();

        if (Match(SqlTokenKind.LeftParen))
        {
            while (!IsAtEnd && !Check(SqlTokenKind.RightParen))
            {
                var before = _index;

                if (IsTableConstraintStart())
                {
                    var constraint = ParseTableConstraint();
                    if (constraint is not null)
                    {
                        constraints.Add(constraint);
                    }
                }
                else
                {
                    var col = ParseColumnDefinition();
                    if (col is not null)
                    {
                        columns.Add(col);
                    }
                }

                if (!Match(SqlTokenKind.Comma))
                {
                    if (Check(SqlTokenKind.RightParen))
                    {
                        break;
                    }

                    if (_index == before)
                    {
                        Advance();
                    }
                }
            }

            ExpectRightParen("CREATE TABLE definition");
        }
        else
        {
            ReportError("Expected '(' starting column definitions in CREATE TABLE statement.");
        }

        // Skip trailing table options (WITHOUT ROWID, STRICT, TABLESPACE, etc.)
        SkipUntilStatementEnd();

        return new CreateTableStatement(
            schema,
            tableName,
            ifNotExists,
            isTemporary,
            columns,
            constraints,
            SpanFrom(start));
    }

    private bool IsTableConstraintStart()
    {
        if (CheckAnyKeyword("CONSTRAINT", "PRIMARY", "UNIQUE", "FOREIGN", "CHECK"))
        {
            // Disambiguate column named "check" or "unique" followed by a data type vs CHECK(...) / UNIQUE(...)
            if (CheckKeyword("CHECK") && Peek(1).Kind != SqlTokenKind.LeftParen)
            {
                return false;
            }
            if (CheckKeyword("UNIQUE") && Peek(1).Kind != SqlTokenKind.LeftParen && !Peek(1).IsAnyKeyword("KEY", "INDEX"))
            {
                return false;
            }
            return true;
        }

        // MySQL inline INDEX / KEY inside CREATE TABLE
        if (CheckAnyKeyword("INDEX", "KEY") && Peek(1).Kind is SqlTokenKind.LeftParen or SqlTokenKind.Identifier or SqlTokenKind.QuotedIdentifier)
        {
            return Peek(1).Kind == SqlTokenKind.LeftParen || Peek(2).Kind == SqlTokenKind.LeftParen;
        }

        return false;
    }

    private TableConstraintDefinition? ParseTableConstraint()
    {
        var start = Current;
        string? constraintName = null;

        if (MatchKeyword("CONSTRAINT"))
        {
            TryReadIdentifier(out constraintName, allowNonReservedKeyword: true);
        }

        if (MatchKeyword("PRIMARY"))
        {
            MatchKeyword("KEY");
            var cols = ParseParenthesizedColumnNameList();
            return new TableConstraintDefinition(
                constraintName,
                TableConstraintKind.PrimaryKey,
                cols,
                null,
                null,
                [],
                null,
                SpanFrom(start));
        }

        if (MatchKeyword("UNIQUE"))
        {
            MatchKeyword("KEY");
            MatchKeyword("INDEX");
            // Optional index name before (...)
            if (!Check(SqlTokenKind.LeftParen))
            {
                TryReadIdentifier(out _, allowNonReservedKeyword: true);
            }
            var cols = ParseParenthesizedColumnNameList();
            return new TableConstraintDefinition(
                constraintName,
                TableConstraintKind.Unique,
                cols,
                null,
                null,
                [],
                null,
                SpanFrom(start));
        }

        if (MatchKeyword("FOREIGN"))
        {
            MatchKeyword("KEY");
            var cols = ParseParenthesizedColumnNameList();
            string? refSchema = null;
            string refTable = string.Empty;
            var refCols = new List<string>();

            if (MatchKeyword("REFERENCES"))
            {
                TryReadQualifiedName(out refSchema, out refTable);
                refCols.AddRange(ParseParenthesizedColumnNameList());
                SkipReferentialActions();
            }

            return new TableConstraintDefinition(
                constraintName,
                TableConstraintKind.ForeignKey,
                cols,
                refSchema,
                refTable,
                refCols,
                null,
                SpanFrom(start));
        }

        if (MatchKeyword("CHECK"))
        {
            SqlExpression? checkExpr = null;
            if (Match(SqlTokenKind.LeftParen))
            {
                checkExpr = ParseExpression();
                ExpectRightParen("CHECK constraint");
            }
            return new TableConstraintDefinition(
                constraintName,
                TableConstraintKind.Check,
                [],
                null,
                null,
                [],
                checkExpr,
                SpanFrom(start));
        }

        // Skip MySQL inline INDEX / KEY
        if (MatchKeyword("INDEX") || MatchKeyword("KEY"))
        {
            if (!Check(SqlTokenKind.LeftParen))
            {
                TryReadIdentifier(out _, allowNonReservedKeyword: true);
            }
            if (Check(SqlTokenKind.LeftParen))
            {
                SkipBalancedParens();
            }
            return null;
        }

        SkipToCommaOrParen();
        return null;
    }

    private ColumnDefinition? ParseColumnDefinition()
    {
        var start = Current;
        if (!TryReadIdentifier(out var colName, allowNonReservedKeyword: true))
        {
            ReportError($"Expected column name in CREATE TABLE, found '{Current.Text}'.");
            SkipToCommaOrParen();
            return null;
        }

        var dataType = ParseDataTypeName();
        var isNullable = true;
        var hasExplicitNullability = false;
        var isPrimaryKey = false;
        var isUnique = false;
        var isAutoIncrement = false;
        SqlExpression? defaultValue = null;
        ForeignKeyReference? references = null;
        SqlExpression? checkExpr = null;

        while (!IsAtEnd && !Check(SqlTokenKind.Comma) && !Check(SqlTokenKind.RightParen))
        {
            var before = _index;

            if (MatchKeyword("CONSTRAINT"))
            {
                TryReadIdentifier(out _, allowNonReservedKeyword: true);
                continue;
            }

            if (MatchKeyword("NOT"))
            {
                if (MatchKeyword("NULL"))
                {
                    isNullable = false;
                    hasExplicitNullability = true;
                }
                continue;
            }

            if (MatchKeyword("NULL"))
            {
                isNullable = true;
                hasExplicitNullability = true;
                continue;
            }

            if (MatchKeyword("PRIMARY"))
            {
                MatchKeyword("KEY");
                MatchKeyword("ASC");
                MatchKeyword("DESC");
                isPrimaryKey = true;
                isNullable = false;
                continue;
            }

            if (MatchKeyword("UNIQUE"))
            {
                MatchKeyword("KEY");
                isUnique = true;
                continue;
            }

            if (MatchKeyword("AUTOINCREMENT") || MatchKeyword("AUTO_INCREMENT"))
            {
                isAutoIncrement = true;
                continue;
            }

            if (MatchKeyword("IDENTITY"))
            {
                isAutoIncrement = true;
                if (Check(SqlTokenKind.LeftParen))
                {
                    SkipBalancedParens();
                }
                continue;
            }

            if (MatchKeyword("GENERATED"))
            {
                if (!MatchKeyword("ALWAYS"))
                {
                    MatchKeyword("BY");
                    MatchKeyword("DEFAULT");
                }
                MatchKeyword("AS");
                if (MatchKeyword("IDENTITY"))
                {
                    isAutoIncrement = true;
                    if (Check(SqlTokenKind.LeftParen))
                    {
                        SkipBalancedParens();
                    }
                }
                else if (Check(SqlTokenKind.LeftParen))
                {
                    SkipBalancedParens();
                    if (Current.IsIdentifierLike && Current.Value.Equals("STORED", StringComparison.OrdinalIgnoreCase) ||
                        Current.IsIdentifierLike && Current.Value.Equals("VIRTUAL", StringComparison.OrdinalIgnoreCase))
                    {
                        Advance();
                    }
                }
                continue;
            }

            if (MatchKeyword("DEFAULT"))
            {
                if (Match(SqlTokenKind.LeftParen))
                {
                    defaultValue = ParseExpression();
                    ExpectRightParen("DEFAULT constraint");
                }
                else
                {
                    defaultValue = ParseUnaryExpression();
                }
                continue;
            }

            if (MatchKeyword("REFERENCES"))
            {
                TryReadQualifiedName(out var refSchema, out var refTable);
                string? refCol = null;
                if (Check(SqlTokenKind.LeftParen))
                {
                    var refCols = ParseParenthesizedColumnNameList();
                    if (refCols.Count > 0)
                    {
                        refCol = refCols[0];
                    }
                }
                var (onDelete, onUpdate) = SkipReferentialActions();
                references = new ForeignKeyReference(refSchema, refTable, refCol, onDelete, onUpdate);
                continue;
            }

            if (MatchKeyword("CHECK"))
            {
                if (Match(SqlTokenKind.LeftParen))
                {
                    checkExpr = ParseExpression();
                    ExpectRightParen("column CHECK constraint");
                }
                continue;
            }

            if (MatchKeyword("COLLATE"))
            {
                if (!TryReadCollationName())
                {
                    ReportError("Expected collation name after COLLATE.");
                }
                continue;
            }

            if (_index == before)
            {
                Advance();
            }
        }

        // Serial types in PostgreSQL are implicitly auto-increment & non-null if primary/serial
        if (dataType.Contains("SERIAL", StringComparison.OrdinalIgnoreCase))
        {
            isAutoIncrement = true;
        }

        return new ColumnDefinition(
            colName,
            dataType,
            isNullable,
            hasExplicitNullability,
            isPrimaryKey,
            isUnique,
            isAutoIncrement,
            defaultValue,
            references,
            checkExpr,
            SpanFrom(start));
    }

    private CreateIndexStatement ParseCreateIndexStatement(SqlToken start, bool isUnique, bool? isClustered)
    {
        var isConcurrently = MatchKeyword("CONCURRENTLY");
        var ifNotExists = false;
        if (MatchKeyword("IF"))
        {
            MatchKeyword("NOT");
            MatchKeyword("EXISTS");
            ifNotExists = true;
        }

        var indexName = string.Empty;
        if (!CheckKeyword("ON") && TryReadIdentifier(out var parsedIdxName, allowNonReservedKeyword: true))
        {
            indexName = parsedIdxName;
        }

        MatchKeyword("ON");
        TryReadQualifiedName(out var schema, out var tableName);

        string? usingMethod = null;
        if (MatchKeyword("USING"))
        {
            TryReadIdentifier(out usingMethod, allowNonReservedKeyword: true);
        }

        var indexedCols = new List<IndexedColumn>();
        if (Match(SqlTokenKind.LeftParen))
        {
            while (!IsAtEnd && !Check(SqlTokenKind.RightParen))
            {
                var before = _index;
                string colName = string.Empty;
                SqlExpression? expr = null;

                if (Current.IsIdentifierLike && Peek(1).Kind != SqlTokenKind.LeftParen)
                {
                    colName = Advance().Value;
                }
                else
                {
                    expr = ParseExpression();
                    if (expr is ColumnRefExpression cr)
                    {
                        colName = cr.ColumnName;
                    }
                }

                // Optional collation and PostgreSQL operator class (e.g. text_pattern_ops, schema.opclass) before ASC/DESC
                if (MatchKeyword("COLLATE"))
                {
                    if (!TryReadCollationName())
                    {
                        ReportError("Expected collation name after COLLATE.");
                    }
                }

                if (!Check(SqlTokenKind.Comma) && !Check(SqlTokenKind.RightParen) &&
                    !CheckAnyKeyword("ASC", "DESC", "NULLS") &&
                    Current.IsIdentifierLike)
                {
                    TryReadQualifiedName(out _, out _);
                    if (Check(SqlTokenKind.LeftParen))
                    {
                        SkipBalancedParens();
                    }
                }

                var dir = SortDirection.Ascending;
                if (MatchKeyword("ASC"))
                {
                    dir = SortDirection.Ascending;
                }
                else if (MatchKeyword("DESC"))
                {
                    dir = SortDirection.Descending;
                }

                var nullsOrder = NullsOrder.Default;
                if (MatchKeyword("NULLS"))
                {
                    if (MatchKeyword("FIRST"))
                    {
                        nullsOrder = NullsOrder.NullsFirst;
                    }
                    else if (MatchKeyword("LAST"))
                    {
                        nullsOrder = NullsOrder.NullsLast;
                    }
                }

                indexedCols.Add(new IndexedColumn(colName, dir, nullsOrder, expr));

                if (!Match(SqlTokenKind.Comma))
                {
                    if (Check(SqlTokenKind.RightParen))
                    {
                        break;
                    }
                    if (_index == before)
                    {
                        Advance();
                    }
                }
            }

            ExpectRightParen("CREATE INDEX column list");
        }

        var includeCols = new List<string>();
        if (MatchKeyword("INCLUDE"))
        {
            includeCols.AddRange(ParseParenthesizedColumnNameList());
        }

        SqlExpression? wherePredicate = null;
        if (MatchKeyword("WHERE"))
        {
            wherePredicate = ParseExpression();
        }

        SkipUntilStatementEnd();

        return new CreateIndexStatement(
            indexName,
            schema,
            tableName,
            isUnique,
            ifNotExists,
            isConcurrently,
            isClustered,
            usingMethod,
            indexedCols,
            includeCols,
            wherePredicate,
            SpanFrom(start));
    }

    private SqlStatement? ParseAlterStatement()
    {
        var start = Current;
        MatchKeyword("ALTER");

        if (!MatchKeyword("TABLE"))
        {
            SkipUntilStatementEnd();
            return null;
        }

        if (MatchKeyword("IF"))
        {
            MatchKeyword("EXISTS");
        }

        TryReadQualifiedName(out var schema, out var tableName);

        if (MatchKeyword("ADD"))
        {
            if (CheckAnyKeyword("CONSTRAINT", "PRIMARY", "UNIQUE", "FOREIGN", "CHECK"))
            {
                var constraint = ParseTableConstraint();
                SkipUntilStatementEnd();
                if (constraint is not null)
                {
                    return new AlterTableAddConstraintStatement(schema, tableName, constraint, SpanFrom(start));
                }
                return null;
            }
        }

        SkipUntilStatementEnd();
        return null;
    }

    private List<string> ParseParenthesizedColumnNameList()
    {
        var cols = new List<string>();
        if (!Match(SqlTokenKind.LeftParen))
        {
            return cols;
        }

        while (!IsAtEnd && !Check(SqlTokenKind.RightParen))
        {
            if (TryReadIdentifier(out var col, allowNonReservedKeyword: true))
            {
                cols.Add(col);
            }
            else
            {
                Advance();
            }

            if (!Match(SqlTokenKind.Comma))
            {
                break;
            }
        }

        ExpectRightParen("column name list");
        return cols;
    }

    private (string? OnDelete, string? OnUpdate) SkipReferentialActions()
    {
        string? onDelete = null;
        string? onUpdate = null;

        while (MatchKeyword("ON"))
        {
            var isDelete = MatchKeyword("DELETE");
            var isUpdate = !isDelete && MatchKeyword("UPDATE");
            if (!isDelete && !isUpdate)
            {
                break;
            }

            var actionParts = new List<string>();
            if (MatchKeyword("CASCADE") || MatchKeyword("RESTRICT"))
            {
                actionParts.Add(_tokens[_index - 1].Value);
            }
            else if (MatchKeyword("SET"))
            {
                actionParts.Add("SET");
                if (MatchKeyword("NULL") || MatchKeyword("DEFAULT"))
                {
                    actionParts.Add(_tokens[_index - 1].Value);
                }
            }
            else if (MatchKeyword("NO"))
            {
                actionParts.Add("NO");
                if (MatchKeyword("ACTION"))
                {
                    actionParts.Add("ACTION");
                }
            }

            var action = string.Join(" ", actionParts);
            if (isDelete)
            {
                onDelete = action;
            }
            else
            {
                onUpdate = action;
            }
        }

        return (onDelete, onUpdate);
    }

    private string ParseDataTypeName()
    {
        var sb = new StringBuilder();
        if (!TryReadIdentifier(out var first, allowNonReservedKeyword: true))
        {
            return "UNKNOWN";
        }

        sb.Append(first);

        while (Match(SqlTokenKind.Dot) && TryReadMemberName(out var member))
        {
            sb.Append('.').Append(member);
        }

        // Multi-word SQL data types: DOUBLE PRECISION, CHARACTER VARYING, TIMESTAMP WITH TIME ZONE, etc.
        while (!IsAtEnd)
        {
            if (Current.IsIdentifierLike && !IsColumnConstraintKeyword(Current))
            {
                var nextVal = Current.Value;
                if (nextVal.Equals("PRECISION", StringComparison.OrdinalIgnoreCase) ||
                    nextVal.Equals("VARYING", StringComparison.OrdinalIgnoreCase) ||
                    nextVal.Equals("ZONE", StringComparison.OrdinalIgnoreCase) ||
                    nextVal.Equals("TIME", StringComparison.OrdinalIgnoreCase) ||
                    nextVal.Equals("UNSIGNED", StringComparison.OrdinalIgnoreCase))
                {
                    sb.Append(' ').Append(Advance().Value);
                    continue;
                }
            }

            if (CheckAnyKeyword("WITH", "WITHOUT") && Peek(1).Value.Equals("TIME", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append(' ').Append(Advance().Value);
                sb.Append(' ').Append(Advance().Value); // TIME
                if (Current.Value.Equals("ZONE", StringComparison.OrdinalIgnoreCase))
                {
                    sb.Append(' ').Append(Advance().Value);
                }
                continue;
            }

            break;
        }

        if (Match(SqlTokenKind.LeftParen))
        {
            sb.Append('(');
            var depth = 1;
            var firstParam = true;
            while (!IsAtEnd && depth > 0)
            {
                var tok = Advance();
                if (tok.Kind == SqlTokenKind.LeftParen)
                {
                    depth++;
                    sb.Append('(');
                }
                else if (tok.Kind == SqlTokenKind.RightParen)
                {
                    depth--;
                    sb.Append(')');
                }
                else if (tok.Kind == SqlTokenKind.Comma)
                {
                    sb.Append(", ");
                }
                else
                {
                    if (!firstParam && sb[^1] != '(' && sb[^1] != ' ')
                    {
                        sb.Append(' ');
                    }
                    sb.Append(tok.Text);
                }
                firstParam = false;
            }
        }

        while (Check(SqlTokenKind.LeftBracket) && Peek(1).Kind == SqlTokenKind.RightBracket)
        {
            Advance();
            Advance();
            sb.Append("[]");
        }

        return sb.ToString();
    }

    private static bool IsColumnConstraintKeyword(SqlToken token) =>
        token.IsAnyKeyword(
            "NOT", "NULL", "PRIMARY", "UNIQUE", "DEFAULT", "REFERENCES",
            "CHECK", "CONSTRAINT", "AUTOINCREMENT", "AUTO_INCREMENT",
            "IDENTITY", "GENERATED", "COLLATE");

    private void SkipToCommaOrParen()
    {
        var depth = 0;
        while (!IsAtEnd)
        {
            if (Check(SqlTokenKind.LeftParen))
            {
                depth++;
            }
            else if (Check(SqlTokenKind.RightParen))
            {
                if (depth == 0)
                {
                    return;
                }
                depth--;
            }
            else if (depth == 0 && Check(SqlTokenKind.Comma))
            {
                return;
            }

            Advance();
        }
    }

    #endregion

    #region Expression Parsing (Precedence Climbing)

    private SqlExpression ParseExpression()
    {
        if (!EnterRecursion())
        {
            return new LiteralExpression(SqlLiteralKind.Null, "NULL", null, Current.Span);
        }

        try
        {
            return ParseOrExpression();
        }
        finally
        {
            ExitRecursion();
        }
    }

    private SqlExpression ParseOrExpression()
    {
        var left = ParseAndExpression();
        while (MatchKeyword("OR"))
        {
            var right = ParseAndExpression();
            left = new BinaryExpression(left, "OR", right, MergeSpan(left.Span, right.Span));
        }
        return left;
    }

    private SqlExpression ParseAndExpression()
    {
        var left = ParseNotExpression();
        while (MatchKeyword("AND"))
        {
            var right = ParseNotExpression();
            left = new BinaryExpression(left, "AND", right, MergeSpan(left.Span, right.Span));
        }
        return left;
    }

    private SqlExpression ParseNotExpression()
    {
        var notTokens = new List<SqlToken>();
        while (MatchKeyword("NOT"))
        {
            var notTok = _tokens[_index - 1];
            if (CheckKeyword("EXISTS"))
            {
                SqlExpression existsExpr = ParseExistsExpression(isNegated: true, startToken: notTok);
                for (var i = notTokens.Count - 1; i >= 0; i--)
                {
                    existsExpr = new UnaryExpression("NOT", existsExpr, MergeSpan(notTokens[i].Span, existsExpr.Span));
                }
                return existsExpr;
            }

            notTokens.Add(notTok);
        }

        var expr = ParseComparisonExpression();
        for (var i = notTokens.Count - 1; i >= 0; i--)
        {
            expr = new UnaryExpression("NOT", expr, MergeSpan(notTokens[i].Span, expr.Span));
        }

        return expr;
    }

    private SqlExpression ParseComparisonExpression()
    {
        var left = ParseBitwiseOrConcatExpression();

        while (!IsAtEnd)
        {
            // Handle NOT IN / NOT BETWEEN / NOT LIKE / NOT ILIKE / NOT SIMILAR TO
            var isNegated = false;
            if (CheckKeyword("NOT") && Peek(1).IsAnyKeyword("IN", "BETWEEN", "LIKE", "ILIKE", "SIMILAR"))
            {
                Advance();
                isNegated = true;
            }

            if (MatchKeyword("IN"))
            {
                if (!Match(SqlTokenKind.LeftParen))
                {
                    ReportError("Expected '(' after IN.");
                    break;
                }

                SelectStatement? subquery = null;
                var values = new List<SqlExpression>();

                if (CheckKeyword("SELECT") || CheckKeyword("WITH"))
                {
                    subquery = ParseSelectQuery([]);
                }
                else if (!Check(SqlTokenKind.RightParen))
                {
                    while (!IsAtEnd && !Check(SqlTokenKind.RightParen))
                    {
                        values.Add(ParseExpression());
                        if (!Match(SqlTokenKind.Comma))
                        {
                            break;
                        }
                    }
                }

                var closeTok = ExpectRightParen("IN expression") ? _tokens[_index - 1] : Current;
                left = new InExpression(left, isNegated, subquery, values, MergeSpan(left.Span, closeTok.Span));
                continue;
            }

            if (MatchKeyword("BETWEEN"))
            {
                var lower = ParseBitwiseOrConcatExpression();
                if (!MatchKeyword("AND"))
                {
                    ReportError("Expected AND in BETWEEN expression.");
                }
                var upper = ParseBitwiseOrConcatExpression();
                left = new BetweenExpression(left, isNegated, lower, upper, MergeSpan(left.Span, upper.Span));
                continue;
            }

            if (MatchKeyword("LIKE") || MatchKeyword("ILIKE") || MatchKeyword("SIMILAR"))
            {
                var opTok = _tokens[_index - 1];
                var opName = opTok.Value;
                if (opName == "SIMILAR")
                {
                    MatchKeyword("TO");
                    opName = "SIMILAR TO";
                }
                var op = isNegated ? $"NOT {opName}" : opName;
                var right = ParseBitwiseOrConcatExpression();
                if (MatchKeyword("ESCAPE"))
                {
                    _ = ParseBitwiseOrConcatExpression();
                }
                left = new BinaryExpression(left, op, right, MergeSpan(left.Span, right.Span));
                continue;
            }

            if (MatchKeyword("IS"))
            {
                var notNull = MatchKeyword("NOT");
                if (MatchKeyword("NULL"))
                {
                    var nullTok = _tokens[_index - 1];
                    left = new IsNullExpression(left, notNull, MergeSpan(left.Span, nullTok.Span));
                    continue;
                }

                if (MatchKeyword("TRUE") || MatchKeyword("FALSE"))
                {
                    var boolTok = _tokens[_index - 1];
                    var boolVal = boolTok.Value == "TRUE";
                    var lit = new LiteralExpression(SqlLiteralKind.Boolean, boolTok.Text, boolVal, boolTok.Span);
                    left = new BinaryExpression(left, notNull ? "IS NOT" : "IS", lit, MergeSpan(left.Span, boolTok.Span));
                    continue;
                }

                if (MatchKeyword("DISTINCT"))
                {
                    MatchKeyword("FROM");
                    var right = ParseBitwiseOrConcatExpression();
                    left = new BinaryExpression(
                        left,
                        notNull ? "IS NOT DISTINCT FROM" : "IS DISTINCT FROM",
                        right,
                        MergeSpan(left.Span, right.Span));
                    continue;
                }

                var fallbackRight = ParseBitwiseOrConcatExpression();
                left = new BinaryExpression(left, notNull ? "IS NOT" : "IS", fallbackRight, MergeSpan(left.Span, fallbackRight.Span));
                continue;
            }

            if (Current.Kind is SqlTokenKind.Equal or SqlTokenKind.NotEqual or
                SqlTokenKind.LessThan or SqlTokenKind.LessThanOrEqual or
                SqlTokenKind.GreaterThan or SqlTokenKind.GreaterThanOrEqual)
            {
                var op = Advance().Value;
                if (CheckAnyKeyword("ANY", "SOME", "ALL") && Peek(1).Kind == SqlTokenKind.LeftParen)
                {
                    var quant = Advance().Value;
                    var right = ParsePrimaryExpression();
                    left = new QuantifiedComparisonExpression(left, op, quant, right, MergeSpan(left.Span, right.Span));
                    continue;
                }

                var rhs = ParseBitwiseOrConcatExpression();
                left = new BinaryExpression(left, op, rhs, MergeSpan(left.Span, rhs.Span));
                continue;
            }

            break;
        }

        return left;
    }

    private SqlExpression ParseBitwiseOrConcatExpression()
    {
        var left = ParseAdditiveExpression();
        while (Current.Kind is SqlTokenKind.Concat or SqlTokenKind.JsonArrow or
               SqlTokenKind.Ampersand or SqlTokenKind.Pipe or SqlTokenKind.Caret)
        {
            var op = Advance().Value;
            var right = ParseAdditiveExpression();
            left = new BinaryExpression(left, op, right, MergeSpan(left.Span, right.Span));
        }
        return left;
    }

    private SqlExpression ParseAdditiveExpression()
    {
        var left = ParseMultiplicativeExpression();
        while (Current.Kind is SqlTokenKind.Plus or SqlTokenKind.Minus)
        {
            var op = Advance().Value;
            var right = ParseMultiplicativeExpression();
            left = new BinaryExpression(left, op, right, MergeSpan(left.Span, right.Span));
        }
        return left;
    }

    private SqlExpression ParseMultiplicativeExpression()
    {
        var left = ParseUnaryExpression();
        while (Current.Kind is SqlTokenKind.Star or SqlTokenKind.Slash or SqlTokenKind.Percent)
        {
            var op = Advance().Value;
            var right = ParseUnaryExpression();
            left = new BinaryExpression(left, op, right, MergeSpan(left.Span, right.Span));
        }
        return left;
    }

    private SqlExpression ParseUnaryExpression()
    {
        var ops = new List<SqlToken>();
        while (Current.Kind is SqlTokenKind.Plus or SqlTokenKind.Minus or SqlTokenKind.Tilde)
        {
            ops.Add(Advance());
        }

        var expr = ParsePostfixExpression();
        for (var i = ops.Count - 1; i >= 0; i--)
        {
            expr = new UnaryExpression(ops[i].Value, expr, MergeSpan(ops[i].Span, expr.Span));
        }

        return expr;
    }

    private SqlExpression ParsePostfixExpression()
    {
        var expr = ParsePrimaryExpression();

        while (!IsAtEnd)
        {
            if (Match(SqlTokenKind.DoubleColon))
            {
                var targetType = ParseDataTypeName();
                expr = new CastExpression(expr, targetType, IsPostgresDoubleColon: true, SpanFromStart(expr.Span));
                continue;
            }

            if (Match(SqlTokenKind.LeftBracket))
            {
                var idxExpr = ParseExpression();
                if (!Match(SqlTokenKind.RightBracket))
                {
                    ReportError("Expected closing ']' in index expression.");
                }
                expr = new BinaryExpression(expr, "[]", idxExpr, SpanFromStart(expr.Span));
                continue;
            }

            if (MatchKeyword("COLLATE"))
            {
                if (!TryReadCollationName())
                {
                    ReportError("Expected collation name after COLLATE.");
                }
                continue;
            }

            break;
        }

        return expr;
    }

    private SqlExpression ParsePrimaryExpression()
    {
        var tok = Current;

        if (tok.Kind == SqlTokenKind.Parameter)
        {
            Advance();
            return new ParameterExpression(tok.Text, tok.Value, tok.ParameterPrefix ?? '@', tok.Span);
        }

        if (tok.Kind == SqlTokenKind.QuestionMark)
        {
            Advance();
            return new ParameterExpression("?", "?", '?', tok.Span);
        }

        if (tok.Kind == SqlTokenKind.StringLiteral)
        {
            Advance();
            return new LiteralExpression(SqlLiteralKind.String, tok.Text, tok.Value, tok.Span);
        }

        if (tok.Kind == SqlTokenKind.NumberLiteral)
        {
            Advance();
            object? numVal = double.TryParse(tok.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : tok.Value;
            return new LiteralExpression(SqlLiteralKind.Number, tok.Text, numVal, tok.Span);
        }

        if (MatchKeyword("NULL"))
        {
            return new LiteralExpression(SqlLiteralKind.Null, tok.Text, null, tok.Span);
        }

        if (MatchKeyword("TRUE"))
        {
            return new LiteralExpression(SqlLiteralKind.Boolean, tok.Text, true, tok.Span);
        }

        if (MatchKeyword("FALSE"))
        {
            return new LiteralExpression(SqlLiteralKind.Boolean, tok.Text, false, tok.Span);
        }

        if (Match(SqlTokenKind.Star))
        {
            return new StarExpression(null, tok.Span);
        }

        if (CheckKeyword("EXISTS"))
        {
            return ParseExistsExpression(isNegated: false, startToken: tok);
        }

        if (CheckKeyword("CASE"))
        {
            return ParseCaseWhenExpression();
        }

        if (CheckAnyKeyword("CAST", "TRY_CAST", "CONVERT"))
        {
            return ParseCastExpression();
        }

        if (MatchKeyword("ARRAY"))
        {
            if (Match(SqlTokenKind.LeftBracket))
            {
                var elements = new List<SqlExpression>();
                while (!IsAtEnd && !Check(SqlTokenKind.RightBracket))
                {
                    elements.Add(ParseExpression());
                    if (!Match(SqlTokenKind.Comma))
                    {
                        break;
                    }
                }
                if (!Match(SqlTokenKind.RightBracket))
                {
                    ReportError("Expected closing ']' in ARRAY literal.");
                }
                return new ArrayLiteralExpression(elements, SpanFrom(tok));
            }

            if (Match(SqlTokenKind.LeftParen))
            {
                var sub = ParseSelectQuery([]);
                ExpectRightParen("ARRAY subquery");
                return new SubqueryExpression(sub, SpanFrom(tok));
            }
        }

        if (Match(SqlTokenKind.LeftParen))
        {
            if (CheckKeyword("SELECT") || CheckKeyword("WITH"))
            {
                var sub = ParseSelectQuery([]);
                ExpectRightParen("scalar subquery");
                return new SubqueryExpression(sub, SpanFrom(tok));
            }

            var first = ParseExpression();
            if (Match(SqlTokenKind.Comma))
            {
                var items = new List<SqlExpression> { first };
                while (!IsAtEnd && !Check(SqlTokenKind.RightParen))
                {
                    items.Add(ParseExpression());
                    if (!Match(SqlTokenKind.Comma))
                    {
                        break;
                    }
                }
                ExpectRightParen("tuple expression");
                return new TupleExpression(items, SpanFrom(tok));
            }

            ExpectRightParen("parenthesized expression");
            return first;
        }

        // Function keywords (COUNT, SUM, AVG, MIN, MAX, COALESCE, NULLIF, IIF, LEFT, RIGHT, REPLACE) or Identifiers
        if (tok.IsIdentifierLike || IsFunctionOrColumnKeyword(tok))
        {
            Advance();
            var name1 = tok.Value;

            // Qualified identifier / table.col / schema.table.col / table.* / schema.fn(...)
            if (Match(SqlTokenKind.Dot))
            {
                if (Match(SqlTokenKind.Star))
                {
                    return new StarExpression(name1, SpanFrom(tok));
                }

                if (!TryReadMemberName(out var name2))
                {
                    ReportError($"Expected identifier after '{name1}.'.");
                    return new ColumnRefExpression(null, name1, string.Empty, SpanFrom(tok));
                }

                if (Match(SqlTokenKind.Dot))
                {
                    if (Match(SqlTokenKind.Star))
                    {
                        return new StarExpression($"{name1}.{name2}", SpanFrom(tok));
                    }

                    if (!TryReadMemberName(out var name3))
                    {
                        ReportError($"Expected column name after '{name1}.{name2}.'.");
                        return new ColumnRefExpression(name1, name2, string.Empty, SpanFrom(tok));
                    }

                    return new ColumnRefExpression(name1, name2, name3, SpanFrom(tok));
                }

                if (Match(SqlTokenKind.LeftParen))
                {
                    return ParseFunctionCall(name1, name2, tok);
                }

                return new ColumnRefExpression(null, name1, name2, SpanFrom(tok));
            }

            if (Match(SqlTokenKind.LeftParen))
            {
                return ParseFunctionCall(null, name1, tok);
            }

            // Typed string literal e.g. DATE '2026-01-01', TIMESTAMP '2026-01-01', INTERVAL '1 day'
            if (Check(SqlTokenKind.StringLiteral) && IsTypedLiteralPrefix(name1))
            {
                var strTok = Advance();
                var lit = new LiteralExpression(SqlLiteralKind.String, strTok.Text, strTok.Value, strTok.Span);
                return new CastExpression(lit, name1, IsPostgresDoubleColon: false, SpanFrom(tok));
            }

            return new ColumnRefExpression(null, null, name1, tok.Span);
        }

        ReportError($"Unexpected token '{tok.Text}' in expression.", tok);
        Advance();
        return new LiteralExpression(SqlLiteralKind.Null, tok.Text, null, tok.Span);
    }

    private ExistsExpression ParseExistsExpression(bool isNegated, SqlToken startToken)
    {
        MatchKeyword("EXISTS");
        if (!Match(SqlTokenKind.LeftParen))
        {
            ReportError("Expected '(' after EXISTS.");
            return new ExistsExpression(CreateEmptySelect([], Current.Span), isNegated, SpanFrom(startToken));
        }

        var sub = ParseSelectQuery([]);
        ExpectRightParen("EXISTS subquery");
        return new ExistsExpression(sub, isNegated, SpanFrom(startToken));
    }

    private CaseWhenExpression ParseCaseWhenExpression()
    {
        var start = Current;
        MatchKeyword("CASE");

        SqlExpression? inputExpr = null;
        if (!CheckKeyword("WHEN"))
        {
            inputExpr = ParseExpression();
        }

        var branches = new List<CaseWhenBranch>();
        while (MatchKeyword("WHEN"))
        {
            var bStart = _tokens[_index - 1];
            var cond = ParseExpression();
            if (!MatchKeyword("THEN"))
            {
                ReportError("Expected THEN in CASE WHEN branch.");
            }
            var res = ParseExpression();
            branches.Add(new CaseWhenBranch(cond, res, SpanFrom(bStart)));
        }

        SqlExpression? elseExpr = null;
        if (MatchKeyword("ELSE"))
        {
            elseExpr = ParseExpression();
        }

        if (!MatchKeyword("END"))
        {
            ReportError("Expected END closing CASE expression.");
        }

        return new CaseWhenExpression(inputExpr, branches, elseExpr, SpanFrom(start));
    }

    private SqlExpression ParseCastExpression()
    {
        var start = Advance(); // CAST, TRY_CAST, or CONVERT
        var fnName = start.Value;

        if (!Match(SqlTokenKind.LeftParen))
        {
            ReportError($"Expected '(' after {fnName}.");
            return new LiteralExpression(SqlLiteralKind.Null, fnName, null, start.Span);
        }

        if (fnName == "CONVERT")
        {
            var targetType = ParseDataTypeName();
            Match(SqlTokenKind.Comma);
            var expr = ParseExpression();
            if (Match(SqlTokenKind.Comma))
            {
                _ = ParseExpression(); // optional style arg
            }
            ExpectRightParen("CONVERT expression");
            return new CastExpression(expr, targetType, IsPostgresDoubleColon: false, SpanFrom(start));
        }

        var inner = ParseExpression();
        MatchKeyword("AS");
        var castType = ParseDataTypeName();
        ExpectRightParen("CAST expression");
        return new CastExpression(inner, castType, IsPostgresDoubleColon: false, SpanFrom(start));
    }

    private FunctionCallExpression ParseFunctionCall(string? schema, string fnName, SqlToken start)
    {
        var isDistinct = MatchKeyword("DISTINCT");
        var args = ParseCallArguments(out var isStarArg, out var orderBy);

        SqlExpression? filterWhere = null;
        if (MatchKeyword("FILTER"))
        {
            if (Match(SqlTokenKind.LeftParen))
            {
                MatchKeyword("WHERE");
                filterWhere = ParseExpression();
                ExpectRightParen("FILTER clause");
            }
        }

        WindowSpecification? overClause = null;
        if (MatchKeyword("OVER"))
        {
            overClause = ParseWindowSpecification();
        }

        return new FunctionCallExpression(
            schema,
            fnName,
            args,
            isDistinct,
            isStarArg,
            filterWhere,
            overClause,
            SpanFrom(start),
            orderBy);
    }

    private List<SqlExpression> ParseCallArguments(out bool isStarArg) =>
        ParseCallArguments(out isStarArg, out _);

    private List<SqlExpression> ParseCallArguments(out bool isStarArg, out IReadOnlyList<OrderByItem>? orderBy)
    {
        var args = new List<SqlExpression>();
        isStarArg = false;
        orderBy = null;

        if (Match(SqlTokenKind.RightParen))
        {
            return args;
        }

        if (Check(SqlTokenKind.Star) && Peek(1).Kind == SqlTokenKind.RightParen)
        {
            var starTok = Advance();
            Advance(); // )
            isStarArg = true;
            args.Add(new StarExpression(null, starTok.Span));
            return args;
        }

        while (!IsAtEnd && !Check(SqlTokenKind.RightParen))
        {
            if (CheckKeyword("ORDER"))
            {
                break;
            }

            var before = _index;
            args.Add(ParseExpression());
            if (Match(SqlTokenKind.Comma) || MatchKeyword("FROM") || MatchKeyword("FOR"))
            {
                continue;
            }
            if (CheckKeyword("ORDER"))
            {
                break;
            }
            if (!Check(SqlTokenKind.RightParen) && _index == before)
            {
                Advance();
            }
            break;
        }

        if (CheckKeyword("ORDER"))
        {
            orderBy = ParseOrderByClause();
        }

        ExpectRightParen("function call arguments");
        return args;
    }

    private WindowSpecification ParseWindowSpecification()
    {
        var start = Current;
        var partitionBy = new List<SqlExpression>();
        IReadOnlyList<OrderByItem> orderBy = [];
        var frameExprs = new List<SqlExpression>();
        string? windowName = null;

        if (Match(SqlTokenKind.LeftParen))
        {
            if (Current.IsIdentifierLike &&
                !CheckAnyKeyword("PARTITION", "ORDER", "ROWS", "RANGE") &&
                !Current.Value.Equals("GROUPS", StringComparison.OrdinalIgnoreCase) &&
                !Current.Value.Equals("EXCLUDE", StringComparison.OrdinalIgnoreCase))
            {
                TryReadIdentifier(out windowName, allowNonReservedKeyword: true);
            }

            if (MatchKeyword("PARTITION"))
            {
                MatchKeyword("BY");
                while (!IsAtEnd)
                {
                    partitionBy.Add(ParseExpression());
                    if (!Match(SqlTokenKind.Comma))
                    {
                        break;
                    }
                }
            }

            if (CheckKeyword("ORDER"))
            {
                orderBy = ParseOrderByClause();
            }

            if (CheckAnyKeyword("ROWS", "RANGE") ||
                (Current.IsIdentifierLike && Current.Value.Equals("GROUPS", StringComparison.OrdinalIgnoreCase)))
            {
                Advance();
                if (MatchKeyword("BETWEEN"))
                {
                    ParseWindowFrameBound(frameExprs);
                    if (!MatchKeyword("AND"))
                    {
                        ReportError("Expected AND in window frame BETWEEN clause.");
                    }
                    ParseWindowFrameBound(frameExprs);
                }
                else
                {
                    ParseWindowFrameBound(frameExprs);
                }

                if (Current.IsIdentifierLike && Current.Value.Equals("EXCLUDE", StringComparison.OrdinalIgnoreCase))
                {
                    Advance();
                    if (MatchKeyword("CURRENT"))
                    {
                        MatchKeyword("ROW");
                    }
                    else if (MatchKeyword("NO"))
                    {
                        if (Current.IsIdentifierLike)
                        {
                            Advance();
                        }
                    }
                    else if (CheckKeyword("GROUP") || CheckKeyword("TIES"))
                    {
                        Advance();
                    }
                }
            }

            if (!IsAtEnd && !Check(SqlTokenKind.RightParen))
            {
                ReportError($"Unexpected token '{Current.Text}' in window specification.");
            }

            // Balanced recovery skip until closing ')' of window specification
            var nestedParenDepth = 0;
            while (!IsAtEnd)
            {
                if (Check(SqlTokenKind.LeftParen))
                {
                    nestedParenDepth++;
                    Advance();
                }
                else if (Check(SqlTokenKind.RightParen))
                {
                    if (nestedParenDepth == 0)
                    {
                        break;
                    }
                    nestedParenDepth--;
                    Advance();
                }
                else
                {
                    Advance();
                }
            }

            ExpectRightParen("window specification");
        }
        else if (TryReadIdentifier(out var refName, allowNonReservedKeyword: true))
        {
            windowName = refName;
        }
        else
        {
            ReportError("Expected '(' or window name after OVER.");
        }

        return new WindowSpecification(
            partitionBy,
            orderBy,
            SpanFrom(start),
            frameExprs.Count > 0 ? frameExprs : null,
            windowName);
    }

    private void ParseWindowFrameBound(List<SqlExpression> frameExprs)
    {
        if (MatchKeyword("UNBOUNDED"))
        {
            if (!MatchKeyword("PRECEDING"))
            {
                MatchKeyword("FOLLOWING");
            }
            return;
        }

        if (MatchKeyword("CURRENT"))
        {
            MatchKeyword("ROW");
            return;
        }

        frameExprs.Add(ParseExpression());
        if (!MatchKeyword("PRECEDING"))
        {
            MatchKeyword("FOLLOWING");
        }
    }

    #endregion

    #region Identifier & Helper Predicates

    private bool TryReadCollationName()
    {
        if (TryReadQualifiedName(out _, out _))
        {
            return true;
        }

        if (Current.Kind == SqlTokenKind.StringLiteral)
        {
            Advance();
            while (Match(SqlTokenKind.Dot))
            {
                if (Current.Kind == SqlTokenKind.StringLiteral)
                {
                    Advance();
                }
                else if (!TryReadMemberName(out _))
                {
                    ReportError("Expected collation name after '.' in COLLATE clause.");
                    break;
                }
            }
            return true;
        }

        return false;
    }

    private bool TryReadQualifiedName(out string? schema, out string name)
    {
        schema = null;
        name = string.Empty;

        if (!TryReadIdentifier(out var first, allowNonReservedKeyword: true))
        {
            return false;
        }

        if (!Match(SqlTokenKind.Dot))
        {
            name = first;
            return true;
        }

        if (!TryReadMemberName(out var second))
        {
            name = first;
            return true;
        }

        if (Match(SqlTokenKind.Dot) && TryReadMemberName(out var third))
        {
            schema = $"{first}.{second}";
            name = third;
            return true;
        }

        schema = first;
        name = second;
        return true;
    }

    private bool TryReadIdentifier(out string name, bool allowNonReservedKeyword)
    {
        var tok = Current;
        if (tok.IsIdentifierLike)
        {
            Advance();
            name = tok.Value;
            return true;
        }

        if (allowNonReservedKeyword && tok.Kind == SqlTokenKind.Keyword && !SqlKeywords.HardReservedKeywords.Contains(tok.Value))
        {
            Advance();
            name = tok.Text;
            return true;
        }

        name = string.Empty;
        return false;
    }

    private bool TryReadMemberName(out string name)
    {
        var tok = Current;
        if (tok.IsIdentifierLike || tok.Kind == SqlTokenKind.Keyword)
        {
            Advance();
            name = tok.Kind == SqlTokenKind.Keyword ? tok.Text : tok.Value;
            return true;
        }

        name = string.Empty;
        return false;
    }

    private bool TryReadAliasName(out string alias)
    {
        var tok = Current;
        if (tok.IsIdentifierLike || tok.Kind == SqlTokenKind.StringLiteral || tok.Kind == SqlTokenKind.Keyword)
        {
            Advance();
            alias = tok.Kind == SqlTokenKind.Keyword ? tok.Text : tok.Value;
            return true;
        }

        alias = string.Empty;
        return false;
    }

    private static bool CanBeImplicitAlias(SqlToken tok)
    {
        if (tok.IsIdentifierLike)
        {
            return true;
        }

        if (tok.Kind == SqlTokenKind.Keyword)
        {
            return !SqlKeywords.ClauseBoundaryKeywords.Contains(tok.Value) &&
                   !SqlKeywords.HardReservedKeywords.Contains(tok.Value);
        }

        return false;
    }

    private static bool IsFunctionOrColumnKeyword(SqlToken tok) =>
        tok.Kind == SqlTokenKind.Keyword && !SqlKeywords.HardReservedKeywords.Contains(tok.Value);

    private static bool IsTypedLiteralPrefix(string identifier) =>
        identifier.Equals("DATE", StringComparison.OrdinalIgnoreCase) ||
        identifier.Equals("TIME", StringComparison.OrdinalIgnoreCase) ||
        identifier.Equals("TIMESTAMP", StringComparison.OrdinalIgnoreCase) ||
        identifier.Equals("TIMESTAMPTZ", StringComparison.OrdinalIgnoreCase) ||
        identifier.Equals("INTERVAL", StringComparison.OrdinalIgnoreCase) ||
        identifier.Equals("UUID", StringComparison.OrdinalIgnoreCase) ||
        identifier.Equals("JSON", StringComparison.OrdinalIgnoreCase) ||
        identifier.Equals("JSONB", StringComparison.OrdinalIgnoreCase);

    private SqlSourceSpan SpanFromStart(SqlSourceSpan startSpan)
    {
        var prev = _index > 0 ? _tokens[_index - 1] : Current;
        var length = Math.Max(0, prev.EndOffset - startSpan.StartOffset);
        return new SqlSourceSpan(startSpan.Line, startSpan.Column, startSpan.StartOffset, length);
    }

    private static SqlSourceSpan MergeSpan(SqlSourceSpan start, SqlSourceSpan end) =>
        new(start.Line, start.Column, start.StartOffset, Math.Max(0, end.EndOffset - start.StartOffset));

    #endregion
}

#endregion
