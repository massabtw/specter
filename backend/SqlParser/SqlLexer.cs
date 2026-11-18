using System.Collections.Frozen;
using System.Text;

namespace Specter.Daemon.SqlParser;

/// <summary>
/// Lexical token categories produced by <see cref="SqlLexer"/> across PostgreSQL, SQL Server, and SQLite dialects.
/// </summary>
public enum SqlTokenKind
{
    EndOfFile = 0,
    Unknown = 1,

    // Identifiers, keywords, literals, parameters
    Keyword = 2,
    Identifier = 3,
    QuotedIdentifier = 4,
    StringLiteral = 5,
    NumberLiteral = 6,
    Parameter = 7,

    // Comments
    LineComment = 8,
    BlockComment = 9,

    // Punctuation
    Comma = 10,
    Dot = 11,
    Semicolon = 12,
    Colon = 13,
    LeftParen = 14,
    RightParen = 15,
    LeftBracket = 16,
    RightBracket = 17,

    // Operators
    DoubleColon = 18,
    Concat = 19,
    Equal = 20,
    NotEqual = 21,
    LessThan = 22,
    LessThanOrEqual = 23,
    GreaterThan = 24,
    GreaterThanOrEqual = 25,
    Plus = 26,
    Minus = 27,
    Star = 28,
    Slash = 29,
    Percent = 30,
    Ampersand = 31,
    Pipe = 32,
    Caret = 33,
    Tilde = 34,
    JsonArrow = 35,
    Bang = 36,
    QuestionMark = 37
}

public enum SqlDiagnosticSeverity
{
    Warning = 0,
    Error = 1
}

/// <summary>
/// Syntax or lexical diagnostic emitted during SQL tokenization or parsing.
/// </summary>
public sealed record SqlParseDiagnostic(
    string Message,
    int Line,
    int Column,
    int StartOffset,
    int Length,
    SqlDiagnosticSeverity Severity = SqlDiagnosticSeverity.Error);

/// <summary>
/// 1-based line/column and 0-based offset span in a SQL source string.
/// </summary>
public readonly record struct SqlSourceSpan(
    int Line,
    int Column,
    int StartOffset,
    int Length)
{
    public int EndOffset => StartOffset + Length;
    public static SqlSourceSpan Empty => new(1, 1, 0, 0);
}

