// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elastic.Esql.Core;
using Elastic.Esql.Materialization;
using Elastic.Esql.Tests.Execution;

namespace Elastic.Esql.Tests.Materialization;

/// <summary>
/// Members declared as read from <c>_source</c> take their value from the document, at their path,
/// rather than from a column: a list of objects arrives as the document holds it.
/// </summary>
public class SourceMemberMaterializationTests
{
	private static readonly SourceMember Lines = new("lines", ["lines"]);
	private static readonly SourceMember WholeRow = new(string.Empty, []);

	private static string Response(params string[] documents) =>
		"{\"columns\":[{\"name\":\"reference\",\"type\":\"keyword\"},{\"name\":\"_source\",\"type\":\"_source\"}],\"values\":["
		+ string.Join(",", documents.Select((document, i) => $"[\"A{i + 1}\",{document}]"))
		+ "]}";

	private static List<T> ReadRows<T>(string json, params SourceMember[] members)
	{
		using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
		var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = EsqlTestMappingContext.Default };
		return new EsqlResponseReader(new JsonMetadataManager(options), members).ReadRows<T>(stream).Rows.ToList();
	}

	private static string Skus(IEnumerable<SourcedLine> lines) => string.Join(",", lines.Select(line => $"{line.Sku}x{line.Qty}"));

	[Test]
	public void ReadRows_AListOfObjectsFromTheDocument_KeepsEachObjectWhole()
	{
		var rows = ReadRows<SourcedOrderDto>(Response("""{"lines":[{"sku":"a","qty":1},{"sku":"b","qty":2}]}"""), Lines);

		_ = rows.Should().ContainSingle();
		_ = rows[0].Reference.Should().Be("A1");
		_ = Skus(rows[0].Lines).Should().Be("ax1,bx2");
	}

	[Test]
	public void ReadRows_TwoMembersFromTheDocument_ReadItOnce()
	{
		var rows = ReadRows<SourcedOrderDto>(
			Response("""{"lines":[{"sku":"a","qty":1}],"returns":[{"sku":"r","qty":1}]}"""),
			Lines,
			new SourceMember("returns", ["returns"])
		);

		_ = Skus(rows[0].Lines).Should().Be("ax1");
		_ = Skus(rows[0].Returns).Should().Be("rx1");
	}

	[Test]
	public void ReadRows_ASingleObjectWhereTheMemberIsAList_BecomesAListOfOne()
	{
		// Elasticsearch accepts one object where the mapping expects several
		var rows = ReadRows<SourcedOrderDto>(Response("""{"lines":{"sku":"solo","qty":3}}"""), Lines);

		_ = Skus(rows[0].Lines).Should().Be("solox3");
	}

	[Test]
	public void ReadRows_ANullInTheDocument_KeepsTheInitializer()
	{
		var rows = ReadRows<SourcedOrderDto>(Response("""{"lines":null}"""), Lines);

		_ = rows[0].Lines.Should().NotBeNull().And.BeEmpty();
	}

	[Test]
	public void ReadRows_AMemberTheDocumentDoesNotHold_KeepsTheInitializer()
	{
		var rows = ReadRows<SourcedOrderDto>(Response("""{"reference":"A1"}"""), Lines);

		_ = rows[0].Lines.Should().NotBeNull().And.BeEmpty();
	}

	[Test]
	public void ReadRows_APathBelowTheTopOfTheDocument_IsFollowed()
	{
		// the top-level lines are a different member, and must not be taken
		var rows = ReadRows<SourcedOrderDto>(
			Response("""{"shipping":{"lines":[{"sku":"n","qty":9}]},"lines":[{"sku":"top","qty":0}]}"""),
			new SourceMember("lines", ["shipping", "lines"])
		);

		_ = Skus(rows[0].Lines).Should().Be("nx9");
	}

	[Test]
	public void ReadRows_AnObjectFromTheDocument_IsReadWhole()
	{
		var rows = ReadRows<SourcedOrderDto>(Response("""{"first":{"sku":"f","qty":1}}"""), new SourceMember("first", ["first"]));

		_ = rows[0].First.Should().NotBeNull();
		_ = rows[0].First!.Sku.Should().Be("f");
	}

	[Test]
	public void ReadRows_ANullSourceCell_LeavesTheMemberAsInitialized()
	{
		var rows = ReadRows<SourcedOrderDto>(Response("null"), Lines);

		_ = rows[0].Reference.Should().Be("A1");
		_ = rows[0].Lines.Should().BeEmpty();
	}

	[Test]
	public void ReadRows_TwoRows_EachReadsItsOwnDocument()
	{
		var rows = ReadRows<SourcedOrderDto>(Response("""{"lines":[{"sku":"a","qty":1}]}""", "{}"), Lines);

		_ = Skus(rows[0].Lines).Should().Be("ax1");
		_ = rows[1].Reference.Should().Be("A2");
		_ = rows[1].Lines.Should().BeEmpty();
	}

	[Test]
	public async Task Query_AMemberDeclaredFromTheDocument_ArrivesFilledSyncAndAsync()
	{
		var executor = new CapturingQueryExecutor
		{
			ResponseJson = Response("""{"lines":[{"sku":"a","qty":1},{"sku":"b","qty":2}]}""")
		};
		var provider = new EsqlQueryProvider(
			new JsonSerializerOptions { TypeInfoResolver = EsqlTestMappingContext.Default, PropertyNamingPolicy = JsonNamingPolicy.CamelCase },
			executor
		);

		var query = new EsqlQueryable<SourcedOrder>(provider)
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedOrderDto { Reference = o.Reference, Lines = EsqlMetadata.SourceAs(o.Lines) });

		_ = Skus(query.ToList()[0].Lines).Should().Be("ax1,bx2");
		_ = Skus((await query.AsEsqlQueryable().ToListAsync())[0].Lines).Should().Be("ax1,bx2");
	}

	[Test]
	public void ReadRows_TheDocumentAsTheRow_FillsEveryMember()
	{
		var rows = ReadRows<SourcedOrder>(
			"""
			{"columns":[{"name":"_source","type":"_source"}],"values":[
			[{"reference":"A1","total":9.5,"lines":[{"sku":"a","qty":1}],"shipping":{"lines":[{"sku":"s","qty":2}]}}]
			]}
			""",
			WholeRow
		);

		_ = rows[0].Reference.Should().Be("A1");
		_ = rows[0].Total.Should().Be(9.5);
		_ = Skus(rows[0].Lines).Should().Be("ax1");
		_ = Skus(rows[0].Shipping!.Lines).Should().Be("sx2");
	}

	[Test]
	public void ReadRows_TheDocumentAsTheRow_WrapsASingleObjectAndKeepsInitializersOverNull()
	{
		var rows = ReadRows<SourcedOrder>(
			"""{"columns":[{"name":"_source","type":"_source"}],"values":[[{"reference":"A1","lines":{"sku":"solo","qty":3},"returns":null}]]}""",
			WholeRow
		);

		_ = Skus(rows[0].Lines).Should().Be("solox3");
		_ = rows[0].Returns.Should().NotBeNull().And.BeEmpty();
	}

	[Test]
	public async Task Query_TheWholeRowFromTheDocument_ArrivesFilledSyncAndAsync()
	{
		var executor = new CapturingQueryExecutor
		{
			ResponseJson = """
				{"columns":[{"name":"_source","type":"_source"}],"values":[
				[{"reference":"A1","lines":[{"sku":"a","qty":1},{"sku":"b","qty":2}]}]
				]}
				"""
		};
		var provider = new EsqlQueryProvider(
			new JsonSerializerOptions { TypeInfoResolver = EsqlTestMappingContext.Default, PropertyNamingPolicy = JsonNamingPolicy.CamelCase },
			executor
		);

		var query = new EsqlQueryable<SourcedOrder>(provider)
			.From("orders", MetadataField.Source)
			.Select(o => EsqlMetadata.SourceAs<SourcedOrder>());

		_ = query.ToString().Should().Be(
			"""
            FROM orders METADATA _source
            | KEEP _source
            """.NativeLineEndings());
		_ = Skus(query.ToList()[0].Lines).Should().Be("ax1,bx2");
		_ = Skus((await query.AsEsqlQueryable().ToListAsync())[0].Lines).Should().Be("ax1,bx2");
	}

	[Test]
	public void Query_AsDocuments_IsTheWholeRowFromTheDocument()
	{
		var executor = new CapturingQueryExecutor
		{
			ResponseJson = """{"columns":[{"name":"_source","type":"_source"}],"values":[[{"reference":"A1","lines":[{"sku":"a","qty":1}]}]]}"""
		};
		var provider = new EsqlQueryProvider(
			new JsonSerializerOptions { TypeInfoResolver = EsqlTestMappingContext.Default, PropertyNamingPolicy = JsonNamingPolicy.CamelCase },
			executor
		);

		var query = new EsqlQueryable<SourcedOrder>(provider)
			.From("orders", MetadataField.Source)
			.AsDocuments();

		_ = query.ToString().Should().Be(
			"""
            FROM orders METADATA _source
            | KEEP _source
            """.NativeLineEndings());
		_ = Skus(query.ToList()[0].Lines).Should().Be("ax1");
	}

	[Test]
	public void Query_AsDocumentsAfterAFilter_FiltersOnTheColumns()
	{
		var query = new EsqlQueryable<SourcedOrder>(new EsqlQueryProvider())
			.From("orders", MetadataField.Source)
			.Where(o => o.Total > 10)
			.OrderBy(o => o.Reference)
			.AsDocuments();

		_ = query.ToString().Should().Be(
			"""
            FROM orders METADATA _source
            | WHERE total > 10.0
            | SORT reference
            | KEEP _source
            """.NativeLineEndings());
	}

	[Test]
	public void Query_ANestedMemberFromTheDocument_IsReadAtItsPath()
	{
		var executor = new CapturingQueryExecutor
		{
			ResponseJson = Response("""{"shipping":{"lines":[{"sku":"n","qty":9}]},"lines":[{"sku":"top","qty":0}]}""")
		};
		var provider = new EsqlQueryProvider(
			new JsonSerializerOptions { TypeInfoResolver = EsqlTestMappingContext.Default, PropertyNamingPolicy = JsonNamingPolicy.CamelCase },
			executor
		);

		var rows = new EsqlQueryable<SourcedOrder>(provider)
			.From("orders")
			.Select(o => new SourcedOrderDto { Reference = o.Reference, Lines = EsqlMetadata.SourceAs(o.Shipping!.Lines) })
			.ToList();

		_ = Skus(rows[0].Lines).Should().Be("nx9");
	}

	private static EsqlQueryable<SourcedOrder> Orders(string responseJson, JsonSerializerOptions? options = null) =>
		new(new EsqlQueryProvider(
			options ?? new JsonSerializerOptions { TypeInfoResolver = EsqlTestMappingContext.Default, PropertyNamingPolicy = JsonNamingPolicy.CamelCase },
			new CapturingQueryExecutor { ResponseJson = responseJson }
		));

	private static string Document(string source) =>
		"{\"columns\":[{\"name\":\"_source\",\"type\":\"_source\"}],\"values\":[[" + source + "]]}";

	[Test]
	public async Task Query_TheFirstRow_IsReadFromTheDocumentSyncAndAsync()
	{
		var documents = Orders(Document("""{"reference":"A1","lines":[{"sku":"a","qty":1}]}""")).From("orders", MetadataField.Source).AsDocuments();
		var members = Orders(Response("""{"lines":[{"sku":"a","qty":1}]}""")).From("orders", MetadataField.Source)
			.Select(o => new SourcedOrderDto { Reference = o.Reference, Lines = EsqlMetadata.SourceAs(o.Lines) });

		var first = documents.First();
		var firstAsync = await documents.FirstAsync();

		_ = first.Reference.Should().Be("A1");
		_ = Skus(first.Lines).Should().Be("ax1");
		_ = Skus(firstAsync.Lines).Should().Be("ax1");
		_ = Skus(members.First().Lines).Should().Be("ax1");
		_ = Skus((await members.AsEsqlQueryable().FirstAsync()).Lines).Should().Be("ax1");
	}

	[Test]
	public void Query_TheDocumentsHandedBackByAnIdentitySelect_AreStillReadFromTheDocument()
	{
		var rows = Orders(Document("""{"reference":"A1","lines":[{"sku":"a","qty":1}]}"""))
			.From("orders", MetadataField.Source)
			.AsDocuments()
			.Select(o => o)
			.ToList();

		_ = rows[0].Reference.Should().Be("A1");
		_ = Skus(rows[0].Lines).Should().Be("ax1");
	}

	[Test]
	public void Query_TheDocumentBesideAMemberFromTheDocument_FillsBothFromTheOneColumn()
	{
		var row = Orders(Document("""{"reference":"A1","lines":{"sku":"a","qty":1}}"""))
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedDocumentDto
			{
				Document = EsqlMetadata.Source,
				Order = EsqlMetadata.SourceAs<SourcedOrder>(),
				Lines = EsqlMetadata.SourceAs(o.Lines)
			})
			.ToList()[0];

		_ = row.Document!["reference"]!.GetValue<string>().Should().Be("A1");
		_ = row.Order!.Reference.Should().Be("A1");
		_ = Skus(row.Order.Lines).Should().Be("ax1");
		_ = Skus(row.Lines).Should().Be("ax1");
	}

	[Test]
	public void Query_TheTypedDocumentIntoAMember_ShapesItAsTheDocumentAsTheRow()
	{
		// RENAME _source AS order: the copy of _source is shaped by the member's type, a single object as a list of one
		const string response = """{"columns":[{"name":"order","type":"_source"}],"values":[[{"reference":"A1","lines":{"sku":"a","qty":1}}]]}""";
		var row = Orders(response)
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedDocumentDto { Order = EsqlMetadata.SourceAs<SourcedOrder>() })
			.ToList()[0];

		_ = row.Order!.Reference.Should().Be("A1");
		_ = Skus(row.Order.Lines).Should().Be("ax1");
	}

	[Test]
	public void Query_TheTypedDocumentIntoAMemberOfANestedObject_ShapesItAsAtTheTop()
	{
		// RENAME _source AS hit.order: the copy of _source under the nested object is shaped by the type of its member too
		const string response = """{"columns":[{"name":"reference","type":"keyword"},{"name":"hit.order","type":"_source"}],"values":[["A1",{"reference":"A1","lines":{"sku":"a","qty":1}}]]}""";
		var row = Orders(response)
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedHitDto { Reference = o.Reference, Hit = new SourcedHit { Order = EsqlMetadata.SourceAs<SourcedOrder>() } })
			.ToList()[0];

		_ = row.Reference.Should().Be("A1");
		_ = row.Hit!.Order!.Reference.Should().Be("A1");
		_ = Skus(row.Hit.Order.Lines).Should().Be("ax1");
	}

	[Test]
	public void Query_TheSourcePropertyAsTheRow_IsTheDocumentAsSourceAsIs()
	{
		const string document = """{"reference":"A1","total":10}""";
		var source = Orders(Document(document)).From("orders", MetadataField.Source).Select(o => EsqlMetadata.Source).ToList()[0];
		var sourceAs = Orders(Document(document)).From("orders", MetadataField.Source).Select(o => EsqlMetadata.SourceAs<JsonObject>()).ToList()[0];

		_ = source.ToJsonString().Should().Be(document);
		_ = sourceAs.ToJsonString().Should().Be(document);
	}

	[Test]
	public void Query_TheDocumentAsTheRowUnderACast_IsTheDocument()
	{
		// a cast to a type the document already is keeps it the row: not a row holding a _source column
		const string document = """{"reference":"A1","total":10}""";
		var source = Orders(Document(document)).From("orders", MetadataField.Source).Select(o => (JsonNode)EsqlMetadata.Source).ToList()[0];
		var sourceAs = Orders(Document(document)).From("orders", MetadataField.Source).Select(o => (JsonNode)EsqlMetadata.SourceAs<JsonObject>()).ToList()[0];

		_ = source.ToJsonString().Should().Be(document);
		_ = sourceAs.ToJsonString().Should().Be(document);
	}

	private static EsqlQueryable<T> Rows<T>(string responseJson) =>
		new(new EsqlQueryProvider(
			new JsonSerializerOptions { TypeInfoResolver = EsqlTestMappingContext.Default, PropertyNamingPolicy = JsonNamingPolicy.CamelCase },
			new CapturingQueryExecutor { ResponseJson = responseJson }
		));

	[Test]
	public void Query_AListInADictionaryHeldAsASingleObject_BecomesAListOfOne()
	{
		var document = Rows<SourcedGroupedOrder>(Document("""{"reference":"A1","groups":{"sale":{"sku":"b","qty":2}}}"""))
			.From("orders", MetadataField.Source)
			.AsDocuments()
			.ToList()[0];
		var member = Rows<SourcedGroupedOrder>(Response("""{"groups":{"sale":{"sku":"b","qty":2}}}"""))
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedGroupedOrder { Reference = o.Reference, Groups = EsqlMetadata.SourceAs(o.Groups) })
			.ToList()[0];

		_ = Skus(document.Groups["sale"]).Should().Be("bx2");
		_ = Skus(member.Groups["sale"]).Should().Be("bx2");
	}

	[Test]
	public void Query_AMemberNamedSourceBesideAMemberFromTheDocument_IsTheDocument()
	{
		var row = Orders(Document("""{"reference":"A1","lines":[{"sku":"a","qty":1}]}"""))
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedDocumentDto { Source = EsqlMetadata.Source, Lines = EsqlMetadata.SourceAs(o.Lines) })
			.ToList()[0];

		_ = row.Source!["reference"]!.GetValue<string>().Should().Be("A1");
		_ = Skus(row.Lines).Should().Be("ax1");
	}

	[Test]
	public void Query_TwoMembersThatTakeTheDocument_AreBothFilledFromTheOneColumn()
	{
		var row = Orders(Document("""{"reference":"A1","lines":{"sku":"a","qty":1}}"""))
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedDocumentDto { Document = EsqlMetadata.Source, Order = EsqlMetadata.SourceAs<SourcedOrder>() })
			.ToList()[0];

		_ = row.Document!["reference"]!.GetValue<string>().Should().Be("A1");
		_ = Skus(row.Order!.Lines).Should().Be("ax1");
	}

	[Test]
	public void Query_ADictionaryAsTheRow_ShapesItsValues()
	{
		var row = Rows<Dictionary<string, List<SourcedLine>>>(Document("""{"sale":{"sku":"b","qty":2}}"""))
			.From("orders", MetadataField.Source)
			.AsDocuments()
			.ToList()[0];

		_ = Skus(row["sale"]).Should().Be("bx2");
	}

	[Test]
	public void Query_ABinaryMember_IsReadAsTheSerializerReadsIt()
	{
		// a byte array is a base64 string to the serializer, not a list to wrap a single value into
		var document = Orders(Document("""{"reference":"A1","scan":"aGk="}""")).From("orders", MetadataField.Source).AsDocuments().ToList()[0];
		var member = Orders(Response("""{"scan":"aGk="}""")).From("orders", MetadataField.Source)
			.Select(o => new SourcedOrderDto { Reference = o.Reference, Scan = EsqlMetadata.SourceAs(o.Scan) })
			.ToList()[0];

		_ = document.Scan.Should().Equal("hi"u8.ToArray());
		_ = member.Scan.Should().Equal("hi"u8.ToArray());
	}

	[Test]
	public void Query_TheDocumentAsTheRow_ShapesNestedMembersAsTheTopLevelOnes()
	{
		var response = """
			{"columns":[{"name":"_source","type":"_source"}],"values":[
			[{"reference":"A1","shipping":{"lines":{"sku":"s","qty":1}}}],
			[{"reference":"A2","shipping":{"lines":null}}]
			]}
			""";
		var rows = Orders(response)
			.From("orders", MetadataField.Source)
			.AsDocuments()
			.ToList();

		_ = Skus(rows[0].Shipping!.Lines).Should().Be("sx1");
		_ = rows[1].Shipping!.Lines.Should().NotBeNull().And.BeEmpty();
	}

	[Test]
	public void Query_ANameInAnotherCase_IsMatchedWhenTheOptionsIgnoreCase()
	{
		var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = EsqlTestMappingContext.Default };

		var member = Orders(Response("""{"Lines":[{"sku":"a","qty":1}]}"""), options).From("orders", MetadataField.Source)
			.Select(o => new SourcedOrderDto { Reference = o.Reference, Lines = EsqlMetadata.SourceAs(o.Lines) })
			.ToList()[0];
		var document = Orders(Document("""{"reference":"A1","Lines":{"sku":"s","qty":1}}"""), options)
			.From("orders", MetadataField.Source)
			.AsDocuments()
			.ToList()[0];

		_ = Skus(member.Lines).Should().Be("ax1");
		_ = Skus(document.Lines).Should().Be("sx1");
	}

	[Test]
	public void Query_TheSameNameUnderTwoParents_FillsEachMemberFromItsOwn()
	{
		var row = Orders(Response("""{"shipping":{"lines":[{"sku":"s","qty":1}]},"billing":{"lines":[{"sku":"b","qty":2}]}}"""))
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedOrderDto
			{
				Reference = o.Reference,
				Lines = EsqlMetadata.SourceAs(o.Shipping!.Lines),
				BillingLines = EsqlMetadata.SourceAs(o.Billing!.Lines)
			})
			.ToList()[0];

		_ = Skus(row.Lines).Should().Be("sx1");
		_ = Skus(row.BillingLines).Should().Be("bx2");
	}

	[Test]
	public void Query_AnObjectAndAMemberBelowIt_AreBothFilled()
	{
		var row = Orders(Response("""{"shipping":{"lines":[{"sku":"s","qty":1}]}}"""))
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedOrderDto
			{
				Reference = o.Reference,
				Shipping = EsqlMetadata.SourceAs(o.Shipping),
				Lines = EsqlMetadata.SourceAs(o.Shipping!.Lines)
			})
			.ToList()[0];

		_ = Skus(row.Shipping!.Lines).Should().Be("sx1");
		_ = Skus(row.Lines).Should().Be("sx1");
	}

	[Test]
	public void Query_OneValueIntoTwoMembers_FillsBoth()
	{
		var row = Orders(Response("""{"lines":[{"sku":"a","qty":1}]}"""))
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedOrderDto { Reference = o.Reference, Lines = EsqlMetadata.SourceAs(o.Lines), Returns = EsqlMetadata.SourceAs(o.Lines) })
			.ToList()[0];

		_ = Skus(row.Lines).Should().Be("ax1");
		_ = Skus(row.Returns).Should().Be("ax1");
	}

	[Test]
	public void Query_MembersNamedLikeAKeywordOrWithADot_AreReadUnderTheirJsonNames()
	{
		// "first" is quoted in ES|QL, and "note.text" is one name in the document, not a path
		var row = Orders(Response("""{"first":{"sku":"f","qty":1},"note":{"text":"nested"},"note.text":"dotted"}"""))
			.From("orders", MetadataField.Source)
			.Select(o => new SourcedOrderDto
			{
				Reference = o.Reference,
				First = EsqlMetadata.SourceAs(o.First),
				NoteText = EsqlMetadata.SourceAs(o.NoteText)
			})
			.ToList()[0];

		_ = row.First!.Sku.Should().Be("f");
		_ = row.NoteText.Should().Be("dotted");
	}

	[Test]
	public void Query_ASingleValueForAJsonArrayMember_IsWrappedAsTheColumnsWrapIt()
	{
		// JsonArray has no collection contract, but its converter takes only an array: the columns wrap a single value too
		var document = Orders(Document("""{"reference":"A1","tags":"x"}""")).From("orders", MetadataField.Source).AsDocuments().ToList()[0];
		var member = Orders(Response("""{"tags":"y"}""")).From("orders", MetadataField.Source)
			.Select(o => new SourcedOrderDto { Reference = o.Reference, Tags = EsqlMetadata.SourceAs(o.Tags) })
			.ToList()[0];

		_ = document.Tags!.ToJsonString().Should().Be("""["x"]""");
		_ = member.Tags!.ToJsonString().Should().Be("""["y"]""");
	}
}
