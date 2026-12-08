using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Alexander.Services.Database;

// The SQL the database understands - the usual core, case-insensitive:
//   SELECT [DISTINCT] <expressions | * | t.*> [AS name] [FROM table [alias]
//          [INNER | LEFT] JOIN table [alias] ON <condition> ...]
//          [WHERE ..] [GROUP BY ..] [HAVING ..] [ORDER BY .. [ASC|DESC]] [LIMIT n [OFFSET m]]
//   INSERT INTO t [(columns)] VALUES (...), (...)
//   UPDATE t SET column = expression, ... [WHERE ..]
//   DELETE FROM t [WHERE ..] [CASCADE | SET NULL]
//   CREATE TABLE t (column type [REQUIRED | NOT NULL] [UNIQUE] [REFERENCES table], ...)
//   DROP TABLE t [FORCE]      SHOW TABLES      DESCRIBE t
// Expressions: numbers, 'text', TRUE / FALSE / NULL, columns (name, table.name,
// alias.name; every table also has id), + - * / % and || , comparisons, AND / OR / NOT,
// [NOT] LIKE ('%' and '_'), [NOT] IN (...), [NOT] BETWEEN .. AND .., IS [NOT] NULL, and
// COUNT / SUM / AVG / MIN / MAX, UPPER, LOWER, LENGTH, TRIM, ABS, ROUND, FLOOR, CEIL,
// COALESCE, CONCAT, SUBSTR, YEAR, MONTH. Names that aren't plain words can be quoted:
// "name", `name` or [name].

public sealed class SqlResult {
	// "rows" (a SELECT, SHOW, DESCRIBE) or "change" (anything that changed the database).
	public string Kind { get; init; } = "rows";

	public List<string> Columns { get; } = [];
	public List<object?[]> Rows { get; } = [];

	// For a SELECT of a single table: where each row came from, so a result row can be opened.
	public List<(string Table, long Id)>? Sources { get; set; }

	public int Affected { get; set; }
	public string Message { get; set; } = "";

	// More rows matched than were returned.
	public bool Truncated { get; set; }

	// The database was changed (and needs saving).
	public bool Changed { get; set; }
}

internal enum Tk {
	Word,
	Quoted,
	Number,
	Text,
	Symbol,
	End
}

internal sealed record Token(Tk Kind, string Text, int Start, int End) {
	public bool IsWord(string word) => Kind == Tk.Word && Text.Equals(word, StringComparison.OrdinalIgnoreCase);

	public bool IsSymbol(string symbol) => Kind == Tk.Symbol && Text == symbol;
}

internal static class SqlLexer {
	private static readonly string[] TwoLetter = ["<=", ">=", "<>", "!=", "==", "||"];

	public static List<Token> Lex(string sql) {
		var tokens = new List<Token>();
		var i = 0;

		while (i < sql.Length) {
			var c = sql[i];

			if (char.IsWhiteSpace(c)) {
				i++;
				continue;
			}

			if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-') {
				while (i < sql.Length && sql[i] != '\n') {
					i++;
				}

				continue;
			}

			if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*') {
				var close = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
				i = close < 0 ? sql.Length : close + 2;
				continue;
			}

			var start = i;

			if (char.IsLetter(c) || c == '_') {
				while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_')) {
					i++;
				}

				tokens.Add(new Token(Tk.Word, sql[start..i], start, i));
			}
			else if (char.IsDigit(c) || (c == '.' && i + 1 < sql.Length && char.IsDigit(sql[i + 1]))) {
				while (i < sql.Length && char.IsDigit(sql[i])) {
					i++;
				}

				if (i < sql.Length && sql[i] == '.') {
					i++;

					while (i < sql.Length && char.IsDigit(sql[i])) {
						i++;
					}
				}

				if (i < sql.Length && (sql[i] is 'e' or 'E')) {
					var look = i + 1;

					if (look < sql.Length && (sql[look] is '+' or '-')) {
						look++;
					}

					if (look < sql.Length && char.IsDigit(sql[look])) {
						i = look;

						while (i < sql.Length && char.IsDigit(sql[i])) {
							i++;
						}
					}
				}

				tokens.Add(new Token(Tk.Number, sql[start..i], start, i));
			}
			else if (c == '\'') {
				var text = new StringBuilder();
				i++;

				while (true) {
					if (i >= sql.Length) {
						throw new DatabaseException($"The text starting at position {start + 1} never ends: add the closing '.");
					}

					if (sql[i] == '\'') {
						if (i + 1 < sql.Length && sql[i + 1] == '\'') {
							text.Append('\'');
							i += 2;
							continue;
						}

						i++;
						break;
					}

					text.Append(sql[i++]);
				}

				tokens.Add(new Token(Tk.Text, text.ToString(), start, i));
			}
			else if (c is '"' or '`' or '[') {
				var end = c == '[' ? ']' : c;
				var close = sql.IndexOf(end, i + 1);

				if (close < 0) {
					throw new DatabaseException($"The name starting at position {start + 1} never ends: add the closing {end}.");
				}

				tokens.Add(new Token(Tk.Quoted, sql[(i + 1)..close], start, close + 1));
				i = close + 1;
			}
			else {
				var two = i + 1 < sql.Length ? sql.Substring(i, 2) : "";

				if (TwoLetter.Contains(two)) {
					tokens.Add(new Token(Tk.Symbol, two == "==" ? "=" : two == "!=" ? "<>" : two, start, i + 2));
					i += 2;
				}
				else if ("(),.*+-/%=<>;".Contains(c)) {
					tokens.Add(new Token(Tk.Symbol, c.ToString(), start, i + 1));
					i++;
				}
				else {
					throw new DatabaseException($"Unexpected '{c}' at position {i + 1}.");
				}
			}
		}

		tokens.Add(new Token(Tk.End, "", sql.Length, sql.Length));
		return tokens;
	}
}

// --- the tree a statement is read into --------------------------------------------

internal abstract record Expr;

internal sealed record Lit(object? Value) : Expr;

internal sealed record Col(string? Table, string Name) : Expr;

internal sealed record Un(string Op, Expr Operand) : Expr;

internal sealed record Bin(string Op, Expr Left, Expr Right) : Expr;

internal sealed record Fn(string Name, IReadOnlyList<Expr> Args, bool Star, bool Distinct) : Expr;

