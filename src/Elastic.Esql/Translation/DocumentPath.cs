// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Linq.Expressions;
using System.Reflection;

namespace Elastic.Esql.Translation;

/// <summary>
/// The path from the row to a member that holds the whole document in a column of its own, as the projections name it:
/// the member of the row, then the member of each object nested in it, each a property, a field, or the constructor
/// parameter it is given through. Two members of the same type, as <c>Hit.Document</c> and <c>Other.Document</c>, have
/// different paths.
/// </summary>
internal sealed class DocumentPath(IReadOnlyList<ICustomAttributeProvider> members)
{
	public IReadOnlyList<ICustomAttributeProvider> Members { get; } = members;

	/// <summary>Whether <paramref name="chain"/>, the members a lambda reads from its row, is this path.</summary>
	public bool Is(IReadOnlyList<MemberInfo> chain) => chain.Count == Members.Count && StartsWith(chain);

	/// <summary>Whether this path starts with <paramref name="chain"/>, as the path of <c>Hit.Document</c> starts with <c>Hit</c>.</summary>
	public bool StartsWith(IReadOnlyList<MemberInfo> chain)
	{
		if (chain.Count > Members.Count)
			return false;

		for (var i = 0; i < chain.Count; i++)
		{
			if (!Names(Members[i], chain[i]))
				return false;
		}

		return true;
	}

	/// <summary>
	/// The members <paramref name="member"/> reads from the parameter of a lambda, the row's own member first: <c>Hit</c>,
	/// then <c>Document</c>, for <c>x.Hit.Document</c>. Null when the access does not start at a parameter.
	/// </summary>
	public static List<MemberInfo>? ChainOf(MemberExpression member)
	{
		var chain = new List<MemberInfo>();
		Expression? current = member;
		while (current is MemberExpression access)
		{
			chain.Insert(0, access.Member);
			current = access.Expression?.UnwrapConvertExpressions();
		}

		return current is ParameterExpression ? chain : null;
	}

	// a member a projection fills: the property or field it names, or the constructor parameter it is given through
	private static bool Names(ICustomAttributeProvider target, MemberInfo member) =>
		target switch
		{
			MemberInfo named => named.DeclaringType == member.DeclaringType && named.Name == member.Name,
			ParameterInfo parameter => parameter.Member.DeclaringType == member.DeclaringType
				&& string.Equals(parameter.Name, member.Name, StringComparison.OrdinalIgnoreCase),
			_ => false
		};
}
