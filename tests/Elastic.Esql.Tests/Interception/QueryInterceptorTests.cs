// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text.Json;
using Elastic.Esql.QueryModel;
using Elastic.Esql.QueryModel.Commands;

namespace Elastic.Esql.Tests.Interception;

public class QueryInterceptorTests
{
	private static EsqlQueryProvider CreateProvider(IEsqlQueryInterceptor? interceptor = null) =>
		new(
			new JsonSerializerOptions
			{
				TypeInfoResolver = EsqlTestMappingContext.Default,
				PropertyNamingPolicy = JsonNamingPolicy.CamelCase
			}
		)
		{ Interceptor = interceptor };

	private static EsqlQueryable<T> CreateQuery<T>(IEsqlQueryInterceptor? interceptor = null) =>
		new(CreateProvider(interceptor));

	[Test]
	public void NoInterceptor_QueryUnchanged()
	{
		var esql = CreateQuery<LogEntry>()
			.From("logs-*")
			.Where(l => l.StatusCode >= 500)
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-*
			| WHERE statusCode >= 500
			""".NativeLineEndings());
	}

	[Test]
	public void Interceptor_PrependsFrom_WhenNoSource()
	{
		var interceptor = new SourceInferenceInterceptor("inferred-index");

		var esql = CreateQuery<LogEntry>(interceptor)
			.Where(l => l.StatusCode >= 500)
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM inferred-index
			| WHERE statusCode >= 500
			""".NativeLineEndings());
	}

	[Test]
	public void Interceptor_LeavesExistingFrom_Unchanged()
	{
		var interceptor = new SourceInferenceInterceptor("inferred-index");

		var esql = CreateQuery<LogEntry>(interceptor)
			.From("explicit-index")
			.Where(l => l.StatusCode >= 500)
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM explicit-index
			| WHERE statusCode >= 500
			""".NativeLineEndings());
	}

	[Test]
	public void WithSource_ReplacesExistingFrom()
	{
		var interceptor = new ReplaceSourceInterceptor("replaced-index");

		var esql = CreateQuery<LogEntry>(interceptor)
			.From("original-index")
			.Where(l => l.StatusCode >= 500)
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM replaced-index
			| WHERE statusCode >= 500
			""".NativeLineEndings());
	}

	[Test]
	public void WithLimit_AddsLimit_WhenNoneExists()
	{
		var interceptor = new DefaultLimitInterceptor(10000);

		var esql = CreateQuery<LogEntry>(interceptor)
			.From("logs-*")
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-*
			| LIMIT 10000
			""".NativeLineEndings());
	}

	[Test]
	public void WithLimit_ReplacesExistingLimit()
	{
		var interceptor = new DefaultLimitInterceptor(10000);

		var esql = CreateQuery<LogEntry>(interceptor)
			.From("logs-*")
			.Take(5)
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-*
			| LIMIT 10000
			""".NativeLineEndings());
	}

	[Test]
	public void WithCommands_AllowsArbitraryManipulation()
	{
		var interceptor = new AppendWhereInterceptor("statusCode > 0");

		var esql = CreateQuery<LogEntry>(interceptor)
			.From("logs-*")
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-*
			| WHERE statusCode > 0
			""".NativeLineEndings());
	}

	[Test]
	public void Interceptor_CanInspectElementType()
	{
		Type? capturedType = null;
		var interceptor = new TypeCapturingInterceptor(t => capturedType = t);

		_ = CreateQuery<LogEntry>(interceptor)
			.From("logs-*")
			.ToString();

		_ = capturedType.Should().Be<LogEntry>();
	}

	[Test]
	public void Interceptor_AppliedToGetParameters()
	{
		var called = false;
		var interceptor = new TypeCapturingInterceptor(_ => called = true);

		var query = CreateQuery<LogEntry>(interceptor)
			.Where(l => l.StatusCode >= 500)
			.AsEsqlQueryable();

		_ = query.GetParameters();

		_ = called.Should().BeTrue();
	}

	[Test]
	public void Interceptor_AppliedToGetQueryOptions()
	{
		var called = false;
		var interceptor = new TypeCapturingInterceptor(_ => called = true);

		var query = CreateQuery<LogEntry>(interceptor)
			.From("logs-*")
			.AsEsqlQueryable();

		_ = query.GetQueryOptions();

		_ = called.Should().BeTrue();
	}

	[Test]
	public void Interceptor_AppliedToGetExecutorOptions()
	{
		var called = false;
		var interceptor = new TypeCapturingInterceptor(_ => called = true);

		var query = CreateQuery<LogEntry>(interceptor)
			.From("logs-*")
			.AsEsqlQueryable();

		_ = query.GetExecutorOptions();

		_ = called.Should().BeTrue();
	}

	[Test]
	public void Interceptor_SetsQueryOptions_VisibleThroughGetQueryOptions()
	{
		var query = CreateQuery<LogEntry>(new TimeZoneInterceptor())
			.From("logs-*")
			.AsEsqlQueryable();

		_ = query.GetQueryOptions()!.TimeZone.Should().Be("UTC");
	}

	[Test]
	public void Interceptor_OnOptionInspection_SeesTheParameterizedModel()
	{
		var threshold = 500;
		var seen = new List<EsqlParameters?>();

		var query = CreateQuery<LogEntry>(new ParametersCapturingInterceptor(seen.Add))
			.Where(l => l.StatusCode >= threshold)
			.AsEsqlQueryable();

		_ = query.GetQueryOptions();
		_ = query.GetExecutorOptions();

		_ = seen.Should().HaveCount(2);
		foreach (var parameters in seen)
		{
			_ = parameters.Should().NotBeNull();
			_ = parameters.Parameters.Should().ContainKey("threshold");
		}
	}

	private sealed class TimeZoneInterceptor : IEsqlQueryInterceptor
	{
		public EsqlQuery Intercept(EsqlQuery query) =>
			query.WithQueryOptions(new EsqlQueryOptions { TimeZone = "UTC" });
	}

	[Test]
	public void Interceptor_InjectsParameterizedWhere_ValueRoundTrips()
	{
		var interceptor = new ParameterizedWhereInterceptor(500);

		var query = CreateQuery<LogEntry>(interceptor)
			.From("logs-*")
			.AsEsqlQueryable();

		var esql = query.ToEsqlString(inlineParameters: false);
		var parameters = query.GetParameters();

		_ = esql.Should().Be(
			"""
			FROM logs-*
			| WHERE statusCode >= ?minStatus
			""".NativeLineEndings());

		_ = parameters.Should().NotBeNull();
		_ = parameters.Parameters["minStatus"].GetInt32().Should().Be(500);
	}

	[Test]
	public void Interceptor_AddingTheFrom_GetsTheSourceTheProjectionReads()
	{
		var esql = CreateQuery<SourcedOrder>(new SourceInferenceInterceptor("inferred-index"))
			.AsDocuments()
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM inferred-index METADATA _source
			| KEEP _source
			""".NativeLineEndings());
	}

	[Test]
	public void Interceptor_ReplacingTheFrom_KeepsTheSourceTheProjectionReads()
	{
		var esql = CreateQuery<SourcedOrder>(new ReplaceSourceInterceptor("replaced-index"))
			.From("orders")
			.AsDocuments()
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM replaced-index METADATA _source
			| KEEP _source
			""".NativeLineEndings());
	}

	private sealed class SourceInferenceInterceptor(string defaultIndex) : IEsqlQueryInterceptor
	{
		public EsqlQuery Intercept(EsqlQuery query)
		{
			if (query.Source is not null)
				return query;
			return query.WithSource(defaultIndex);
		}
	}

	private sealed class ReplaceSourceInterceptor(string newIndex) : IEsqlQueryInterceptor
	{
		public EsqlQuery Intercept(EsqlQuery query) =>
			query.WithSource(newIndex);
	}

	private sealed class DefaultLimitInterceptor(int limit) : IEsqlQueryInterceptor
	{
		public EsqlQuery Intercept(EsqlQuery query) =>
			query.WithLimit(limit);
	}

	private sealed class AppendWhereInterceptor(string condition) : IEsqlQueryInterceptor
	{
		public EsqlQuery Intercept(EsqlQuery query)
		{
			var commands = query.Commands.ToList();
			commands.Add(new WhereCommand(condition));
			return query.WithCommands(commands);
		}
	}

	private sealed class TypeCapturingInterceptor(Action<Type> capture) : IEsqlQueryInterceptor
	{
		public EsqlQuery Intercept(EsqlQuery query)
		{
			capture(query.ElementType);
			return query;
		}
	}

	private sealed class ParametersCapturingInterceptor(Action<EsqlParameters?> capture) : IEsqlQueryInterceptor
	{
		public EsqlQuery Intercept(EsqlQuery query)
		{
			capture(query.Parameters);
			return query;
		}
	}

	private sealed class ParameterizedWhereInterceptor(int minStatus) : IEsqlQueryInterceptor
	{
		public EsqlQuery Intercept(EsqlQuery query)
		{
			var parameters = query.Parameters ?? new();
			var name = parameters.Add("minStatus", JsonSerializer.SerializeToElement(minStatus));

			var commands = query.Commands.ToList();
			commands.Add(new WhereCommand($"statusCode >= ?{name}"));

			return query.WithCommands(commands).WithParameters(parameters);
		}
	}
}