internal sealed record InExpr(Expr Value, IReadOnlyList<Expr> Items, bool Not) : Expr;

internal sealed record BetweenExpr(Expr Value, Expr Low, Expr High, bool Not) : Expr;

internal sealed record IsNullExpr(Expr Value, bool Not) : Expr;

internal sealed record LikeExpr(Expr Value, Expr Pattern, bool Not) : Expr;

internal abstract record Statement;

internal sealed record SelectItem(Expr? Value, bool Star, string? StarTable, string Name);

internal sealed record TableRef(string Table, string Alias);

internal sealed record JoinRef(bool Left, TableRef Table, Expr On);

internal sealed record OrderItem(Expr Value, bool Desc);

internal sealed record SelectStmt(
	bool Distinct,
	IReadOnlyList<SelectItem> Items,
	TableRef? From,
	IReadOnlyList<JoinRef> Joins,
	Expr? Where,
	IReadOnlyList<Expr> GroupBy,
	Expr? Having,
	IReadOnlyList<OrderItem> Order,
	long? Limit,
	long Offset) : Statement;

internal sealed record InsertStmt(string Table, IReadOnlyList<string>? Columns, IReadOnlyList<IReadOnlyList<Expr>> Rows) : Statement;

internal sealed record UpdateStmt(string Table, IReadOnlyList<(string Column, Expr Value)> Sets, Expr? Where) : Statement;

internal sealed record DeleteStmt(string Table, Expr? Where, OnReferenced Mode) : Statement;

internal sealed record CreateStmt(string Table, IReadOnlyList<DbColumn> Columns) : Statement;

internal sealed record DropStmt(string Table, bool Force) : Statement;

internal sealed record ShowStmt : Statement;

internal sealed record DescribeStmt(string Table) : Statement;

// --- reading ------------------------------------------------------------------------

internal sealed class SqlParser {
	// Words that end a select item or a table name, so they're not taken for an alias.
	private static readonly HashSet<string> Clauses = new(StringComparer.OrdinalIgnoreCase) {
		"from", "where", "group", "order", "having", "limit", "offset", "join", "inner", "left", "right", "outer",
		"cross", "on", "set", "values", "union", "as", "and", "or", "not", "cascade", "force"
	};

	private readonly string sql;
	private readonly List<Token> tokens;
	private int position;

	public SqlParser(string sql) {
		this.sql = sql;
		tokens = SqlLexer.Lex(sql);
	}

	private Token Peek => tokens[position];

	private Token PeekAt(int ahead) => tokens[Math.Min(position + ahead, tokens.Count - 1)];

	private Token Take() {
		var token = tokens[position];

		if (token.Kind != Tk.End) {
			position++;
		}

		return token;
	}

	private DatabaseException Error(string expected) {
		var found = Peek.Kind == Tk.End ? "the end" : $"'{Peek.Text}' (position {Peek.Start + 1})";
		return new DatabaseException($"Expected {expected}, found {found}.");
	}

	private bool Accept(string word) {
		if (Peek.IsWord(word)) {
			position++;
			return true;
		}

		return false;
	}

	private bool AcceptSymbol(string symbol) {
		if (Peek.IsSymbol(symbol)) {
			position++;
			return true;
		}

		return false;
	}

	private void Expect(string word) {
		if (!Accept(word)) {
			throw Error(word.ToUpperInvariant());
		}
	}

	private void ExpectSymbol(string symbol) {
		if (!AcceptSymbol(symbol)) {
			throw Error($"'{symbol}'");
		}
	}

	private string Name(string what) {
		if (Peek.Kind is Tk.Word or Tk.Quoted) {
			return Take().Text;
		}

		throw Error(what);
	}

	public Statement Parse() {
		Statement statement;

		if (Accept("select")) {
			statement = ParseSelect();
		}
		else if (Accept("insert")) {
			statement = ParseInsert();
		}
		else if (Accept("update")) {
			statement = ParseUpdate();
		}
		else if (Accept("delete")) {
			statement = ParseDelete();
		}
		else if (Accept("create")) {
			statement = ParseCreate();
		}
		else if (Accept("drop")) {
			Expect("table");
			var table = Name("a table name");
			statement = new DropStmt(table, Accept("force"));
		}
		else if (Accept("show")) {
			if (!Accept("tables")) {
				throw Error("TABLES");
			}

			statement = new ShowStmt();
		}
		else if (Accept("describe") || Accept("desc")) {
			statement = new DescribeStmt(Name("a table name"));
		}
		else {
			throw new DatabaseException(
				"Start with SELECT, INSERT, UPDATE, DELETE, CREATE TABLE, DROP TABLE, SHOW TABLES or DESCRIBE <table>.");
		}

		AcceptSymbol(";");

		if (Peek.Kind != Tk.End) {
			throw new DatabaseException($"Unexpected '{Peek.Text}' at position {Peek.Start + 1}.");
		}

		return statement;
	}

	private SelectStmt ParseSelect() {
		var distinct = Accept("distinct");
		var items = new List<SelectItem>();

		do {
			if (AcceptSymbol("*")) {
				items.Add(new SelectItem(null, true, null, "*"));
				continue;
			}

			if (Peek.Kind is Tk.Word or Tk.Quoted && PeekAt(1).IsSymbol(".") && PeekAt(2).IsSymbol("*")) {
				var table = Take().Text;
				position += 2;
				items.Add(new SelectItem(null, true, table, table + ".*"));
				continue;
			}

			var first = Peek;
			var value = ParseExpression();
			var text = sql[first.Start..tokens[position - 1].End];
			var name = text;

			if (Accept("as")) {
				name = Name("a name for the column");
			}
			else if (Peek.Kind is Tk.Word or Tk.Quoted && !(Peek.Kind == Tk.Word && Clauses.Contains(Peek.Text))) {
				name = Take().Text;
			}
			else if (value is Col column) {
				name = column.Name;
			}

			items.Add(new SelectItem(value, false, null, name));
		}
		while (AcceptSymbol(","));

		TableRef? from = null;
		var joins = new List<JoinRef>();

		if (Accept("from")) {
			from = ParseTableRef();

			while (true) {
				var left = false;

				if (Accept("left")) {
					Accept("outer");
					left = true;
				}
				else if (!Accept("inner") && !Peek.IsWord("join")) {
					break;
				}

				Expect("join");
				var joined = ParseTableRef();
				Expect("on");
				joins.Add(new JoinRef(left, joined, ParseExpression()));
			}
		}

		var where = Accept("where") ? ParseExpression() : null;
		var groupBy = new List<Expr>();

		if (Accept("group")) {
			Expect("by");

			do {
				groupBy.Add(ParseExpression());
			}
			while (AcceptSymbol(","));
		}

		var having = Accept("having") ? ParseExpression() : null;
		var order = new List<OrderItem>();

		if (Accept("order")) {
			Expect("by");

			do {
				var value = ParseExpression();
				var desc = Accept("desc");

				if (!desc) {
					Accept("asc");
				}

				order.Add(new OrderItem(value, desc));
			}
			while (AcceptSymbol(","));
		}

		long? limit = null;
		long offset = 0;

		if (Accept("limit")) {
			limit = ParseCount("a number after LIMIT");

			if (Accept("offset")) {
				offset = ParseCount("a number after OFFSET");
			}
		}
		else if (Accept("offset")) {
			offset = ParseCount("a number after OFFSET");
		}

		return new SelectStmt(distinct, items, from, joins, where, groupBy, having, order, limit, offset);
	}

