// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;

using Elastic.Esql.Core;
using Elastic.Esql.Extensions;
using Elastic.Esql.Formatting;
using Elastic.Esql.QueryModel;
using Elastic.Esql.QueryModel.Commands;

namespace Elastic.Esql.Translation;

/// <summary>
/// Main visitor that translates LINQ expressions to ES|QL query model.
/// </summary>
internal sealed class EsqlExpressionVisitor(EsqlQueryProvider provider, bool inlineParameters) : ExpressionVisitor
{
	// Tracks pending GroupBy key selector for combining with subsequent Select
	private LambdaExpression? _pendingGroupByKeySelector;

	// Tracks pending GroupBy element selector, applied to parameterless Sum/Average/Min/Max in the subsequent Select
	private Expression? _pendingGroupByElement;

	// Tracks pending GroupJoin for combining with subsequent SelectMany (left outer join pattern)
	private PendingGroupJoin? _pendingGroupJoin;

	// Tracks the Selects that return a single value, and the column each leaves
	private readonly ScalarSelectVisitor _scalarSelects = new();

	private sealed record PendingGroupJoin(
		Expression InnerSource,
		LambdaExpression OuterKeySelector,
		LambdaExpression InnerKeySelector,
		LambdaExpression ResultSelector
	);

	public EsqlQueryProvider Provider { get; } = provider ?? throw new ArgumentNullException(nameof(provider));
	public EsqlTranslationContext Context { get; } = new() { Metadata = provider.Metadata, InlineParameters = inlineParameters };

#pragma warning disable IDE0032
	private ProjectionCommandEmitter? _projectionEmitter;
#pragma warning restore IDE0032
	private ProjectionCommandEmitter ProjectionEmitter => _projectionEmitter ??= new ProjectionCommandEmitter(Context);

#pragma warning disable IDE0032
	private JoinTranslator? _joinTranslator;
#pragma warning restore IDE0032
	private JoinTranslator JoinTranslator => _joinTranslator ??= new JoinTranslator(Context, ProjectionEmitter);

#pragma warning disable IDE0032
	private ForkFuseTranslator? _forkFuseTranslator;
#pragma warning restore IDE0032
	private ForkFuseTranslator ForkFuse => _forkFuseTranslator ??= new ForkFuseTranslator(Provider, Context, inlineParameters: inlineParameters);

	/// <summary>
	/// Translates a LINQ expression to an ES|QL query model.
	/// </summary>
	public EsqlQuery Translate(Expression expression)
	{
		expression = new IndexedSelectVisitor().Visit(expression);
		expression = new SelectMergingVisitor().Visit(expression);
		expression = _scalarSelects.Visit(expression);
		_ = Visit(expression);

		if (_pendingGroupJoin is not null)
			throw new NotSupportedException("GroupJoin must be followed by SelectMany with DefaultIfEmpty() to form a left outer join pattern.");

		if (_pendingGroupByKeySelector is not null)
			throw new NotSupportedException(
				"GroupBy must be followed by a Select that projects the group key and aggregations, " +
				"e.g. '.GroupBy(x => x.Field).Select(g => new { g.Key, Count = g.Count() })'.");

		if (Context.ElementType is null)
			throw new InvalidOperationException("Failed to determine result type for the given expression.");

		return new EsqlQuery(
			Context.ElementType,
			[.. Context.Commands],
			!Context.Parameters.HasParameters ? null : Context.Parameters,
			queryOptions: Context.QueryOptions,
			executorOptions: Context.ExecutorOptions
		)
		{
			SourceMembers = [.. Context.SourceMembers],
			ReadsSource = Context.ReadsSource
		};
	}

	protected override Expression VisitConstant(ConstantExpression node)
	{
		if (node.Value is IQueryable queryable)
		{
			Context.ElementType = queryable.ElementType;
			return node;
		}

		return base.VisitConstant(node);
	}

