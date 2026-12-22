// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Linq.Expressions;
using System.Runtime.CompilerServices;

using Elastic.Esql.Core;
using Elastic.Esql.Extensions;
using Elastic.Esql.Formatting;

namespace Elastic.Esql.Translation;

internal static class TranslationExtensions
{
	/// <summary>The name of <c>EsqlMetadata.SourceAs</c> as the refusals of its calls write it.</summary>
	public const string SourceAsName = $"{nameof(EsqlMetadata)}.{nameof(EsqlMetadata.SourceAs)}";

	/// <summary>
	/// Determines whether the expression is a constant/member-access chain that can be
	/// evaluated to a value (closure-rooted, or static when <paramref name="allowStaticRoot"/> is set).
	/// </summary>
	private static bool TerminatesInEvaluableRoot(Expression? expression, bool allowStaticRoot)
	{
		var current = expression;

		while (current is not null)
		{
			switch (current)
			{
				case ConstantExpression:
					// Closure-rooted constant.
					return true;
				case MemberExpression member:
					current = member.Expression;
					break;
				case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert:
					current = convert.Operand;
					break;
				default:
					// Unsupported expression types like method calls, parameter expressions, etc.
					return false;
			}
		}

		// The chain walked off the end: a static member access.
		return allowStaticRoot;
	}

	/// <summary>
	/// Determines whether the expression can be evaluated to a constant value
	/// (closure-rooted or static member-access chains).
	/// </summary>
	public static bool SupportsEvaluation(this Expression expression) =>
		TerminatesInEvaluableRoot(expression, allowStaticRoot: true);

	/// <summary>
	/// Returns true when a member-access chain terminates in a <see cref="ConstantExpression"/>
	/// (a compiler-generated closure instance), meaning the chain can be evaluated to a value.
	/// Static chains terminate in null and keep their dedicated translations (e.g. NOW()).
	/// </summary>
	public static bool IsClosureRooted(this Expression? expression) =>
		TerminatesInEvaluableRoot(expression, allowStaticRoot: false);

	public static Expression UnwrapConvertExpressions(this Expression expression)
	{
		while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convertExpression)
			expression = convertExpression.Operand;