	private long ParseCount(string expected) {
		if (Peek.Kind == Tk.Number && long.TryParse(Peek.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var count)) {
			position++;
			return count;
		}

		throw Error(expected);
	}

	private TableRef ParseTableRef() {
		var table = Name("a table name");
		var alias = table;

		if (Accept("as")) {
			alias = Name("an alias");
		}
		else if (Peek.Kind is Tk.Word or Tk.Quoted && !(Peek.Kind == Tk.Word && Clauses.Contains(Peek.Text))) {
			alias = Take().Text;
		}

		return new TableRef(table, alias);
	}

	private InsertStmt ParseInsert() {
		Expect("into");
		var table = Name("a table name");
		List<string>? columns = null;

		if (AcceptSymbol("(")) {
			columns = [];

			do {
				columns.Add(Name("a column name"));
			}
			while (AcceptSymbol(","));

			ExpectSymbol(")");
		}

		Expect("values");
		var rows = new List<IReadOnlyList<Expr>>();

		do {
			ExpectSymbol("(");
			var values = new List<Expr>();

			do {
				values.Add(ParseExpression());
			}
			while (AcceptSymbol(","));

			ExpectSymbol(")");
			rows.Add(values);
		}
		while (AcceptSymbol(","));

		return new InsertStmt(table, columns, rows);
	}

	private UpdateStmt ParseUpdate() {
		var table = Name("a table name");
		Expect("set");
		var sets = new List<(string, Expr)>();

		do {
			var column = Name("a column name");
			ExpectSymbol("=");
			sets.Add((column, ParseExpression()));
		}
		while (AcceptSymbol(","));

		return new UpdateStmt(table, sets, Accept("where") ? ParseExpression() : null);
	}

	private DeleteStmt ParseDelete() {
		Expect("from");
		var table = Name("a table name");
		var where = Accept("where") ? ParseExpression() : null;
		var mode = OnReferenced.Restrict;

		if (Accept("cascade")) {
			mode = OnReferenced.Cascade;
		}
		else if (Accept("set")) {
			Expect("null");
			mode = OnReferenced.Clear;
		}

		return new DeleteStmt(table, where, mode);
	}

	private CreateStmt ParseCreate() {
		Expect("table");
		var table = Name("a table name");
		ExpectSymbol("(");
		var columns = new List<DbColumn>();

		do {
			var name = Name("a column name");
			var type = DbValue.ParseType(Name("a column type"));
			var column = new DbColumn { Name = name, Type = type };

			// (n) or (n, m) after a type name, as in varchar(40) / decimal(10, 2), is ignored.
			if (AcceptSymbol("(")) {
				while (!AcceptSymbol(")")) {
					if (Take().Kind == Tk.End) {
						throw Error("')'");
					}
				}
			}

			while (true) {
				if (Accept("required")) {
					column.Required = true;
				}
				else if (Peek.IsWord("not") && PeekAt(1).IsWord("null")) {
					position += 2;
					column.Required = true;
				}
				else if (Accept("unique")) {
					column.Unique = true;
				}
				else if (Peek.IsWord("primary") && PeekAt(1).IsWord("key")) {
					position += 2;
				}
				else if (Accept("references")) {
					column.References = Name("a table name");

					if (AcceptSymbol("(")) {
						Name("a column name");
						ExpectSymbol(")");
					}
				}
				else {
					break;
				}
			}

			// Every table has its own id: a column called id is that.
			if (!name.Equals("id", StringComparison.OrdinalIgnoreCase)) {
				columns.Add(column);
			}
		}
		while (AcceptSymbol(","));

		ExpectSymbol(")");
		return new CreateStmt(table, columns);
	}

	// --- expressions, loosest to tightest ----------------------------------------------

	private Expr ParseExpression() => ParseOr();

	private Expr ParseOr() {
		var left = ParseAnd();

		while (Accept("or")) {
			left = new Bin("or", left, ParseAnd());
		}

		return left;
	}

	private Expr ParseAnd() {
		var left = ParseNot();

		while (Accept("and")) {
			left = new Bin("and", left, ParseNot());
		}

		return left;
	}

	private Expr ParseNot() {
		return Accept("not") ? new Un("not", ParseNot()) : ParseComparison();
	}

	private Expr ParseComparison() {
		var left = ParseAdditive();

		while (true) {
			if (Peek.Kind == Tk.Symbol && Peek.Text is "=" or "<>" or "<" or ">" or "<=" or ">=") {
				var op = Take().Text;
				left = new Bin(op, left, ParseAdditive());
				continue;
			}

			if (Accept("is")) {
				var not = Accept("not");
				Expect("null");
				left = new IsNullExpr(left, not);
				continue;
			}

			var negated = Peek.IsWord("not") && (PeekAt(1).IsWord("like") || PeekAt(1).IsWord("in") || PeekAt(1).IsWord("between"));

			if (negated) {
				position++;
			}

			if (Accept("like")) {
				left = new LikeExpr(left, ParseAdditive(), negated);
			}
			else if (Accept("in")) {
				ExpectSymbol("(");
				var items = new List<Expr>();

				do {
					items.Add(ParseExpression());
				}
				while (AcceptSymbol(","));

				ExpectSymbol(")");
				left = new InExpr(left, items, negated);
			}
			else if (Accept("between")) {
				var low = ParseAdditive();
				Expect("and");
				left = new BetweenExpr(left, low, ParseAdditive(), negated);
			}
			else {
				return left;
			}
		}
	}

