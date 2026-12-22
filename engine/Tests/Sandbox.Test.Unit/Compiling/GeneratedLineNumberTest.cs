using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;

namespace CompilingTests;

/// <summary>
/// Exceptions from compiled game code point at the line the user wrote, not the line after code generation.
/// </summary>
[TestClass]
[DoNotParallelize]
public class GeneratedLineNumberTest
{
	/// <summary>
	/// Each source throws from its constructor, on the line marked <c>// throws</c>.
	/// </summary>
	[TestMethod]
	[DataRow( """
		using Sandbox;

		public sealed class Probe : Component
		{
			[Property] public GameObject Prop;

			public static Probe Sng;

			GameObject Foo = Sng.Prop; // throws

			int SomethingElse = 0;
		}
		""", DisplayName = "Field initializer" )]
	[DataRow( """
		using Sandbox;

		public sealed class Probe : Component
		{
			[Property] public GameObject Prop { get; set; }

			public static Probe Sng;

			public GameObject Foo { get; set; } = Sng.Prop; // throws
		}
		""", DisplayName = "Property initializer" )]
	[DataRow( """
		using Sandbox;

		public sealed class Probe : Component
		{
			int Number;
			static Probe Sng;
			int Foo = Get();

			[System.Runtime.CompilerServices.MethodImpl( System.Runtime.CompilerServices.MethodImplOptions.NoInlining )]
			static int Get()
			{
				return Sng.Number; // throws
			}
		}
		""", DisplayName = "Return statement" )]
	[DataRow( """
		using Sandbox;

		public sealed class Probe : Component
		{
			[Property]
		#if !MISSING
			public GameObject Prop;
		#endif

			/// <summary>Described.</summary>
			[Property]
		#if !MISSING
			public int Value { get; set; } = 5;
		#endif

			static Probe Sng;

			[Property]
		#if !MISSING
			public GameObject Foo = Sng.Prop; // throws
		#endif
		}
		""", DisplayName = "Directive after attribute" )]
	public async Task ExceptionHasSourceLine( string source )
	{
		var fileSystem = new MemoryFileSystem();
		fileSystem.WriteAllText( "/Probe.cs", source );

		using var group = new CompileGroup( "GeneratedLineNumber" );
		var compiler = group.GetOrCreateCompiler( "generated-line-number" );
		compiler.AddSourceLocation( fileSystem );
		compiler.MarkForRecompile();
		await group.BuildAsync();
		Assert.IsTrue( compiler.Output.Successful, group.BuildResult.BuildDiagnosticsString() );

		var type = Assembly.Load( compiler.Output.AssemblyData ).GetType( "Probe" );
		var exception = Assert.ThrowsException<TargetInvocationException>( () => Activator.CreateInstance( type ) ).InnerException;

		var expected = Array.FindIndex( source.Split( '\n' ), x => x.Contains( "// throws" ) ) + 1;
		Assert.IsInstanceOfType<NullReferenceException>( exception );

		Assert.AreEqual( expected, new StackTrace( exception, true ).GetFrame( 0 ).GetFileLineNumber() );
	}
}
