// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Elastic.Esql.Execution;
using Elastic.Esql.Extensions;
using Elastic.Esql.Generation;
using Elastic.Esql.Materialization;
using Elastic.Esql.QueryModel;
using Elastic.Esql.QueryModel.Commands;
using Elastic.Esql.Translation;
using Elastic.Esql.Validation;

namespace Elastic.Esql.Core;

/// <summary>
/// The ES|QL query provider. Translates LINQ expressions to ES|QL and executes them
/// via an <see cref="IEsqlQueryExecutor"/> when one is supplied.
/// </summary>
public sealed class EsqlQueryProvider : IQueryProvider
{
	private readonly IEsqlQueryExecutor _executor;
	private readonly EsqlResponseReader _reader;
	private readonly ConcurrentDictionary<string, EsqlResponseReader> _sourceReaders = new(StringComparer.Ordinal);

	/// <summary>Centralized STJ metadata manager with provider-scoped caching.</summary>
	internal JsonMetadataManager Metadata { get; }

	/// <summary>Optional interceptor invoked after translation but before formatting and execution.</summary>
	public IEsqlQueryInterceptor? Interceptor { get; init; }

	/// <summary>Creates a translation-only provider using default camelCase JSON options.</summary>
	public EsqlQueryProvider() : this(CreateDefaultJsonOptions()) { }

	/// <summary>Creates a translation-only provider using the provided <see cref="JsonSerializerOptions"/>.</summary>
	public EsqlQueryProvider(JsonSerializerOptions options)
		: this(options, ThrowingQueryExecutor.Instance) { }

	/// <summary>Creates a translation-only provider from a source-generated <see cref="JsonSerializerContext"/>.</summary>
	public EsqlQueryProvider(JsonSerializerContext context)
		: this(context, ThrowingQueryExecutor.Instance) { }

	/// <summary>Creates an execution-capable provider using the provided <see cref="JsonSerializerOptions"/> and executor.</summary>
	public EsqlQueryProvider(JsonSerializerOptions options, IEsqlQueryExecutor executor)
	{
		Verify.NotNull(options);
		Verify.NotNull(executor);

		Metadata = new JsonMetadataManager(options);
		_reader = new EsqlResponseReader(Metadata);
		_executor = executor;
	}

	/// <summary>Creates an execution-capable provider from a source-generated <see cref="JsonSerializerContext"/> and executor.</summary>
	public EsqlQueryProvider(JsonSerializerContext context, IEsqlQueryExecutor executor)
		: this(ResolveOptions(context), executor) { }