	private Expr ParseAdditive() {
		var left = ParseMultiplicative();

		while (Peek.Kind == Tk.Symbol && Peek.Text is "+" or "-" or "||") {
			var op = Take().Text;
			left = new Bin(op, left, ParseMultiplicative());
		}

		return left;
	}

	private Expr ParseMultiplicative() {
		var left = ParseUnary();

		while (Peek.Kind == Tk.Symbol && Peek.Text is "*" or "/" or "%") {
			var op = Take().Text;
			left = new Bin(op, left, ParseUnary());
		}

		return left;
	}

	private Expr ParseUnary() {
		if (AcceptSymbol("-")) {
			return new Un("neg", ParseUnary());
		}

		AcceptSymbol("+");
		return ParsePrimary();
	}

	private Expr ParsePrimary() {
		var token = Peek;

		switch (token.Kind) {
			case Tk.Number:
				position++;

				if (long.TryParse(token.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var whole)) {
					return new Lit(whole);
				}

				return new Lit(double.Parse(token.Text, NumberStyles.Float, CultureInfo.InvariantCulture));

			case Tk.Text:
				position++;
				return new Lit(token.Text);

			case Tk.Symbol when token.Text == "(":
				position++;
				var inner = ParseExpression();
				ExpectSymbol(")");
				return inner;

			case Tk.Word when token.IsWord("null"):
				position++;
				return new Lit(null);

			case Tk.Word when token.IsWord("true"):
				position++;
				return new Lit(true);

			case Tk.Word when token.IsWord("false"):
				position++;
				return new Lit(false);

			case Tk.Word when PeekAt(1).IsSymbol("("):
				position += 2;
				var distinct = Accept("distinct");
				var args = new List<Expr>();
				var star = false;

				if (AcceptSymbol("*")) {
					star = true;
				}
				else if (!Peek.IsSymbol(")")) {
					do {
						args.Add(ParseExpression());
					}
					while (AcceptSymbol(","));
				}

				ExpectSymbol(")");
				return new Fn(token.Text.ToLowerInvariant(), args, star, distinct);

			case Tk.Word or Tk.Quoted:
				// A clause word where a value should be is a mistake in the statement ("SELECT FROM t"); a
				// column that has such a name has to be quoted.
				if (token.Kind == Tk.Word && Clauses.Contains(token.Text) && !PeekAt(1).IsSymbol(".")) {
					throw Error("a value or a column name");
				}

				position++;

				if (AcceptSymbol(".")) {
					return new Col(token.Text, Name("a column name"));
				}

				return new Col(null, token.Text);
		}

		throw Error("a value or a column name");
	}
}

// --- running ------------------------------------------------------------------------

public static class DbSql {
	// Whether the statement changes the database (so the caller takes the write path).
	public static bool IsWrite(string sql) {
		var first = SqlLexer.Lex(sql).FirstOrDefault();
		return first is not null && first.Kind == Tk.Word && first.Text.ToLowerInvariant() is "insert" or "update" or "delete" or "create" or "drop";
	}

	public static SqlResult Run(DbDatabase db, string sql, int maxRows = 5000) {
		if (string.IsNullOrWhiteSpace(sql)) {
			throw new DatabaseException("Type a statement, e.g. SELECT * FROM Customers.");
		}

		return new SqlRunner(db, maxRows).Run(new SqlParser(sql).Parse());
	}
}

internal sealed class SqlRunner(DbDatabase db, int maxRows) {
	private static readonly HashSet<string> Aggregates = ["count", "sum", "avg", "min", "max"];

	private sealed record Source(string Alias, DbTable Table);

	private sealed class Scope {
		public readonly List<Source> Sources = [];
		private readonly Dictionary<Col, (int Index, string Column)> resolved = [];

		public void Add(DbTable table, string alias) {
			if (Sources.Any(source => source.Alias.Equals(alias, StringComparison.OrdinalIgnoreCase))) {
				throw new DatabaseException($"'{alias}' is used twice in FROM: give one of them another name (an alias).");
			}

			Sources.Add(new Source(alias, table));
		}

		public (int Index, string Column) Resolve(Col reference) {
			if (resolved.TryGetValue(reference, out var known)) {
				return known;
			}

			(int, string) found;

			if (reference.Table is not null) {
				var index = Sources.FindIndex(source => source.Alias.Equals(reference.Table, StringComparison.OrdinalIgnoreCase));

				if (index < 0) {
					index = Sources.FindIndex(source => source.Table.Name.Equals(reference.Table, StringComparison.OrdinalIgnoreCase));
				}

				if (index < 0) {
					throw new DatabaseException($"'{reference.Table}' isn't a table in this query's FROM (it has: {string.Join(", ", Sources.Select(source => source.Alias))}).");
				}

				found = (index, Canonical(Sources[index].Table, reference.Name));
			}
			else {
				var matches = new List<(int, string)>();

				for (var i = 0; i < Sources.Count; i++) {
					if (reference.Name.Equals("id", StringComparison.OrdinalIgnoreCase)) {
						matches.Add((i, "id"));
					}
					else if (Sources[i].Table.Column(reference.Name) is { } column) {
						matches.Add((i, column.Name));
					}
				}

				if (matches.Count == 0) {
					throw new DatabaseException(Sources.Count == 0
						? $"No column '{reference.Name}': there's no FROM table here."
						: $"No column '{reference.Name}' in {string.Join(", ", Sources.Select(source => source.Table.Name))}.");
				}

				if (matches.Count > 1) {
					throw new DatabaseException($"'{reference.Name}' is in more than one table here: write {Sources[matches[0].Item1].Alias}.{reference.Name} (or another table's name in front).");
				}

				found = matches[0];
			}

			resolved[reference] = found;
			return found;
		}

		private static string Canonical(DbTable table, string name) {
			return name.Equals("id", StringComparison.OrdinalIgnoreCase) ? "id" : table.RequireColumn(name).Name;
		}
	}

	private Scope scope = new();

