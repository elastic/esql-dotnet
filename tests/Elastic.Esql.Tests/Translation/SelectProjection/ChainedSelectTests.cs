// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text.Json.Nodes;

namespace Elastic.Esql.Tests.Translation.SelectProjection;

public class ChainedSelectTests : EsqlTestBase
{
	[Test]
	public void ChainedSelect_NarrowFields_SingleKeep()
	{
		var esql = CreateQuery<LogEntry>()
			.From("logs-*")
			.Select(l => new { l.Message, l.StatusCode, l.Duration })
			.Select(x => new { x.Message })
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-*
			| KEEP message
			""".NativeLineEndings());
	}

	[Test]
	public void ChainedSelect_IdentityAfterAProjection_KeepsTheProjection()
	{
		var esql = CreateQuery<LogEntry>()
			.From("logs-*")
			.Select(l => new { l.Message, l.StatusCode })
			.Select(x => x)
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-*
			| KEEP message, statusCode
			""".NativeLineEndings());
	}

	[Test]
	public void ChainedSelect_IdentityAfterATake_KeepsEveryColumn()
	{
		// translated, the identity was a projection of no member, whose KEEP held only the metadata
		var esql = CreateQuery<LogEntry>()
			.From("logs-*", MetadataField.Id)
			.Select(l => new { l.Message, l.StatusCode })
			.Take(5)
			.Select(x => x)
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-* METADATA _id
			| KEEP message, statusCode, _id
			| LIMIT 5
			""".NativeLineEndings());
	}

	[Test]
	public void Select_IdentityAfterAWhere_KeepsEveryColumn()
	{
		var esql = CreateQuery<LogEntry>()
			.From("logs-*", MetadataField.Id)
			.Where(l => l.StatusCode > 1)
			.Select(l => l)
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-* METADATA _id
			| WHERE statusCode > 1
			""".NativeLineEndings());
	}

	[Test]
	public void Select_IdentityThroughAsAfterAWhere_KeepsEveryColumn()
	{
		// as to a type the row already is hands it back as a cast does: translated, it was a KEEP of the metadata alone
		var esql = CreateQuery<LogEntry>()
			.From("logs-*", MetadataField.Id)
			.Where(l => l.StatusCode > 1)
			.Select(l => l as object)
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-* METADATA _id
			| WHERE statusCode > 1
			""".NativeLineEndings());
	}

	[Test]
	public void Select_TheRowConvertedByAnOperator_ThrowsNotSupported()
	{
		// the operator computes Quantity + 1: taken for an identity, the Select handed back the column, 300 for 301
		var act = () => CreateQuery<ConvertibleQuantity>()
			.From("amounts")
			.Keep("quantity")
			.Select(q => (int)q)
			.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("A Select that converts ConvertibleQuantity to Int32 can change the value*");
	}

	[Test]
	public void Select_TheRowConvertedToDoubleByAnOperator_ThrowsNotSupported()
	{
		// a conversion to double keeps a number's value, but this one adds 1.5: the column holds 300 for 301.5
		var act = () => CreateQuery<ConvertibleQuantity>()
			.From("amounts")
			.Keep("quantity")
			.Select(q => (double)q)
			.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("A Select that converts ConvertibleQuantity to Double can change the value*");
	}

	[Test]
	public void Select_AStructRowConvertedByAnOperator_ThrowsNotSupported()
	{
		var act = () => CreateQuery<ConvertibleUnit>()
			.From("units")
			.Keep("quantity")
			.Select(u => (double)u)
			.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("A Select that converts ConvertibleUnit to Double can change the value*");
	}

	[Test]
	public void Select_AValueSelectedBeforeConvertedByAnOperator_ReadsTheValue()
	{
		// the rows hold the value the first Select read, not an object: the operator converts that value, as it would merged
		var act = () => CreateQuery<WeightedOrder>()
			.From("orders")
			.Select(o => o.Weight)
			.Take(1)
			.Select(w => (double)w!)
			.ToString();

		_ = act.Should().NotThrow();
	}

	[Test]
	public void Select_AnObjectAProjectionBuiltConvertedByAnOperator_ThrowsNotSupported()
	{
		var act = () => CreateQuery<ConvertibleQuantity>()
			.From("amounts")
			.Select(q => new ConvertibleQuantity { Quantity = q.Quantity })
			.Take(1)
			.Select(q => (double)q)
			.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("A Select that converts ConvertibleQuantity to Double can change the value*");
	}

	[Test]
	public void Select_TheRowHandedBackAsItsBaseTypeThenConvertedByAnOperator_ThrowsNotSupported()
	{
		// the cast to the base type hands the documents on as they are: the operator still computes Quantity + 1.5
		var act = () => CreateQuery<DerivedQuantity>()
			.From("amounts")
			.Keep("quantity")
			.Select(q => (ConvertibleQuantity)q)
			.Take(1)
			.Select(q => (double)q)
			.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("A Select that converts ConvertibleQuantity to Double can change the value*");
	}

	[Test]
	public void Select_TheRowConvertedByAnOperatorRightAfterACastToItsBaseType_ThrowsNotSupported()
	{
		var act = () => CreateQuery<DerivedQuantity>()
			.From("amounts")
			.Select(q => (ConvertibleQuantity)q)
			.Select(q => (double)q)
			.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("A Select that converts ConvertibleQuantity to Double can change the value*");
	}

	[Test]
	public void Select_TheRowHandedBackAsObjectThenConvertedByAnOperator_ThrowsNotSupported()
	{
		var act = () => CreateQuery<ConvertibleQuantity>()
			.From("amounts")
			.Keep("quantity")
			.Select(q => (object)q)
			.Take(1)
			.Select(o => (double)(ConvertibleQuantity)o)
			.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("A Select that converts ConvertibleQuantity to Double can change the value*");
	}

	[Test]
	public void Select_AStructRowHandedBackAsNullableThenConvertedByAnOperator_ThrowsNotSupported()
	{
		var act = () => CreateQuery<ConvertibleUnit>()
			.From("units")
			.Keep("quantity")
			.Select(u => (ConvertibleUnit?)u)
			.Take(1)
			.Select(u => (double)(ConvertibleUnit)u!)
			.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("A Select that converts ConvertibleUnit to Double can change the value*");
	}

	[Test]
	public void Select_TheRowHandedBackAsItsBaseTypeThenConvertedToAnotherTypeByAnOperator_ThrowsNotSupported()
	{
		var act = () => CreateQuery<DerivedQuantity>()
			.From("amounts")
			.Keep("quantity")
			.Select(q => (ConvertibleQuantity)q)
			.Take(1)
			.Select(q => (SourcedLine)q)
			.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("A Select that converts ConvertibleQuantity to SourcedLine can change the value*");
	}

	[Test]
	public void Select_AnObjectBuiltUnderACastToItsBaseTypeConvertedByAnOperator_ThrowsNotSupported()
	{
		// the projection builds an object, declared as its base type: the operator computes Quantity + 1.5 from it
		var act = () => CreateQuery<ConvertibleQuantity>()
			.From("amounts")
			.Select(q => (ConvertibleQuantity)new DerivedQuantity { Quantity = q.Quantity })
			.Take(1)
			.Select(q => (double)q)
			.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("A Select that converts ConvertibleQuantity to Double can change the value*");
	}

	[Test]
	public void Select_AnObjectBuiltUnderACastToObjectConvertedByAnOperator_ThrowsNotSupported()
	{
		var act = () => CreateQuery<ConvertibleQuantity>()
			.From("amounts")
			.Select(q => (object)new ConvertibleQuantity { Quantity = q.Quantity })
			.Take(1)
			.Select(o => (double)(ConvertibleQuantity)o)
			.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("A Select that converts ConvertibleQuantity to Double can change the value*");
	}

	[Test]
	public void Select_AStructBuiltUnderACastToNullableConvertedByAnOperator_ThrowsNotSupported()
	{
		var act = () => CreateQuery<ConvertibleUnit>()
			.From("units")
			.Select(u => (ConvertibleUnit?)new ConvertibleUnit(u.Quantity))
			.Take(1)
			.Select(u => (double)(ConvertibleUnit)u!)
			.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("A Select that converts ConvertibleUnit to Double can change the value*");
	}

	[Test]
	public void Select_TheRowHandedBackThroughAsThenConvertedByAnOperator_ThrowsNotSupported()
	{
		var act = () => CreateQuery<DerivedQuantity>()
			.From("amounts")
			.Keep("quantity")
			.Select(q => q as ConvertibleQuantity)
			.Take(1)
			.Select(q => (double)q)
			.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("A Select that converts ConvertibleQuantity to Double can change the value*");
	}

	[Test]
	public void Select_TheRowThroughAsConvertedByAnOperator_ThrowsNotSupported()
	{
		// the as hands on the row itself: the operator computes Quantity + 7 from it, which no column holds
		var act = () => CreateQuery<ConvertibleQuantity>()
			.From("amounts")
			.Keep("quantity")
			.Select(q => (SourcedLine)(q as DerivedQuantity)!)
			.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("A Select that converts DerivedQuantity to SourcedLine can change the value*");
	}

	[Test]
	public void Select_TheRowThroughAsConvertedToDoubleByAnOperator_ThrowsNotSupported()
	{
		var act = () => CreateQuery<ConvertibleQuantity>()
			.From("amounts")
			.Keep("quantity")
			.Select(q => (double)(q as DerivedQuantity)!)
			.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("A Select that converts DerivedQuantity to Double can change the value*");
	}

	[Test]
	public void Select_TheRowThroughAsAndACastConvertedByAnOperator_ThrowsNotSupported()
	{
		var act = () => CreateQuery<ConvertibleQuantity>()
			.From("amounts")
			.Keep("quantity")
			.Select(q => (SourcedLine)(ConvertibleQuantity)(q as object))
			.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("A Select that converts ConvertibleQuantity to SourcedLine can change the value*");
	}

	[Test]
	public void Select_AnObjectBuiltUnderAsConvertedByAnOperator_ThrowsNotSupported()
	{
		var act = () => CreateQuery<ConvertibleQuantity>()
			.From("amounts")
			.Select(q => new DerivedQuantity { Quantity = q.Quantity } as ConvertibleQuantity)
			.Take(1)
			.Select(q => (double)q)
			.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("A Select that converts ConvertibleQuantity to Double can change the value*");
	}

	[Test]
	public void Select_AValueHandedBackAsObjectThenConvertedByAnOperator_ReadsTheValue()
	{
		// the rows hold the value the first Select read, through the cast to object as well: the operator converts that value
		var act = () => CreateQuery<WeightedOrder>()
			.From("orders")
			.Select(o => o.Weight)
			.Select(w => (object)w!)
			.Take(1)
			.Select(w => (double)(JsonNode)w)
			.ToString();

		_ = act.Should().NotThrow();
	}

	[Test]
	public void Select_TheRowConvertedToAnotherTypeByAnOperator_ThrowsNotSupported()
	{
		var act = () => CreateQuery<ConvertibleQuantity>()
			.From("amounts")
			.Keep("quantity")
			.Select(q => (SourcedLine)q)
			.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("A Select that converts ConvertibleQuantity to SourcedLine can change the value*");
	}

	[Test]
	public void Select_AVectorFunctionOverAnArrayField_KeepsTheConversionOfTheLibrary()
	{
		// the array field becomes a DenseVector through an operator of the library itself, which the function expects
		var queryVector = new float[] { 1f, 0f };

		var esql = CreateQuery<BookDocument>()
			.From("books")
			.Select(b => new { Similarity = EsqlFunctions.VDotProduct(b.TitleVec, queryVector) })
			.ToString();

		_ = esql.Should().Contain("V_DOT_PRODUCT(titleVec, [1.0, 0.0])");
	}

	[Test]
	public void Select_TheValueOfAColumnConvertedByAnOperator_ReadsTheColumn()
	{
		// the operator converts the value of a column, not the row: the column holds it as it is
		var esql = CreateQuery<WeightedOrder>()
			.From("orders")
			.Select(o => new { Scaled = o.Total * (double)o.Weight! })
			.ToString();

		_ = esql.Should().Contain("EVAL scaled = (total * weight)");
	}

	[Test]
	public void Select_ASumConvertedToAnInteger_ThrowsNotSupported()
	{
		var act = () => CreateQuery<LogEntry>()
			.From("logs-*")
			.GroupBy(l => l.Level)
			.Select(g => g.Sum(l => l.Duration))
			.Select(d => (int)d)
			.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("A Select that converts Double to Int32 can change the value*");
	}

	[Test]
	public void ChainedSelect_NarrowToTwoFields_SingleKeep()
	{
		var esql = CreateQuery<LogEntry>()
			.From("logs-*")
			.Select(l => new { l.Message, l.StatusCode, l.Duration })
			.Select(x => new { x.Message, x.StatusCode })
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-*
			| KEEP message, statusCode
			""".NativeLineEndings());
	}

	[Test]
	public void ChainedSelect_RenameChaining_SingleRename()
	{
		var esql = CreateQuery<LogEntry>()
			.From("logs-*")
			.Select(l => new { Severity = l.Level, l.Message })
			.Select(x => new { Sev = x.Severity, x.Message })
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-*
			| RENAME log.level AS sev
			| KEEP message, sev
			""".NativeLineEndings());
	}

	[Test]
	public void ChainedSelect_DeadRenameEliminated()
	{
		var esql = CreateQuery<LogEntry>()
			.From("logs-*")
			.Select(l => new { Severity = l.Level, l.Message })
			.Select(x => new { x.Message })
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-*
			| KEEP message
			""".NativeLineEndings());
	}

	[Test]
	public void ChainedSelect_DeadEvalEliminated()
	{
		var esql = CreateQuery<LogEntry>()
			.From("logs-*")
			.Select(l => new { l.Message, Adjusted = l.StatusCode - 100 })
			.Select(x => new { x.Message })
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-*
			| KEEP message
			""".NativeLineEndings());
	}

	[Test]
	public void ChainedSelect_EvalTargetRenamed()
	{
		var esql = CreateQuery<LogEntry>()
			.From("logs-*")
			.Select(l => new { l.Message, Adjusted = l.StatusCode - 100 })
			.Select(x => new { x.Message, Adj = x.Adjusted })
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-*
			| EVAL adj = (statusCode - 100)
			| KEEP message, adj
			""".NativeLineEndings());
	}

	[Test]
	public void ChainedSelect_ComputedFieldUsedInSubsequentComputation()
	{
		var esql = CreateQuery<LogEntry>()
			.From("logs-*")
			.Select(l => new { l.Message, Adjusted = l.StatusCode - 100 })
			.Select(x => new { x.Message, Doubled = x.Adjusted * 2 })
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-*
			| EVAL doubled = ((statusCode - 100) * 2)
			| KEEP message, doubled
			""".NativeLineEndings());
	}

	[Test]
	public void ChainedSelect_ThreeSelects_AllMerged()
	{
		var esql = CreateQuery<LogEntry>()
			.From("logs-*")
			.Select(l => new { l.Message, l.StatusCode, l.Duration })
			.Select(x => new { x.Message, x.StatusCode })
			.Select(y => new { y.Message })
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-*
			| KEEP message
			""".NativeLineEndings());
	}

	[Test]
	public void ChainedSelect_ThreeSelects_WithRenameChaining()
	{
		var esql = CreateQuery<LogEntry>()
			.From("logs-*")
			.Select(l => new { Severity = l.Level, l.Message })
			.Select(x => new { Sev = x.Severity, x.Message })
			.Select(y => new { S = y.Sev, y.Message })
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-*
			| RENAME log.level AS s
			| KEEP message, s
			""".NativeLineEndings());
	}

	[Test]
	public void ChainedSelect_NonAnonymousInnerType_MergedCorrectly()
	{
		var esql = CreateQuery<LogEntry>()
			.From("logs-*")
			.Select(l => new LogProjection
			{
				Level = l.Level,
				Message = l.Message,
				StatusCode = l.StatusCode
			})
			.Select(x => new { x.Message })
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-*
			| KEEP message
			""".NativeLineEndings());
	}

	[Test]
	public void ChainedSelect_NonAnonymousOuterType_PreservesResultType()
	{
		var esql = CreateQuery<LogEntry>()
			.From("logs-*")
			.Select(l => new { l.Level, l.Message, l.StatusCode })
			.Select(x => new LogProjection { Level = x.Level, Message = x.Message })
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-*
			| RENAME log.level AS log_level
			| KEEP message, log_level
			""".NativeLineEndings());
	}

	[Test]
	public void ChainedSelect_NonAnonymousToNonAnonymous_RenameChained()
	{
		var esql = CreateQuery<LogEntry>()
			.From("logs-*")
			.Select(l => new LogProjection { Level = l.Level, Message = l.Message })
			.Select(x => new { x.Level })
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-*
			| RENAME log.level AS level
			| KEEP level
			""".NativeLineEndings());
	}

	[Test]
	public void ChainedSelect_AfterWhere_NotMergedAcrossWhere()
	{
		var esql = CreateQuery<LogEntry>()
			.From("logs-*")
			.Select(l => new { l.Message, l.StatusCode })
			.Where(x => x.StatusCode > 200)
			.Select(x => new { x.Message })
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-*
			| KEEP message, statusCode
			| WHERE statusCode > 200
			| KEEP message
			""".NativeLineEndings());
	}

	[Test]
	public void ChainedSelect_SingleFieldAccess_NoMerge()
	{
		var esql = CreateQuery<LogEntry>()
			.From("logs-*")
			.Select(l => l.Message)
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-*
			| KEEP message
			""".NativeLineEndings());
	}

	[Test]
	public void ChainedSelect_WithEvalAndRename_CombinedCleanly()
	{
		var esql = CreateQuery<LogEntry>()
			.From("logs-*")
			.Select(l => new
			{
				Severity = l.Level,
				l.Message,
				Adjusted = l.StatusCode - 100
			})
			.Select(x => new { x.Message, x.Adjusted })
			.ToString();

		_ = esql.Should().Be(
			"""
			FROM logs-*
			| EVAL adjusted = (statusCode - 100)
			| KEEP message, adjusted
			""".NativeLineEndings());
	}
}
