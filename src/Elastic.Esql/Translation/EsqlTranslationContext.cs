// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using Elastic.Esql.Core;
using Elastic.Esql.Formatting;
using Elastic.Esql.Materialization;
using Elastic.Esql.QueryModel;
using Elastic.Esql.QueryModel.Commands;

namespace Elastic.Esql.Translation;

internal sealed class EsqlTranslationContext
{
	public required JsonMetadataManager Metadata { get; init; }
	public required bool InlineParameters { get; init; }

	public JsonSerializerOptions SerializerOptions => Metadata.Options;

	public Type? ElementType { get; set; }
	public List<QueryCommand> Commands { get; } = [];

	/// <summary>
	/// Whether a Select has replaced the rows with something built from them. Keep and
	/// Drop narrow the columns but leave the row itself, so they do not set this.
	/// </summary>
	public bool HasProjected { get; set; }

	/// <summary>
	/// The context of the pipeline a Fork branch continues. Elasticsearch verifies a branch on
	/// top of that pipeline, so a rule about the commands before a point holds across the two.
	/// </summary>
	public EsqlTranslationContext? Parent { get; set; }

	/// <summary>The commands before this point, those of the parent pipelines first.</summary>
	public IEnumerable<QueryCommand> CommandsInThePipeline() =>
		Parent is null ? Commands : Parent.CommandsInThePipeline().Concat(Commands);

	/// <summary>
	/// Named-parameter accumulator. Settable internally so sub-pipeline visitors (e.g. FORK
	/// branches) can share the parent's instance and avoid losing parameters at branch boundaries.
	/// </summary>
	public EsqlParameters Parameters { get; internal set; } = new();

	public EsqlQueryOptions? QueryOptions { get; set; }

	public object? ExecutorOptions { get; set; }

	/// <summary>
	/// Document metadata fields that are currently in scope (either requested via
	/// <c>FROM ... METADATA</c> or implicitly added by FORK).
	/// </summary>
	public MetadataField ActiveMetadata { get; set; } = MetadataField.None;

	/// <summary>
	/// The members the last projection declared as read from <c>_source</c>, with
	/// <c>EsqlMetadata.SourceAs(o.Member)</c>.
	/// </summary>
	public List<SourceMember> SourceMembers { get; } = [];

	/// <summary>
	/// The columns the last projection fills with the whole document, by a <c>RENAME</c> of <c>_source</c>, in rows of
	/// <see cref="DocumentRowType"/>. ES|QL gives the members inside a <c>_source</c> no column, so an operator after the
	/// projection cannot read them.
	/// </summary>
	public HashSet<string> DocumentColumns { get; } = [];

	/// <summary>The type of the rows that hold the <see cref="DocumentColumns"/>.</summary>
	public Type? DocumentRowType { get; set; }

	/// <summary>
	/// True once the query reads <c>_source</c>: an interceptor that adds or replaces the <c>FROM</c> after
	/// translation then gets <c>METADATA _source</c> on it as well.
	/// </summary>
	public bool ReadsSource { get; private set; }

	/// <summary>True when the <c>FORK</c> command is in scope and <c>_fork</c> is therefore implicitly available.</summary>
	public bool ForkActive { get; set; }

	/// <summary>
	/// True when this context belongs to a sub-translation driven by <c>ForkBranchVisitor</c>.
	/// Used to detect (and reject) a <c>Fork</c> command nested inside another fork's branch lambda.
	/// </summary>
	public bool InsideForkBranch { get; set; }