	public SqlResult Run(Statement statement) {
		return statement switch {
			SelectStmt select => Select(select),
			InsertStmt insert => Insert(insert),
			UpdateStmt update => Update(update),
			DeleteStmt delete => Delete(delete),
			CreateStmt create => Create(create),
			DropStmt drop => Drop(drop),
			ShowStmt => Show(),
			DescribeStmt describe => Describe(describe),
			_ => throw new DatabaseException("That statement isn't supported.")
		};
	}

	// --- statements that change things ---------------------------------------------------

	private SqlResult Create(CreateStmt create) {
		DbEngine.CreateTable(db, create.Table, create.Columns);
		return new SqlResult { Kind = "change", Changed = true, Message = $"Created table {create.Table} ({create.Columns.Count} columns, plus its id)." };
	}

	private SqlResult Drop(DropStmt drop) {
		var table = db.RequireTable(drop.Table);
		var rows = table.Rows.Count;
		DbEngine.DropTable(db, drop.Table, drop.Force);
		return new SqlResult { Kind = "change", Changed = true, Affected = rows, Message = $"Dropped table {table.Name} and its {rows} row(s)." };
	}

	private SqlResult Insert(InsertStmt insert) {
		var table = db.RequireTable(insert.Table);
		var names = insert.Columns ?? [.. table.Columns.Select(column => column.Name)];
		var ids = new List<long>();

		foreach (var valueRow in insert.Rows) {
			if (valueRow.Count != names.Count) {
				throw new DatabaseException($"Row {ids.Count + 1} of VALUES has {valueRow.Count} value(s), but {names.Count} column(s) were named.");
			}

			var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

			for (var i = 0; i < names.Count; i++) {
				if (!values.TryAdd(names[i], Eval(valueRow[i], null, null))) {
					throw new DatabaseException($"Column '{names[i]}' is given twice.");
				}
			}

			ids.Add(DbEngine.AddRow(db, table.Name, values).Id);
		}

		var range = ids.Count == 1 ? $"id {ids[0]}" : $"ids {ids[0]} to {ids[^1]}";
		return new SqlResult { Kind = "change", Changed = true, Affected = ids.Count, Message = $"Inserted {ids.Count} row(s) into {table.Name} ({range})." };
	}

	private SqlResult Update(UpdateStmt update) {
		var table = db.RequireTable(update.Table);
		scope.Add(table, table.Name);
		var matched = Matching(table, update.Where);

		foreach (var row in matched) {
			var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

			foreach (var (column, value) in update.Sets) {
				values[column] = Eval(value, [row], null);
			}

			DbEngine.UpdateRow(db, table.Name, row.Id, values);
		}

		return new SqlResult { Kind = "change", Changed = matched.Count > 0, Affected = matched.Count, Message = $"Updated {matched.Count} row(s) in {table.Name}." };
	}

	private SqlResult Delete(DeleteStmt delete) {
		var table = db.RequireTable(delete.Table);
		scope.Add(table, table.Name);
		var matched = Matching(table, delete.Where);
		var (deleted, cleared) = DbEngine.DeleteRows(db, table.Name, matched.Select(row => row.Id), delete.Mode);
		var note = cleared > 0 ? $" ({cleared} pointing value(s) emptied)" : "";
		return new SqlResult { Kind = "change", Changed = deleted > 0, Affected = deleted, Message = $"Deleted {deleted} row(s) from {table.Name}{note}." };
	}

	private List<DbRow> Matching(DbTable table, Expr? where) {
		return where is null
			? [.. table.Rows]
			: [.. table.Rows.Where(row => Eval(where, [row], null) is true)];
	}

	// --- statements that show things -------------------------------------------------------

	private SqlResult Show() {
		var result = new SqlResult();
		result.Columns.AddRange(["table", "rows", "columns", "references"]);

		foreach (var table in db.Tables) {
			var references = table.Columns.Where(column => column.References is not null).Select(column => $"{column.Name} -> {column.References}");
			result.Rows.Add([table.Name, (long)table.Rows.Count, (long)table.Columns.Count, string.Join(", ", references)]);
		}

		result.Message = $"{db.Tables.Count} table(s).";
		return result;
	}

	private SqlResult Describe(DescribeStmt describe) {
		var table = db.RequireTable(describe.Table);
		var result = new SqlResult();
		result.Columns.AddRange(["column", "type", "required", "unique", "references"]);
		result.Rows.Add(["id", "integer", true, true, null]);

		foreach (var column in table.Columns) {
			result.Rows.Add([column.Name, DbValue.TypeName(column.Type), column.Required, column.Unique, column.References]);
		}

		result.Message = $"{table.Name}: {table.Rows.Count} row(s).";
		return result;
	}

	// --- SELECT -----------------------------------------------------------------------------

	private sealed class Out(object?[] values, DbRow?[]? row, List<DbRow?[]>? group) {
		public readonly object?[] Values = values;
		public readonly DbRow?[]? Row = row;
		public readonly List<DbRow?[]>? Group = group;
	}