	protected override Expression VisitMethodCall(MethodCallExpression node)
	{
		// Visit the source first (builds the query from inside out).
		if (node.Arguments.Count > 0)
			_ = Visit(node.Arguments[0]);

		// Only now, so that the refusal of an operator in the source comes first.
		_scalarSelects.ThrowIfReadingAValueWithoutColumn(node);

		var methodName = node.Method.Name;
		var declaringType = node.Method.DeclaringType;
		var isQueryableMethod = declaringType == typeof(Queryable);
		var isEsqlExtensionMethod = declaringType == typeof(EsqlQueryableExtensions);

		ThrowIfUsingMembersReadFromSource(node, isQueryOperator: isQueryableMethod || isEsqlExtensionMethod);

		switch (methodName)
		{
			case nameof(EsqlQueryableExtensions.From) when isEsqlExtensionMethod:
				VisitFrom(node);
				break;

			case nameof(Queryable.Where) when isQueryableMethod:
				VisitWhere(node);
				break;

			case nameof(Queryable.Select) when isQueryableMethod:
				VisitSelect(node);
				break;

			case nameof(Queryable.OrderBy) when isQueryableMethod:
				VisitOrderBy(node, descending: false);
				break;

			case nameof(Queryable.OrderByDescending) when isQueryableMethod:
				VisitOrderBy(node, descending: true);
				break;

			case nameof(Queryable.ThenBy) when isQueryableMethod:
				VisitThenBy(node, descending: false);
				break;

			case nameof(Queryable.ThenByDescending) when isQueryableMethod:
				VisitThenBy(node, descending: true);
				break;

			case nameof(Queryable.Take) when isQueryableMethod:
				VisitTake(node);
				break;

			case nameof(Queryable.Skip) when isQueryableMethod:
				// Skip is not directly supported in ES|QL
				// For now, we'll throw an informative exception
				throw new NotSupportedException(
					$"'{nameof(Queryable.Skip)}' is not directly supported in ES|QL. Use SORT with pagination instead.");

			case nameof(Queryable.First) when isQueryableMethod:
			case nameof(Queryable.FirstOrDefault) when isQueryableMethod:
			case nameof(EsqlQueryableExtensions.FirstAsync) when isEsqlExtensionMethod:
			case nameof(EsqlQueryableExtensions.FirstOrDefaultAsync) when isEsqlExtensionMethod:
				VisitFirst(node);
				break;

			case nameof(Queryable.Single) when isQueryableMethod:
			case nameof(Queryable.SingleOrDefault) when isQueryableMethod:
			case nameof(EsqlQueryableExtensions.SingleAsync) when isEsqlExtensionMethod:
			case nameof(EsqlQueryableExtensions.SingleOrDefaultAsync) when isEsqlExtensionMethod:
				VisitSingle(node);
				break;

			case nameof(Queryable.Count) when isQueryableMethod:
			case nameof(Queryable.LongCount) when isQueryableMethod:
			case nameof(EsqlQueryableExtensions.CountAsync) when isEsqlExtensionMethod:
				VisitCount(node);
				break;

			case nameof(Queryable.Sum) when isQueryableMethod:
				VisitAggregation(node, "SUM");
				break;

			case nameof(Queryable.Average) when isQueryableMethod:
				VisitAggregation(node, "AVG");
				break;

			case nameof(Queryable.Min) when isQueryableMethod:
				VisitAggregation(node, "MIN");
				break;

			case nameof(Queryable.Max) when isQueryableMethod:
				VisitAggregation(node, "MAX");
				break;

			case nameof(Queryable.Any) when isQueryableMethod:
			case nameof(EsqlQueryableExtensions.AnyAsync) when isEsqlExtensionMethod:
				VisitAny(node);
				break;

			case nameof(Queryable.GroupBy) when isQueryableMethod:
				VisitGroupBy(node);
				break;

			case nameof(Queryable.Distinct) when isQueryableMethod:
				// Distinct can be handled with STATS ... BY all fields
				throw new NotSupportedException(
					$"'{nameof(Queryable.Distinct)}' is not directly supported. Consider using '{nameof(Queryable.GroupBy)}' instead.");

			case nameof(EsqlQueryableExtensions.Keep) when isEsqlExtensionMethod:
				VisitKeep(node);
				break;

			case nameof(EsqlQueryableExtensions.Drop) when isEsqlExtensionMethod:
				VisitDrop(node);
				break;

			case nameof(EsqlQueryableExtensions.Row) when isEsqlExtensionMethod:
				VisitRow(node);
				break;

			case nameof(EsqlQueryableExtensions.Completion) when isEsqlExtensionMethod:
				VisitCompletion(node);
				break;

			case nameof(EsqlQueryableExtensions.RawEsql) when isEsqlExtensionMethod:
				VisitRawEsql(node);
				break;

			case nameof(EsqlQueryableExtensions.LookupJoin) when isEsqlExtensionMethod:
			case nameof(EsqlQueryableExtensions.LeftJoin) when isEsqlExtensionMethod:
			case "LeftJoin" when isQueryableMethod:
				VisitLookupJoin(node);
				break;

			case nameof(EsqlQueryableExtensions.Fork) when isEsqlExtensionMethod:
				ForkFuse.TranslateFork(node);
				break;

			case nameof(EsqlQueryableExtensions.Fuse) when isEsqlExtensionMethod:
				ForkFuse.TranslateFuse(node);
				break;

			case nameof(Queryable.Join) when isQueryableMethod:
				VisitJoin(node);
				break;

			case nameof(Queryable.GroupJoin) when isQueryableMethod:
				VisitGroupJoin(node);
				break;

			case nameof(Queryable.SelectMany) when isQueryableMethod:
				VisitSelectMany(node);
				break;

			case nameof(Queryable.AsQueryable) when isQueryableMethod:
				// Transparent query shape conversion; no ES|QL command impact.
				break;

			default:
				// Options-carrying extension methods are defined by downstream executor
				// implementations (e.g. Elastic.Clients.Esql) with their own concrete options
				// types, so the core translator matches on the marker attribute rather than
				// method names or declaring types.
				if (node.Method.IsDefined(typeof(EsqlQueryOptionsMethodAttribute), inherit: false))
				{
					VisitQueryOptions(node);
					break;
				}

				throw new NotSupportedException($"Method '{declaringType?.Name}.{methodName}' is not supported in ES|QL translation.");
		}

		return node;
	}

	private void VisitWhere(MethodCallExpression node)
	{
		if (node.Arguments.Count < 2)
			return;

		var predicate = node.Arguments[1];
		if (predicate is UnaryExpression { Operand: LambdaExpression lambda })
		{
			var whereVisitor = new WhereClauseVisitor(Context);
			var condition = whereVisitor.Translate(lambda.Body);
			Context.Commands.Add(new WhereCommand(condition));
		}
	}

	private void VisitSelect(MethodCallExpression node)
	{
		if (node.Arguments.Count < 2)
			return;

		var selector = node.Arguments[1];
		if (selector is UnaryExpression { Operand: LambdaExpression lambda })
		{
			// Check if this Select follows a GroupBy (result selector for aggregations)
			if (_pendingGroupByKeySelector != null)
			{
				var groupByVisitor = new GroupByVisitor(Context);
				var statsCommand = groupByVisitor.Translate(_pendingGroupByKeySelector, lambda, _pendingGroupByElement);
				Context.Commands.Add(statsCommand);
				_pendingGroupByKeySelector = null;
				_pendingGroupByElement = null;
				ClearMetadataAfterStats();
				return;
			}

			// A Select that hands the row back as it is projects nothing: the rows, and what the projection before it reads
			// from the document, stay as they were. Translated, it would be a projection of no member, whose KEEP holds
			// only the metadata.
			if (IsIdentitySelector(lambda))
				return;

			// A computed single value is projected into the result column, as the member of a one-member row.
			ScalarSelectVisitor.ThrowIfConversionChangesTheValue(lambda, rowsAreObjects: RowsAreObjects(node.Arguments[0]));
			var kind = ScalarSelectVisitor.Classify(lambda);
			if (kind == ScalarSelectorKind.None)
				ScalarSelectVisitor.ThrowIfComputedAsAnotherType(lambda);

			var projectionVisitor = new SelectProjectionVisitor(Context);
			var result = kind == ScalarSelectorKind.Computed
				? projectionVisitor.TranslateValue(lambda.Body, ScalarSelectVisitor.ResultMemberOf(lambda.ReturnType))
				: projectionVisitor.Translate(lambda);

			// From here the rows are whatever the selector built, not the document. Raised after the translation, since
			// within this selector the parameter is still the row that came before.
			Context.HasProjected = true;

			ProjectionEmitter.Emit(result, retainMetadata: kind == ScalarSelectorKind.None);
		}
	}