	/// <summary>
	/// Resolves a <see cref="EsqlMetadata"/> member name to its ES|QL identifier
	/// (e.g. <c>_id</c>) and validates that the corresponding <see cref="MetadataField"/>
	/// flag was requested on the <c>FROM</c> command (or that <c>_fork</c> is in scope).
	/// </summary>
	public string ResolveMetadataMemberOrThrow(string memberName)
	{
		var name = MetadataFieldHelper.FromMemberName(memberName)
			?? throw new NotSupportedException($"'{nameof(EsqlMetadata)}.{memberName}' is not a recognized metadata member.");

		var flag = MetadataFieldHelper.FlagFromMemberName(memberName);

		if (flag is null or MetadataField.None)
		{
			if (memberName == nameof(EsqlMetadata.Fork) && !ForkActive)
			{
				throw new InvalidOperationException(CommandsInThePipeline().OfType<ForkCommand>().Any()
					? LeftOutOfTheRows(memberName, name)
					: $"'{nameof(EsqlMetadata)}.{nameof(EsqlMetadata.Fork)}' can only be referenced after a 'Fork' command.");
			}

			return name;
		}

		if ((ActiveMetadata & flag.Value) == 0)
		{
			throw new InvalidOperationException(CommandsInThePipeline().OfType<FromCommand>().Any(from => (from.Metadata & flag.Value) != 0)
				? LeftOutOfTheRows(memberName, name)
				: $"'{nameof(EsqlMetadata)}.{memberName}' was referenced but '{nameof(MetadataField)}.{flag}' was not requested on 'From'.");
		}

		return name;
	}

	/// <summary>The refusal of a metadata field that the rows held once: a projection renamed or left it out, or a STATS dropped it.</summary>
	private static string LeftOutOfTheRows(string memberName, string name) =>
		$"'{nameof(EsqlMetadata)}.{memberName}' was referenced after a projection that renames or leaves out {name}, or a STATS, "
		+ "and the rows no longer hold it. Read it before that command.";

	/// <summary>
	/// Requests <c>METADATA _source</c> for a projection that reads the document, and returns its name.
	/// <c>_source</c> is added to the <c>FROM</c> command when it was not requested there, or to the one an
	/// interceptor adds when the query has none yet. Either way the document has to be in the rows still:
	/// a <c>KEEP</c> without it, a <c>DROP</c> or <c>RENAME</c> of it, a <c>STATS</c>, or a <c>FORK</c>
	/// branch that does one of these, leaves the projection nothing to read, and is refused.
	/// </summary>
	/// <param name="bindsRowMembers">
	/// True for <c>EsqlMetadata.SourceAs</c> as the row or as the value of a member, which read the document into the row:
	/// after a projection the row is no longer the document, so these are refused there. False for the property
	/// <c>EsqlMetadata.Source</c>, which the refusals then name.
	/// </param>
	public string RequestSourceOrThrow(bool bindsRowMembers)
	{
		const string sourceName = "_source";
		var marker = bindsRowMembers
			? TranslationExtensions.SourceAsName
			: $"{nameof(EsqlMetadata)}.{nameof(EsqlMetadata.Source)}";

		if (InsideForkBranch && bindsRowMembers)
		{
			throw new NotSupportedException(
				$"{marker} cannot be used inside a FORK branch, whose rows the FORK hands on without the members "
				+ $"it would read. Read the document after the FORK, as in .Fork(...).AsDocuments(), with "
				+ $"{nameof(MetadataField)}.{nameof(MetadataField.Source)} requested on From.");
		}

		if (HasProjected && bindsRowMembers)
		{
			throw new NotSupportedException(
				$"{marker} reads the document into the row, which a projection or a join before it has already replaced. "
				+ "Read the document in the first projection, and filter or sort before it.");
		}

		var fromIndex = Commands.FindIndex(command => command is FromCommand);
		if (fromIndex < 0 && Commands.OfType<SourceCommand>().Any())
			throw new NotSupportedException($"{marker} reads the document's _source, which only a FROM command provides.");

		var from = fromIndex < 0 ? null : (FromCommand)Commands[fromIndex];
		var requested = from is not null && (from.Metadata & MetadataField.Source) != 0;

		var removedBy = FindCommandRemovingSource(Commands.Skip(fromIndex + 1));
		if (removedBy is not null)
			throw new NotSupportedException(SourceRemovedMessage(marker, removedBy, requestedOnFrom: requested));

		// without a FROM yet, an interceptor adds it after translation, and _source with it
		if (from is not null && !requested)
			Commands[fromIndex] = new FromCommand(from.IndexPattern, from.Metadata | MetadataField.Source);

		ActiveMetadata |= MetadataField.Source;
		ReadsSource = true;
		return sourceName;
	}

