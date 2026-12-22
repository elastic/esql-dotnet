// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text.Json.Nodes;

namespace Elastic.Esql.Tests.Translation.SelectProjection;

/// <summary>
/// A member of a projection declared as read from <c>_source</c> with
/// <c>EsqlMetadata.SourceAs(o.Member)</c>: the document is kept, and the member contributes
/// no column of its own.
/// </summary>
public class SourceMemberProjectionTests : EsqlTestBase
{
	[Test]
	public void Select_AMemberFromTheDocument_KeepsSource()
	{
		var esql = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedOrderDto { Reference = o.Reference, Total = o.Total, Lines = EsqlMetadata.SourceAs(o.Lines) })
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | KEEP reference, total, _source
            """.NativeLineEndings());
	}

	[Test]
	public void Select_TwoMembersFromTheDocument_KeepSourceOnce()
	{
		var esql = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedOrderDto
			{
				Reference = o.Reference,
				Lines = EsqlMetadata.SourceAs(o.Lines),
				Returns = EsqlMetadata.SourceAs(o.Returns)
			})
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | KEEP reference, _source
            """.NativeLineEndings());
	}

	[Test]
	public void Select_AMemberFromTheDocumentIntoAnAnonymousType_KeepsSource()
	{
		var esql = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Source)
			.Select(o => new { o.Reference, Lines = EsqlMetadata.SourceAs(o.Lines) })
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | KEEP reference, _source
            """.NativeLineEndings());
	}

	[Test]
	public void Select_SourceAsOfSomethingOtherThanAMember_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Source)
			.Select(o => new { Lines = EsqlMetadata.SourceAs(new List<SourcedLine>()) });

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*takes a member of the document*");
	}

	[Test]
	public void Select_AMemberFromTheDocumentWithoutSourceRequested_RequestsIt()
	{
		var esql = CreateQuery<SourcedOrder>()
			.From("orders")
			.Where(o => o.Total > 10)
			.Select(o => new SourcedOrderDto { Reference = o.Reference, Lines = EsqlMetadata.SourceAs(o.Lines) })
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | WHERE total > 10.0
            | KEEP reference, _source
            """.NativeLineEndings());
	}

	[Test]
	public void Select_AMemberFromTheDocumentWithOtherMetadataRequested_AddsSource()
	{
		var esql = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Id)
			.Select(o => new { EsqlMetadata.Id, Lines = EsqlMetadata.SourceAs(o.Lines) })
			.ToString();

		_ = esql.Should().Contain("FROM orders METADATA _id, _source");
	}

	[Test]
	public void Select_TheWholeRowWithoutSourceRequested_RequestsIt()
	{
		var esql = CreateQuery<SourcedOrder>()
			.From("orders")
			.AsDocuments()
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | KEEP _source
            """.NativeLineEndings());
	}

	[Test]
	public void Select_TheDocumentIntoAMemberWithoutSourceRequested_RequestsIt()
	{
		var esql = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new { o.Reference, Document = EsqlMetadata.SourceAs<SourcedOrder>() })
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | RENAME _source AS document
            | KEEP reference, document
            """.NativeLineEndings());
	}

	[Test]
	public void Select_AMemberFromTheDocumentAfterAKeep_ThrowsNotSupported()
	{
		// the KEEP has dropped the document from the rows by the time the projection reads it
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Keep("reference", "lines")
			.Select(o => new { Lines = EsqlMetadata.SourceAs(o.Lines) });

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*no longer carry after KEEP. Read the document before it.");
	}

	[Test]
	public void AsDocuments_AfterAKeepWithoutTheDocument_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Source)
			.Keep("reference")
			.AsDocuments();

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*which KEEP has removed from the rows. Read the document before it.");
	}

	[Test]
	public void AsDocuments_AfterADropMatchingTheDocument_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Source)
			.Drop("_*")
			.AsDocuments();

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("*which DROP has removed from the rows. Keep _source there, or read the document before it.");
	}

	[Test]
	public void Select_TheDocumentAfterAStats_ThrowsNotSupported()
	{
		// a STATS leaves only the groups and the aggregates, so the document can only be read before it
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.GroupBy(o => o.Reference)
			.Select(g => new { g.Key, Count = g.Count() })
			.Where(x => x.Count > 1)
			.Select(x => new { x.Key, Doc = EsqlMetadata.Source });

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*no longer carry after STATS. Read the document before it.");
	}

	[Test]
	public void AsDocuments_AfterAKeepOfTheDocument_ReadsIt()
	{
		var esql = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Source)
			.Keep("reference", "_source")
			.AsDocuments()
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | KEEP reference, _source
            | KEEP _source
            """.NativeLineEndings());
	}

	[Test]
	public void AsDocuments_WithOtherMetadataRequested_KeepsOnlyTheDocument()
	{
		// the document is the row: an _id beside it would be a member the target may not have
		var esql = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Id)
			.AsDocuments()
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _id, _source
            | KEEP _source
            """.NativeLineEndings());
	}

	[Test]
	public void AsDocuments_AfterAFork_ReadsTheDocumentEveryBranchKept()
	{
		var esql = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Source)
			.Fork(b => b.Where(o => o.Total > 1).Take(10), b => b.Where(o => o.Total < 1).Take(10))
			.AsDocuments()
			.ToString();

		_ = esql.Should().EndWith("| KEEP _source".NativeLineEndings());
	}

	[Test]
	public void Fork_ABranchReadingTheDocument_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Source)
			.Fork(b => b.Where(o => o.Total > 1).Select(o => EsqlMetadata.SourceAs<SourcedOrder>()), b => b.Where(o => o.Total < 1));

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*inside a FORK branch*AsDocuments()*");
	}

	[Test]
	public void Fork_ABranchTakingTheDocumentIntoTwoMembers_ThrowsNotSupported()
	{
		// both members are read from the _source column, which the FORK hands on without them: they would come back empty
		var query = CreateQuery<SourcedDocumentDto>()
			.From("orders", MetadataField.Source)
			.Fork(
				b => b.Where(o => o.Reference == "a").Select(o => new SourcedDocumentDto { Order = EsqlMetadata.SourceAs<SourcedOrder>(), Document = EsqlMetadata.Source }),
				b => b.Where(o => o.Reference == "b"));

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("A FORK branch cannot read *from the _source column*");
	}

	[Test]
	public void Fork_ABranchTakingTheDocumentIntoOneMember_RenamesSource()
	{
		var esql = CreateQuery<SourcedDocumentDto>()
			.From("orders", MetadataField.Source)
			.Fork(
				b => b.Where(o => o.Reference == "a").Select(o => new SourcedDocumentDto { Reference = o.Reference, Order = EsqlMetadata.SourceAs<SourcedOrder>() }),
				b => b.Where(o => o.Reference == "b").Select(o => new SourcedDocumentDto { Reference = o.Reference, Order = EsqlMetadata.SourceAs<SourcedOrder>() }))
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | FORK (WHERE reference == "a" | RENAME _source AS order | KEEP reference, order) (WHERE reference == "b" | RENAME _source AS order | KEEP reference, order)
            """.NativeLineEndings());
	}

	[Test]
	public void Select_AMemberFromTheDocumentIntoANestedObject_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedOrderDto { Reference = o.Reference, Shipping = new SourcedShipping { Lines = EsqlMetadata.SourceAs(o.Lines) } });

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*not of an object nested in it*");
	}

	[Test]
	public void Select_AMemberFromTheDocumentAsTheRow_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Source)
			.Select(o => EsqlMetadata.SourceAs(o.Lines));

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*has to be the value of one*");
	}

	[Test]
	public void Select_AnObjectFromTheDocumentAsTheRow_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => EsqlMetadata.SourceAs(o.Shipping));

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*has to be the value of one*");
	}

	[Test]
	public void Select_AValueFromTheDocumentAsTheRow_ThrowsNotSupported()
	{
		// a single value takes the path of a scalar Select, which refuses it the same way
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => EsqlMetadata.SourceAs(o.Reference));

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*has to be the value of one*");
	}

	[Test]
	public void Select_AValueFromTheDocumentAsTheRowThroughAs_ThrowsNotSupported()
	{
		// the as hides nothing: the value still has no member of the row to fill, and it was read as the column
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => EsqlMetadata.SourceAs(o.Reference) as object);

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*has to be the value of one*");
	}

	[Test]
	public void Select_AMemberFromTheDocumentAsTheRowThroughAs_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => EsqlMetadata.SourceAs(o.Lines) as object);

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*has to be the value of one*");
	}

	[Test]
	public void Select_AMemberFromTheDocumentAsTheRowThroughAsAndACast_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => (IEnumerable<SourcedLine>)(EsqlMetadata.SourceAs(o.Lines) as object));

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*has to be the value of one*");
	}

	[Test]
	public void Select_AfterAProjectionFromTheDocument_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedOrderDto { Reference = o.Reference, Lines = EsqlMetadata.SourceAs(o.Lines) })
			.Take(5)
			.Select(d => new { d.Reference, d.Lines });

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*A Select after a projection that reads members*");
	}

	[Test]
	public void Where_OnAMemberReadFromTheDocument_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedOrderDto { Reference = EsqlMetadata.SourceAs(o.Reference) })
			.Where(d => d.Reference == "A");

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*'Where' cannot use d.Reference*");
	}

	[Test]
	public void Where_OnAColumnAfterAProjectionFromTheDocument_StaysOnTheColumn()
	{
		var esql = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedOrderDto { Reference = o.Reference, Lines = EsqlMetadata.SourceAs(o.Lines) })
			.Where(d => d.Reference == "A")
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | KEEP reference, _source
            | WHERE reference == "A"
            """.NativeLineEndings());
	}

	[Test]
	public void OrderBy_AfterTheDocumentAsTheRow_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.AsDocuments()
			.OrderBy(o => o.Total);

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*hold only _source*");
	}

	[Test]
	public void Select_AfterAWhereOnAColumnOfAProjectionFromTheDocument_ThrowsNotSupported()
	{
		// the Where keeps the two Selects apart; the second would keep a column that lines never had
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new SourcedOrderDto { Reference = o.Reference, Total = o.Total, Lines = EsqlMetadata.SourceAs(o.Lines) })
			.Where(d => d.Total > 10)
			.Select(d => new { d.Reference, d.Lines });

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("*A Select after a projection that reads members*Project what is needed in that projection.");
	}

	[Test]
	public void Keep_AfterAProjectionFromTheDocument_ThrowsNotSupported()
	{
		// a KEEP reshapes the columns the members are read with, even when it names none of them
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new SourcedOrderDto { Reference = o.Reference, Lines = EsqlMetadata.SourceAs(o.Lines) })
			.Keep("reference");

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("'Keep' after a projection that reads members with EsqlMetadata.SourceAs is not supported. Apply it before the projection.");
	}

	[Test]
	public void Completion_AfterAProjectionFromTheDocument_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new SourcedOrderDto { Reference = o.Reference, Lines = EsqlMetadata.SourceAs(o.Lines) })
			.Completion("reference", InferenceEndpoints.OpenAi.Gpt41);

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("'Completion' after a projection that reads members with EsqlMetadata.SourceAs is not supported. Apply it before the projection.");
	}

	[Test]
	public void LookupJoin_AMemberOfTheLookupSideFromTheDocument_ThrowsNotSupported()
	{
		var query = CreateQuery<LogEntry>()
			.From("employees")
			.LookupJoin<LogEntry, LanguageLookup, int, object>(
				"languages_lookup",
				outer => outer.StatusCode,
				inner => inner.LanguageCode,
				(outer, inner) => new { outer.Message, Name = EsqlMetadata.SourceAs(inner!.LanguageName) }
			);

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*member of the lookup side*");
	}

	[Test]
	public void AsDocuments_AfterAJoinThatReturnsTheLookupSide_ThrowsNotSupported()
	{
		// _source is the document of the outer side: read as the lookup side, it would fill it with the wrong document
		var query = CreateQuery<LogEntry>()
			.From("employees", MetadataField.Source)
			.LookupJoin<LogEntry, LanguageLookup, int, LanguageLookup>(
				"languages_lookup",
				outer => outer.StatusCode,
				inner => inner.LanguageCode,
				(outer, inner) => inner!
			)
			.AsDocuments();

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*a projection or a join before it has already replaced*");
	}

	[Test]
	public void Select_AMemberFromTheDocumentAfterAJoinThatReturnsTheLookupSide_ThrowsNotSupported()
	{
		var query = CreateQuery<LogEntry>()
			.From("employees", MetadataField.Source)
			.LookupJoin<LogEntry, LanguageLookup, int, LanguageLookup>(
				"languages_lookup",
				outer => outer.StatusCode,
				inner => inner.LanguageCode,
				(outer, inner) => inner!
			)
			.Select(language => new { Name = EsqlMetadata.SourceAs(language.LanguageName) });

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*a projection or a join before it has already replaced*");
	}

	[Test]
	public void Select_TheDocumentIntoAMemberAfterAJoinThatReturnsTheLookupSide_ReadsTheOuterDocument()
	{
		// in a member the document is the _source metadata field, which after a join is the outer document, as for every marker
		var esql = CreateQuery<LogEntry>()
			.From("employees", MetadataField.Source)
			.LookupJoin<LogEntry, LanguageLookup, int, LanguageLookup>(
				"languages_lookup",
				outer => outer.StatusCode,
				inner => inner.LanguageCode,
				(outer, inner) => inner!
			)
			.Select(language => new { language.LanguageName, Employee = EsqlMetadata.SourceAs<LogEntry>() })
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM employees METADATA _source
            | LOOKUP JOIN languages_lookup ON statusCode == languageCode
            | RENAME _source AS employee
            | KEEP languageName, employee
            """.NativeLineEndings());
	}

	[Test]
	public void AsDocuments_AfterALeftOuterJoinThatReturnsTheLookupSide_ThrowsNotSupported()
	{
		// GroupJoin + SelectMany, whose result is the lookup side: _source holds the outer document
		var lookup = CreateQuery<LanguageLookup>().From("languages_lookup");
		var query = (
			from outer in CreateQuery<LogEntry>().From("employees", MetadataField.Source)
			join inner in lookup on outer.StatusCode equals inner.LanguageCode into ps
			from inner in ps.DefaultIfEmpty()
			select inner
		).AsDocuments();

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*a projection or a join before it has already replaced*");
	}

	[Test]
	public void LookupJoin_TheDocumentAsTheRow_KeepsOnlySource()
	{
		// the document is the row in the result selector too: _id would be a member of it
		var esql = CreateQuery<LogEntry>()
			.From("employees", MetadataField.Id)
			.LookupJoin<LogEntry, LanguageLookup, int, JsonObject>(
				"languages_lookup",
				outer => outer.StatusCode,
				inner => inner.LanguageCode,
				(outer, inner) => EsqlMetadata.Source
			)
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM employees METADATA _id, _source
            | LOOKUP JOIN languages_lookup ON statusCode == languageCode
            | KEEP _source
            """.NativeLineEndings());
	}

	[Test]
	public void LookupJoin_TheDocumentIntoAMemberNamedLikeALookupColumn_KeepsSourceOnce()
	{
		// renamed onto a column of the lookup side, _source would be an EVAL copy, which EVAL does not take
		var esql = CreateQuery<LogEntry>()
			.From("employees")
			.LookupJoin<LogEntry, LanguageLookup, int, object>(
				"languages_lookup",
				outer => outer.StatusCode,
				inner => inner.LanguageCode,
				(outer, inner) => new { LanguageName = EsqlMetadata.Source }
			)
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM employees METADATA _source
            | LOOKUP JOIN languages_lookup ON statusCode == languageCode
            | KEEP _source
            """.NativeLineEndings());
	}

	[Test]
	public void LookupJoin_AMemberFromTheDocumentNamedLikeALookupColumn_CopiesNoColumn()
	{
		// the outer lines are read from _source, which the join leaves as it is: an EVAL copy of lines would name no column
		var esql = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Source)
			.LookupJoin<SourcedOrder, SourcedOrder, double, object>(
				"orders_lookup",
				outer => outer.Total,
				inner => inner.Total,
				(outer, inner) => new { inner!.Reference, Lines = EsqlMetadata.SourceAs(outer.Lines) }
			)
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | LOOKUP JOIN orders_lookup ON total
            | KEEP reference, _source
            """.NativeLineEndings());
	}

	[Test]
	public void AsDocuments_AfterAJoinThatProjects_ThrowsNotSupported()
	{
		var query = CreateQuery<LogEntry>()
			.From("employees", MetadataField.Source)
			.LookupJoin<LogEntry, LanguageLookup, int, LogEntry>(
				"languages_lookup",
				outer => outer.StatusCode,
				inner => inner.LanguageCode,
				(outer, inner) => new LogEntry { Message = inner!.LanguageName }
			)
			.AsDocuments();

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*a projection or a join before it has already replaced*");
	}

	[Test]
	public void AsDocuments_AfterAJoinThatReturnsTheOuterSide_ReadsTheOuterDocument()
	{
		var esql = CreateQuery<LogEntry>()
			.From("employees", MetadataField.Source)
			.LookupJoin<LogEntry, LanguageLookup, int, LogEntry>(
				"languages_lookup",
				outer => outer.StatusCode,
				inner => inner.LanguageCode,
				(outer, inner) => outer
			)
			.AsDocuments()
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM employees METADATA _source
            | LOOKUP JOIN languages_lookup ON statusCode == languageCode
            | KEEP _source
            """.NativeLineEndings());
	}

	[Test]
	public void AsDocuments_AfterAProjection_ThrowsNotSupported()
	{
		// merged, the second Select would drop the first: Total would come from the document, not from the projection
		var query = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedOrder { Reference = o.Reference, Total = o.Total * 0.8 })
			.AsDocuments();

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*a projection or a join before it has already replaced*");
	}

	[Test]
	public void Select_AMemberFromTheDocumentAfterAProjection_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedOrderDto { Reference = o.Reference, Lines = o.Lines })
			.Select(d => new { d.Reference, Lines = EsqlMetadata.SourceAs(d.Lines) });

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*a projection or a join before it has already replaced*");
	}

	[Test]
	public void Select_AMemberFromTheDocumentMergedIntoTheRow_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedOrderDto { Lines = EsqlMetadata.SourceAs(o.Lines) })
			.Select(d => d.Lines);

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*has to be the value of one*");
	}

	[Test]
	public void AsDocuments_AfterACompletion_ReadsTheDocument()
	{
		// COMPLETION adds a column and keeps the others
		var esql = CreateQuery<LogEntry>()
			.From("logs")
			.Completion("message", InferenceEndpoints.OpenAi.Gpt41)
			.AsDocuments()
			.ToString();

		_ = esql.Should().StartWith("FROM logs METADATA _source").And.EndWith("| KEEP _source".NativeLineEndings());
	}

	[Test]
	public void AsDocuments_AfterARawFragment_ReadsTheDocument()
	{
		// a raw fragment is not read here: Elasticsearch names a missing _source itself
		var esql = CreateQuery<SourcedOrder>()
			.From("orders")
			.RawEsql("WHERE total > 10")
			.AsDocuments()
			.ToString();

		_ = esql.Should().StartWith("FROM orders METADATA _source").And.EndWith("| KEEP _source".NativeLineEndings());
	}

	[Test]
	public void AsDocuments_AfterAFuse_ReadsTheDocument()
	{
		// FUSE merges the rows of the branches and keeps their columns
		var esql = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Id | MetadataField.Index | MetadataField.Score | MetadataField.Source)
			.Fork(b => b.Where(o => o.Total > 1).Take(10), b => b.Where(o => o.Total < 1).Take(10))
			.Fuse()
			.AsDocuments()
			.ToString();

		_ = esql.Should().Contain("| FUSE").And.EndWith("| KEEP _source".NativeLineEndings());
	}

	[Test]
	public void Select_TheSourcePropertyWithoutTheFlag_RequestsIt()
	{
		var esql = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new { o.Reference, Doc = EsqlMetadata.Source })
			.ToString();

		_ = esql.Should().StartWith("FROM orders METADATA _source");
	}

	[Test]
	public void Select_TheSourcePropertyAfterAKeep_ThrowsNotSupported()
	{
		// the refusal names the property the projection wrote
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Keep("reference")
			.Select(o => new { o.Reference, Doc = EsqlMetadata.Source });

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("EsqlMetadata.Source reads the document's _source, which the rows no longer carry after KEEP. Read the document before it.");
	}

	[Test]
	public void Select_TheSourcePropertyAsTheRow_KeepsOnlySource()
	{
		// the row is the document, as with SourceAs<JsonObject>(): the other metadata would be members of it
		var esql = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Source | MetadataField.Score)
			.Select(o => EsqlMetadata.Source)
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _score, _source
            | KEEP _source
            """.NativeLineEndings());
	}

	[Test]
	public void Select_TheDocumentAsTheRowCastToObject_IsStillTheDocument()
	{
		// the cast keeps the value: the row is read from _source, as the type the cast names
		var esql = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => (object)EsqlMetadata.SourceAs<SourcedOrder>())
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | KEEP _source
            """.NativeLineEndings());
	}

	[Test]
	public void Select_TheDocumentAsTheRowThroughAs_IsStillTheDocument()
	{
		var esql = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => EsqlMetadata.SourceAs<SourcedOrder>() as object)
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | KEEP _source
            """.NativeLineEndings());
	}

	[Test]
	public void Select_TheDocumentAsTheRowCastAfterAProjection_ThrowsNotSupported()
	{
		var act = () => CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new { o.Reference })
			.Take(1)
			.Select(x => (object)EsqlMetadata.SourceAs<SourcedOrder>())
			.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("*reads the document into the row, which a projection or a join before it has already replaced*");
	}

	[Test]
	public void Select_AnIdentitySelectAfterAMemberFromTheDocument_KeepsTheProjection()
	{
		var esql = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedOrderDto { Reference = o.Reference, Lines = EsqlMetadata.SourceAs(o.Lines) })
			.Select(x => x)
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | KEEP reference, _source
            """.NativeLineEndings());
	}

	[Test]
	public void Select_AnIdentitySelectAfterATakeOfTheDocumentTakenIntoAMember_KeepsTheProjection()
	{
		// translated, the identity kept only _source, and total came back 0
		var esql = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new { o.Total, _source = EsqlMetadata.SourceAs<SourcedOrder>() })
			.Take(1)
			.Select(x => x)
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | KEEP total, _source
            | LIMIT 1
            """.NativeLineEndings());
	}

	[Test]
	public void Select_AfterATakeOfTheDocumentTakenIntoAMember_KeepsNoSource()
	{
		// renamed to document, _source is no longer a column: kept again, Elasticsearch answers Unknown column [_source]
		var esql = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new { o.Total, Document = EsqlMetadata.SourceAs<SourcedOrder>() })
			.Take(1)
			.Select(x => new { x.Total })
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | RENAME _source AS document
            | KEEP total, document
            | LIMIT 1
            | KEEP total
            """.NativeLineEndings());
	}

	[Test]
	public void Select_TheDocumentTakenIntoAMemberNamedSource_ThrowsNotSupported()
	{
		// read as an object of columns, the member gave KEEP _source.*, which Elasticsearch refuses
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new { _source = EsqlMetadata.SourceAs<SourcedOrder>() })
			.Take(1)
			.Select(x => new { x._source });

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("'Select' cannot use x._source, into which the projection before it takes the whole document*Project what is needed in that projection.");
	}

	[Test]
	public void Select_TheDocumentTakenIntoAMember_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new SourcedDocumentDto { Reference = o.Reference, Order = EsqlMetadata.SourceAs<SourcedOrder>() })
			.Where(d => d.Reference == "A")
			.Select(d => new { d.Reference, d.Order });

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("'Select' cannot use d.Order, into which*");
	}

	[Test]
	public void LookupJoin_TheDocumentTakenIntoAMember_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new SourcedDocumentDto { Reference = o.Reference, Order = EsqlMetadata.SourceAs<SourcedOrder>() })
			.LookupJoin<SourcedDocumentDto, SourcedOrder, string, object>(
				"orders_lookup",
				outer => outer.Reference,
				inner => inner.Reference,
				(outer, inner) => new { outer.Order, inner!.Total }
			);

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("'LookupJoin' cannot use outer.Order, into which*");
	}

	[Test]
	public void Select_AValueOfAColumnBesideTheDocumentTakenIntoAMember_IsComputed()
	{
		// the member that holds the document is matched as the projection names it: Length of a string names no column
		var esql = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new SourcedDocumentDto { Reference = o.Reference, Order = EsqlMetadata.SourceAs<SourcedOrder>() })
			.Take(1)
			.Select(d => new { Size = d.Reference.Length })
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | RENAME _source AS order
            | KEEP reference, order
            | LIMIT 1
            | EVAL size = LENGTH(reference)
            | KEEP size
            """.NativeLineEndings());
	}

	[Test]
	public void Where_InsideAnotherMemberOfTheSameTypeAsTheOneThatHoldsTheDocument_StaysOnTheColumn()
	{
		// Other.Order is built from the columns: only Hit.Order, by its whole path, holds the document
		var esql = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new
			{
				Hit = new SourcedHit { Order = EsqlMetadata.SourceAs<SourcedOrder>() },
				Other = new SourcedHit { Order = new SourcedOrder { Total = o.Total } }
			})
			.Where(x => x.Other.Order!.Total > 1)
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | RENAME _source AS hit.order, total AS other.order.total
            | KEEP hit.order, other.order.total
            | WHERE other.order.total > 1.0
            """.NativeLineEndings());
	}

	[Test]
	public void Where_InsideTheDocumentTakenIntoAMemberOfANestedObject_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new
			{
				Hit = new SourcedHit { Order = EsqlMetadata.SourceAs<SourcedOrder>() },
				Other = new SourcedHit { Order = new SourcedOrder { Total = o.Total } }
			})
			.Where(x => x.Hit.Order!.Total > 1);

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("'Where' cannot use x.Hit.Order.Total*");
	}

	[Test]
	public void Where_InsideTheDocumentOfAnObjectALaterSelectKeeps_ThrowsNotSupported()
	{
		// KEEP hit.* keeps hit.order, which still holds the document: WHERE hit.order.total would name no column
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new SourcedHitDto { Reference = o.Reference, Hit = new SourcedHit { Order = EsqlMetadata.SourceAs<SourcedOrder>() } })
			.Take(1)
			.Select(d => new { d.Hit })
			.Where(x => x.Hit!.Order!.Total > 1);

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("'Where' cannot use x.Hit.Order.Total*");
	}

	[Test]
	public void Select_AnObjectThatHoldsTheDocumentInAMember_KeepsIt()
	{
		var esql = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new SourcedHitDto { Reference = o.Reference, Hit = new SourcedHit { Order = EsqlMetadata.SourceAs<SourcedOrder>() } })
			.Take(1)
			.Select(d => new { d.Hit })
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | RENAME _source AS hit.order
            | KEEP reference, hit.order
            | LIMIT 1
            | KEEP hit.*
            """.NativeLineEndings());
	}

	[Test]
	public void Select_AfterAForkWhoseBranchesRenamedTheDocument_KeepsNoSource()
	{
		// renamed to order in every branch, _source is no column after the FORK: kept again, Elasticsearch answers Unknown column
		var esql = CreateQuery<SourcedDocumentDto>()
			.From("orders", MetadataField.Source)
			.Fork(
				b => b.Where(d => d.Reference == "a").Select(d => new SourcedDocumentDto { Reference = d.Reference, Order = EsqlMetadata.SourceAs<SourcedOrder>() }),
				b => b.Where(d => d.Reference == "b").Select(d => new SourcedDocumentDto { Reference = d.Reference, Order = EsqlMetadata.SourceAs<SourcedOrder>() }))
			.Select(d => new { d.Reference })
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | FORK (WHERE reference == "a" | RENAME _source AS order | KEEP reference, order) (WHERE reference == "b" | RENAME _source AS order | KEEP reference, order)
            | KEEP reference, _fork
            """.NativeLineEndings());
	}

	[Test]
	public void Fork_BranchesThatHoldTheDocumentDifferently_ThrowsNotSupported()
	{
		// one branch renames _source into order, the other keeps it: Elasticsearch fills each with null in the other branch,
		// which it cannot do for a _source, and refuses the query
		var query = CreateQuery<SourcedDocumentDto>()
			.From("orders", MetadataField.Source)
			.Fork(
				b => b.Where(d => d.Reference == "a").Select(d => new SourcedDocumentDto { Reference = d.Reference, Order = EsqlMetadata.SourceAs<SourcedOrder>() }),
				b => b.Where(d => d.Reference == "b"))
			.Select(d => new { d.Reference });

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("The branches of this FORK hold the document in different columns (fork1: order; fork2: _source)*");
	}

	[Test]
	public void Fork_BranchesThatLeaveOutTheDocument_KeepThem()
	{
		// the KEEP after the projection leaves order out: neither branch holds the document
		var esql = CreateQuery<ForkedOrder>()
			.From("orders", MetadataField.Source)
			.Fork(
				b => b.Select(o => new ForkedOrder { Reference = o.Reference, Total = o.Total, Order = EsqlMetadata.SourceAs<SourcedOrder>() })
					.Keep(o => o.Total, o => o.Reference),
				b => b.Keep(o => o.Total, o => o.Reference))
			.ToString();

		_ = esql.Should().Contain("| FORK (RENAME _source AS order | KEEP reference, total, order | KEEP total, reference) (KEEP total, reference)");
	}

	[Test]
	public void Fork_ABranchThatLeavesOutTheDocumentTheOtherHolds_ThrowsNotSupported()
	{
		var query = CreateQuery<ForkedOrder>()
			.From("orders", MetadataField.Source)
			.Fork(
				b => b.Select(o => new ForkedOrder { Reference = o.Reference, Total = o.Total, Order = EsqlMetadata.SourceAs<SourcedOrder>() })
					.Keep(o => o.Total, o => o.Reference),
				b => b.Select(o => new ForkedOrder { Reference = o.Reference, Total = o.Total, Order = EsqlMetadata.SourceAs<SourcedOrder>() }));

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("The branches of this FORK hold the document in different columns (fork1: none; fork2: order)*");
	}

	[Test]
	public void Fork_AfterTheDocumentIsDropped_KeepsTheBranches()
	{
		var esql = CreateQuery<ForkedOrder>()
			.From("orders", MetadataField.Source)
			.Drop("_source")
			.Fork(b => b.Take(1), b => b.Keep(o => o.Total, o => o.Reference))
			.ToString();

		_ = esql.Should().Contain("| DROP _source").And.Contain("| FORK (LIMIT 1) (KEEP total, reference)");
	}

	[Test]
	public void Fork_ARawBranchThatRenamesTheDocumentAsTheOtherDoes_KeepsIt()
	{
		var esql = CreateQuery<SourcedDocumentDto>()
			.From("orders", MetadataField.Source)
			.Fork(
				b => b.Select(d => new SourcedDocumentDto { Reference = d.Reference, Order = EsqlMetadata.SourceAs<SourcedOrder>() }),
				b => b.RawEsql("RENAME _source AS order | KEEP reference, order"))
			.ToString();

		_ = esql.Should().Contain("| FORK (RENAME _source AS order | KEEP reference, order) (RENAME _source AS order | KEEP reference, order)");
	}

	[Test]
	public void Fork_ARawBranchOfSeveralCommands_IsReadCommandByCommand()
	{
		// RawEsql splits its commands at line ends only: the fragment holds both, which are read one by one
		var esql = CreateQuery<SourcedDocumentDto>()
			.From("orders", MetadataField.Source)
			.Fork(
				b => b.RawEsql("RENAME _source AS order | KEEP order"),
				b => b.Select(d => new SourcedDocumentDto { Order = EsqlMetadata.SourceAs<SourcedOrder>() }))
			.ToString();

		_ = esql.Should().Contain("| FORK (RENAME _source AS order | KEEP order) (RENAME _source AS order | KEEP order)");
	}

	[Test]
	public void Fork_ARawBranchThatDropsTheDocumentAfterAWhere_ThrowsNotSupported()
	{
		var query = CreateQuery<ForkedOrder>()
			.From("orders", MetadataField.Source)
			.Fork(b => b.RawEsql("WHERE total > 0 | DROP _source"), b => b.Where(o => o.Total > 0));

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("The branches of this FORK hold the document in different columns (fork1: none; fork2: _source)*");
	}

	[Test]
	public void Fork_ARawBranchWithAComment_IsNotJudged()
	{
		// a comment, a quote or a backtick can hide a comma or a pipe: the fragment is not read, and its branch is left out
		var esql = CreateQuery<ForkedOrder>()
			.From("orders", MetadataField.Source)
			.Fork(b => b.RawEsql("KEEP total, _source /* document */"), b => b.RawEsql("KEEP total, _source"))
			.ToString();

		_ = esql.Should().Contain("| FORK (KEEP total, _source /* document */) (KEEP total, _source)");
	}

	[Test]
	public void Fork_ABranchThatCannotBeReadBesideTwoThatDiffer_ThrowsNotSupported()
	{
		// the quotes leave the third branch unread: the first two are compared still, and they differ
		var query = CreateQuery<ForkedOrder>()
			.From("orders", MetadataField.Source)
			.Fork(
				b => b.Keep(o => o.Total, o => o.Reference),
				b => b.Take(1),
				b => b.RawEsql("WHERE reference == \"a\""));

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("The branches of this FORK hold the document in different columns (fork1: none; fork2: _source)*");
	}

	[Test]
	public void Fork_ABranchThatCannotBeReadFirst_ComparesTheOthers()
	{
		var query = CreateQuery<ForkedOrder>()
			.From("orders", MetadataField.Source)
			.Fork(
				b => b.RawEsql("WHERE total > 0 /* positive */"),
				b => b.Keep(o => o.Total, o => o.Reference),
				b => b.Take(1));

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("The branches of this FORK hold the document in different columns (fork2: none; fork3: _source)*");
	}

	[Test]
	public void Fork_ABranchThatCannotBeReadBesideTwoThatAgree_KeepsTheBranches()
	{
		var esql = CreateQuery<ForkedOrder>()
			.From("orders", MetadataField.Source)
			.Fork(
				b => b.Take(1),
				b => b.Where(o => o.Total > 0),
				b => b.RawEsql("KEEP total, `_source`"))
			.ToString();

		_ = esql.Should().Contain("| FORK (LIMIT 1) (WHERE total > 0").And.Contain("(KEEP total, `_source`)");
	}

	[Test]
	public void Fork_AfterAProjectionThatRenamedTheDocument_ChecksTheBranches()
	{
		// order holds the document before the FORK: one branch keeps it, the other leaves it out
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new SourcedDocumentDto { Reference = o.Reference, Order = EsqlMetadata.SourceAs<SourcedOrder>() })
			.Fork(b => b.Where(d => d.Reference == "a"), b => b.Keep(d => d.Reference, d => d.Lines));

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("The branches of this FORK hold the document in different columns (fork1: order; fork2: none)*");
	}

	[Test]
	public void Fork_BranchesThatHoldTheDocumentInTheSameColumn_KeepIt()
	{
		// a member named _source is the _source column itself, which the other branch keeps as metadata
		var esql = CreateQuery<SourcedDocumentDto>()
			.From("orders", MetadataField.Source)
			.Fork(
				b => b.Select(d => new SourcedDocumentDto { Reference = d.Reference, Source = EsqlMetadata.Source }),
				b => b.Select(d => new SourcedDocumentDto { Reference = d.Reference }))
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | FORK (KEEP reference, _source) (KEEP reference, _source)
            """.NativeLineEndings());
	}

	[Test]
	public void Where_InsideTheDocumentAfterAnIdentitySelect_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new SourcedDocumentDto { Reference = o.Reference, Order = EsqlMetadata.SourceAs<SourcedOrder>() })
			.Take(1)
			.Select(d => d)
			.Where(d => d.Order!.Total > 0);

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("'Where' cannot use d.Order.Total*");
	}

	[Test]
	public void Select_TheRowAsAWholeAfterAMemberFromTheDocument_ThrowsNotSupported()
	{
		// the second selector takes the row whole, so it has no member to take from the first: the two stay apart
		var query = CreateQuery<SourcedOrder>()
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedOrderDto { Reference = o.Reference, Lines = EsqlMetadata.SourceAs(o.Lines) })
			.Select(x => new { Order = x });

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("A Select after a projection that reads members with EsqlMetadata.SourceAs is not supported*");
	}

	[Test]
	public void Select_TheSourcePropertyBesideAMemberFromTheDocument_DoesNotDependOnTheirOrder()
	{
		var sourceFirst = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new { Doc = EsqlMetadata.Source, Lines = EsqlMetadata.SourceAs(o.Lines) })
			.ToString();
		var memberFirst = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new { Lines = EsqlMetadata.SourceAs(o.Lines), Doc = EsqlMetadata.Source })
			.ToString();

		// _source stays one column, which the reader reads both members from: EVAL does not take a _source
		const string expected = """
            FROM orders METADATA _source
            | KEEP _source
            """;
		_ = sourceFirst.Should().Be(expected.NativeLineEndings());
		_ = memberFirst.Should().Be(expected.NativeLineEndings());
	}

	[Test]
	public void Select_TheTypedDocumentBesideAMemberFromTheDocument_KeepsSourceOnce()
	{
		var esql = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new SourcedDocumentDto
			{
				Reference = o.Reference,
				Order = EsqlMetadata.SourceAs<SourcedOrder>(),
				Lines = EsqlMetadata.SourceAs(o.Lines)
			})
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | KEEP reference, _source
            """.NativeLineEndings());
	}

	[Test]
	public void Select_TwoMembersThatTakeTheDocument_KeepSourceOnce()
	{
		// two aliases of _source would be EVAL copies, which EVAL does not take: both are read from the one column
		var esql = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new SourcedDocumentDto { Document = EsqlMetadata.Source, Order = EsqlMetadata.SourceAs<SourcedOrder>() })
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | KEEP _source
            """.NativeLineEndings());
	}

	[Test]
	public void Select_AMemberNamedSourceBesideAMemberFromTheDocument_KeepsSourceOnce()
	{
		var esql = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new { _source = EsqlMetadata.Source, Lines = EsqlMetadata.SourceAs(o.Lines) })
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | KEEP _source
            """.NativeLineEndings());
	}

	[Test]
	public void Select_TheDocumentInANestedObjectBesideAMemberFromTheDocument_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new { Inner = new { Doc = EsqlMetadata.Source }, Lines = EsqlMetadata.SourceAs(o.Lines) });

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("*takes the whole document, which is read here from the _source column*");
	}

	[Test]
	public void Where_InsideTheDocumentTakenIntoAMember_ThrowsNotSupported()
	{
		// renamed from _source, the member holds the document in its column, but the members inside it have none
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new SourcedDocumentDto { Reference = o.Reference, Order = EsqlMetadata.SourceAs<SourcedOrder>() })
			.Where(d => d.Order!.Total > 0);

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>()
			.WithMessage("'Where' cannot use d.Order.Total: the projection before it takes the whole document into d.Order*");
	}

	[Test]
	public void OrderBy_InsideTheDocumentTakenIntoAMember_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new SourcedDocumentDto { Reference = o.Reference, Order = EsqlMetadata.SourceAs<SourcedOrder>() })
			.OrderBy(d => d.Order!.Total);

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("'OrderBy' cannot use d.Order.Total*");
	}

	[Test]
	public void Select_InsideTheDocumentTakenIntoAMember_ThrowsNotSupported()
	{
		// the two Selects stay apart: the document has no member to merge into the second
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new SourcedDocumentDto { Reference = o.Reference, Order = EsqlMetadata.SourceAs<SourcedOrder>() })
			.Select(d => new { d.Reference, d.Order!.Total });

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("'Select' cannot use d.Order.Total*");
	}

	[Test]
	public void GroupBy_SummingInsideTheDocumentTakenIntoAMember_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new SourcedDocumentDto { Reference = o.Reference, Order = EsqlMetadata.SourceAs<SourcedOrder>() })
			.GroupBy(d => d.Reference)
			.Select(g => new { g.Key, Total = g.Sum(d => d.Order!.Total) });

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("'Select' cannot use d.Order.Total*");
	}

	[Test]
	public void LookupJoin_OnAKeyInsideTheDocumentTakenIntoAMember_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new SourcedDocumentDto { Reference = o.Reference, Order = EsqlMetadata.SourceAs<SourcedOrder>() })
			.LookupJoin<SourcedDocumentDto, SourcedOrder, double, object>(
				"orders_lookup",
				outer => outer.Order!.Total,
				inner => inner.Total,
				(outer, inner) => new { outer.Reference, inner!.Total }
			);

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("'LookupJoin' cannot use outer.Order.Total*");
	}

	[Test]
	public void Fork_ABranchReadingInsideTheDocumentTakenIntoAMember_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new SourcedDocumentDto { Reference = o.Reference, Order = EsqlMetadata.SourceAs<SourcedOrder>() })
			.Fork(b => b.Where(d => d.Order!.Total > 1), b => b.Where(d => d.Reference == "A"));

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("'Where' cannot use d.Order.Total*");
	}

	[Test]
	public void Where_InsideTheDocumentTheBranchesOfAForkTookIntoAMember_ThrowsNotSupported()
	{
		var query = CreateQuery<SourcedDocumentDto>()
			.From("orders", MetadataField.Source)
			.Fork(
				b => b.Where(d => d.Reference == "a").Select(d => new SourcedDocumentDto { Reference = d.Reference, Order = EsqlMetadata.SourceAs<SourcedOrder>() }),
				b => b.Where(d => d.Reference == "b").Select(d => new SourcedDocumentDto { Reference = d.Reference, Order = EsqlMetadata.SourceAs<SourcedOrder>() }))
			.Where(d => d.Order!.Total > 1);

		var act = () => query.ToString();

		_ = act.Should().Throw<NotSupportedException>().WithMessage("'Where' cannot use d.Order.Total*");
	}

	[Test]
	public void Where_OnAColumnBesideTheDocumentTakenIntoAMember_StaysOnTheColumn()
	{
		var esql = CreateQuery<SourcedOrder>()
			.From("orders")
			.Select(o => new SourcedDocumentDto { Reference = o.Reference, Order = EsqlMetadata.SourceAs<SourcedOrder>() })
			.Where(d => d.Reference == "A")
			.ToString();

		_ = esql.Should().Be(
			"""
            FROM orders METADATA _source
            | RENAME _source AS order
            | KEEP reference, order
            | WHERE reference == "A"
            """.NativeLineEndings());
	}
}
