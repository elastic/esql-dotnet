// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text;
using System.Text.Json.Serialization.Metadata;

namespace Elastic.Esql.Materialization;

/// <summary>
/// A member of the result that a projection declared as read from <c>_source</c>, with
/// <c>EsqlMetadata.SourceAs(o.Lines)</c>: the member is bound to the value at <see cref="Path"/>
/// inside the document rather than to a column.
/// </summary>
/// <param name="Name">The member's JSON name in the result row; empty for the whole row.</param>
/// <param name="Path">The JSON property names leading to the value inside <c>_source</c>, one per level; empty when the document is the row.</param>
internal sealed record SourceMember(string Name, IReadOnlyList<string> Path)
{
	/// <summary>The member's ES|QL column name in the result, which later operators would refer to.</summary>
	public string Column { get; init; } = Name;

	/// <summary>A key that tells two declarations apart, for caching what is built from them.</summary>
	public static string Signature(IReadOnlyList<SourceMember> members) =>
		string.Join("\n", members.Select(member => member.Name + "=" + string.Join("\u0001", member.Path)));
}

/// <summary>How the <c>_source</c> leaf writes the declared members into the row.</summary>
internal sealed class SourceReadPlan
{
	/// <summary>True when the document is the row: its properties are written as the row's.</summary>
	public bool IsWholeRow { get; init; }

	/// <summary>The contract of the row when <see cref="IsWholeRow"/>, which shapes every value the document holds.</summary>
	public JsonTypeInfo? Row { get; init; }

	/// <summary>The declared members, by the path of each inside the document.</summary>
	public SourcePathNode Members { get; } = new(string.Empty);

	/// <summary>Whether property names match without regard to case, as the serializer options say.</summary>
	public bool IgnoreCase { get; init; }
}

/// <summary>
/// One level of the paths the declared members take inside the document. Two members read from
/// the same name under different parents are under different nodes.
/// </summary>
internal sealed class SourcePathNode(string name)
{
	public string Name { get; } = name;

	public byte[] NameUtf8 { get; } = Encoding.UTF8.GetBytes(name);

	/// <summary>The members whose path ends here.</summary>
	public List<SourceBinding> Bindings { get; } = [];

	/// <summary>The levels below, for members whose path goes deeper.</summary>
	public List<SourcePathNode> Children { get; } = [];

	public SourcePathNode Child(string childName)
	{
		foreach (var child in Children)
		{
			if (string.Equals(child.Name, childName, StringComparison.Ordinal))
				return child;
		}

		var node = new SourcePathNode(childName);
		Children.Add(node);
		return node;
	}
}

/// <summary>A declared member, as the <c>_source</c> leaf writes it into the row.</summary>
/// <param name="PrefixBytes">The member's <c>"name":</c> prefix.</param>
/// <param name="Target">
/// The contract of the member's type, which shapes the value: a single value where it is a collection
/// is written as a list of one, and a null under a property the contract declares is left out, so the
/// property keeps its initializer. Null when the value is copied as the document holds it.
/// </param>
internal sealed record SourceBinding(byte[] PrefixBytes, JsonTypeInfo? Target);