	/// <summary>
	/// After a projection that reads members from <c>_source</c>, with <c>EsqlMetadata.SourceAs</c>, those members
	/// have no column, and when the document is the row only <c>_source</c> is left. An operator that would read
	/// one of them, or reshape the columns, has nothing to work on and is refused; limiting and counting the rows
	/// stay as they are.
	/// </summary>
	private void ThrowIfUsingMembersReadFromSource(MethodCallExpression node, bool isQueryOperator)
	{
		if (!isQueryOperator)
			return;

		ThrowIfUsingAMemberThatHoldsTheDocument(node);

		if (Context.SourceMembers.Count == 0)
			return;

		var methodName = node.Method.Name;
		const string sourceAs = TranslationExtensions.SourceAsName;

		switch (methodName)
		{
			case nameof(Queryable.Select):
				if (node.Arguments is [_, UnaryExpression { Operand: LambdaExpression selector }] && IsIdentitySelector(selector))
					return;

				throw new NotSupportedException(
					$"A Select after a projection that reads members with {sourceAs} is not supported: those members have no "
					+ "column for it to read. Project what is needed in that projection.");

			case nameof(EsqlQueryableExtensions.Keep) or nameof(EsqlQueryableExtensions.Drop)
				or nameof(EsqlQueryableExtensions.Fork) or nameof(EsqlQueryableExtensions.Fuse)
				or nameof(EsqlQueryableExtensions.LookupJoin) or nameof(EsqlQueryableExtensions.LeftJoin)
				or nameof(EsqlQueryableExtensions.Completion) or nameof(EsqlQueryableExtensions.RawEsql)
				or nameof(Queryable.Join) or nameof(Queryable.GroupJoin) or nameof(Queryable.SelectMany):
				throw new NotSupportedException(
					$"'{methodName}' after a projection that reads members with {sourceAs} is not supported. Apply it before the projection.");
		}

		var wholeRow = Context.SourceMembers.Any(member => member.IsTheRow);
		var columns = new HashSet<string>(Context.SourceMembers.Select(member => member.Column), StringComparer.Ordinal);

		foreach (var argument in node.Arguments.Skip(1))
		{
			if (argument is not UnaryExpression { Operand: LambdaExpression { Parameters: [var row] } lambda })
				continue;

			var read = new SourceMemberUseFinder(row, wholeRow: wholeRow, columns, Context).Find(lambda.Body);
			if (read is null)
				continue;

			throw new NotSupportedException(
				wholeRow
					? $"'{methodName}' cannot use {read}: after a projection that reads the whole row with {sourceAs}, the rows "
						+ $"hold only _source. Apply '{methodName}' before that projection."
					: $"'{methodName}' cannot use {read}, which the projection before it reads with {sourceAs} and which "
						+ $"therefore has no column. Apply '{methodName}' before that projection."
			);
		}
	}

	/// <summary>Finds a use of the row, in a lambda after a projection that reads _source, that has no column to read.</summary>
	private sealed class SourceMemberUseFinder(
		ParameterExpression row,
		bool wholeRow,
		HashSet<string> columns,
		EsqlTranslationContext context) : ExpressionVisitor
	{
		private Expression? _found;

		public Expression? Find(Expression body)
		{
			_ = Visit(body);
			return _found;
		}

		protected override Expression VisitMember(MemberExpression node)
		{
			if (_found is null && node.Expression?.UnwrapConvertExpressions() == row
				&& (wholeRow || columns.Contains(node.ResolveFieldName(context.Metadata))))
			{
				_found = node;
				return node;
			}

			return base.VisitMember(node);
		}

		protected override Expression VisitParameter(ParameterExpression node)
		{
			if (_found is null && wholeRow && node == row)
				_found = node;

			return node;
		}
	}

	// The operators whose selectors build the rows after them: there a member that holds the whole document would be
	// read as an object of columns, as document.*, which a _source is not.
	private static readonly HashSet<string> Projections =
	[
		nameof(Queryable.Select),
		nameof(Queryable.SelectMany),
		nameof(Queryable.Join),
		nameof(Queryable.GroupJoin),
		nameof(EsqlQueryableExtensions.LookupJoin),
		nameof(EsqlQueryableExtensions.LeftJoin)
	];

	/// <summary>
	/// After a projection that takes the whole document into a member by a <c>RENAME</c> of <c>_source</c>, the member's
	/// column holds the document, and the members inside it have none: ES|QL reads no member of a <c>_source</c>. An
	/// operator that reads one, as in <c>Where(x =&gt; x.Document.Total &gt; 0)</c>, is refused rather than sent, and so is
	/// a later Select or join that uses the member at all, which would read it as an object of columns.
	/// </summary>
	private void ThrowIfUsingAMemberThatHoldsTheDocument(MethodCallExpression node)
	{
		if (Context.MembersHoldingTheDocument.Count == 0)
			return;

		var methodName = node.Method.Name;
		var finder = new DocumentMemberUseFinder(Context.MembersHoldingTheDocument, wholeMember: Projections.Contains(methodName));
		foreach (var argument in node.Arguments.Skip(1))
		{
			if (argument is not UnaryExpression { Operand: LambdaExpression lambda } || finder.Find(lambda.Body) is not { } use)
				continue;

			var advice = methodName == nameof(Queryable.Select)
				? "Project what is needed in that projection."
				: $"Apply '{methodName}' before that projection.";
			throw new NotSupportedException(finder.FoundTheMember
				? $"'{methodName}' cannot use {use}, into which the projection before it takes the whole document: a later "
					+ $"projection would read it as an object of columns, which a _source is not. {advice}"
				: $"'{methodName}' cannot use {use}: the projection before it takes the whole document into {use.Expression}, "
					+ $"whose members have no column of their own. {advice}");
		}
	}