/// <summary>
/// Represents a single SQL lexical token with exact source position metadata.
/// </summary>
public sealed record SqlToken(
    SqlTokenKind Kind,
    string Text,
    string Value,
    int Line,
    int Column,
    int StartOffset,
    int Length,
    char? QuoteChar = null,
    char? ParameterPrefix = null)
{
    public int EndOffset => StartOffset + Length;
    public SqlSourceSpan Span => new(Line, Column, StartOffset, Length);

    public bool IsKeyword(string keyword) =>
        Kind == SqlTokenKind.Keyword &&
        string.Equals(Value, keyword, StringComparison.OrdinalIgnoreCase);

    public bool IsAnyKeyword(params string[] keywords)
    {
        if (Kind != SqlTokenKind.Keyword)
        {
            return false;
        }

        foreach (var keyword in keywords)
        {
            if (string.Equals(Value, keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public bool IsIdentifierLike =>
        Kind is SqlTokenKind.Identifier or SqlTokenKind.QuotedIdentifier;

    public bool IsComment =>
        Kind is SqlTokenKind.LineComment or SqlTokenKind.BlockComment;
}

/// <summary>
/// Keyword tables shared by <see cref="SqlLexer"/> and <see cref="RecursiveDescentSqlParser"/>.
/// </summary>
public static class SqlKeywords
{
    public static readonly FrozenSet<string> All = new[]
    {
        // Query clauses & set operations
        "SELECT", "DISTINCT", "ALL", "TOP", "PERCENT", "TIES", "WITH", "RECURSIVE",
        "MATERIALIZED", "AS", "FROM", "WHERE", "GROUP", "BY", "HAVING", "ORDER",
        "ASC", "DESC", "NULLS", "FIRST", "LAST", "LIMIT", "OFFSET", "FETCH", "NEXT",
        "ROWS", "ROW", "ONLY", "UNION", "INTERSECT", "EXCEPT", "FOR", "SHARE", "LOCK",
        "NOWAIT", "SKIP", "LOCKED",

        // Joins
        "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "CROSS", "OUTER", "NATURAL", "ON", "USING",

        // DML
        "INSERT", "INTO", "VALUES", "DEFAULT", "RETURNING", "OUTPUT", "CONFLICT",
        "DO", "NOTHING", "EXCLUDED", "UPDATE", "SET", "DELETE", "MERGE",

        // DDL
        "CREATE", "OR", "REPLACE", "TEMP", "TEMPORARY", "GLOBAL", "LOCAL", "TABLE",
        "IF", "EXISTS", "INDEX", "CONCURRENTLY", "CLUSTERED", "NONCLUSTERED",
        "UNIQUE", "PRIMARY", "KEY", "FOREIGN", "REFERENCES", "CONSTRAINT", "CHECK",
        "AUTOINCREMENT", "AUTO_INCREMENT", "IDENTITY", "GENERATED", "ALWAYS",
        "INCLUDE", "ALTER", "ADD", "DROP", "COLUMN", "CASCADE", "RESTRICT", "NO",
        "ACTION", "WITHOUT", "ROWID", "STRICT", "TABLESPACE",

        // Expressions & predicates
        "CASE", "WHEN", "THEN", "ELSE", "END", "AND", "OR", "NOT", "IN", "IS",
        "NULL", "TRUE", "FALSE", "BETWEEN", "LIKE", "ILIKE", "SIMILAR", "TO",
        "ESCAPE", "ANY", "SOME", "ARRAY",

        // Built-in casts & aggregates / windowing
        "CAST", "TRY_CAST", "CONVERT", "COUNT", "SUM", "AVG", "MIN", "MAX",
        "COALESCE", "NULLIF", "IIF", "OVER", "PARTITION", "RANGE", "UNBOUNDED",
        "PRECEDING", "FOLLOWING", "CURRENT", "FILTER", "WINDOW",

        // Batch / transaction / misc
        "BEGIN", "COMMIT", "ROLLBACK", "TRANSACTION", "GO", "COLLATE",
        "PRAGMA", "EXPLAIN", "ANALYZE", "NOLOCK"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Keywords that introduce SQL clauses or delimiters and must never be silently
    /// consumed as an implicit table or projection alias.
    /// </summary>
    public static readonly FrozenSet<string> ClauseBoundaryKeywords = new[]
    {
        "FROM", "WHERE", "GROUP", "HAVING", "ORDER", "UNION", "INTERSECT", "EXCEPT",
        "LIMIT", "OFFSET", "FETCH", "INTO", "JOIN", "INNER", "LEFT", "RIGHT", "FULL",
        "CROSS", "NATURAL", "OUTER", "ON", "USING", "SET", "VALUES", "RETURNING",
        "OUTPUT", "WHEN", "THEN", "ELSE", "END", "AND", "OR", "FOR", "WINDOW",
        "WITH", "GO", "CONFLICT", "SELECT", "INSERT", "UPDATE", "DELETE", "CREATE",
        "ALTER", "DROP", "AS", "ASC", "DESC", "NULLS", "FIRST", "LAST", "IS", "IN",
        "BETWEEN", "LIKE", "ILIKE", "SIMILAR", "NOT", "COLLATE"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Keywords that are hard-reserved in SQL and cannot act as unquoted standalone identifiers
    /// without AS or dot-qualification.
    /// </summary>
    public static readonly FrozenSet<string> HardReservedKeywords = new[]
    {
        "SELECT", "FROM", "WHERE", "GROUP", "HAVING", "ORDER", "UNION", "INTERSECT",
        "EXCEPT", "LIMIT", "OFFSET", "FETCH", "INTO", "JOIN", "INNER", "LEFT",
        "RIGHT", "FULL", "CROSS", "NATURAL", "OUTER", "ON", "USING", "SET",
        "VALUES", "RETURNING", "OUTPUT", "INSERT", "UPDATE", "DELETE", "CREATE",
        "ALTER", "DROP", "WITH", "AS", "CASE", "WHEN", "THEN", "ELSE", "END",
        "AND", "OR", "NOT", "IN", "IS", "NULL", "TRUE", "FALSE", "BETWEEN",
        "LIKE", "ILIKE", "SIMILAR", "EXISTS", "DISTINCT", "CAST", "TRY_CAST",
        "PRIMARY", "FOREIGN", "REFERENCES", "CONSTRAINT", "CHECK", "UNIQUE",
        "DEFAULT", "FOR", "WINDOW", "GO", "CONFLICT"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Hand-written character-by-character SQL lexical scanner supporting PostgreSQL, SQL Server, and SQLite syntax.
/// Tracks 1-based line/column and 0-based character offsets accurately across LF and CRLF line endings.
/// </summary>
public sealed class SqlLexer
{
    private readonly string _source;
    private readonly int _length;
    private readonly List<SqlParseDiagnostic> _diagnostics = [];
    private int _pos;
    private int _line = 1;
    private int _column = 1;

    public SqlLexer(string? source)
    {
        _source = source ?? string.Empty;
        _length = _source.Length;
    }

    public IReadOnlyList<SqlParseDiagnostic> Diagnostics => _diagnostics;

    /// <summary>
    /// Tokenizes a SQL input string into a sequence of <see cref="SqlToken"/>s ending with <see cref="SqlTokenKind.EndOfFile"/>.
    /// </summary>
    public static IReadOnlyList<SqlToken> Tokenize(string? sql, bool includeComments = false)
    {
        var lexer = new SqlLexer(sql);
        return lexer.ScanAll(includeComments);
    }

    /// <summary>
    /// Tokenizes a SQL input string and returns both tokens and any lexical diagnostics (e.g., unterminated strings/comments).
    /// </summary>
    public static IReadOnlyList<SqlToken> Tokenize(
        string? sql,
        out IReadOnlyList<SqlParseDiagnostic> diagnostics,
        bool includeComments = false)
    {
        var lexer = new SqlLexer(sql);
        var tokens = lexer.ScanAll(includeComments);
        diagnostics = lexer.Diagnostics;
        return tokens;
    }

    public IReadOnlyList<SqlToken> ScanAll(bool includeComments = false)
    {
        var tokens = new List<SqlToken>();

        while (!IsAtEnd)
        {
            SkipWhitespace();
            if (IsAtEnd)
            {
                break;
            }

            var token = ScanNextToken();
            if (includeComments || !token.IsComment)
            {
                tokens.Add(token);
            }
        }

        tokens.Add(new SqlToken(
            SqlTokenKind.EndOfFile,
            string.Empty,
            string.Empty,
            _line,
            _column,
            _pos,
            0));

        return tokens;
    }

    private bool IsAtEnd => _pos >= _length;

    private char Peek(int offset = 0)
    {
        var index = _pos + offset;
        return index >= 0 && index < _length ? _source[index] : '\0';
    }

    private void Advance()
    {
        if (_pos >= _length)
        {
            return;
        }

        var c = _source[_pos++];
        if (c == '\r')
        {
            if (_pos < _length && _source[_pos] == '\n')
            {
                _pos++;
            }

            _line++;
            _column = 1;
        }
        else if (c == '\n')
        {
            _line++;
            _column = 1;
        }
        else
        {
            _column++;
        }
    }

    private void SkipWhitespace()
    {
        while (!IsAtEnd && (char.IsWhiteSpace(Peek()) || Peek() == '\uFEFF'))
        {
            Advance();
        }
    }

    private SqlToken ScanNextToken()
    {
        var startOffset = _pos;
        var startLine = _line;
        var startCol = _column;
        var c = Peek();

        // Line comment: --
        if (c == '-' && Peek(1) == '-')
        {
            return ScanLineComment(startOffset, startLine, startCol);
        }

        // Block comment: /* ... */ (supports nesting)
        if (c == '/' && Peek(1) == '*')
        {
            return ScanBlockComment(startOffset, startLine, startCol);
        }

        // SQL Server national string literal N'...' or PostgreSQL escape string E'...'
        if ((c is 'N' or 'n' or 'E' or 'e') && Peek(1) == '\'')
        {
            var prefix = char.ToUpperInvariant(c);
            Advance(); // consume N or E
            return ScanStringLiteral(startOffset, startLine, startCol, allowBackslashEscape: prefix == 'E');
        }

        // Single-quoted string literal '...'
        if (c == '\'')
        {
            return ScanStringLiteral(startOffset, startLine, startCol, allowBackslashEscape: false);
        }

        // Double-quoted identifier "..."
        if (c == '"')
        {
            return ScanQuotedIdentifier(startOffset, startLine, startCol, '"', '"');
        }

        // SQL Server bracketed identifier [...]
        if (c == '[')
        {
            return ScanBracketedIdentifier(startOffset, startLine, startCol);
        }

        // Backtick quoted identifier `...`
        if (c == '`')
        {
            return ScanQuotedIdentifier(startOffset, startLine, startCol, '`', '`');
        }

        // @Param or @@SystemVariable
        if (c == '@')
        {
            return ScanAtToken(startOffset, startLine, startCol);
        }

        // :: (PostgreSQL cast), :Param, or :
        if (c == ':')
        {
            return ScanColonToken(startOffset, startLine, startCol);
        }

        // $1 positional parameter, $name parameter, or $$...$$ dollar-quoted string
        if (c == '$')
        {
            return ScanDollarToken(startOffset, startLine, startCol);
        }

        // Numeric literal: digits or .digits
        if (char.IsAsciiDigit(c) || (c == '.' && char.IsAsciiDigit(Peek(1))))
        {
            return ScanNumberLiteral(startOffset, startLine, startCol);
        }

        // Identifier or Keyword
        if (IsIdentifierStart(c))
        {
            return ScanIdentifierOrKeyword(startOffset, startLine, startCol);
        }

        // Multi-char and single-char operators / punctuation
        return ScanOperatorOrPunctuation(startOffset, startLine, startCol);
    }

    private SqlToken ScanLineComment(int startOffset, int startLine, int startCol)
    {
        Advance(); // -
        Advance(); // -
        var bodyStart = _pos;

        while (!IsAtEnd && Peek() != '\r' && Peek() != '\n')
        {
            Advance();
        }

        var raw = _source[startOffset.._pos];
        var value = _source[bodyStart.._pos];
        return new SqlToken(SqlTokenKind.LineComment, raw, value, startLine, startCol, startOffset, _pos - startOffset);
    }

    private SqlToken ScanBlockComment(int startOffset, int startLine, int startCol)
    {
        Advance(); // /
        Advance(); // *
        var bodyStart = _pos;
        var depth = 1;

        while (!IsAtEnd && depth > 0)
        {
            if (Peek() == '/' && Peek(1) == '*')
            {
                depth++;
                Advance();
                Advance();
            }
            else if (Peek() == '*' && Peek(1) == '/')
            {
                depth--;
                if (depth == 0)
                {
                    var bodyEnd = _pos;
                    Advance(); // *
                    Advance(); // /
                    var raw = _source[startOffset.._pos];
                    var value = _source[bodyStart..bodyEnd];
                    return new SqlToken(SqlTokenKind.BlockComment, raw, value, startLine, startCol, startOffset, _pos - startOffset);
                }

                Advance();
                Advance();
            }
            else
            {
                Advance();
            }
        }

        _diagnostics.Add(new SqlParseDiagnostic(
            "Unterminated block comment.",
            startLine,
            startCol,
            startOffset,
            _pos - startOffset));

        var unterminatedRaw = _source[startOffset.._pos];
        var unterminatedValue = _source[bodyStart.._pos];
        return new SqlToken(SqlTokenKind.BlockComment, unterminatedRaw, unterminatedValue, startLine, startCol, startOffset, _pos - startOffset);
    }

    private SqlToken ScanStringLiteral(int startOffset, int startLine, int startCol, bool allowBackslashEscape)
    {
        Advance(); // opening '
        var sb = new StringBuilder();
        var closed = false;

        while (!IsAtEnd)
        {
            var c = Peek();
            if (c == '\'')
            {
                if (Peek(1) == '\'')
                {
                    sb.Append('\'');
                    Advance();
                    Advance();
                    continue;
                }

                Advance(); // closing '
                closed = true;
                break;
            }

            if (allowBackslashEscape && c == '\\' && !IsAtEnd)
            {
                Advance(); // consume \
                if (!IsAtEnd)
                {
                    var escaped = Peek();
                    sb.Append(escaped switch
                    {
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        '\\' => '\\',
                        '\'' => '\'',
                        _ => escaped
                    });
                    Advance();
                }
                continue;
            }

            if (c == '\r' && Peek(1) == '\n')
            {
                sb.Append("\r\n");
                Advance();
            }
            else
            {
                sb.Append(c);
                Advance();
            }
        }

        if (!closed)
        {
            _diagnostics.Add(new SqlParseDiagnostic(
                "Unterminated string literal.",
                startLine,
                startCol,
                startOffset,
                _pos - startOffset));
        }

        var raw = _source[startOffset.._pos];
        return new SqlToken(
            SqlTokenKind.StringLiteral,
            raw,
            sb.ToString(),
            startLine,
            startCol,
            startOffset,
            _pos - startOffset,
            QuoteChar: '\'');
    }

    private SqlToken ScanQuotedIdentifier(int startOffset, int startLine, int startCol, char openQuote, char closeQuote)
    {
        Advance(); // opening quote
        var sb = new StringBuilder();
        var closed = false;

        while (!IsAtEnd)
        {
            var c = Peek();
            if (c == closeQuote)
            {
                if (Peek(1) == closeQuote)
                {
                    sb.Append(closeQuote);
                    Advance();
                    Advance();
                    continue;
                }

                Advance(); // closing quote
                closed = true;
                break;
            }

            if (c == '\r' && Peek(1) == '\n')
            {
                sb.Append("\r\n");
                Advance();
            }
            else
            {
                sb.Append(c);
                Advance();
            }
        }

        if (!closed)
        {
            _diagnostics.Add(new SqlParseDiagnostic(
                $"Unterminated quoted identifier starting with {openQuote}.",
                startLine,
                startCol,
                startOffset,
                _pos - startOffset));
        }

        var raw = _source[startOffset.._pos];
        return new SqlToken(
            SqlTokenKind.QuotedIdentifier,
            raw,
            sb.ToString(),
            startLine,
            startCol,
            startOffset,
            _pos - startOffset,
            QuoteChar: openQuote);
    }

    private SqlToken ScanBracketedIdentifier(int startOffset, int startLine, int startCol)
    {
        Advance(); // opening [
        var sb = new StringBuilder();
        var closed = false;

        while (!IsAtEnd)
        {
            var c = Peek();
            if (c == ']')
            {
                if (Peek(1) == ']')
                {
                    sb.Append(']');
                    Advance();
                    Advance();
                    continue;
                }

                Advance(); // closing ]
                closed = true;
                break;
            }

            if (c == '\r' && Peek(1) == '\n')
            {
                sb.Append("\r\n");
                Advance();
            }
            else
            {
                sb.Append(c);
                Advance();
            }
        }

        if (!closed)
        {
            _diagnostics.Add(new SqlParseDiagnostic(
                "Unterminated bracketed identifier '['.",
                startLine,
                startCol,
                startOffset,
                _pos - startOffset));
        }

        var raw = _source[startOffset.._pos];
        return new SqlToken(
            SqlTokenKind.QuotedIdentifier,
            raw,
            sb.ToString(),
            startLine,
            startCol,
            startOffset,
            _pos - startOffset,
            QuoteChar: '[');
    }

    private SqlToken ScanAtToken(int startOffset, int startLine, int startCol)
    {
        Advance(); // @

        // T-SQL system variables like @@ROWCOUNT or @@IDENTITY
        if (Peek() == '@')
        {
            Advance();
            while (!IsAtEnd && IsIdentifierPart(Peek()))
            {
                Advance();
            }

            var sysRaw = _source[startOffset.._pos];
            return new SqlToken(SqlTokenKind.Identifier, sysRaw, sysRaw, startLine, startCol, startOffset, _pos - startOffset);
        }

        if (IsIdentifierStart(Peek()) || Peek() == '$')
        {
            var nameStart = _pos;
            Advance();
            while (!IsAtEnd && IsIdentifierPart(Peek()))
            {
                Advance();
            }

            var raw = _source[startOffset.._pos];
            var name = _source[nameStart.._pos];
            return new SqlToken(
                SqlTokenKind.Parameter,
                raw,
                name,
                startLine,
                startCol,
                startOffset,
                _pos - startOffset,
                ParameterPrefix: '@');
        }

        return new SqlToken(SqlTokenKind.Unknown, "@", "@", startLine, startCol, startOffset, 1);
    }

    private SqlToken ScanColonToken(int startOffset, int startLine, int startCol)
    {
        Advance(); // :

        if (Peek() == ':')
        {
            Advance();
            return new SqlToken(SqlTokenKind.DoubleColon, "::", "::", startLine, startCol, startOffset, 2);
        }

        if (IsIdentifierStart(Peek()))
        {
            var nameStart = _pos;
            Advance();
            while (!IsAtEnd && IsIdentifierPart(Peek()))
            {
                Advance();
            }

            var raw = _source[startOffset.._pos];
            var name = _source[nameStart.._pos];
            return new SqlToken(
                SqlTokenKind.Parameter,
                raw,
                name,
                startLine,
                startCol,
                startOffset,
                _pos - startOffset,
                ParameterPrefix: ':');
        }

        return new SqlToken(SqlTokenKind.Colon, ":", ":", startLine, startCol, startOffset, 1);
    }

    private SqlToken ScanDollarToken(int startOffset, int startLine, int startCol)
    {
        Advance(); // $

        // PostgreSQL dollar-quoted string $$...$$ or $tag$...$tag$
        if (Peek() == '$')
        {
            return ScanDollarQuotedString(startOffset, startLine, startCol, tag: string.Empty);
        }

        if (char.IsAsciiDigit(Peek()))
        {
            var numStart = _pos;
            while (!IsAtEnd && char.IsAsciiDigit(Peek()))
            {
                Advance();
            }

            var raw = _source[startOffset.._pos];
            var name = _source[numStart.._pos];
            return new SqlToken(
                SqlTokenKind.Parameter,
                raw,
                name,
                startLine,
                startCol,
                startOffset,
                _pos - startOffset,
                ParameterPrefix: '$');
        }

        if (IsIdentifierStart(Peek()))
        {
            var nameStart = _pos;
            while (!IsAtEnd && (char.IsLetterOrDigit(Peek()) || Peek() == '_'))
            {
                Advance();
            }

            if (Peek() == '$')
            {
                var tag = _source[nameStart.._pos];
                return ScanDollarQuotedString(startOffset, startLine, startCol, tag);
            }

            var raw = _source[startOffset.._pos];
            var name = _source[nameStart.._pos];
            return new SqlToken(
                SqlTokenKind.Parameter,
                raw,
                name,
                startLine,
                startCol,
                startOffset,
                _pos - startOffset,
                ParameterPrefix: '$');
        }

        return new SqlToken(SqlTokenKind.Unknown, "$", "$", startLine, startCol, startOffset, 1);
    }

    private SqlToken ScanDollarQuotedString(int startOffset, int startLine, int startCol, string tag)
    {
        Advance(); // closing $ of opening delimiter
        var bodyStart = _pos;
        var delimiter = $"${tag}$";

        while (!IsAtEnd)
        {
            if (Peek() == '$' && _pos + delimiter.Length <= _length &&
                string.CompareOrdinal(_source, _pos, delimiter, 0, delimiter.Length) == 0)
            {
                var bodyEnd = _pos;
                for (var i = 0; i < delimiter.Length; i++)
                {
                    Advance();
                }

                var raw = _source[startOffset.._pos];
                var value = _source[bodyStart..bodyEnd];
                return new SqlToken(
                    SqlTokenKind.StringLiteral,
                    raw,
                    value,
                    startLine,
                    startCol,
                    startOffset,
                    _pos - startOffset,
                    QuoteChar: '$');
            }

            Advance();
        }

        _diagnostics.Add(new SqlParseDiagnostic(
            $"Unterminated dollar-quoted string {delimiter}.",
            startLine,
            startCol,
            startOffset,
            _pos - startOffset));

        return new SqlToken(
            SqlTokenKind.StringLiteral,
            _source[startOffset.._pos],
            _source[bodyStart.._pos],
            startLine,
            startCol,
            startOffset,
            _pos - startOffset,
            QuoteChar: '$');
    }

    private SqlToken ScanNumberLiteral(int startOffset, int startLine, int startCol)
    {
        // Hex literal: 0x...
        if (Peek() == '0' && Peek(1) is 'x' or 'X')
        {
            Advance();
            Advance();
            var hexDigitsStart = _pos;
            while (!IsAtEnd && IsHexDigit(Peek()))
            {
                Advance();
            }

            if (_pos == hexDigitsStart)
            {
                _diagnostics.Add(new SqlParseDiagnostic(
                    "Invalid hexadecimal literal '0x' with no digits.",
                    startLine,
                    startCol,
                    startOffset,
                    _pos - startOffset));
            }

            var hexRaw = _source[startOffset.._pos];
            return new SqlToken(SqlTokenKind.NumberLiteral, hexRaw, hexRaw, startLine, startCol, startOffset, _pos - startOffset);
        }

        var hasDot = false;
        if (Peek() == '.')
        {
            hasDot = true;
            Advance();
            while (!IsAtEnd && char.IsAsciiDigit(Peek()))
            {
                Advance();
            }
        }
        else
        {
            while (!IsAtEnd && (char.IsAsciiDigit(Peek()) || (Peek() == '_' && char.IsAsciiDigit(Peek(1)))))
            {
                Advance();
            }

            if (!hasDot && Peek() == '.' && Peek(1) != '.')
            {
                Advance(); // .
                while (!IsAtEnd && (char.IsAsciiDigit(Peek()) || (Peek() == '_' && char.IsAsciiDigit(Peek(1)))))
                {
                    Advance();
                }
            }
        }

        // Optional scientific exponent e[+-]?digits
        if (Peek() is 'e' or 'E' &&
            (char.IsAsciiDigit(Peek(1)) || ((Peek(1) is '+' or '-') && char.IsAsciiDigit(Peek(2)))))
        {
            Advance(); // e/E
            if (Peek() is '+' or '-')
            {
                Advance();
            }

            while (!IsAtEnd && char.IsAsciiDigit(Peek()))
            {
                Advance();
            }
        }

        var raw = _source[startOffset.._pos];
        var normalized = raw.Replace("_", string.Empty, StringComparison.Ordinal);
        return new SqlToken(SqlTokenKind.NumberLiteral, raw, normalized, startLine, startCol, startOffset, _pos - startOffset);
    }

    private SqlToken ScanIdentifierOrKeyword(int startOffset, int startLine, int startCol)
    {
        Advance();
        while (!IsAtEnd && IsIdentifierPart(Peek()))
        {
            Advance();
        }

        var raw = _source[startOffset.._pos];
        if (SqlKeywords.All.Contains(raw))
        {
            return new SqlToken(
                SqlTokenKind.Keyword,
                raw,
                raw.ToUpperInvariant(),
                startLine,
                startCol,
                startOffset,
                _pos - startOffset);
        }

        return new SqlToken(
            SqlTokenKind.Identifier,
            raw,
            raw,
            startLine,
            startCol,
            startOffset,
            _pos - startOffset);
    }

    private SqlToken ScanOperatorOrPunctuation(int startOffset, int startLine, int startCol)
    {
        var c = Peek();
        var next = Peek(1);

        // 3-char operators: ->> and #>>
        if ((c == '-' || c == '#') && next == '>' && Peek(2) == '>')
        {
            Advance();
            Advance();
            Advance();
            var op3 = _source[startOffset.._pos];
            return new SqlToken(SqlTokenKind.JsonArrow, op3, op3, startLine, startCol, startOffset, 3);
        }

        // 2-char operators
        if (c == '|' && next == '|')
        {
            Advance();
            Advance();
            return new SqlToken(SqlTokenKind.Concat, "||", "||", startLine, startCol, startOffset, 2);
        }

        if ((c == '<' && next == '>') || (c == '!' && next == '='))
        {
            Advance();
            Advance();
            var op2 = _source[startOffset.._pos];
            return new SqlToken(SqlTokenKind.NotEqual, op2, op2, startLine, startCol, startOffset, 2);
        }

        if (c == '<' && next == '=')
        {
            Advance();
            Advance();
            return new SqlToken(SqlTokenKind.LessThanOrEqual, "<=", "<=", startLine, startCol, startOffset, 2);
        }

        if (c == '>' && next == '=')
        {
            Advance();
            Advance();
            return new SqlToken(SqlTokenKind.GreaterThanOrEqual, ">=", ">=", startLine, startCol, startOffset, 2);
        }

        if ((c == '-' || c == '#') && next == '>')
        {
            Advance();
            Advance();
            var arrow = _source[startOffset.._pos];
            return new SqlToken(SqlTokenKind.JsonArrow, arrow, arrow, startLine, startCol, startOffset, 2);
        }

        // Single-char tokens
        Advance();
        var chText = _source[startOffset.._pos];
        var kind = c switch
        {
            ',' => SqlTokenKind.Comma,
            '.' => SqlTokenKind.Dot,
            ';' => SqlTokenKind.Semicolon,
            '(' => SqlTokenKind.LeftParen,
            ')' => SqlTokenKind.RightParen,
            '[' => SqlTokenKind.LeftBracket,
            ']' => SqlTokenKind.RightBracket,
            '=' => SqlTokenKind.Equal,
            '<' => SqlTokenKind.LessThan,
            '>' => SqlTokenKind.GreaterThan,
            '+' => SqlTokenKind.Plus,
            '-' => SqlTokenKind.Minus,
            '*' => SqlTokenKind.Star,
            '/' => SqlTokenKind.Slash,
            '%' => SqlTokenKind.Percent,
            '&' => SqlTokenKind.Ampersand,
            '|' => SqlTokenKind.Pipe,
            '^' => SqlTokenKind.Caret,
            '~' => SqlTokenKind.Tilde,
            '!' => SqlTokenKind.Bang,
            '?' => SqlTokenKind.QuestionMark,
            _ => SqlTokenKind.Unknown
        };

        if (kind == SqlTokenKind.Unknown)
        {
            _diagnostics.Add(new SqlParseDiagnostic(
                $"Unexpected character '{c}'.",
                startLine,
                startCol,
                startOffset,
                1));
        }

        return new SqlToken(kind, chText, chText, startLine, startCol, startOffset, 1);
    }

    private static bool IsIdentifierStart(char c) =>
        char.IsLetter(c) || c == '_';

    private static bool IsIdentifierPart(char c) =>
        char.IsLetterOrDigit(c) || c == '_' || c == '$';

    private static bool IsHexDigit(char c) =>
        char.IsAsciiDigit(c) || c is (>= 'a' and <= 'f') or (>= 'A' and <= 'F');
}