		return expression;
	}

	/// <summary>
	/// The expression without any cast or <c>as</c> around it, whatever the types: for a check that refuses what it finds,
	/// which an <c>as</c> must not hide any more than a cast does.
	/// </summary>
	public static Expression UnwrapConvertAndAsExpressions(this Expression expression)
	{
		while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs } conversion)
			expression = conversion.Operand;

		return expression;
	}

	/// <summary>
	/// The expression without the conversions that hand its value on as it is: a cast with no operator, or an <c>as</c>, to
	/// a type the value already is, such as <c>object</c>, a base type or its own nullable form. A numeric conversion, or
	/// one an operator defines, stays.
	/// </summary>
	public static Expression WithoutConversionsThatKeepTheValue(this Expression expression)
	{
		while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs, Method: null } conversion
			&& (conversion.Type.IsAssignableFrom(conversion.Operand.Type) || Nullable.GetUnderlyingType(conversion.Type) == conversion.Operand.Type))
			expression = conversion.Operand;

		return expression;
	}

	/// <summary>
	/// Whether a raw ES|QL fragment is the given command. Keywords are case-insensitive and any
	/// whitespace may follow them, so "limit 10" and a tab-separated "LIMIT\t10" are both a LIMIT.
	/// </summary>
	public static bool StartsWithCommand(this string fragment, string command)
	{
		var trimmed = fragment.TrimStart();

		return trimmed.StartsWith(command, StringComparison.OrdinalIgnoreCase)
			&& (trimmed.Length == command.Length || char.IsWhiteSpace(trimmed[command.Length]));
	}

	/// <summary>
	/// The commands of a raw ES|QL fragment, split at the pipes that separate them. A pipe inside
	/// a string, triple-quoted or with its escapes, or inside a backtick-quoted name, is part of it.
	/// </summary>
	public static IEnumerable<string> SplitCommands(this string fragment)
	{
		var start = 0;

		for (var i = 0; i < fragment.Length; i++)
		{
			switch (fragment[i])
			{
				case '"' when string.CompareOrdinal(fragment, i, "\"\"\"", 0, 3) == 0:
					var close = fragment.IndexOf("\"\"\"", i + 3, StringComparison.Ordinal);
					i = close < 0 ? fragment.Length : close + 2;
					break;

				case '"':
					for (i++; i < fragment.Length && fragment[i] != '"'; i++)
					{
						if (fragment[i] == '\\')
							i++;
					}

					break;

				// a doubled backtick inside a quoted name reads as a closing and an opening one
				case '`':
					var end = fragment.IndexOf('`', i + 1);
					i = end < 0 ? fragment.Length : end;
					break;

				case '|':
					yield return fragment.Substring(start, i - start);
					start = i + 1;
					break;
			}
		}

		yield return fragment.Substring(start);
	}

	/// <summary>
	/// Resolves a field name from an expression, handling plain member access and <c>MultiField()</c> calls.
	/// Returned paths are ES|QL-escaped per segment via <see cref="EsqlIdentifier.EscapeColumnName"/>.
	/// </summary>
	public static string ResolveFieldName(this Expression expression, JsonMetadataManager metadata)
	{
		expression = expression.UnwrapConvertExpressions();

		return expression switch
		{
			MethodCallExpression
			{
				Method.Name: "MultiField",
				Arguments: [var sourceExpression, ConstantExpression { Value: string multiField }]
			} mc
				when mc.Method.DeclaringType == typeof(GeneralPurposeExtensions) =>
				$"{sourceExpression.ResolveFieldName(metadata)}.{EsqlIdentifier.EscapeColumnName(multiField)}",
			MemberExpression member => ResolveMemberFieldPath(member, metadata),
			_ => throw new NotSupportedException($"Cannot extract field name from expression: {expression}")
		};
	}

	/// <summary>
	/// Resolves the JSON property names of a member path rooted in a parameter, one per level and unescaped,
	/// as a document holds them: <c>o.Shipping.Lines</c> is <c>["shipping", "lines"]</c>, and a name with a dot
	/// in it stays one name.
	/// </summary>
	public static IReadOnlyList<string> ResolveJsonPath(this MemberExpression member, JsonMetadataManager metadata)
	{
		var path = new List<string>();
		Expression? current = member;
		while (current is MemberExpression level)
		{
			path.Add(ResolveMemberSegmentName(level, metadata));
			current = level.Expression?.UnwrapConvertExpressions();
		}

		if (current is not ParameterExpression)
			throw new NotSupportedException($"Cannot extract field name from expression: {member}");

		path.Reverse();
		return path;
	}

	/// <summary>Whether the expression calls <c>EsqlMetadata.SourceAs</c>, for the whole row or for a member.</summary>
	public static bool IsSourceAsCall(this Expression expression) =>
		expression is MethodCallExpression { Method: { Name: nameof(EsqlMetadata.SourceAs), DeclaringType: var declaringType } }
		&& declaringType == typeof(EsqlMetadata);

	/// <summary>The argument of <c>EsqlMetadata.SourceAs(o.Member)</c>; null for any other expression, the whole-row form included.</summary>
	public static Expression? SourceAsMember(this Expression expression) =>
		expression is MethodCallExpression { Arguments: [var member] } && expression.IsSourceAsCall() ? member : null;

	private static string ResolveMemberFieldPath(MemberExpression member, JsonMetadataManager metadata)
	{
		// Escape only the leaf segment; parent segments from recursion are already escaped to avoid double-quoting composed paths.
		var segment = EsqlIdentifier.EscapeColumnName(ResolveMemberSegmentName(member, metadata));
		var parent = member.Expression?.UnwrapConvertExpressions();

		return parent switch
		{
			ParameterExpression => segment,
			MemberExpression parentMember => $"{ResolveMemberFieldPath(parentMember, metadata)}.{segment}",
			_ => throw new NotSupportedException($"Cannot extract field name from expression: {member}")
		};
	}

	private static string ResolveMemberSegmentName(MemberExpression member, JsonMetadataManager metadata)
	{
		var declaringType = member.Member.DeclaringType
			?? throw new NotSupportedException($"Cannot extract field name from expression: {member}");

		return declaringType.IsDefined(typeof(CompilerGeneratedAttribute), false)
			? metadata.Options.PropertyNamingPolicy?.ConvertName(member.Member.Name) ?? member.Member.Name
			: metadata.ResolvePropertyName(declaringType, member.Member);
	}
}
