using System.IO;
using Editor;

namespace CompilingTests.CodeAccess;

[TestClass]
public class MaterialDependencyFingerprintTests
{
	[TestMethod]
	public void FingerprintFollowsIncludesAndSearchOrder()
	{
		var folder = Directory.CreateTempSubdirectory();
		try
		{
			var shader = Path.Combine( folder.FullName, "test.shader" );
			var firstRoot = Path.Combine( folder.FullName, "first" );
			var secondRoot = folder.CreateSubdirectory( "second" ).FullName;
			var include = Path.Combine( secondRoot, "material-inputs.slangh" );
			File.WriteAllText( shader, "#include \"sbox/pass.slangh\"\nMode( Default );\n#include \"material-inputs.slangh\"\n[shader( \"compute\" )] [numthreads( 1, 1, 1 )] void MainCs() {}\n" );
			File.WriteAllText( include, "BoolAttribute( alpha, true );\n" );
			var key = $"{shader}|00000000||{firstRoot}|{secondRoot}";
			uint? Fingerprint() => new SlangMaterialCompiler.ShaderFingerprintBatch().Get( key );

			var original = Fingerprint();
			Assert.IsNotNull( original );
			File.AppendAllText( include, "// Code-only change.\n" );
			Assert.AreEqual( original, Fingerprint(), "no material declaration changed" );
			File.WriteAllText( include, "BoolAttribute( alpha, false );\n" );
			var changed = Fingerprint();
			Assert.IsNotNull( changed );
			Assert.AreNotEqual( original, changed, "the shader file didn't change, but its material attribute did" );
			Directory.CreateDirectory( firstRoot );
			File.WriteAllText( Path.Combine( firstRoot, "material-inputs.slangh" ), "BoolAttribute( alpha, true );\n" );
			Assert.AreEqual( original, Fingerprint(), "a newly shadowing include wins" );
		}
		finally
		{
			folder.Delete( recursive: true );
		}
	}
}
