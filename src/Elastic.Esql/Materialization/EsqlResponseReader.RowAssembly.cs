// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Elastic.Esql.Materialization;

internal sealed partial class EsqlResponseReader
{
	// A row keeps its per-column and per-branch scratch on the stack up to these counts and rents it from the pool beyond
	// them, which bounds the stack a wide layout takes per row.
	private const int MaxStackBranches = 128;
	private const int MaxStackColumns = 64;

	[UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Serialization delegates to the user-provided JsonSerializerOptions/JsonSerializerContext which is expected to include an AOT-safe TypeInfoResolver.")]
	[UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Serialization delegates to the user-provided JsonSerializerOptions/JsonSerializerContext which is expected to include an AOT-safe TypeInfoResolver.")]
	private static bool TryReadNextRow<T>(
		ref ReadOnlySequence<byte> buffer,
		bool isFinalBlock,
		ref JsonReaderState state,
		ColumnLayout layout,
		RowAssemblyBuffers buffers,
		RowMaterializationPlan<T> plan,
		out T? item,
		out bool reachedEnd)
	{
		item = default;
		reachedEnd = false;

		// Fast paths: eligible layouts bind cells straight off the reader, and scalar reads of the built-in
		// kinds read the one cell the same way. A row whose token shapes need the serializer's coercion or error
		// semantics falls through, per row, to assemble-and-deserialize below.
		var bindsDirect = buffers.IsScalar ? plan.ScalarKind is not null : layout.DirectBinder is not null;
		if (bindsDirect)
		{
			var savedState = state;
			var savedBuffer = buffer;

			var reader = new Utf8JsonReader(buffer, isFinalBlock, state);

			if (!reader.Read())
				return false;

			if (reader.TokenType == JsonTokenType.EndArray)
			{
				reachedEnd = true;
				state = reader.CurrentState;
				buffer = buffer.Slice(reader.Position);
				return true;
			}

			if (reader.TokenType == JsonTokenType.StartArray)
			{
				var bound = buffers.IsScalar
					? TryBindScalarDirect(ref reader, plan.ScalarKind!.Value, out item, out var incomplete)
					: TryBindRowDirect(ref reader, buffer, layout.DirectBinder!, buffers, out item, out incomplete);

				if (bound)
				{
					state = reader.CurrentState;
					buffer = buffer.Slice(reader.Position);
					return true;
				}

				if (incomplete)
				{
					state = savedState;
					buffer = savedBuffer;
					return false;
				}

				// state and buffer still hold the saved values, so TryAssembleNextRow re-reads this row from its StartArray.
			}
		}

		if (!TryAssembleNextRow(ref buffer, isFinalBlock, ref state, layout, buffers, out reachedEnd))
			return false;

		if (reachedEnd)
			return true;

		item = plan.TypeInfo is not null
			? JsonSerializer.Deserialize(buffers.RowBuffer.WrittenSpan, plan.TypeInfo)
			: JsonSerializer.Deserialize<T>(buffers.RowBuffer.WrittenSpan, plan.Options);

		return true;
	}

	/// <summary>
	/// Parses the next row from the <c>values</c> array and assembles it into the row buffer
	/// (a JSON object, or a bare scalar value when <paramref name="buffers"/>.<see cref="RowAssemblyBuffers.IsScalar"/> is set)
	/// without deserializing. Returns <see langword="false"/> when more input is needed; state and buffer are
	/// restored so the caller can retry with more data.
	/// </summary>
	private static bool TryAssembleNextRow(
		ref ReadOnlySequence<byte> buffer,
		bool isFinalBlock,
		ref JsonReaderState state,
		ColumnLayout layout,
		RowAssemblyBuffers buffers,
		out bool reachedEnd)
	{
		reachedEnd = false;

		var savedState = state;
		var savedBuffer = buffer;

		var reader = new Utf8JsonReader(buffer, isFinalBlock, state);

		if (!reader.Read())
			return false;

		if (reader.TokenType == JsonTokenType.EndArray)
		{
			reachedEnd = true;
			state = reader.CurrentState;
			buffer = buffer.Slice(reader.Position);
			return true;
		}

		if (reader.TokenType != JsonTokenType.StartArray)
		{
			state = reader.CurrentState;
			buffer = buffer.Slice(reader.Position);
			return false;
		}

		var materialized = buffers.IsScalar
			? TryCopyScalarValue(ref reader, buffer, buffers)
			: TryMaterializeRow(ref reader, buffer, layout, buffers);

		if (!materialized)
		{
			state = savedState;
			buffer = savedBuffer;
			return false;
		}

		state = reader.CurrentState;
		buffer = buffer.Slice(reader.Position);
		return true;
	}

	[DoesNotReturn]
	private static void ThrowMoreValuesThanColumns(int columnCount) =>
		throw new JsonException($"ES|QL row contains more values than declared columns ({columnCount}).");

	[DoesNotReturn]
	private static void ThrowFewerValuesThanColumns(int colIndex, int columnCount) =>
		throw new JsonException($"ES|QL row contains fewer values ({colIndex}) than declared columns ({columnCount}).");

	private static bool TryMaterializeRow(ref Utf8JsonReader reader, in ReadOnlySequence<byte> source, ColumnLayout layout, RowAssemblyBuffers buffers) =>
		layout.BranchNodeCount == 0
			? TryMaterializeFlatRow(ref reader, source, layout, buffers.RowBuffer)
			: TryMaterializeNestedRow(ref reader, source, layout, buffers.RowBuffer, buffers.ValueBuffer);

	/// <summary>
	/// Flat layouts list their leaves in column order, so every non-null cell is written into the row object as
	/// it is read. No per-cell scratch or regrouping is needed.
	/// </summary>
	private static bool TryMaterializeFlatRow(
		ref Utf8JsonReader reader,
		in ReadOnlySequence<byte> source,
		ColumnLayout layout,
		PooledBufferWriter rowBuffer)
	{
		var columnCount = layout.ColumnCount;
		rowBuffer.ResetWrittenCount();
		rowBuffer.Write((byte)'{');

		var colIndex = 0;
		var needsComma = false;
		while (true)
		{
			if (!reader.Read())
				return false;

			if (reader.TokenType == JsonTokenType.EndArray)
				break;

			if (colIndex >= columnCount)
				ThrowMoreValuesThanColumns(columnCount);

			if (reader.TokenType == JsonTokenType.Null)
			{
				colIndex++;
				continue;
			}

			var leaf = layout.LeafNodesByColumnIndex[colIndex];
			if (leaf.SourceRead is { } plan)
			{
				if (!TryWriteSourceMembers(ref reader, source, plan, rowBuffer, ref needsComma))
					return false;

				colIndex++;
				continue;
			}

			if (needsComma)
				rowBuffer.Write((byte)',');
			needsComma = true;

			rowBuffer.Write(leaf.PrefixBytes);

			if (!TryCopyCell(ref reader, source, rowBuffer, leaf.IsCollection))
				return false;

			colIndex++;
		}

		if (colIndex < columnCount)
			ThrowFewerValuesThanColumns(colIndex, columnCount);

		rowBuffer.Write((byte)'}');
		return true;
	}

	/// <summary>
	/// Nested layouts regroup cells into nested objects, so the cells are buffered in column order first and the
	/// row object is assembled from the tree afterwards.
	/// </summary>
	private static bool TryMaterializeNestedRow(
		ref Utf8JsonReader reader,
		in ReadOnlySequence<byte> source,
		ColumnLayout layout,
		PooledBufferWriter rowBuffer,
		PooledBufferWriter valueBuffer)
	{
		valueBuffer.ResetWrittenCount();

		var columnCount = layout.ColumnCount;

		ValueSlice[]? rentedSlices = null;
		var slices = columnCount <= MaxStackColumns
			? stackalloc ValueSlice[columnCount]
			: (rentedSlices = ArrayPool<ValueSlice>.Shared.Rent(columnCount)).AsSpan(0, columnCount);

		bool[]? rentedActiveBranches = null;
		var activeBranches = layout.BranchNodeCount switch
		{
			0 => [],
			<= MaxStackBranches => stackalloc bool[layout.BranchNodeCount],
			_ => (rentedActiveBranches = ArrayPool<bool>.Shared.Rent(layout.BranchNodeCount)).AsSpan(0, layout.BranchNodeCount)
		};
		activeBranches.Clear();

		try
		{
			var colIndex = 0;
			while (true)
			{
				if (!reader.Read())
					return false;

				if (reader.TokenType == JsonTokenType.EndArray)
					break;

				if (colIndex >= columnCount)
					ThrowMoreValuesThanColumns(columnCount);

				if (reader.TokenType == JsonTokenType.Null)
				{
					slices[colIndex] = new ValueSlice(0, 0, IsNull: true);
					colIndex++;
					continue;
				}

				var leaf = layout.LeafNodesByColumnIndex[colIndex];
				var start = valueBuffer.WrittenCount;

				if (!TryCopyCell(ref reader, source, valueBuffer, leaf.IsCollection))
					return false;

				slices[colIndex] = new ValueSlice(start, valueBuffer.WrittenCount - start, IsNull: false);
				MarkActiveBranches(leaf, activeBranches);
				colIndex++;
			}

			if (colIndex < columnCount)
				ThrowFewerValuesThanColumns(colIndex, columnCount);

			rowBuffer.ResetWrittenCount();
			rowBuffer.Write((byte)'{');
			AssembleChildren(layout.Root.Children!, rowBuffer, valueBuffer.WrittenSpan, slices, activeBranches);
			rowBuffer.Write((byte)'}');

			return true;
		}
		finally
		{
			if (rentedSlices is not null)
				ArrayPool<ValueSlice>.Shared.Return(rentedSlices);
			if (rentedActiveBranches is not null)
				ArrayPool<bool>.Shared.Return(rentedActiveBranches);
		}
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static void MarkActiveBranches(ColumnNode leafNode, Span<bool> activeBranches)
	{
		if (activeBranches.IsEmpty)
			return;

		var current = leafNode.Parent;
		while (current is not null)
		{
			if (current.BranchIndex >= 0)
				activeBranches[current.BranchIndex] = true;
			current = current.Parent;
		}
	}

	private static void AssembleChildren(
		List<ColumnNode> children,
		PooledBufferWriter buffer,
		ReadOnlySpan<byte> values,
		ReadOnlySpan<ValueSlice> slices,
		ReadOnlySpan<bool> activeBranches)
	{
		var needsComma = false;
		foreach (var child in children)
		{
			if (child.ColumnIndex >= 0)
			{
				var slice = slices[child.ColumnIndex];
				if (slice.IsNull)
					continue;

				if (child.SourceRead is { } plan)
				{
					var document = new ReadOnlySequence<byte>(values.Slice(slice.Start, slice.Length).ToArray());
					var documentReader = new Utf8JsonReader(document);
					if (!documentReader.Read() || !TryWriteSourceMembers(ref documentReader, document, plan, buffer, ref needsComma))
						throw new JsonException("The _source column holds an incomplete document.");
					continue;
				}

				if (needsComma)
					buffer.Write((byte)',');
				needsComma = true;

				buffer.Write(child.PrefixBytes);
				buffer.Write(values.Slice(slice.Start, slice.Length));
			}
			else
			{
				if (child.Children is null)
					continue;
				if (child.BranchIndex >= 0 && !activeBranches[child.BranchIndex])
					continue;

				if (needsComma)
					buffer.Write((byte)',');
				needsComma = true;

				buffer.Write(child.PrefixBytes);
				buffer.Write((byte)'{');
				AssembleChildren(child.Children, buffer, values, slices, activeBranches);
				buffer.Write((byte)'}');
			}
		}
	}

	/// <summary>
	/// Writes the declared members from the <c>_source</c> document the reader is positioned on, in one pass
	/// over the document, or every property of the document when the document is the row. A member that takes
	/// the whole document has the document as its value, and the document is then read once per use. Each value is
	/// shaped by the contract of the member it fills, at every depth: a single value where the contract has a
	/// collection is written as a list of one, and a null under a property the contract declares is left out,
	/// so the property keeps its initializer. A member the document does not hold is left out too.
	/// Returns false when the buffer ends inside the document; the caller then retries with more data.
	/// </summary>
	private static bool TryWriteSourceMembers(
		ref Utf8JsonReader reader,
		in ReadOnlySequence<byte> source,
		SourceReadPlan plan,
		PooledBufferWriter row,
		ref bool needsComma)
	{
		if (reader.TokenType != JsonTokenType.StartObject)
			return reader.TrySkip();

		// the document as the row: its properties are the row's, or its entries where the row is a dictionary
		if (plan.IsWholeRow)
		{
			return plan.Row is { Kind: JsonTypeInfoKind.Dictionary } dictionary
				? TryWriteShapedEntries(ref reader, source, dictionary, plan, row, ref needsComma)
				: TryWriteShapedProperties(ref reader, source, plan.Row, plan, row, ref needsComma);
		}

		if (plan.DocumentMembers.Count == 0)
			return TryWriteSourceLevel(ref reader, source, plan.Members, plan, row, ref needsComma);

		// the document fills members whole as well as the members at paths inside it: it is read once per use
		var start = reader.TokenStartIndex;
		if (!reader.TrySkip())
			return false;
		var document = source.Slice(start, reader.BytesConsumed - start);

		foreach (var binding in plan.DocumentMembers)
		{
			if (needsComma)
				row.Write((byte)',');
			needsComma = true;

			row.Write(binding.PrefixBytes);
			var documentReader = new Utf8JsonReader(document);
			if (!documentReader.Read() || !TryWriteShapedValue(ref documentReader, document, binding.Shape, plan, row))
				throw new JsonException("The _source column holds an incomplete document.");
		}

		if (plan.Members.Children.Count > 0)
		{
			var documentReader = new Utf8JsonReader(document);
			if (!documentReader.Read() || !TryWriteSourceLevel(ref documentReader, document, plan.Members, plan, row, ref needsComma))
				throw new JsonException("The _source column holds an incomplete document.");
		}

		return true;
	}

	/// <summary>
	/// Walks one object of the document along the declared paths: a property that is the end of a path is
	/// written under each member bound to it, and one that leads deeper is walked in turn.
	/// </summary>
	private static bool TryWriteSourceLevel(
		ref Utf8JsonReader reader,
		in ReadOnlySequence<byte> source,
		SourcePathNode level,
		SourceReadPlan plan,
		PooledBufferWriter row,
		ref bool needsComma)
	{
		while (true)
		{
			if (!reader.Read())
				return false;

			if (reader.TokenType == JsonTokenType.EndObject)
				return true;

			var node = FindChild(ref reader, level, ignoreCase: plan.IgnoreCase);

			if (!reader.Read())
				return false;

			if (node is null || reader.TokenType == JsonTokenType.Null)
			{
				if (!reader.TrySkip())
					return false;
				continue;
			}

			if (node.Bindings.Count == 1 && node.Children.Count == 0)
			{
				var binding = node.Bindings[0];
				if (needsComma)
					row.Write((byte)',');
				needsComma = true;

				row.Write(binding.PrefixBytes);
				if (!TryWriteShapedValue(ref reader, source, binding.Shape, plan, row))
					return false;
				continue;
			}

			if (node.Bindings.Count == 0)
			{
				if (reader.TokenType == JsonTokenType.StartObject)
				{
					if (!TryWriteSourceLevel(ref reader, source, node, plan, row, ref needsComma))
						return false;
				}
				else if (!reader.TrySkip())
					return false;
				continue;
			}

			// the value fills several members, or one member and the members below it: it is read once per use
			var start = reader.TokenStartIndex;
			if (!reader.TrySkip())
				return false;
			var value = source.Slice(start, reader.BytesConsumed - start);

			foreach (var binding in node.Bindings)
			{
				if (needsComma)
					row.Write((byte)',');
				needsComma = true;

				row.Write(binding.PrefixBytes);
				var valueReader = new Utf8JsonReader(value);
				if (!valueReader.Read() || !TryWriteShapedValue(ref valueReader, value, binding.Shape, plan, row))
					throw new JsonException("The _source column holds an incomplete value.");
			}

			if (node.Children.Count > 0)
			{
				var valueReader = new Utf8JsonReader(value);
				if (!valueReader.Read())
					throw new JsonException("The _source column holds an incomplete value.");
				if (valueReader.TokenType == JsonTokenType.StartObject
					&& !TryWriteSourceLevel(ref valueReader, value, node, plan, row, ref needsComma))
					throw new JsonException("The _source column holds an incomplete value.");
			}
		}
	}

	/// <summary>The level below <paramref name="level"/> named by the property the reader is positioned on, if any.</summary>
	private static SourcePathNode? FindChild(ref Utf8JsonReader reader, SourcePathNode level, bool ignoreCase)
	{
		foreach (var child in level.Children)
		{
			if (reader.ValueTextEquals(child.NameUtf8))
				return child;
		}

		if (!ignoreCase || level.Children.Count == 0)
			return null;

		var name = reader.GetString();
		foreach (var child in level.Children)
		{
			if (string.Equals(child.Name, name, StringComparison.OrdinalIgnoreCase))
				return child;
		}

		return null;
	}

	/// <summary>
	/// Writes the value the reader is positioned on, as <paramref name="shape"/> says: an object is walked against its
	/// contract's properties, the values of a dictionary and the elements of a collection against the shape of their type,
	/// and a single value where the contract has a collection is written as a list of one. Any other value is copied as the
	/// document holds it, and wrapped in a list where the columns would wrap it.
	/// </summary>
	private static bool TryWriteShapedValue(
		ref Utf8JsonReader reader,
		in ReadOnlySequence<byte> source,
		SourceValueShape shape,
		SourceReadPlan plan,
		PooledBufferWriter row)
	{
		if (reader.TokenType == JsonTokenType.Null)
			return TryCopyCurrentValue(ref reader, source, row);

		if (shape.Contract is not { } contract)
		{
			if (!shape.WrapsSingleValue || reader.TokenType == JsonTokenType.StartArray)
				return TryCopyCurrentValue(ref reader, source, row);

			row.Write((byte)'[');
			if (!TryCopyCurrentValue(ref reader, source, row))
				return false;
			row.Write((byte)']');
			return true;
		}

		if (contract.Kind == JsonTypeInfoKind.Object)
		{
			if (reader.TokenType != JsonTokenType.StartObject)
				return TryCopyCurrentValue(ref reader, source, row);

			row.Write((byte)'{');
			var needsComma = false;
			if (!TryWriteShapedProperties(ref reader, source, contract, plan, row, ref needsComma))
				return false;
			row.Write((byte)'}');
			return true;
		}

		if (contract.Kind == JsonTypeInfoKind.Dictionary)
			return TryWriteShapedDictionary(ref reader, source, contract, plan, row);

		var element = plan.ElementOf(contract);
		row.Write((byte)'[');
		if (reader.TokenType != JsonTokenType.StartArray)
		{
			// Elasticsearch takes a single value where the mapping holds several
			if (!TryWriteShapedValue(ref reader, source, element, plan, row))
				return false;
			row.Write((byte)']');
			return true;
		}

		var first = true;
		while (true)
		{
			if (!reader.Read())
				return false;
			if (reader.TokenType == JsonTokenType.EndArray)
				break;
			if (!first)
				row.Write((byte)',');
			first = false;
			if (!TryWriteShapedValue(ref reader, source, element, plan, row))
				return false;
		}

		row.Write((byte)']');
		return true;
	}

	/// <summary>
	/// Writes the object the reader is positioned on for a dictionary contract: each key as the document writes it, and
	/// each value shaped by the dictionary's value type. A value that is not an object is copied, for the serializer.
	/// </summary>
	private static bool TryWriteShapedDictionary(
		ref Utf8JsonReader reader,
		in ReadOnlySequence<byte> source,
		JsonTypeInfo contract,
		SourceReadPlan plan,
		PooledBufferWriter row)
	{
		if (reader.TokenType != JsonTokenType.StartObject)
			return TryCopyCurrentValue(ref reader, source, row);

		row.Write((byte)'{');
		var needsComma = false;
		if (!TryWriteShapedEntries(ref reader, source, contract, plan, row, ref needsComma))
			return false;
		row.Write((byte)'}');
		return true;
	}

	/// <summary>
	/// Writes the entries of the object the reader is positioned on, without its braces, for a dictionary contract: each
	/// key as the document writes it, and each value shaped by the dictionary's value type.
	/// </summary>
	private static bool TryWriteShapedEntries(
		ref Utf8JsonReader reader,
		in ReadOnlySequence<byte> source,
		JsonTypeInfo contract,
		SourceReadPlan plan,
		PooledBufferWriter row,
		ref bool needsComma)
	{
		var value = plan.ElementOf(contract);
		while (true)
		{
			if (!reader.Read())
				return false;
			if (reader.TokenType == JsonTokenType.EndObject)
				return true;

			if (needsComma)
				row.Write((byte)',');
			needsComma = true;

			// the key as the document writes it, escapes included
			row.Write((byte)'"');
			if (reader.HasValueSequence)
				row.Write(reader.ValueSequence);
			else
				row.Write(reader.ValueSpan);
			row.Write("\":"u8);

			if (!reader.Read() || !TryWriteShapedValue(ref reader, source, value, plan, row))
				return false;
		}
	}

	/// <summary>
	/// Writes the properties of the object the reader is positioned on, without its braces, each shaped by the
	/// contract's property of the same name. A null under a property the contract declares is left out, so the
	/// property keeps its initializer; a property the contract does not declare is copied, for the serializer
	/// to ignore or refuse as its options say.
	/// </summary>
	private static bool TryWriteShapedProperties(
		ref Utf8JsonReader reader,
		in ReadOnlySequence<byte> source,
		JsonTypeInfo? contract,
		SourceReadPlan plan,
		PooledBufferWriter row,
		ref bool needsComma)
	{
		while (true)
		{
			if (!reader.Read())
				return false;

			if (reader.TokenType == JsonTokenType.EndObject)
				return true;

			var property = contract is null ? null : FindProperty(ref reader, contract, ignoreCase: plan.IgnoreCase);

			// the name as the document writes it, escapes included
			var nameIsSequence = reader.HasValueSequence;
			var nameSequence = nameIsSequence ? reader.ValueSequence : default;
			var nameSpan = nameIsSequence ? default : reader.ValueSpan;

			if (!reader.Read())
				return false;

			if (property is not null && reader.TokenType == JsonTokenType.Null)
				continue;

			if (needsComma)
				row.Write((byte)',');
			needsComma = true;

			row.Write((byte)'"');
			if (nameIsSequence)
				row.Write(nameSequence);
			else
				row.Write(nameSpan);
			row.Write("\":"u8);

			var shape = property is null ? SourceValueShape.Copy : plan.ShapeOf(property);
			if (!TryWriteShapedValue(ref reader, source, shape, plan, row))
				return false;
		}
	}

	private static JsonPropertyInfo? FindProperty(ref Utf8JsonReader reader, JsonTypeInfo contract, bool ignoreCase)
	{
		var properties = contract.Properties;
		for (var i = 0; i < properties.Count; i++)
		{
			if (reader.ValueTextEquals(properties[i].Name))
				return properties[i];
		}

		if (!ignoreCase || properties.Count == 0)
			return null;

		var name = reader.GetString();
		for (var i = 0; i < properties.Count; i++)
		{
			if (string.Equals(properties[i].Name, name, StringComparison.OrdinalIgnoreCase))
				return properties[i];
		}

		return null;
	}

	private static bool TryCopyScalarValue(ref Utf8JsonReader reader, in ReadOnlySequence<byte> source, RowAssemblyBuffers buffers)
	{
		var rowBuffer = buffers.RowBuffer;
		rowBuffer.ResetWrittenCount();

		if (!reader.Read())
			return false;

		if (!TryCopyCell(ref reader, source, rowBuffer, buffers.WrapScalarInArray))
			return false;

		if (!reader.Read())
			return false;

		if (reader.TokenType != JsonTokenType.EndArray)
			ThrowMoreValuesThanColumns(1);

		return true;
	}

	/// <summary>Copies the current cell, writing a bare value for a collection target as <c>[value]</c>.</summary>
	private static bool TryCopyCell(ref Utf8JsonReader reader, in ReadOnlySequence<byte> source, PooledBufferWriter destination, bool collectionTarget)
	{
		// ES|QL returns a single-valued multi-value field as a bare scalar, but a collection target reads a JSON array.
		// A null cell stays null.
		var wrap = collectionTarget && reader.TokenType is not (JsonTokenType.StartArray or JsonTokenType.Null);
		if (wrap)
			destination.Write((byte)'[');

		if (!TryCopyCurrentValue(ref reader, source, destination))
			return false;

		if (wrap)
			destination.Write((byte)']');

		return true;
	}

	/// <summary>
	/// Copies the current token's JSON text verbatim. The bytes already passed the reader's validation, so
	/// re-encoding them through a writer would only add a decode, a string allocation, and a second escape pass.
	/// </summary>
	private static bool TryCopyCurrentValue(ref Utf8JsonReader reader, in ReadOnlySequence<byte> source, PooledBufferWriter destination)
	{
		switch (reader.TokenType)
		{
			case JsonTokenType.String:
				destination.Write((byte)'"');
				CopyTokenValue(ref reader, destination);
				destination.Write((byte)'"');
				return true;

			case JsonTokenType.Number:
				CopyTokenValue(ref reader, destination);
				return true;

			case JsonTokenType.True:
				destination.Write("true"u8);
				return true;

			case JsonTokenType.False:
				destination.Write("false"u8);
				return true;

			case JsonTokenType.Null:
				destination.Write("null"u8);
				return true;

			case JsonTokenType.StartArray:
			case JsonTokenType.StartObject:
				return TryCopyComplexValue(ref reader, source, destination);

			default:
				throw new JsonException($"Unexpected token {reader.TokenType} in ES|QL row value.");
		}
	}

	private static void CopyTokenValue(ref Utf8JsonReader reader, PooledBufferWriter destination)
	{
		if (reader.HasValueSequence)
			destination.Write(reader.ValueSequence);
		else
			destination.Write(reader.ValueSpan);
	}

	/// <summary>
	/// Skips the array or object and copies its source bytes, whitespace included, in one block. Returns false when
	/// the buffer ends inside the value, and the caller then retries with more data.
	/// </summary>
	private static bool TryCopyComplexValue(ref Utf8JsonReader reader, in ReadOnlySequence<byte> source, PooledBufferWriter destination)
	{
		var start = reader.TokenStartIndex;
		if (!reader.TrySkip())
			return false;

		destination.Write(source.Slice(start, reader.BytesConsumed - start));
		return true;
	}
}