	/// <summary>
	/// Finds a member read inside a document that a member of the row holds whole, in a lambda or in the lambdas nested in
	/// it, such as the selector of an aggregate; with <c>wholeMember</c>, a use of that member itself as well. The members
	/// are matched by their path as the projection names them, not by their column, which a member of a value, such as the
	/// length of a string, does not have.
	/// </summary>
	private sealed class DocumentMemberUseFinder(List<DocumentPath> membersHoldingTheDocument, bool wholeMember) : ExpressionVisitor
	{
		private MemberExpression? _found;

		/// <summary>True when what was found is a member that holds the document, not a member read inside one.</summary>
		public bool FoundTheMember { get; private set; }

		public MemberExpression? Find(Expression body)
		{
			_found = null;
			FoundTheMember = false;
			_ = Visit(body);
			return _found;
		}

		protected override Expression VisitMember(MemberExpression node)
		{
			if (_found is null && node.Expression?.UnwrapConvertExpressions() is MemberExpression holder && HoldsTheDocument(holder))
			{
				_found = node;
				return node;
			}

			if (_found is null && wholeMember && HoldsTheDocument(node))
			{
				_found = node;
				FoundTheMember = true;
				return node;
			}

			return base.VisitMember(node);
		}

		private bool HoldsTheDocument(MemberExpression member) =>
			DocumentPath.ChainOf(member) is { } chain && membersHoldingTheDocument.Exists(path => path.Is(chain));
	}

	/// <summary>
	/// A selector that returns its parameter, possibly through a conversion to a type the row already is, such as
	/// <c>object</c>, a base type or its own nullable form. A conversion that can change the value, as a numeric one or one
	/// an operator defines, makes the selector a projection of its own, which is checked and translated as such.
	/// </summary>
	private static bool IsIdentitySelector(LambdaExpression lambda)
	{
		var body = lambda.Body;

		while (body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked, Method: null } convert
			&& (convert.Type.IsAssignableFrom(convert.Operand.Type) || Nullable.GetUnderlyingType(convert.Type) == convert.Operand.Type))
			body = convert.Operand;