	private SqlResult Select(SelectStmt select) {
		scope = new Scope();
		List<DbRow?[]> rows;

		if (select.From is null) {
			rows = [[]];
		}
		else {
			var first = db.RequireTable(select.From.Table);
			scope.Add(first, select.From.Alias);
			rows = [.. first.Rows.Select(row => new DbRow?[] { row })];

			foreach (var join in select.Joins) {
				var table = db.RequireTable(join.Table.Table);
				scope.Add(table, join.Table.Alias);
				rows = Join(rows, table, join);
			}
		}

		if (select.Where is not null) {
			if (HasAggregate(select.Where)) {
				throw new DatabaseException("COUNT, SUM and the like can't be used in WHERE (it picks rows before they're counted): use HAVING.");
			}

			rows = [.. rows.Where(row => Eval(select.Where, row, null) is true)];
		}

		// What the columns are: * and t.* become the table's columns.
		var columns = new List<(string Name, Expr Value)>();

		foreach (var item in select.Items) {
			if (!item.Star) {
				columns.Add((item.Name, item.Value!));
				continue;
			}

			var wanted = scope.Sources.Where(source => item.StarTable is null
				|| source.Alias.Equals(item.StarTable, StringComparison.OrdinalIgnoreCase)
				|| source.Table.Name.Equals(item.StarTable, StringComparison.OrdinalIgnoreCase)).ToList();

			if (wanted.Count == 0) {
				throw new DatabaseException(item.StarTable is null ? "SELECT * needs a FROM table." : $"'{item.StarTable}' isn't a table in this query's FROM.");
			}

			foreach (var source in wanted) {
				columns.Add((wanted.Count > 1 ? $"{source.Alias}.id" : "id", new Col(source.Alias, "id")));

				foreach (var column in source.Table.Columns) {
					columns.Add((wanted.Count > 1 ? $"{source.Alias}.{column.Name}" : column.Name, new Col(source.Alias, column.Name)));
				}
			}
		}

		var aggregating = select.GroupBy.Count > 0 || columns.Any(column => HasAggregate(column.Value)) || (select.Having is not null && HasAggregate(select.Having));
		var produced = new List<Out>();

		if (aggregating) {
			var keys = select.GroupBy.Select(key => key is Lit { Value: long n } && n >= 1 && n <= columns.Count ? columns[(int)n - 1].Value : key).ToList();
			var groups = new Dictionary<string, List<DbRow?[]>>();
			var order = new List<List<DbRow?[]>>();

			foreach (var row in rows) {
				var key = string.Join('\u001f', keys.Select(expression => KeyOf(Eval(expression, row, null))));

				if (!groups.TryGetValue(key, out var members)) {
					groups[key] = members = [];
					order.Add(members);
				}

				members.Add(row);
			}

			// Counting with no GROUP BY gives one row even when nothing matched.
			if (select.GroupBy.Count == 0 && order.Count == 0) {
				order.Add([]);
			}

			foreach (var members in order) {
				var anchor = members.FirstOrDefault();

				if (select.Having is not null && Eval(select.Having, anchor, members) is not true) {
					continue;
				}

				produced.Add(new Out([.. columns.Select(column => Eval(column.Value, anchor, members))], anchor, members));
			}
		}
		else {
			foreach (var row in rows) {
				produced.Add(new Out([.. columns.Select(column => Eval(column.Value, row, null))], row, null));
			}
		}

		if (select.Distinct) {
			var seen = new HashSet<string>();
			produced = [.. produced.Where(output => seen.Add(string.Join('\u001f', output.Values.Select(KeyOf))))];
		}

		if (select.Order.Count > 0) {
			var keys = produced.Select(output => select.Order.Select(item => OrderKey(item.Value, output, columns)).ToArray()).ToList();
			var indexes = Enumerable.Range(0, produced.Count).ToList();

			indexes.Sort((a, b) => {
				for (var i = 0; i < select.Order.Count; i++) {
					var compared = DbValue.Compare(keys[a][i], keys[b][i]);

					if (compared != 0) {
						return select.Order[i].Desc ? -compared : compared;
					}
				}

				return a.CompareTo(b);
			});

			produced = [.. indexes.Select(index => produced[index])];
		}

		var skipped = produced.Skip((int)Math.Min(select.Offset, int.MaxValue)).ToList();
		var limit = (int)Math.Min(select.Limit ?? maxRows, maxRows);

		var result = new SqlResult { Truncated = skipped.Count > limit };
		result.Columns.AddRange(columns.Select(column => column.Name));
		result.Message = "";

		foreach (var output in skipped.Take(limit)) {
			result.Rows.Add(output.Values);
		}

		if (!aggregating && !select.Distinct && scope.Sources.Count == 1) {
			var table = scope.Sources[0].Table.Name;
			result.Sources = [.. skipped.Take(limit).Select(output => (table, output.Row![0]!.Id))];
		}

		result.Message = result.Truncated
			? $"{result.Rows.Count} row(s) shown ({skipped.Count} matched)."
			: $"{result.Rows.Count} row(s).";

		return result;
	}

	// What ORDER BY sorts one output row by: a column's position (ORDER BY 2), a
	// name given in the select list (an alias), else the expression itself.
	private object? OrderKey(Expr value, Out output, List<(string Name, Expr Value)> columns) {
		if (value is Lit { Value: long n } && n >= 1 && n <= columns.Count) {
			return output.Values[(int)n - 1];
		}

		if (value is Col { Table: null } named) {
			var index = columns.FindIndex(column => column.Name.Equals(named.Name, StringComparison.OrdinalIgnoreCase));

			if (index >= 0) {
				return output.Values[index];
			}
		}

		return Eval(value, output.Row, output.Group);
	}

	private List<DbRow?[]> Join(List<DbRow?[]> left, DbTable table, JoinRef join) {
		var width = scope.Sources.Count;
		var newIndex = width - 1;
		var joined = new List<DbRow?[]>();

		// An equality between a column of the new table and one before it is matched by a lookup.
		if (join.On is Bin { Op: "=", Left: Col a, Right: Col b }) {
			var (ai, aname) = scope.Resolve(a);
			var (bi, bname) = scope.Resolve(b);

			if ((ai == newIndex) != (bi == newIndex) && Math.Max(ai, bi) == newIndex) {
				var (newName, oldIndex, oldName) = ai == newIndex ? (aname, bi, bname) : (bname, ai, aname);
				var lookup = new Dictionary<string, List<DbRow>>();

				foreach (var row in table.Rows) {
					if (JoinKey(row.Get(newName)) is { } key) {
						if (!lookup.TryGetValue(key, out var bucket)) {
							lookup[key] = bucket = [];
						}

						bucket.Add(row);
					}
				}

				foreach (var row in left) {
					var key = JoinKey(row[oldIndex]?.Get(oldName));
					var found = key is not null && lookup.TryGetValue(key, out var bucket) ? bucket : null;

					if (found is null) {
						if (join.Left) {
							joined.Add(Extend(row, width, null));
						}

						continue;
					}

					joined.AddRange(found.Select(match => Extend(row, width, match)));
				}

				return joined;
			}
		}

		foreach (var row in left) {
			var any = false;

			foreach (var candidate in table.Rows) {
				var combined = Extend(row, width, candidate);

				if (Eval(join.On, combined, null) is true) {
					joined.Add(combined);
					any = true;
				}
			}

			if (!any && join.Left) {
				joined.Add(Extend(row, width, null));
			}
		}

		return joined;
	}