	/// <summary>
	/// The refusal of a projection that reads <c>_source</c> after the command that removed it. After a <c>KEEP</c> or a
	/// <c>STATS</c> it says only to read the document before the command.
	/// </summary>
	private static string SourceRemovedMessage(string marker, string removedBy, bool requestedOnFrom)
	{
		var removed = requestedOnFrom
			? $"{marker} reads the document's _source, which {removedBy} has removed from the rows."
			: $"{marker} reads the document's _source, which the rows no longer carry after {removedBy}.";

		return removedBy switch
		{
			"KEEP" or "STATS" => $"{removed} Read the document before it.",
			_ when requestedOnFrom => $"{removed} Keep _source there, or read the document before it.",
			_ => $"{removed} Request {nameof(MetadataField)}.{nameof(MetadataField.Source)} on From and keep it, or read the document before it."
		};
	}

	/// <summary>The first command after which the rows no longer hold <c>_source</c>, by its ES|QL name; null when they still do.</summary>
	private static string? FindCommandRemovingSource(IEnumerable<QueryCommand> commands)
	{
		foreach (var command in commands)
		{
			switch (command)
			{
				case WhereCommand or SortCommand or LimitCommand or EvalCommand or LookupJoinCommand:
					continue;
				case KeepCommand keep when keep.Fields.Any(IsSourcePattern):
					continue;
				case KeepCommand:
					return "KEEP";
				case DropCommand drop when drop.Fields.Any(IsSourcePattern):
					return "DROP";
				case DropCommand:
					continue;
				case RenameCommand rename when rename.Fields.Any(field => IsSourcePattern(field.OldName)):
					return "RENAME";
				case RenameCommand:
					continue;
				case ForkCommand fork when fork.Branches.Any(BranchRemovesSource):
					return "FORK";
				case ForkCommand:
					continue;
				case StatsCommand:
					return "STATS";
				default:
					// COMPLETION and FUSE keep the columns; a raw fragment is not read here, and Elasticsearch
					// names a missing _source itself
					continue;
			}
		}

		return null;
	}

	/// <summary>Whether a <c>FORK</c> branch, as its ES|QL fragments write it, removes <c>_source</c> from its rows.</summary>
	private static bool BranchRemovesSource(ForkBranch branch)
	{
		foreach (var fragment in branch.Fragments)
		{
			var text = fragment.Trim();
			var space = text.IndexOf(' ');
			var name = (space < 0 ? text : text[..space]).ToUpperInvariant();
			var rest = space < 0 ? string.Empty : text[(space + 1)..];

			switch (name)
			{
				case "KEEP" when !rest.Split(',').Any(IsSourcePattern):
				case "DROP" when rest.Split(',').Any(IsSourcePattern):
				case "RENAME" when rest.Split(',').Any(rename => IsSourcePattern(rename.Split([" AS ", " as "], StringSplitOptions.None)[0])):
				case "STATS":
					return true;
				default:
					continue;
			}
		}

		return false;
	}

	/// <summary>Whether a <c>KEEP</c>, <c>DROP</c> or <c>RENAME</c> field, possibly a wildcard pattern, names <c>_source</c>.</summary>
	private static bool IsSourcePattern(string field)
	{
		var pattern = string.Join(".", EsqlIdentifier.SplitColumnName(field.Trim()));
		if (pattern.IndexOf('*') < 0)
			return pattern == "_source";

		var regex = "^" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + "$";
		return Regex.IsMatch("_source", regex);
	}