	/// <inheritdoc/>
	/// <remarks>
	/// This non-generic overload instantiates <c>EsqlQueryable&lt;T&gt;</c> for a runtime-discovered element type
	/// and is not supported under Native AOT or trimming. Use <see cref="CreateQuery{TElement}(Expression)"/> instead.
	/// </remarks>
	[UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The generic CreateQuery<TElement> is the supported AOT-safe path. This non-generic IQueryProvider bridge requires runtime type instantiation and is documented as unsupported under Native AOT.")]
	public IQueryable CreateQuery(Expression expression)
	{
		Verify.NotNull(expression);

		var elementType = GetElementType(expression)
						  ?? throw new ArgumentException("Expression does not represent a queryable sequence.", nameof(expression));

		var queryableType = typeof(EsqlQueryable<>).MakeGenericType(elementType);

		try
		{
			var instance = Activator.CreateInstance(queryableType, this, expression);
			if (instance is IQueryable queryable)
				return queryable;

			throw new InvalidOperationException($"Unable to create queryable instance for '{queryableType.FullName}'.");
		}
		catch (TargetInvocationException ex) when (ex.InnerException is not null)
		{
			ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
			throw; // unreachable
		}
	}

	/// <inheritdoc/>
	public IQueryable<TElement> CreateQuery<TElement>(Expression expression)
	{
		Verify.NotNull(expression);

		return new EsqlQueryable<TElement>(this, expression);
	}

	/// <inheritdoc/>
	public object? Execute(Expression expression)
	{
		Verify.NotNull(expression);

		return ExecuteCore<object?>(expression);
	}

	/// <inheritdoc/>
	public TResult Execute<TResult>(Expression expression)
	{
		Verify.NotNull(expression);

		return ExecuteCore<TResult>(expression);
	}

	/// <summary>
	/// Executes a query synchronously and returns the raw response body. The explicit <paramref name="format"/> overrides the
	/// query model's format; when both are unset, JSON is requested. Used by extension methods.
	/// </summary>
	internal IEsqlResponse Execute(Expression expression, EsqlFormat? format)
	{
		var (esql, query) = TranslateAndFormat(expression);
		return _executor.ExecuteQuery(BuildRequest(esql, query, format ?? query.Format ?? EsqlFormat.Json));
	}

	/// <summary>Asynchronously executes a scalar query represented by a specified expression tree.</summary>
	internal async Task<TResult> ExecuteAsync<TResult>(Expression expression, CancellationToken cancellationToken)
	{
		Verify.NotNull(expression);

		var (esql, query) = TranslateAndFormat(expression);
		EnsureTypedMaterializationFormat(query);

		var response = await _executor
			.ExecuteQueryAsync(BuildRequest(esql, query, query.Format), cancellationToken)
			.ConfigureAwait(false);
		await using var responseDisposal = response.ConfigureAwait(false);

		var result = await ReaderFor(query).ReadScalarAsync<TResult>(response.Body, cancellationToken)
			.ConfigureAwait(false);

		ValidateScalarCardinality(expression, result.RowCount);
		return result.Value!;
	}

	/// <summary>
	/// Executes a query asynchronously and returns the raw response body. The explicit <paramref name="format"/> overrides the
	/// query model's format; when both are unset, JSON is requested. Used by extension methods.
	/// </summary>
	internal Task<IEsqlAsyncResponse> ExecuteAsync(Expression expression, EsqlFormat? format, CancellationToken cancellationToken)
	{
		var (esql, query) = TranslateAndFormat(expression);
		return _executor.ExecuteQueryAsync(BuildRequest(esql, query, format ?? query.Format ?? EsqlFormat.Json), cancellationToken);
	}

	/// <summary>Executes the specified query expression asynchronously and returns the results as a stream of elements.</summary>
	internal async IAsyncEnumerable<TElement> ExecuteStreamingAsync<TElement>(
		Expression expression,
		[EnumeratorCancellation] CancellationToken cancellationToken)
	{
		Verify.NotNull(expression);

		var elementType = GetElementType(expression);
		if (elementType is null || elementType != typeof(TElement))
			throw new ArgumentException($"Expression must return a queryable of '{typeof(TElement).Name}' elements.", nameof(expression));

		var (esql, query) = TranslateAndFormat(expression);
		EnsureTypedMaterializationFormat(query);

		var response = await _executor
			.ExecuteQueryAsync(BuildRequest(esql, query, query.Format), cancellationToken)
			.ConfigureAwait(false);
		await using var responseDisposal = response.ConfigureAwait(false);

		await using var results = await ReaderFor(query).ReadRowsAsync<TElement>(response.Body, cancellationToken: cancellationToken).ConfigureAwait(false);
		await foreach (var item in results.Rows.ConfigureAwait(false).WithCancellation(cancellationToken))
			yield return item;
	}

	/// <summary>Translates the specified LINQ expression into an equivalent ES|QL query representation.</summary>
	internal EsqlQuery TranslateExpression(Expression expression, bool inlineParameters)
	{
		Verify.NotNull(expression);

		// Options without a resolver resolve no member until they are made read-only with the reflection resolver, which
		// the reader does at the first read. Translation names the members of a query before any read.
		if (Metadata.Options.TypeInfoResolver is null)
			JsonMetadataManager.TryMakeReadOnly(Metadata.Options);

		var visitor = new EsqlExpressionVisitor(this, inlineParameters);

		return visitor.Translate(expression);
	}

	/// <summary>Translates and applies the query interceptor if one is configured.</summary>
	internal EsqlQuery TranslateAndIntercept(Expression expression, bool inlineParameters)
	{
		var query = TranslateExpression(expression, inlineParameters);
		if (Interceptor is null)
			return query;

		var intercepted = Interceptor.Intercept(query);
		intercepted.SourceMembers = query.SourceMembers;
		intercepted.ReadsSource = query.ReadsSource;
		return query.ReadsSource ? WithSourceRequested(intercepted) : intercepted;
	}

	/// <summary>
	/// A query that reads <c>_source</c>, with <c>METADATA _source</c> on its <c>FROM</c>: an interceptor may have added
	/// the <c>FROM</c> after translation, or replaced it with one that does not request it.
	/// </summary>
	private static EsqlQuery WithSourceRequested(EsqlQuery query)
	{
		var commands = query.Commands.ToList();
		var fromIndex = commands.FindIndex(command => command is FromCommand);
		if (fromIndex < 0 || commands[fromIndex] is not FromCommand from || (from.Metadata & MetadataField.Source) != 0)
			return query;

		commands[fromIndex] = new FromCommand(from.IndexPattern, from.Metadata | MetadataField.Source);

		var requested = query.WithCommands(commands);
		requested.SourceMembers = query.SourceMembers;
		requested.ReadsSource = true;
		return requested;
	}

	/// <summary>Submits an async ES|QL query from a LINQ expression. Used by extension methods.</summary>
	internal EsqlAsyncQuery<T> SubmitAsyncQuery<T>(Expression expression, EsqlAsyncQueryOptions? asyncOptions)
	{
		var (esql, query) = TranslateAndFormat(expression);
		EnsureTypedMaterializationFormat(query);
		var requireId = asyncOptions?.KeepOnCompletion == true;
		var request = BuildRequest(esql, query, query.Format, asyncOptions);
		var response = _executor.SubmitAsyncQuery(request);

		try
		{
			var reader = ReaderFor(query);
			var result = reader.ReadRows<T>(response.Body, requireId: requireId);
			return new EsqlAsyncQuery<T>(_executor, result, response, reader, request);
		}
		catch
		{
			// The response is only owned by EsqlAsyncQuery after successful construction.
			try
			{
				response.Dispose();
			}
			catch
			{
				// A failing dispose must not mask the in-flight exception.
			}
			throw;
		}
	}

	/// <summary>Submits an async ES|QL query from a LINQ expression with a raw response format. Used by extension methods.</summary>
	internal EsqlAsyncQuery SubmitAsyncQuery(Expression expression, EsqlFormat format, EsqlAsyncQueryOptions? asyncOptions)
	{
		var (esql, query) = TranslateAndFormat(expression);
		var request = BuildRequest(esql, query, format, asyncOptions);
		var response = _executor.SubmitAsyncQuery(request);
		return new EsqlAsyncQuery(_executor, response, request);
	}

	/// <summary>Submits an async ES|QL query from a LINQ expression asynchronously. Used by extension methods.</summary>
	internal async Task<EsqlAsyncQuery<T>> SubmitAsyncQueryAsync<T>(
		Expression expression,
		EsqlAsyncQueryOptions? asyncOptions,
		CancellationToken cancellationToken)
	{
		var requireId = asyncOptions?.KeepOnCompletion == true;
		var (esql, query) = TranslateAndFormat(expression);
		EnsureTypedMaterializationFormat(query);
		var request = BuildRequest(esql, query, query.Format, asyncOptions);
		var response = await _executor
			.SubmitAsyncQueryAsync(request, cancellationToken)
			.ConfigureAwait(false);

		try
		{
			var reader = ReaderFor(query);
			var result = await reader.ReadRowsAsync<T>(response.Body, requireId: requireId, cancellationToken).ConfigureAwait(false);
			return new EsqlAsyncQuery<T>(_executor, result, response, reader, request);
		}
		catch
		{
			// The response is only owned by EsqlAsyncQuery after successful construction.
			try
			{
				await response.DisposeAsync().ConfigureAwait(false);
			}
			catch
			{
				// A failing dispose must not mask the in-flight exception.
			}
			throw;
		}
	}

	/// <summary>Submits an async ES|QL query from a LINQ expression with a raw response format asynchronously. Used by extension methods.</summary>
	internal async Task<EsqlAsyncQuery> SubmitAsyncQueryAsync(
		Expression expression,
		EsqlFormat format,
		EsqlAsyncQueryOptions? asyncOptions,
		CancellationToken cancellationToken)
	{
		var (esql, query) = TranslateAndFormat(expression);
		var request = BuildRequest(esql, query, format, asyncOptions);
		var response = await _executor
			.SubmitAsyncQueryAsync(request, cancellationToken)
			.ConfigureAwait(false);
		return new EsqlAsyncQuery(_executor, response, request);
	}

	private TResult ExecuteCore<TResult>(Expression expression)
	{
		var (esql, query) = TranslateAndFormat(expression);

		if (GetElementType(expression) is not null)
		{
			throw new NotSupportedException(
				$"Collection queries must use {nameof(ExecuteEnumerable)} via GetEnumerator(). " +
				$"Execute<{typeof(TResult).Name}> is only supported for scalar results.");
		}

		return ExecuteScalar<TResult>(esql, query, expression);
	}

	private TResult ExecuteScalar<TResult>(string esql, EsqlQuery query, Expression expression)
	{
		EnsureTypedMaterializationFormat(query);
		using var response = _executor.ExecuteQuery(BuildRequest(esql, query, query.Format));
		var result = ReaderFor(query).ReadScalar<TResult>(response.Body);

		ValidateScalarCardinality(expression, result.RowCount);
		return result.Value!;
	}

	/// <summary>Executes a collection query and returns rows as the correct element type.</summary>
	internal IEnumerable<TElement> ExecuteEnumerable<TElement>(Expression expression)
	{
		var (esql, query) = TranslateAndFormat(expression);
		EnsureTypedMaterializationFormat(query);
		using var response = _executor.ExecuteQuery(BuildRequest(esql, query, query.Format));
		using var results = ReaderFor(query).ReadRows<TElement>(response.Body);

		foreach (var item in results.Rows)
			yield return item;
	}

	private static void ValidateScalarCardinality(Expression expression, int rowCount)
	{
		var methodName = expression is MethodCallExpression method ? method.Method.Name : string.Empty;

		switch (methodName)
		{
			case nameof(Queryable.First):
			case nameof(EsqlQueryableExtensions.FirstAsync):
				if (rowCount == 0)
					throw new InvalidOperationException("Sequence contains no elements");
				break;

			case nameof(Queryable.Single):
			case nameof(EsqlQueryableExtensions.SingleAsync):
				if (rowCount == 0)
					throw new InvalidOperationException("Sequence contains no elements");
				if (rowCount > 1)
					throw new InvalidOperationException("Sequence contains more than one element");
				break;

			case nameof(Queryable.SingleOrDefault):
			case nameof(EsqlQueryableExtensions.SingleOrDefaultAsync):
				if (rowCount > 1)
					throw new InvalidOperationException("Sequence contains more than one element");
				break;

			case nameof(Queryable.FirstOrDefault):
			case nameof(EsqlQueryableExtensions.FirstOrDefaultAsync):
				break;

			case nameof(Queryable.Any):
			case nameof(EsqlQueryableExtensions.AnyAsync):
				if (rowCount != 1)
					throw new InvalidOperationException($"Operation '{methodName}' expected exactly one row but got {rowCount}");
				break;

			case nameof(Queryable.Count):
			case nameof(EsqlQueryableExtensions.CountAsync):
			case nameof(Queryable.LongCount):
			case nameof(Queryable.Sum):
			case nameof(Queryable.Average):
			case nameof(Queryable.Min):
			case nameof(Queryable.Max):
				if (rowCount != 1)
					throw new InvalidOperationException($"Operation '{methodName}' expected exactly one row but got {rowCount}");
				break;

			default:
				throw new NotSupportedException($"Operation '{methodName}' is not supported.");
		}
	}

	private static void EnsureTypedMaterializationFormat(EsqlQuery query)
	{
		if (query.Format is not (null or EsqlFormat.Json))
		{
			throw new InvalidOperationException(
				$"The query model requests the '{query.Format}' response format, but this execution path materializes typed results from JSON. " +
				"Only the default (null) or EsqlFormat.Json can be used here. " +
				"Use ToStream, ToStreamAsync, ToPipeReaderAsync, or a format-taking ToAsyncQuery overload to consume other formats.");
		}
	}

	private static EsqlExecutionRequest BuildRequest(string esql, EsqlQuery query, EsqlFormat? format, EsqlAsyncQueryOptions? asyncOptions = null) =>
		new()
		{
			Esql = esql,
			Parameters = query.Parameters,
			QueryOptions = query.QueryOptions,
			ExecutorOptions = query.ExecutorOptions,
			AsyncOptions = asyncOptions,
			Format = format
		};

	/// <summary>
	/// The reader for a query: the shared one, or, when the projection reads members from
	/// <c>_source</c>, one that binds them, kept per declaration so its layouts are cached too.
	/// </summary>
	private EsqlResponseReader ReaderFor(EsqlQuery query) =>
		query.SourceMembers.Count == 0
			? _reader
			: _sourceReaders.GetOrAdd(SourceMember.Signature(query.SourceMembers), _ => new EsqlResponseReader(Metadata, query.SourceMembers));

	private (string Esql, EsqlQuery Query) TranslateAndFormat(Expression expression)
	{
		var query = TranslateAndIntercept(expression, false);
		var esql = new EsqlFormatter().Format(query);
		return (esql, query);
	}

	private static Type? GetElementType(Expression expression)
	{
		Verify.NotNull(expression);

		var type = TypeHelper.FindGenericType(typeof(IQueryable<>), expression.Type);
		if (type is null)
			return null;

		return type.GetGenericArguments()[0];
	}

	[UnconditionalSuppressMessage("AOT", "IL3050", Justification = "The reflection resolver is kept behind the user context on purpose: under Native AOT it still serves types with explicit JsonConverter attributes, and every other type is expected to be declared in the context.")]
	[UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "The reflection resolver is kept behind the user context on purpose: under Native AOT it still serves types with explicit JsonConverter attributes, and every other type is expected to be declared in the context.")]
	private static JsonSerializerOptions ResolveOptions(JsonSerializerContext context)
	{
		var options = new JsonSerializerOptions
		{
			TypeInfoResolver = JsonTypeInfoResolver.Combine(context, new DefaultJsonTypeInfoResolver()),
			PropertyNamingPolicy = context.Options.PropertyNamingPolicy
		};

		// The library's own options are frozen where they are built: no caller can reach them to configure them later, and
		// the metadata manager caches contracts only on read-only options.
		JsonMetadataManager.TryMakeReadOnly(options);
		return options;
	}

	[UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Default options are a convenience for non-trimmed apps; Native AOT callers pass a JsonSerializerContext, and the reflection fallback is deliberately retained for converter-attributed types.")]
	[UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Default options are a convenience for non-trimmed apps; Native AOT callers pass a JsonSerializerContext, and the reflection fallback is deliberately retained for converter-attributed types.")]
	internal static JsonSerializerOptions CreateDefaultJsonOptions()
	{
		var options = new JsonSerializerOptions(JsonSerializerOptions.Default)
		{
			PropertyNamingPolicy = JsonNamingPolicy.CamelCase
		};

		// The library's own options are frozen where they are built: no caller can reach them to configure them later, and
		// the metadata manager caches contracts only on read-only options.
		JsonMetadataManager.TryMakeReadOnly(options);
		return options;
	}
}
