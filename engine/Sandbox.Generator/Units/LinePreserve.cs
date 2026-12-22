using Sandbox;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System.Collections.Generic;
using System.Linq;

namespace Sandbox.Generator
{
	static class LinePreserve
	{
		public static T AddLineNumber<T>( T node, T originalNode, SyntaxTree tree, Worker master ) where T : SyntaxNode
		{
			if ( !master.IsFullGeneration )
				return node;

			if ( tree.FilePath.StartsWith( "_gen_" ) )
				return node;

			var lineSpan = originalNode.GetLocation().GetLineSpan();
			if ( originalNode.HasLeadingTrivia ) lineSpan = originalNode.GetLeadingTrivia().First().GetLocation().GetLineSpan();

			var trivia = node.HasLeadingTrivia ? node.GetLeadingTrivia() : SyntaxFactory.TriviaList();

			trivia = trivia.Insert( 0, CreateDirective( lineSpan.StartLinePosition.Line + 1, tree.FilePath ) );

			return node.WithLeadingTrivia( trivia );
		}

		/// <summary>
		/// Code generated into <paramref name="node"/> can take up more lines than <paramref name="originalNode"/> did.
		/// Ends it with a directive mapping what follows back to its own line.
		/// </summary>
		public static T ResumeAfter<T>( T node, T originalNode, SyntaxTree tree, Worker master ) where T : SyntaxNode
		{
			if ( !master.IsFullGeneration )
				return node;

			var end = originalNode.FullSpan.End;

			// Razor hides the code it generates, which has no line of its own to go back to
			if ( tree.GetLineVisibility( end ) == LineVisibility.Hidden )
				return node;

			var mapped = tree.GetMappedLineSpan( new TextSpan( end, 0 ) );
			var directive = CreateDirective( mapped.StartLinePosition.Line + 1, mapped.Path );

			return node.WithTrailingTrivia( originalNode.GetTrailingTrivia().Add( directive ) );
		}

		private static SyntaxTrivia CreateDirective( int lineNumber, string path )
		{
			var lineNm = SyntaxFactory.Literal( $"{lineNumber}", lineNumber );
			var file = SyntaxFactory.Literal( path );

			// "\r#line 12 "file"\r\n", built with its whitespace in place - NormalizeWhitespace on every
			// statement was a good part of the generator's time
			return SyntaxFactory.Trivia( SyntaxFactory.LineDirectiveTrivia(
				SyntaxFactory.Token( SyntaxFactory.TriviaList( SyntaxFactory.CarriageReturn ), SyntaxKind.HashToken, SyntaxFactory.TriviaList() ),
				SyntaxFactory.Token( SyntaxFactory.TriviaList(), SyntaxKind.LineKeyword, SyntaxFactory.TriviaList( SyntaxFactory.Space ) ),
				lineNm.WithLeadingTrivia().WithTrailingTrivia( SyntaxFactory.Space ),
				file.WithLeadingTrivia().WithTrailingTrivia(),
				SyntaxFactory.Token( SyntaxFactory.TriviaList(), SyntaxKind.EndOfDirectiveToken, SyntaxFactory.TriviaList( SyntaxFactory.CarriageReturnLineFeed ) ),
				true ) );
		}
	}
}
