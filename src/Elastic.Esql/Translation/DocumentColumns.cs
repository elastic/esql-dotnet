// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text.RegularExpressions;
using Elastic.Esql.Formatting;
using Elastic.Esql.QueryModel;
using Elastic.Esql.QueryModel.Commands;

namespace Elastic.Esql.Translation;

/// <summary>
/// The columns of a pipeline that hold the whole document, as its commands leave them: <c>_source</c> from a <c>FROM</c>
/// that requests it, moved by a <c>RENAME</c>, kept or removed by a <c>KEEP</c> or a <c>DROP</c>, by name or pattern, and
/// removed by an <c>EVAL</c> that writes its name or by a <c>STATS</c>. A command this cannot read, as a raw fragment of
/// another kind, makes the answer unknown, so that no refusal rests on a guess.
/// </summary>
internal static class DocumentColumns
{
	private const string Source = "_source";

	/// <summary>The columns that hold the document after <paramref name="commands"/>, starting from <paramref name="start"/>; null when unknown.</summary>
	public static HashSet<string>? After(IEnumerable<QueryCommand> commands, IEnumerable<string> start)
	{
		var columns = new HashSet<string>(start, StringComparer.Ordinal);
		foreach (var command in commands)
		{
			if (!Apply(command, columns))
				return null;
		}

		return columns;
	}

	private static bool Apply(QueryCommand command, HashSet<string> columns)
	{
		switch (command)
		{
			case FromCommand from:
				columns.Clear();
				if ((from.Metadata & MetadataField.Source) != 0)
					_ = columns.Add(Source);
				return true;
			case RowCommand or StatsCommand:
				columns.Clear();
				return true;
			case WhereCommand or SortCommand or LimitCommand or LookupJoinCommand or CompletionCommand:
				return true;
			case KeepCommand keep:
				Keep(columns, keep.Fields);
				return true;
			case DropCommand drop:
				Drop(columns, drop.Fields);
				return true;
			case RenameCommand rename:
				Rename(columns, rename.Fields);
				return true;
			case EvalCommand eval:
				foreach (var expression in eval.Expressions)
				{
					var equals = expression.IndexOf('=');
					if (equals > 0)
						_ = columns.Remove(Normalize(expression[..equals]));
				}
				return true;
			case RawFragmentCommand raw:
				return ApplyRaw(raw.Fragment, columns);
			default:
				return false;
		}
	}

	// A raw fragment is read command by command, split at its pipes, and only when nothing in it can hide a pipe or a
	// comma, as quotes, backticks or comments can: then the answer is unknown.
	private static bool ApplyRaw(string fragment, HashSet<string> columns)
	{
		if (fragment.IndexOfAny(['"', '`', '\'']) >= 0 || fragment.Contains("/*") || fragment.Contains("//"))
			return false;

		foreach (var command in fragment.Split('|'))
		{
			if (!ApplyRawCommand(command, columns))
				return false;
		}

		return true;
	}

	// A raw command is read only when it is one of those that move or keep columns by name; any other changes the
	// answer to unknown, save those that leave the columns as they are.
	private static bool ApplyRawCommand(string command, HashSet<string> columns)
	{
		var text = command.Trim();
		var space = text.IndexOf(' ');
		var verb = (space < 0 ? text : text[..space]).ToUpperInvariant();
		var rest = space < 0 ? string.Empty : text[(space + 1)..];

		switch (verb)
		{
			case "WHERE" or "SORT" or "LIMIT":
				return true;
			case "KEEP":
				Keep(columns, rest.Split(','));
				return true;
			case "DROP":
				Drop(columns, rest.Split(','));
				return true;
			case "RENAME":
				var pairs = new List<(string OldName, string NewName)>();
				foreach (var item in rest.Split(','))
				{
					var parts = item.Split([" AS ", " as "], StringSplitOptions.None);
					if (parts.Length != 2)
						return false;
					pairs.Add((parts[0], parts[1]));
				}

				Rename(columns, pairs);
				return true;
			default:
				return false;
		}
	}

	private static void Keep(HashSet<string> columns, IEnumerable<string> fields)
	{
		var kept = fields.ToList();
		_ = columns.RemoveWhere(column => !kept.Exists(field => Names(field, column)));
	}

	private static void Drop(HashSet<string> columns, IEnumerable<string> fields)
	{
		var dropped = fields.ToList();
		_ = columns.RemoveWhere(column => dropped.Exists(field => Names(field, column)));
	}

	// a RENAME onto a column replaces it; renamed, a column that held the document holds it under its new name
	private static void Rename(HashSet<string> columns, IEnumerable<(string OldName, string NewName)> fields)
	{
		foreach (var (oldName, newName) in fields)
		{
			var target = Normalize(newName);
			var moves = columns.Remove(Normalize(oldName));
			_ = columns.Remove(target);
			if (moves)
				_ = columns.Add(target);
		}
	}

	// Whether a KEEP or DROP field, possibly a wildcard pattern, names the column.
	private static bool Names(string field, string column)
	{
		var pattern = Normalize(field);
		if (pattern.IndexOf('*') < 0)
			return pattern == column;

		var regex = "^" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + "$";
		return Regex.IsMatch(column, regex);
	}

	private static string Normalize(string name) => string.Join(".", EsqlIdentifier.SplitColumnName(name.Trim()));
}
