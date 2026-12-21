// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Linq.Expressions;

using Elastic.Esql.Core;
using Elastic.Esql.Generation;
using Elastic.Esql.QueryModel;
using Elastic.Esql.QueryModel.Commands;

namespace Elastic.Esql.Translation;

/// <summary>
/// Translates a single <c>Fork</c> branch lambda into a <see cref="ForkBranch"/>.
/// The branch's <see cref="LambdaExpression.Parameters"/>[0] is substituted with the
/// parent's source expression via <see cref="ExpressionVisitor"/>, then the rewritten expression
/// is translated through the same <see cref="EsqlExpressionVisitor"/> machinery used for
/// top-level queries. The resulting commands are formatted individually so they can be wrapped
/// in parentheses inside <c>FORK ( ... )</c>.
/// </summary>
internal static class ForkBranchVisitor
{
	public static ForkBranch Translate(
		EsqlQueryProvider provider,
		LambdaExpression branchLambda,
		Type elementType,
		MetadataField inheritedMetadata,
		bool inlineParameters,
		EsqlTranslationContext parentContext,
		out EsqlTranslationContext branchContext)
	{
		// Substitute the branch's input parameter with a synthetic root expression.
		var branchParameter = branchLambda.Parameters[0];
		var rootExpression = Expression.Constant(null, branchParameter.Type);
		var rewrittenBody = ExpressionTranslationHelpers.ReplaceParameter(branchLambda.Body, branchParameter, rootExpression)
			?? throw new NotSupportedException("Fork branch lambda body could not be rewritten.");

		var visitor = new EsqlExpressionVisitor(provider, inlineParameters);
		visitor.Context.ElementType = elementType;
		visitor.Context.ActiveMetadata = inheritedMetadata;
		visitor.Context.InsideForkBranch = true;
		// a branch starts from whatever the parent had built: if the rows were already
		// projected there, they are projected in the branch too
		visitor.Context.HasProjected = parentContext.HasProjected;
		// and the members that hold the whole document there hold it in the branch
		visitor.Context.DocumentRowType = parentContext.DocumentRowType;
		visitor.Context.DocumentColumns.UnionWith(parentContext.DocumentColumns);
		visitor.Context.Parent = parentContext;
		branchContext = visitor.Context;

		// Share the parent's parameter accumulator so closure-captured values inside branches
		// land in the final params payload (and uniquely-suffixed names are reserved across branches).
		visitor.Context.Parameters = parentContext.Parameters;

		var query = visitor.Translate(rewrittenBody);

		// the FORK hands on the rows of its branches, not the members a branch's projection reads from the _source
		// column: those would come back empty
		if (query.SourceMembers.Count > 0)
		{
			var members = string.Join(", ", query.SourceMembers.Select(member => member.Name));
			throw new NotSupportedException(
				$"A FORK branch cannot read {members} from the _source column, as its projection does where a member that takes "
				+ "the document cannot be a RENAME of _source: the FORK hands on its rows without the members that column fills. "
				+ "Take the document into a single member in the branch, or read it after the FORK, with "
				+ $"{nameof(MetadataField)}.{nameof(MetadataField.Source)} requested on From.");
		}

		// Format each command individually so the FORK formatter can join them with " | ".
		var fragments = new List<string>();
		var formatter = new EsqlFormatter();
		foreach (var command in query.Commands)
		{
			var single = new EsqlQuery(elementType, [command], parameters: null, queryOptions: null);
			fragments.Add(formatter.Format(single));
		}

		// FUSE requires a LIMIT in every FORK branch. Track it on the command model here instead
		// of string-sniffing formatted fragments during validation. Raw fragments are opaque
		// strings by nature, so those alone are still inspected textually.
		var hasLimit = query.Commands.Any(command => command switch
		{
			LimitCommand => true,
			RawFragmentCommand raw => raw.Fragment.StartsWithCommand("LIMIT"),
			_ => false
		});

		// a branch that projects leaves the rows projected for whatever follows the Fork
		return new ForkBranch(fragments, hasLimit: hasLimit, hasProjected: visitor.Context.HasProjected);
	}
}