	private Dictionary<Type, HashSet<string>>? _anonymousTypeFields;

	/// <summary>
	/// Resolves a field name from a declaring type and member, as <see cref="ResolveJsonName"/> does. The returned
	/// name is ES|QL-escaped via <see cref="EsqlIdentifier.EscapeColumnName"/>.
	/// </summary>
	public string ResolveFieldName(Type declaringType, MemberInfo member) =>
		EsqlIdentifier.EscapeColumnName(ResolveJsonName(declaringType, member));

	/// <summary>
	/// Resolves the JSON name of a member, unescaped, handling anonymous types by applying
	/// <see cref="JsonSerializerOptions.PropertyNamingPolicy"/> instead of looking up registered type metadata.
	/// </summary>
	public string ResolveJsonName(Type declaringType, MemberInfo member) =>
		declaringType.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false)
			? SerializerOptions.PropertyNamingPolicy?.ConvertName(member.Name) ?? member.Name
			: Metadata.ResolvePropertyName(declaringType, member);

	/// <summary>
	/// Registers the resolved field names for an anonymous type, extracted from a <see cref="NewExpression"/>.
	/// </summary>
	public void RegisterAnonymousTypeFields(Type type, HashSet<string> fieldNames)
	{
		_anonymousTypeFields ??= [];
		_anonymousTypeFields[type] = fieldNames;
	}

	/// <summary>
	/// Returns true when field names were explicitly tracked for an anonymous type
	/// during projection translation.
	/// </summary>
	public bool IsTrackedAnonymousType(Type type) =>
		_anonymousTypeFields is not null && _anonymousTypeFields.ContainsKey(type);

	/// <summary>
	/// Tries to retrieve tracked field names for a type. Returns the registered set for
	/// anonymous types, or resolves all property names from the metadata manager for concrete types.
	/// </summary>
	public HashSet<string> GetAllFieldNames(Type type)
	{
		if (_anonymousTypeFields is not null && _anonymousTypeFields.TryGetValue(type, out var tracked))
			return tracked;

		// Callers compare these names against translator-resolved (escaped) column paths,
		// so apply the same escaping here. Anonymous-type sets are already stored escaped.
		var names = new HashSet<string>(StringComparer.Ordinal);
		foreach (var name in Metadata.GetAllPropertyNames(type))
			_ = names.Add(EsqlIdentifier.EscapeColumnName(name));

		return names;
	}

	/// <summary>
	/// Returns a formatted string representing either the provided value or the parameter name, depending on the current
	/// parameter inlining mode. Values are serialized via <see cref="JsonSerializer"/> to respect user-configured
	/// <see cref="JsonSerializerOptions"/> (e.g. enum converters, custom converters).
	/// </summary>
	/// <param name="name">The name of the parameter to use in the formatted output.</param>
	/// <param name="value">The value to format or associate with the parameter name.</param>
	/// <param name="propertyContext">Optional property member whose custom <see cref="JsonConverter"/> should be respected.</param>
	/// <returns>A string containing either the formatted value or a parameter reference, based on whether parameters are inlined.</returns>
	public string GetValueOrParameterName(string name, object? value, MemberInfo? propertyContext = null)
	{
		if (InlineParameters)
			return FormatValue(value, propertyContext);

		var element = SerializeToElement(value, propertyContext);
		return $"?{Parameters.Add(name, element)}";
	}

	/// <summary>
	/// Formats a value as an ES|QL literal. When a property-level custom converter
	/// is present, the value is serialized through <see cref="JsonSerializer"/> to honour that converter;
	/// otherwise it is formatted via <see cref="EsqlFormatting.FormatValue"/>.
	/// </summary>
	public string FormatValue(object? value, MemberInfo? propertyContext = null) =>
		SerializeWithPropertyConverter(value, propertyContext) is { } element
			? EsqlFormatting.FormatJsonElement(element)
			: EsqlFormatting.FormatValue(value, SerializerOptions);

	[UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Serialization delegates to the user-provided JsonSerializerOptions/JsonSerializerContext which is expected to include an AOT-safe TypeInfoResolver.")]
	[UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Serialization delegates to the user-provided JsonSerializerOptions/JsonSerializerContext which is expected to include an AOT-safe TypeInfoResolver.")]
	private JsonElement SerializeToElement(object? value, MemberInfo? propertyContext = null)
	{
		// A property-level converter receives the original value; the duration literal is only the default for members without one.
		if (SerializeWithPropertyConverter(value, propertyContext) is { } converted)
			return converted;

		if (value is TimeSpan ts)
			value = EsqlFormatting.FormatTimeSpanRaw(ts);

		// STJ renders whole doubles without a decimal point (100.0 -> 100), which ES types as an
		// integer parameter and integer division truncates. Parse the explicit literal instead, unless
		// a converter registered on the options claims the type: its output must win.
		if (value is double doubleValue && !HasRegisteredConverter(typeof(double)))
			return ParseRawJson(EsqlFormatting.FormatDouble(doubleValue));
		if (value is float floatValue && !HasRegisteredConverter(typeof(float)))
			return ParseRawJson(EsqlFormatting.FormatFloat(floatValue));

		// The same integer-typing hazard applies element-wise to captured numeric collections; nullable
		// element types are separate interfaces and keep their null entries.
		if (value is IEnumerable<double> doubles && UsesDefaultNumericSerialization(typeof(double), value))
			return ParseRawJson($"[{string.Join(",", doubles.Select(EsqlFormatting.FormatDouble))}]");
		if (value is IEnumerable<float> floats && UsesDefaultNumericSerialization(typeof(float), value))
			return ParseRawJson($"[{string.Join(",", floats.Select(EsqlFormatting.FormatFloat))}]");
		if (value is IEnumerable<double?> nullableDoubles && UsesDefaultNumericSerialization(typeof(double?), value))
			return ParseRawJson($"[{string.Join(",", nullableDoubles.Select(d => d is { } present ? EsqlFormatting.FormatDouble(present) : "null"))}]");
		if (value is IEnumerable<float?> nullableFloats && UsesDefaultNumericSerialization(typeof(float?), value))
			return ParseRawJson($"[{string.Join(",", nullableFloats.Select(f => f is { } present ? EsqlFormatting.FormatFloat(present) : "null"))}]");

		return JsonSerializer.SerializeToElement(value, value?.GetType() ?? typeof(object), SerializerOptions);
	}

	[UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Serialization delegates to the user-provided JsonSerializerOptions/JsonSerializerContext which is expected to include an AOT-safe TypeInfoResolver.")]
	[UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Serialization delegates to the user-provided JsonSerializerOptions/JsonSerializerContext which is expected to include an AOT-safe TypeInfoResolver.")]
	private JsonElement? SerializeWithPropertyConverter(object? value, MemberInfo? propertyContext) =>
		value is not null && Metadata.GetOptionsWithPropertyConverter(propertyContext) is { } converterOptions
			? JsonSerializer.SerializeToElement(value, value.GetType(), converterOptions)
			: null;

	private bool UsesDefaultNumericSerialization(Type elementType, object collection) =>
		!HasRegisteredConverter(elementType)
		&& (Nullable.GetUnderlyingType(elementType) is not { } underlying || !HasRegisteredConverter(underlying))
		&& !HasRegisteredConverter(collection.GetType());

	// Only converters the user registered on the options count; the resolver's built-in converters are
	// exactly what the explicit-decimal fast path stands in for.
	internal bool HasRegisteredConverter(Type type)
	{
		foreach (var converter in SerializerOptions.Converters)
		{
			if (converter.CanConvert(type))
				return true;
		}

		return false;
	}

	private static JsonElement ParseRawJson(string json)
	{
		using var document = JsonDocument.Parse(json);
		return document.RootElement.Clone();
	}
}