	private static DbRow?[] Extend(DbRow?[] row, int width, DbRow? added) {
		var extended = new DbRow?[width];
		Array.Copy(row, extended, row.Length);
		extended[width - 1] = added;
		return extended;
	}

	private static string? JoinKey(object? value) {
		return value switch {
			null => null,
			long or double or int => "n" + DbValue.ToDouble(value).ToString("R", CultureInfo.InvariantCulture),
			_ => "s" + DbValue.Format(value).ToLowerInvariant()
		};
	}

	private static string KeyOf(object? value) => value is null ? "\u0000" : JoinKey(value)!;

	// --- evaluating an expression ----------------------------------------------------------
	// row: the tables' rows for this result row (null where a LEFT JOIN found nothing);
	// group: the rows an aggregate runs over (null outside a grouped query).

	private object? Eval(Expr expression, DbRow?[]? row, List<DbRow?[]>? group) {
		switch (expression) {
			case Lit literal:
				return literal.Value;

			case Col reference: {
				var (index, column) = scope.Resolve(reference);
				var at = row ?? group?.FirstOrDefault();
				return at is null || index >= at.Length ? null : at[index]?.Get(column);
			}

			case Un { Op: "not" } negation: {
				var value = Eval(negation.Operand, row, group);
				return value is null ? null : !Truth(value);
			}

			case Un negate: {
				var value = Eval(negate.Operand, row, group);

				if (value is null) {
					return null;
				}

				if (value is long whole) {
					return -whole;
				}

				if (value is double number) {
					return -number;
				}

				throw new DatabaseException($"Can't negate '{DbValue.Format(value)}': it isn't a number.");
			}

			case Bin { Op: "and" } both: {
				var left = Eval(both.Left, row, group);

				if (left is not null && !Truth(left)) {
					return false;
				}

				var right = Eval(both.Right, row, group);

				if (right is not null && !Truth(right)) {
					return false;
				}

				return left is null || right is null ? null : true;
			}

			case Bin { Op: "or" } either: {
				var left = Eval(either.Left, row, group);

				if (left is not null && Truth(left)) {
					return true;
				}

				var right = Eval(either.Right, row, group);

				if (right is not null && Truth(right)) {
					return true;
				}

				return left is null || right is null ? null : false;
			}

			case Bin binary:
				return Binary(binary.Op, Eval(binary.Left, row, group), Eval(binary.Right, row, group));

			case IsNullExpr isNull:
				return (Eval(isNull.Value, row, group) is null) != isNull.Not;

			case LikeExpr like: {
				var value = Eval(like.Value, row, group);
				var pattern = Eval(like.Pattern, row, group);

				if (value is null || pattern is null) {
					return null;
				}

				return LikeRegex(DbValue.Format(pattern)).IsMatch(DbValue.Format(value)) != like.Not;
			}

			case InExpr list: {
				var value = Eval(list.Value, row, group);

				if (value is null) {
					return null;
				}

				var found = list.Items.Any(item => Cmp(value, Eval(item, row, group)) == 0);
				return found != list.Not;
			}

			case BetweenExpr between: {
				var value = Eval(between.Value, row, group);
				var low = Cmp(value, Eval(between.Low, row, group));
				var high = Cmp(value, Eval(between.High, row, group));

				if (low is null || high is null) {
					return null;
				}

				return (low >= 0 && high <= 0) != between.Not;
			}

			case Fn function:
				return Aggregates.Contains(function.Name)
					? Aggregate(function, group ?? throw new DatabaseException($"{function.Name.ToUpperInvariant()}(...) can only be used in the SELECT list, HAVING and ORDER BY."))
					: Scalar(function, [.. function.Args.Select(arg => Eval(arg, row, group))]);
		}

		throw new DatabaseException("That expression isn't supported.");
	}

	private static bool Truth(object? value) {
		return value switch {
			bool flag => flag,
			long whole => whole != 0,
			double number => number != 0,
			string text => text.Length > 0,
			_ => false
		};
	}

	private static int? Cmp(object? left, object? right) {
		if (left is null || right is null) {
			return null;
		}

		if (DbValue.IsNumber(left) && right is string rightText && double.TryParse(rightText, NumberStyles.Float, CultureInfo.InvariantCulture, out var rightNumber)) {
			return DbValue.ToDouble(left).CompareTo(rightNumber);
		}

		if (DbValue.IsNumber(right) && left is string leftText && double.TryParse(leftText, NumberStyles.Float, CultureInfo.InvariantCulture, out var leftNumber)) {
			return leftNumber.CompareTo(DbValue.ToDouble(right));
		}

		return DbValue.Compare(left, right);
	}

	private static object? Binary(string op, object? left, object? right) {
		switch (op) {
			case "=":
				return Cmp(left, right) is { } equal ? equal == 0 : null;

			case "<>":
				return Cmp(left, right) is { } different ? different != 0 : null;

			case "<":
				return Cmp(left, right) is { } less ? less < 0 : null;

			case ">":
				return Cmp(left, right) is { } more ? more > 0 : null;

			case "<=":
				return Cmp(left, right) is { } atMost ? atMost <= 0 : null;

			case ">=":
				return Cmp(left, right) is { } atLeast ? atLeast >= 0 : null;

			case "||":
				return left is null || right is null ? null : DbValue.Format(left) + DbValue.Format(right);
		}

		if (left is null || right is null) {
			return null;
		}

		if (op == "+" && (left is string || right is string)) {
			return DbValue.Format(left) + DbValue.Format(right);
		}

		if (!DbValue.IsNumber(left) || !DbValue.IsNumber(right)) {
			throw new DatabaseException($"Can't do '{DbValue.Format(left)} {op} {DbValue.Format(right)}': both sides have to be numbers.");
		}

		if (left is long a && right is long b) {
			switch (op) {
				case "+":
					return a + b;

				case "-":
					return a - b;

				case "*":
					return a * b;

				case "%":
					return b == 0 ? null : a % b;

				case "/":
					if (b == 0) {
						return null;
					}

					if (a % b == 0) {
						return a / b;
					}

					return (double)a / b;
			}
		}

		double x = DbValue.ToDouble(left), y = DbValue.ToDouble(right);

		switch (op) {
			case "+":
				return x + y;

			case "-":
				return x - y;

			case "*":
				return x * y;

			case "/":
				return y == 0 ? null : x / y;

			case "%":
				return y == 0 ? null : x % y;
		}

