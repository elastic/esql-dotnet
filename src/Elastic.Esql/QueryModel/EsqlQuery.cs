// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using Elastic.Esql.Materialization;
using Elastic.Esql.QueryModel.Commands;

namespace Elastic.Esql.QueryModel;

/// <summary>
/// Represents an intermediate ES|QL query model.
/// </summary>
/// <remarks>
/// Command properties that carry query text (for example <see cref="WhereCommand.Condition"/>,
/// <see cref="StatsCommand.Aggregations"/> and <see cref="ForkCommand.Branches"/>) contain final
/// ES|QL fragments: identifiers and literals are already escaped, and the text may contain
/// <c>?name</c> placeholders whose values are registered in <see cref="Parameters"/>.
/// </remarks>
/// <param name="elementType">The element type.</param>
/// <param name="commands">The ESQL query commands.</param>
/// <param name="parameters">The ESQL query parameters.</param>
/// <param name="queryOptions">Protocol-level query options extracted from the expression tree.</param>
/// <param name="format">Optional response format for raw queries. <c>null</c> means typed-POCO materialization.</param>
/// <param name="executorOptions">Opaque executor-specific options extracted from the expression tree.</param>
public sealed class EsqlQuery(
	Type elementType,
	IReadOnlyList<QueryCommand> commands,
	EsqlParameters? parameters,
	EsqlQueryOptions? queryOptions = null,
	EsqlFormat? format = null,
	object? executorOptions = null)
{
	/// <summary>
	/// The element type of the query.
	/// </summary>
	public Type ElementType { get; } = elementType ?? throw new ArgumentNullException(nameof(elementType));

	/// <summary>
	/// The commands in this query.
	/// </summary>
	public IReadOnlyList<QueryCommand> Commands { get; } = commands ?? throw new ArgumentNullException(nameof(commands));

	/// <summary>
	/// Gets the collection of ESQL query parameters.
	/// </summary>
	public EsqlParameters? Parameters { get; } = parameters;

	/// <summary>
	/// Gets the protocol-level query options, or <c>null</c> when none were set.
	/// </summary>
	public EsqlQueryOptions? QueryOptions { get; } = queryOptions;

	/// <summary>
	/// Gets the opaque executor-specific options extracted from the expression tree.
	/// The concrete type is defined by the downstream executor implementation.
	/// </summary>
	public object? ExecutorOptions { get; } = executorOptions;

	/// <summary>
	/// Gets the requested wire-level response format. <c>null</c> means the default JSON path with typed materialization.
	/// </summary>
	public EsqlFormat? Format { get; } = format;

	/// <summary>
	/// The members the projection declared as read from <c>_source</c>; empty when every member
	/// comes from a column.
	/// </summary>
	internal IReadOnlyList<SourceMember> SourceMembers { get; set; } = [];

	/// <summary>True when the query reads <c>_source</c>, which its <c>FROM</c> then has to request.</summary>
	internal bool ReadsSource { get; set; }

	/// <summary>
	/// Get the source command (e.g. FROM, ROW, etc.) if present.
	/// </summary>
	public SourceCommand? Source => Commands.OfType<SourceCommand>().SingleOrDefault();

	/// <summary>
	/// Gets the FROM command if present.
	/// </summary>
	public FromCommand? From => Commands.OfType<FromCommand>().SingleOrDefault();

	/// <summary>
	/// Gets the ROW command if present.
	/// </summary>
	public RowCommand? Row => Commands.OfType<RowCommand>().SingleOrDefault();

	/// <summary>
	/// Gets all WHERE commands.
	/// </summary>
	public IEnumerable<WhereCommand> WhereCommands => Commands.OfType<WhereCommand>();

	/// <summary>
	/// Gets the LIMIT command if present.
	/// </summary>
	public LimitCommand? Limit => Commands.OfType<LimitCommand>().LastOrDefault();

	/// <summary>
	/// Gets all SORT commands.
	/// </summary>
	public IEnumerable<SortCommand> SortCommands => Commands.OfType<SortCommand>();

	/// <summary>
	/// Gets all COMPLETION commands.
	/// </summary>
	public IEnumerable<CompletionCommand> CompletionCommands => Commands.OfType<CompletionCommand>();

	/// <summary>
	/// Gets all LOOKUP JOIN commands.
	/// </summary>
	public IEnumerable<LookupJoinCommand> LookupJoinCommands => Commands.OfType<LookupJoinCommand>();

	/// <summary>Creates a copy with a different command list.</summary>
	public EsqlQuery WithCommands(IReadOnlyList<QueryCommand> commands) =>
		new(ElementType, commands, Parameters, QueryOptions, format: Format, executorOptions: ExecutorOptions);

	/// <summary>Creates a copy with different parameters.</summary>
	public EsqlQuery WithParameters(EsqlParameters? parameters) =>
		new(ElementType, Commands, parameters, QueryOptions, format: Format, executorOptions: ExecutorOptions);

	/// <summary>Creates a copy with the specified protocol-level query options.</summary>
	public EsqlQuery WithQueryOptions(EsqlQueryOptions? queryOptions) =>
		new(ElementType, Commands, Parameters, queryOptions, format: Format, executorOptions: ExecutorOptions);

	/// <summary>Creates a copy with the specified response format.</summary>
	public EsqlQuery WithFormat(EsqlFormat? format) =>
		new(ElementType, Commands, Parameters, QueryOptions, format: format, executorOptions: ExecutorOptions);

	/// <summary>Creates a copy with the source command set to FROM with the given index pattern. Replaces an existing source command or prepends one.</summary>
	public EsqlQuery WithSource(string indexPattern)
	{
		var list = Commands.ToList();
		var existing = list.FindIndex(c => c is SourceCommand);
		if (existing >= 0)
			list[existing] = new FromCommand(indexPattern);
		else
			list.Insert(0, new FromCommand(indexPattern));
		return new(ElementType, list, Parameters, QueryOptions, format: Format, executorOptions: ExecutorOptions);
	}

	/// <summary>Creates a copy with the LIMIT set to the specified count. Replaces an existing LIMIT or appends one.</summary>
	public EsqlQuery WithLimit(int count)
	{
		var list = Commands.ToList();
		var existing = list.FindLastIndex(c => c is LimitCommand);
		if (existing >= 0)
			list[existing] = new LimitCommand(count);
		else
			list.Add(new LimitCommand(count));
		return new(ElementType, list, Parameters, QueryOptions, format: Format, executorOptions: ExecutorOptions);
	}
}
