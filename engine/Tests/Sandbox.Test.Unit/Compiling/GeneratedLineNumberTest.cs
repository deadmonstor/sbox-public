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
	[DataRow( """
		using Sandbox;

		public sealed class Probe : Component
		{
			[Sync] public int Synced { get; set; }

			int Number;
			static Probe Sng;

			int Foo = Sng.Number; // throws
		}
		""", DisplayName = "Field after synced property" )]
	[DataRow( """
		using Sandbox;

		public sealed class Probe : Component
		{
			int Number; static Probe Sng;

			[Sync] public int Synced { get; set; } int Foo = Sng.Number; // throws
		}
		""", DisplayName = "Field on the same line as a synced property" )]
	[DataRow( """
		using Sandbox;

		public sealed class Probe : Component
		{
			[Rpc.Broadcast]
			public void Broadcast( int value )
			{
				Synced = value;
			}

			[Sync] public int Synced { get; set; }
		#if !MISSING
			int Number;
		#endif
			static Probe Sng;

			public Probe()
			{
				if ( Sng.Number > 0 ) // throws
					Broadcast( 1 );
			}
		}
		""", DisplayName = "Constructor after RPC and synced property" )]
	[DataRow( """
		using Sandbox;

		public sealed class Probe : Component
		{
			public sealed class Nested : Component
			{
				[Sync] public int Synced { get; set; }
			}

			int Number;
			static Probe Sng;

			int Foo = Sng.Number; // throws
		}
		""", DisplayName = "Field after nested class with synced property" )]
	[DataRow( """
		@using Sandbox
		@inherits PanelComponent

		<root>Hello</root>

		@code
		{
			[Sync] public int Synced { get; set; }

			int Number;
			static Probe Sng;

			int Foo = Sng.Number; // throws
		}
		""", "/Probe.razor", DisplayName = "Razor field after synced property" )]
	public async Task ExceptionHasSourceLine( string source, string path = "/Probe.cs" )
	{
		var fileSystem = new MemoryFileSystem();
		fileSystem.WriteAllText( path, source );

		using var group = new CompileGroup( "GeneratedLineNumber" );
		var compiler = group.GetOrCreateCompiler( "generated-line-number" );
		compiler.AddSourceLocation( fileSystem );
		compiler.MarkForRecompile();
		await group.BuildAsync();
		Assert.IsTrue( compiler.Output.Successful, group.BuildResult.BuildDiagnosticsString() );

		var type = Assembly.Load( compiler.Output.AssemblyData ).GetTypes().Single( x => x.Name == "Probe" );
		var exception = Assert.ThrowsException<TargetInvocationException>( () => Activator.CreateInstance( type ) ).InnerException;

		var expected = Array.FindIndex( source.Split( '\n' ), x => x.Contains( "// throws" ) ) + 1;
		Assert.IsInstanceOfType<NullReferenceException>( exception );

		var frame = new StackTrace( exception, true ).GetFrame( 0 );
		Assert.AreEqual( expected, frame.GetFileLineNumber() );
		StringAssert.EndsWith( frame.GetFileName(), path.TrimStart( '/' ) );
	}
}