		throw new DatabaseException($"Unknown operator {op}.");
	}

	private static readonly Dictionary<string, Regex> LikeCache = [];

	private static Regex LikeRegex(string pattern) {
		lock (LikeCache) {
			if (!LikeCache.TryGetValue(pattern, out var regex)) {
				var text = new StringBuilder("^");

				foreach (var letter in pattern) {
					text.Append(letter switch {
						'%' => ".*",
						'_' => ".",
						_ => Regex.Escape(letter.ToString())
					});
				}

				text.Append('$');
				regex = new Regex(text.ToString(), RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

				if (LikeCache.Count > 200) {
					LikeCache.Clear();
				}

				LikeCache[pattern] = regex;
			}

			return regex;
		}
	}

	private static bool HasAggregate(Expr expression) {
		return expression switch {
			Fn function => Aggregates.Contains(function.Name) || function.Args.Any(HasAggregate),
			Un unary => HasAggregate(unary.Operand),
			Bin binary => HasAggregate(binary.Left) || HasAggregate(binary.Right),
			InExpr list => HasAggregate(list.Value) || list.Items.Any(HasAggregate),
			BetweenExpr between => HasAggregate(between.Value) || HasAggregate(between.Low) || HasAggregate(between.High),
			IsNullExpr isNull => HasAggregate(isNull.Value),
			LikeExpr like => HasAggregate(like.Value) || HasAggregate(like.Pattern),
			_ => false
		};
	}

	private object? Aggregate(Fn function, List<DbRow?[]> group) {
		if (function.Star) {
			if (function.Name != "count") {
				throw new DatabaseException($"{function.Name.ToUpperInvariant()}(*) isn't a thing: name a column.");
			}

			return (long)group.Count;
		}

		if (function.Args.Count != 1) {
			throw new DatabaseException($"{function.Name.ToUpperInvariant()} takes one column or expression.");
		}

		var values = group.Select(row => Eval(function.Args[0], row, null)).Where(value => value is not null).ToList();

		if (function.Distinct) {
			var seen = new HashSet<string>();
			values = [.. values.Where(value => seen.Add(KeyOf(value)))];
		}

		switch (function.Name) {
			case "count":
				return (long)values.Count;

			case "min":
				return values.Count == 0 ? null : values.Aggregate((best, next) => DbValue.Compare(next, best) < 0 ? next : best);

			case "max":
				return values.Count == 0 ? null : values.Aggregate((best, next) => DbValue.Compare(next, best) > 0 ? next : best);
		}

		if (values.Count == 0) {
			return null;
		}

		if (values.Any(value => !DbValue.IsNumber(value))) {
			throw new DatabaseException($"{function.Name.ToUpperInvariant()} needs numbers, and '{DbValue.Format(values.First(value => !DbValue.IsNumber(value)))}' isn't one.");
		}

		if (function.Name == "sum") {
			if (values.All(value => value is long)) {
				return values.Sum(value => (long)value!);
			}

			return values.Sum(DbValue.ToDouble);
		}

		return values.Average(DbValue.ToDouble);
	}

	private static object? Scalar(Fn function, object?[] args) {
		void Count(int wanted) {
			if (args.Length != wanted) {
				throw new DatabaseException($"{function.Name.ToUpperInvariant()} takes {wanted} value(s).");
			}
		}

		switch (function.Name) {
			case "coalesce" or "ifnull":
				return args.FirstOrDefault(arg => arg is not null);

			case "concat":
				return string.Concat(args.Select(DbValue.Format));

			case "upper":
				Count(1);
				return args[0] is null ? null : DbValue.Format(args[0]).ToUpperInvariant();

			case "lower":
				Count(1);
				return args[0] is null ? null : DbValue.Format(args[0]).ToLowerInvariant();

			case "trim":
				Count(1);
				return args[0] is null ? null : DbValue.Format(args[0]).Trim();

			case "length":
				Count(1);
				return args[0] is null ? null : (long)DbValue.Format(args[0]).Length;

			case "abs":
				Count(1);

				if (args[0] is null) {
					return null;
				}

				if (args[0] is long magnitude) {
					return Math.Abs(magnitude);
				}

				return Math.Abs(DbValue.ToDouble(args[0]));

			case "floor":
				Count(1);
				return args[0] is null ? null : (long)Math.Floor(DbValue.ToDouble(args[0]));

			case "ceil" or "ceiling":
				Count(1);
				return args[0] is null ? null : (long)Math.Ceiling(DbValue.ToDouble(args[0]));

			case "round":
				if (args.Length is < 1 or > 2) {
					throw new DatabaseException("ROUND takes a number and, optionally, how many decimals.");
				}

				if (args[0] is null) {
					return null;
				}

				var digits = args.Length == 2 && args[1] is not null ? (int)DbValue.ToDouble(args[1]) : 0;
				var rounded = Math.Round(DbValue.ToDouble(args[0]), Math.Clamp(digits, 0, 12), MidpointRounding.AwayFromZero);
				if (digits <= 0) {
					return (long)rounded;
				}

				return rounded;

			case "substr" or "substring":
				if (args.Length is < 2 or > 3) {
					throw new DatabaseException("SUBSTR takes the text, a start (1 is the first letter) and optionally a length.");
				}

				if (args[0] is null) {
					return null;
				}

				var text = DbValue.Format(args[0]);
				var start = Math.Clamp((int)DbValue.ToDouble(args[1]) - 1, 0, text.Length);
				var length = args.Length == 3 && args[2] is not null ? Math.Clamp((int)DbValue.ToDouble(args[2]), 0, text.Length - start) : text.Length - start;
				return text.Substring(start, length);

			case "year" or "month":
				Count(1);

				if (args[0] is null) {
					return null;
				}

				if (!DateTime.TryParse(DbValue.Format(args[0]), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) {
					throw new DatabaseException($"'{DbValue.Format(args[0])}' isn't a date.");
				}

				return (long)(function.Name == "year" ? date.Year : date.Month);
		}

		throw new DatabaseException($"There's no function called {function.Name.ToUpperInvariant()}. Known: COUNT, SUM, AVG, MIN, MAX, UPPER, LOWER, LENGTH, TRIM, ABS, ROUND, FLOOR, CEIL, COALESCE, CONCAT, SUBSTR, YEAR, MONTH.");
	}
}
