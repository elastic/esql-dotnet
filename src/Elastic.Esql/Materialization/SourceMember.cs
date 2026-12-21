// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Elastic.Esql.Core;

namespace Elastic.Esql.Materialization;

/// <summary>
/// A member of the result that a projection declared as read from <c>_source</c>, with
/// <c>EsqlMetadata.SourceAs(o.Lines)</c>: the member is bound to the value at <see cref="Path"/>
/// inside the document rather than to a column.
/// </summary>
/// <param name="Name">The member's JSON name in the result row; empty for the whole row.</param>
/// <param name="Path">The JSON property names leading to the value inside <c>_source</c>, one per level; empty for the whole document.</param>
internal sealed record SourceMember(string Name, IReadOnlyList<string> Path)
{
	/// <summary>The member's ES|QL column name in the result, which later operators would refer to.</summary>
	public string Column { get; init; } = Name;

	/// <summary>True when the document is the row itself, rather than the value of one of its members.</summary>
	public bool IsTheRow => Name.Length == 0;

	/// <summary>A key that tells two declarations apart, for caching what is built from them.</summary>
	public static string Signature(IReadOnlyList<SourceMember> members) =>
		string.Join("\n", members.Select(member => member.Name + "=" + string.Join("\u0001", member.Path)));
}

/// <summary>How the <c>_source</c> leaf writes the declared members into the row.</summary>
internal sealed class SourceReadPlan
{
	private readonly ConcurrentDictionary<JsonPropertyInfo, SourceValueShape> _propertyShapes = [];
	private readonly ConcurrentDictionary<JsonTypeInfo, SourceValueShape> _elementShapes = [];

	/// <summary>True when the document is the row: its properties are written as the row's.</summary>
	public bool IsWholeRow { get; init; }

	/// <summary>The contract of the row when <see cref="IsWholeRow"/>, which shapes every value the document holds.</summary>
	public JsonTypeInfo? Row { get; init; }

	/// <summary>The declared members, by the path of each inside the document.</summary>
	public SourcePathNode Members { get; } = new(string.Empty);

	/// <summary>The members that take the whole document as their value, beside the row's own.</summary>
	public List<SourceBinding> DocumentMembers { get; } = [];

	/// <summary>Whether property names match without regard to case, as the serializer options say.</summary>
	public bool IgnoreCase { get; init; }

	/// <summary>The shape of a property's value, resolved once for the plan.</summary>
	public SourceValueShape ShapeOf(JsonPropertyInfo property) =>
		_propertyShapes.GetOrAdd(property, static p => SourceValueShape.Of(p.PropertyType, p.CustomConverter, p.Options));

	/// <summary>The shape of an element of a collection contract, resolved once for the plan.</summary>
	public SourceValueShape ElementOf(JsonTypeInfo collection) =>
		_elementShapes.GetOrAdd(collection, static c => c.ElementType is { } element ? SourceValueShape.Of(element, null, c.Options) : SourceValueShape.Copy);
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
/// <param name="Shape">How the value is written for the member's type.</param>
internal sealed record SourceBinding(byte[] PrefixBytes, SourceValueShape Shape);

/// <summary>
/// How a value read from <c>_source</c> is written for the type it fills. An object, dictionary or collection contract is
/// walked, so that the values inside it are shaped in turn: a null under a property the contract declares is left out, so
/// the property keeps its initializer, each value of a dictionary is shaped by the dictionary's value type, and a single
/// value where the contract has a collection is written as a list of one. Any other value is copied, and a single value is
/// wrapped in a list where the columns would wrap it.
/// </summary>
internal sealed class SourceValueShape
{
	private SourceValueShape(JsonTypeInfo? contract, bool wrapsSingleValue)
	{
		Contract = contract;
		WrapsSingleValue = wrapsSingleValue;
	}

	/// <summary>A value copied as the document holds it.</summary>
	public static SourceValueShape Copy { get; } = new(null, wrapsSingleValue: false);

	/// <summary>The object or collection contract the value is walked against; null when it is copied.</summary>
	public JsonTypeInfo? Contract { get; }

	/// <summary>For a copied value, whether a single value is written as a list of one.</summary>
	public bool WrapsSingleValue { get; }

	/// <summary>The shape for <paramref name="type"/>, read through <paramref name="converter"/> when it has one of its own.</summary>
	public static SourceValueShape Of(Type type, JsonConverter? converter, JsonSerializerOptions options)
	{
		var typeInfo = JsonMetadataManager.TryResolveTypeInfo(type, options);
		return converter is null && typeInfo is { Kind: JsonTypeInfoKind.Object or JsonTypeInfoKind.Dictionary or JsonTypeInfoKind.Enumerable }
			? new SourceValueShape(typeInfo, wrapsSingleValue: false)
			: new SourceValueShape(null, wrapsSingleValue: ColumnLayout.IsCollectionContract(type, typeInfo, converter, options));
	}
}