		return lambda.Parameters.Count == 1 && body == lambda.Parameters[0];
	}

	private void VisitOrderBy(MethodCallExpression node, bool descending)
	{
		if (node.Arguments.Count < 2)
			return;

		var keySelector = node.Arguments[1];
		if (keySelector is UnaryExpression unary && unary.Operand is LambdaExpression lambda)
		{
			var fieldName = ExtractSortExpression(lambda.Body);
			Context.Commands.Add(new SortCommand(new SortField(fieldName, descending)));
		}
	}

	private void VisitThenBy(MethodCallExpression node, bool descending)
	{
		if (node.Arguments.Count < 2)
			return;

		var keySelector = node.Arguments[1];
		if (keySelector is UnaryExpression unary && unary.Operand is LambdaExpression lambda)
		{
			var fieldName = ExtractSortExpression(lambda.Body);

			if (Context.Commands.Count > 0 && Context.Commands[^1] is SortCommand lastSort)
			{
				var allFields = lastSort.Fields.ToList();
				allFields.Add(new SortField(fieldName, descending));
				Context.Commands[^1] = new SortCommand(allFields);
			}
			else
				Context.Commands.Add(new SortCommand(new SortField(fieldName, descending)));
		}
	}

	private string ExtractSortExpression(Expression expression)
	{
		expression = expression.UnwrapConvertExpressions();

		// EsqlMetadata.X marker access -> emit underscore-prefixed identifier.
		if (expression is MemberExpression { Expression: null, Member: { } metaMember }
			&& metaMember.DeclaringType == typeof(EsqlMetadata))
			return Context.ResolveMetadataMemberOrThrow(metaMember.Name);

		if (expression is MethodCallExpression methodCall && methodCall.Method.DeclaringType != typeof(GeneralPurposeExtensions))
		{
			var translated = EsqlFunctionTranslator.TryTranslateMethodCall(methodCall, ExtractSortExpression);
			return translated ?? throw new NotSupportedException(
				$"Method {methodCall.Method.DeclaringType?.Name}.{methodCall.Method.Name} is not supported in ORDER BY.");
		}

		if (expression.SupportsEvaluation())
			return Context.FormatValue(ExpressionConstantResolver.Resolve(expression));

		return expression.ResolveFieldName(Context.Metadata);
	}

	private void VisitTake(MethodCallExpression node)
	{
		if (node.Arguments.Count < 2)
			return;

		var countArg = node.Arguments[1];
		if (countArg is ConstantExpression constant && constant.Value is int count)
			Context.Commands.Add(new LimitCommand(count));
		else if (ExpressionConstantResolver.Resolve(countArg) is int resolved)
			Context.Commands.Add(new LimitCommand(resolved));
		else
			throw new NotSupportedException(
				"'Take' with a non-int count (e.g. the 'Take(Range)' overload) is not supported in ES|QL. Use 'Take(int)' instead.");
	}

	private void VisitFirst(MethodCallExpression node)
	{
		// Add WHERE clause if predicate provided
		if (node.Arguments.Count >= 2)
		{
			var predicate = node.Arguments[1];
			if (predicate is UnaryExpression unary && unary.Operand is LambdaExpression lambda)
			{
				var whereVisitor = new WhereClauseVisitor(Context);
				var condition = whereVisitor.Translate(lambda.Body);
				Context.Commands.Add(new WhereCommand(condition));
			}
		}

		Context.Commands.Add(new LimitCommand(1));
	}

	private void VisitSingle(MethodCallExpression node)
	{
		// Add WHERE clause if predicate provided
		if (node.Arguments.Count >= 2)
		{
			var predicate = node.Arguments[1];
			if (predicate is UnaryExpression { Operand: LambdaExpression lambda })
			{
				var whereVisitor = new WhereClauseVisitor(Context);
				var condition = whereVisitor.Translate(lambda.Body);
				Context.Commands.Add(new WhereCommand(condition));
			}
		}

		// Limit to 2 to detect multiple results
		Context.Commands.Add(new LimitCommand(2));
	}

	private void VisitCount(MethodCallExpression node)
	{
		// Add WHERE clause if predicate provided
		if (node.Arguments.Count >= 2)
		{
			var predicate = node.Arguments[1];
			if (predicate is UnaryExpression { Operand: LambdaExpression lambda })
			{
				var whereVisitor = new WhereClauseVisitor(Context);
				var condition = whereVisitor.Translate(lambda.Body);
				Context.Commands.Add(new WhereCommand(condition));
			}
		}

		Context.Commands.Add(new StatsCommand(["count = COUNT(*)"]));
		ClearMetadataAfterStats();
	}

	private void VisitAggregation(MethodCallExpression node, string function)
	{
		var fieldName = "*";

		if (node.Arguments.Count >= 2)
		{
			var selector = node.Arguments[1];
			if (selector is UnaryExpression unary && unary.Operand is LambdaExpression lambda)
				fieldName = ExtractFieldName(lambda.Body);
		}
		// Sum(), Max() and the like after a Select returning a single value aggregate the column it is held in.
		else if (_scalarSelects.SingleValueColumnOf(node.Arguments[0]) is { } column)
			fieldName = ExtractFieldName(column);

		var resultName = function.ToLowerInvariant();
		Context.Commands.Add(new StatsCommand([$"{resultName} = {function}({fieldName})"]));
		ClearMetadataAfterStats();
	}

	/// <summary>
	/// After a STATS command, document metadata fields are no longer accessible to subsequent
	/// commands per ES|QL semantics. Clear active metadata to reflect that.
	/// </summary>
	private void ClearMetadataAfterStats()
	{
		Context.ActiveMetadata = MetadataField.None;
		Context.ForkActive = false;
	}

	private void VisitAny(MethodCallExpression node)
	{
		// Add WHERE clause if predicate provided
		if (node.Arguments.Count >= 2)
		{
			var predicate = node.Arguments[1];
			if (predicate is UnaryExpression unary && unary.Operand is LambdaExpression lambda)
			{
				var whereVisitor = new WhereClauseVisitor(Context);
				var condition = whereVisitor.Translate(lambda.Body);
				Context.Commands.Add(new WhereCommand(condition));
			}
		}

		Context.Commands.Add(new StatsCommand(["result = COUNT(*)"]));
		Context.Commands.Add(new EvalCommand("result = result > 0"));
	}

	private void VisitGroupBy(MethodCallExpression node)
	{
		if (node.Arguments.Count < 2)
			return;

		if (node.Arguments[1] is not UnaryExpression { Operand: LambdaExpression lambda })
			return;

		static NotSupportedException ResultSelectorNotSupported() =>
			new(
				"GroupBy with a result selector is not supported. " +
				"Project the key and aggregations in a subsequent Select instead, " +
				"e.g. '.GroupBy(x => x.Field).Select(g => new { g.Key, Count = g.Count() })'.");

		// The rows of a single value group that value, in the column that holds it.
		var element = _scalarSelects.SingleValueColumnOf(node.Arguments[0]);

		if (node.Arguments.Count > 2)
		{
			// A comparer (or any other non-lambda) can trail every GroupBy overload; classify it
			// before the arity check so 4-arg comparer forms do not get the result-selector message.
			if (node.Arguments[^1] is not UnaryExpression { Operand: LambdaExpression })
				throw new NotSupportedException(
					"GroupBy with an IEqualityComparer or other non-lambda argument is not supported. " +
					"Use a plain key selector, e.g. '.GroupBy(x => x.Field)'.");

			if (node.Arguments.Count > 3)
				throw ResultSelectorNotSupported();

			if (node.Arguments[2] is not UnaryExpression { Operand: LambdaExpression extraLambda })
				throw ResultSelectorNotSupported();

			if (extraLambda.Parameters.Count != 1)
				throw ResultSelectorNotSupported();

			var elementBody = extraLambda.Body.UnwrapConvertExpressions();

			// x => x selects the group element itself, which is what a missing element selector means.
			if (elementBody is not ParameterExpression)
			{
				if (elementBody is not MemberExpression)
					throw new NotSupportedException(
						"GroupBy element selectors are limited to a single field access (e.g. '.GroupBy(x => x.Key, x => x.Field)'); " +
						"project composite values in a subsequent Select instead.");

				element = extraLambda.Body;
			}
		}

		// Store the selectors for combining with the subsequent Select into STATS...BY.
		// Overwrite unconditionally: a later GroupBy without an element selector must not inherit a stale one.
		_pendingGroupByKeySelector = lambda;
		_pendingGroupByElement = element;
	}

	private void VisitFrom(MethodCallExpression node)
	{
		if (node.Arguments.Count < 2)
			throw new NotSupportedException();

		var indexPatternExpression = node.Arguments[1];
		var indexPattern = ExpressionConstantResolver.Resolve(indexPatternExpression);

		if (indexPattern is not string indexPatternString)
			throw new NotSupportedException("The index pattern only supports string constants.");

		var metadata = MetadataField.None;
		if (node.Arguments.Count >= 3)
		{
			var resolved = ExpressionConstantResolver.Resolve(node.Arguments[2]);
			if (resolved is MetadataField flags)
				metadata = flags;
		}

		if (Context.Commands.OfType<SourceCommand>().Any())
			throw new InvalidOperationException("A source command (FROM or ROW) already exists.");

		Context.Commands.Insert(0, new FromCommand(indexPatternString, metadata));
		Context.ActiveMetadata = metadata;
	}

	private void VisitKeep(MethodCallExpression node)
	{
		if (node.Arguments.Count < 2)
			return;

		var arg = node.Arguments[1];

		// String params overload: Keep("field1", "field2")
		if (arg is ConstantExpression { Value: string[] fields })
		{
			Context.Commands.Add(new KeepCommand(fields));
			return;
		}

		// Lambda selector overload: Keep(l => l.Field1, l => l.Field2)
		if (arg is NewArrayExpression arrayExpr)
		{
			var fieldNames = ExtractFieldsFromSelectors(arrayExpr);
			Context.Commands.Add(new KeepCommand(fieldNames));
			return;
		}

		// Projection overload: Keep(l => new { l.Field1, Alias = l.Field2 })
		if (arg is UnaryExpression { Operand: LambdaExpression lambda })
		{
			var projectionVisitor = new SelectProjectionVisitor(Context);
			var result = projectionVisitor.Translate(lambda);
			ProjectionEmitter.Emit(result);
		}
	}

	private void VisitDrop(MethodCallExpression node)
	{
		if (node.Arguments.Count < 2)
			return;

		var arg = node.Arguments[1];

		// String params overload: Drop("field1", "field2")
		if (arg is ConstantExpression { Value: string[] fields })
		{
			Context.Commands.Add(new DropCommand(fields));
			return;
		}

		// Lambda selector overload: Drop(l => l.Field1, l => l.Field2)
		if (arg is NewArrayExpression arrayExpr)
		{
			var fieldNames = ExtractFieldsFromSelectors(arrayExpr);
			Context.Commands.Add(new DropCommand(fieldNames));
		}
	}

	private void VisitRow(MethodCallExpression node)
	{
		if (node.Arguments.Count < 2)
			return;

		var arg = node.Arguments[1];
		if (arg is not UnaryExpression { Operand: LambdaExpression lambda })
			throw new NotSupportedException("Row requires a lambda expression.");

		if (lambda.Body is not NewExpression newExpr)
			throw new NotSupportedException("Row lambda must return an anonymous object (new { ... }).");

		var expressions = new List<string>();
		var members = newExpr.Members ?? throw new NotSupportedException("Row lambda must provide named members.");
		for (var i = 0; i < newExpr.Arguments.Count; i++)
		{
			var name = members[i].Name;
			var value = ExpressionConstantResolver.Resolve(newExpr.Arguments[i]);
			var formatted = Context.GetValueOrParameterName(name, value);
			expressions.Add($"{EsqlIdentifier.EscapeColumnName(name)} = {formatted}");
		}

		if (Context.Commands.OfType<SourceCommand>().Any())
			throw new InvalidOperationException("A source command (FROM or ROW) already exists.");

		Context.Commands.Insert(0, new RowCommand(expressions));
	}

	private void VisitCompletion(MethodCallExpression node)
	{
		if (node.Arguments.Count < 4)
			return;

		var promptArg = node.Arguments[1];
		var inferenceIdArg = node.Arguments[2];
		var columnArg = node.Arguments[3];

		var inferenceId = ExpressionConstantResolver.Resolve(inferenceIdArg) as string
			?? throw new NotSupportedException("The inferenceId parameter must be a string constant.");

		var column = ExpressionConstantResolver.Resolve(columnArg) as string;

		// Lambda overload: Completion(l => l.Field, inferenceId, column)
		if (promptArg is UnaryExpression { Operand: LambdaExpression lambda })
		{
			var fieldName = ExtractFieldName(lambda.Body);
			Context.Commands.Add(new CompletionCommand(fieldName, inferenceId, column));
			return;
		}

		// String overload: Completion("fieldName", inferenceId, column)
		if (ExpressionConstantResolver.Resolve(promptArg) is string prompt)
			Context.Commands.Add(new CompletionCommand(prompt, inferenceId, column));
	}

	private void VisitRawEsql(MethodCallExpression node)
	{
		if (node.Arguments.Count < 2)
			return;

		if (ExpressionConstantResolver.Resolve(node.Arguments[1]) is not string rawEsql)
			throw new NotSupportedException("RawEsql requires a string fragment.");

		var fragments = NormalizeRawFragments(rawEsql);
		foreach (var fragment in fragments)
			Context.Commands.Add(new RawFragmentCommand(fragment));

		Context.ElementType = ResolveQueryableElementType(node.Method.ReturnType) ?? Context.ElementType;
	}

	private void VisitQueryOptions(MethodCallExpression node)
	{
		if (node.Arguments.Count < 2)
			return;

		// The core WithOptions overload carries the typed protocol options; downstream executors
		// define their own overloads with executor-specific types, so dispatch on the constant's
		// type. Each slot may be set only once per chain, so guard the target slot independently.
		var value = ExpressionConstantResolver.Resolve(node.Arguments[1]);

		if (value is EsqlQueryOptions queryOptions)
		{
			if (Context.QueryOptions is not null)
				throw new InvalidOperationException(
					$"Query options were already set earlier in this query chain; '{node.Method.Name}' can only be called once per query.");

			Context.QueryOptions = queryOptions;
		}
		else
		{
			if (Context.ExecutorOptions is not null)
				throw new InvalidOperationException(
					$"Query options were already set earlier in this query chain; '{node.Method.Name}' can only be called once per query.");

			Context.ExecutorOptions = value;
		}
	}

	private static IReadOnlyList<string> NormalizeRawFragments(string rawEsql)
	{
		if (string.IsNullOrWhiteSpace(rawEsql))
			throw new NotSupportedException("RawEsql requires at least one non-empty fragment.");

		var normalized = rawEsql.Replace("\r\n", "\n")
			.Replace('\r', '\n');

		var fragments = normalized
			.Split('\n')
			.Select(NormalizeRawFragmentLine)
			.Where(fragment => !string.IsNullOrEmpty(fragment))
			.Select(fragment => fragment!)
			.ToList();

		if (fragments.Count == 0)
			throw new NotSupportedException("RawEsql requires at least one non-empty fragment.");

		return fragments;
	}

	private static string? NormalizeRawFragmentLine(string line)
	{
		var trimmed = line.Trim();
		if (trimmed.Length == 0)
			return null;

		if (trimmed[0] == '|')
			trimmed = trimmed[1..].TrimStart();

		return trimmed.Length == 0 ? null : trimmed;
	}

	private static Type? ResolveQueryableElementType(Type returnType)
	{
		var queryableType = TypeHelper.FindGenericType(typeof(IQueryable<>), returnType);
		return queryableType?.GetGenericArguments()[0];
	}

	/// <summary>
	/// Whether the rows a Select reads are objects, members and all: the documents of the <c>FROM</c>, or what a projection
	/// that builds an object, or takes the whole document, made of them, through the operators that hand the rows on as
	/// they are, a Select that hands the row back as another type it already is included. Rows that a Select of a single
	/// value made, as <c>Select(q =&gt; q.Quantity)</c>, hold that value, whatever its type; rows of any other kind, as
	/// those of a join or of a raw fragment, are not judged.
	/// </summary>
	private static bool RowsAreObjects(Expression source)
	{
		var current = source;
		while (current is MethodCallExpression { Arguments.Count: > 0 } call && HandsTheRowsOn(call))
			current = call.Arguments[0];

		return current switch
		{
			ConstantExpression constant => ResolveQueryableElementType(constant.Type) is { } element && !TypeHelper.IsSingleValueType(element),
			MethodCallExpression { Method.Name: nameof(Queryable.Select), Arguments: [_, UnaryExpression { Operand: LambdaExpression selector }] } =>
				selector.Body is NewExpression or MemberInitExpression || selector.Body.IsSourceAsCall(),
			_ => false
		};
	}

	// an operator whose rows are those of its source: a Select that hands the row back, whatever type it declares it as,
	// such as object or a base type, or any other operator that keeps the type of the rows
	private static bool HandsTheRowsOn(MethodCallExpression call) =>
		call.Method.Name == nameof(Queryable.Select)
			? call.Arguments is [_, UnaryExpression { Operand: LambdaExpression selector }] && IsIdentitySelector(selector)
			: ResolveQueryableElementType(call.Type) is { } element && element == ResolveQueryableElementType(call.Arguments[0].Type);

	private void VisitLookupJoin(MethodCallExpression node)
	{
		var lookupIndex = ExtractLookupIndex(node.Arguments[1].UnwrapConvertExpressions());

		string onCondition;
		Expression resultSelectorArg;

		if (node.Arguments.Count == 5)
		{
			// Key-selector variant: args are [source, inner/index, outerKey, innerKey, resultSelector]
			var outerKeyArg = node.Arguments[2];
			var innerKeyArg = node.Arguments[3];
			resultSelectorArg = node.Arguments[4];

			var outerField = ExtractFieldFromQuotedLambda(outerKeyArg);
			var innerField = ExtractFieldFromQuotedLambda(innerKeyArg);

			onCondition = outerField == innerField
				? outerField
				: $"{outerField} == {innerField}";
		}
		else
		{
			// Predicate variant: args are [source, inner/index, onCondition, resultSelector]
			var predicateArg = node.Arguments[2];
			resultSelectorArg = node.Arguments[3];

			if (predicateArg is not UnaryExpression { Operand: LambdaExpression lambda })
				throw new NotSupportedException("The ON condition must be a lambda expression.");

			var whereVisitor = new WhereClauseVisitor(Context);
			onCondition = whereVisitor.Translate(lambda.Body);
		}

		JoinTranslator.EmitJoin(lookupIndex, onCondition, resultSelectorArg);
	}

	private void VisitJoin(MethodCallExpression node)
	{
		var lookupIndex = ExtractLookupIndex(node.Arguments[1].UnwrapConvertExpressions());
		var resultSelectorArg = node.Arguments[4];

		var outerField = ExtractFieldFromQuotedLambda(node.Arguments[2]);
		var innerField = ExtractFieldFromQuotedLambda(node.Arguments[3]);

		var onCondition = outerField == innerField
			? outerField
			: $"{outerField} == {innerField}";

		JoinTranslator.EmitJoin(lookupIndex, onCondition, resultSelectorArg, whereNotNullField: innerField);
	}

	private void VisitGroupJoin(MethodCallExpression node)
	{
		if (_pendingGroupJoin is not null)
			throw new NotSupportedException("GroupJoin must be followed by SelectMany with DefaultIfEmpty() to form a left outer join pattern.");

		if (node.Arguments.Count < 5)
			throw new NotSupportedException("GroupJoin requires 5 arguments.");

		var innerSource = node.Arguments[1];
		var outerKeyArg = node.Arguments[2];
		var innerKeyArg = node.Arguments[3];
		var resultSelectorArg = node.Arguments[4];

		if (outerKeyArg is not UnaryExpression { Operand: LambdaExpression outerKey })
			throw new NotSupportedException("Expected a lambda expression for outer key selector.");

		if (innerKeyArg is not UnaryExpression { Operand: LambdaExpression innerKey })
			throw new NotSupportedException("Expected a lambda expression for inner key selector.");

		if (resultSelectorArg is not UnaryExpression { Operand: LambdaExpression resultSelector })
			throw new NotSupportedException("Expected a lambda expression for GroupJoin result selector.");

		_pendingGroupJoin = new PendingGroupJoin(innerSource, outerKey, innerKey, resultSelector);
	}

	private void VisitSelectMany(MethodCallExpression node)
	{
		if (_pendingGroupJoin is null)
			throw new NotSupportedException("SelectMany is only supported as part of a left outer join pattern (GroupJoin + SelectMany with DefaultIfEmpty).");

		if (node.Arguments.Count < 3)
			throw new NotSupportedException("SelectMany requires a collection selector and result selector for the join pattern.");

		var collectionSelectorArg = node.Arguments[1];
		var resultSelectorArg = node.Arguments[2];

		if (collectionSelectorArg is not UnaryExpression { Operand: LambdaExpression collectionSelector })
			throw new NotSupportedException("Expected a lambda expression for collection selector.");

		if (!IsDefaultIfEmptyCall(collectionSelector.Body))
			throw new NotSupportedException("SelectMany is only supported with DefaultIfEmpty() for the left outer join pattern.");

		var pending = _pendingGroupJoin;
		_pendingGroupJoin = null;

		var lookupIndex = ExtractLookupIndex(pending.InnerSource.UnwrapConvertExpressions());

		var outerField = ExtractFieldName(pending.OuterKeySelector.Body);
		var innerField = ExtractFieldName(pending.InnerKeySelector.Body);

		var onCondition = outerField == innerField
			? outerField
			: $"{outerField} == {innerField}";

		if (resultSelectorArg is UnaryExpression { Operand: LambdaExpression resultLambda }
			&& resultLambda.Body is not ParameterExpression)
		{
			var rewrittenLambda = RewriteGroupJoinResultSelector(pending.ResultSelector, resultLambda);

			// Wrap the rewritten lambda back into a UnaryExpression so JoinTranslator.EmitJoin can unwrap it
			var quotedLambda = Expression.Quote(rewrittenLambda);
			JoinTranslator.EmitJoin(lookupIndex, onCondition, quotedLambda);
		}
		else
		{
			JoinTranslator.EmitJoinWithoutProjection(lookupIndex, onCondition);
		}
	}

	private static bool IsDefaultIfEmptyCall(Expression expression) =>
		expression is MethodCallExpression { Method.Name: "DefaultIfEmpty" };

	/// <summary>
	/// Rewrites the SelectMany result selector so it references outer/inner parameters directly,
	/// instead of going through the intermediate anonymous type created by GroupJoin.
	/// </summary>
	/// <remarks>
	/// GroupJoin produces <c>(outer, innerCollection) => new { c = outer, ps = innerCollection }</c>.
	/// SelectMany then has <c>(temp, p) => new { temp.c.Name, p.Price }</c>.
	/// This method rewrites the SelectMany lambda into <c>(outer, inner) => new { outer.Name, inner.Price }</c>
	/// so that <see cref="SelectProjectionVisitor"/> can process it identically to a <c>LeftJoin</c> result selector.
	/// </remarks>
	[UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Expression tree construction for GroupJoin rewriting; types are statically known.")]
	private static LambdaExpression RewriteGroupJoinResultSelector(LambdaExpression groupJoinResultSelector, LambdaExpression selectManyResultSelector)
	{
		if (groupJoinResultSelector.Body is not NewExpression groupJoinNew || groupJoinNew.Members is null)
			throw new NotSupportedException("GroupJoin result selector must create an anonymous type.");

		var groupJoinOuterParam = groupJoinResultSelector.Parameters[0];

		string? outerMemberName = null;
		for (var i = 0; i < groupJoinNew.Arguments.Count; i++)
		{
			if (groupJoinNew.Arguments[i] == groupJoinOuterParam)
			{
				outerMemberName = groupJoinNew.Members[i].Name;
				break;
			}
		}

		if (outerMemberName is null)
			throw new NotSupportedException("Could not identify the outer entity member in the GroupJoin result selector.");

		var selectManyTempParam = selectManyResultSelector.Parameters[0];
		var selectManyInnerParam = selectManyResultSelector.Parameters[1];

		var newOuterParam = Expression.Parameter(groupJoinOuterParam.Type, "outer");
		var newInnerParam = Expression.Parameter(selectManyInnerParam.Type, "inner");

		var rewriter = new GroupJoinResultRewriter(selectManyTempParam, outerMemberName, selectManyInnerParam, newOuterParam, newInnerParam);
		var rewrittenBody = rewriter.Visit(selectManyResultSelector.Body);

		return Expression.Lambda(rewrittenBody, newOuterParam, newInnerParam);
	}

	/// <summary>
	/// Replaces member accesses through the GroupJoin intermediate type with direct parameter references.
	/// <c>temp.c</c> becomes <c>outerParam</c> and <c>p</c> becomes <c>innerParam</c>.
	/// </summary>
	private sealed class GroupJoinResultRewriter(
		ParameterExpression tempParam,
		string outerMemberName,
		ParameterExpression originalInnerParam,
		ParameterExpression newOuterParam,
		ParameterExpression newInnerParam
	) : ExpressionVisitor
	{
		protected override Expression VisitMember(MemberExpression node)
		{
			if (node.Expression == tempParam && node.Member.Name == outerMemberName)
				return newOuterParam;

			return base.VisitMember(node);
		}

		protected override Expression VisitParameter(ParameterExpression node) =>
			node == originalInnerParam ? newInnerParam : base.VisitParameter(node);
	}

	private string ExtractLookupIndex(Expression innerExpression)
	{
		if (innerExpression is ConstantExpression { Value: string indexName })
			return indexName;

		// Unwrap: if it's a ConstantExpression wrapping a queryable, use the queryable's expression
		if (innerExpression is ConstantExpression { Value: IQueryable innerQueryable })
			innerExpression = innerQueryable.Expression;

		var innerVisitor = new EsqlExpressionVisitor(Provider, inlineParameters);
		var innerQuery = innerVisitor.Translate(innerExpression);
		var from = innerQuery.From;

		if (from is null || string.IsNullOrEmpty(from.IndexPattern))
			throw new NotSupportedException("The lookup source must specify an index using '.From(\"index_name\")'.");

		if (innerQuery.Commands.Any(c => c is not FromCommand))
			throw new NotSupportedException("The lookup source must contain only a FROM command.");

		return from.IndexPattern;
	}

	private string ExtractFieldFromQuotedLambda(Expression arg)
	{
		if (arg is not UnaryExpression { Operand: LambdaExpression lambda })
			throw new NotSupportedException("Expected a lambda expression for key selector.");

		return ExtractFieldName(lambda.Body);
	}

	private List<string> ExtractFieldsFromSelectors(NewArrayExpression arrayExpr)
	{
		var fieldNames = new List<string>();
		foreach (var element in arrayExpr.Expressions)
		{
			if (element is UnaryExpression { Operand: LambdaExpression selectorLambda })
				fieldNames.Add(ResolveSelectorFieldName(selectorLambda.Body));
		}
		return fieldNames;
	}

	private string ResolveSelectorFieldName(Expression expression)
	{
		expression = expression.UnwrapConvertExpressions();

		var fieldName = expression.ResolveFieldName(Context.Metadata);
		if (expression is not MemberExpression member)
			return fieldName;

		if (!ExpressionTranslationHelpers.IsObjectSelectionType(member.Type))
			return fieldName;

		return $"{fieldName}.*";
	}

	private string ExtractFieldName(Expression expression) =>
		expression.ResolveFieldName(Context.Metadata);
}
