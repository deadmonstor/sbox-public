using Borealis.Source2.Shaders;
using NativeEngine;
using Sandbox.Resources;
using Sandbox.ShaderCompiler;
using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.IO.Hashing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Editor;

/// <summary>
/// Every material (<c>.vmat</c>). A shader's features, texture inputs and texture processing are read from its module
/// (<see cref="MaterialInputs"/>): a Slang <c>.shader</c> is its own module, and a VFX one is read as the standalone module it
/// converts to (<see cref="PassConverter.ConvertStandalone"/>). The material is written as the native compiler wrote one
/// (<see cref="MaterialCompile"/>), its made textures compiled as children. There's no other material compiler: a material
/// whose shader can't be found or converted fails, saying why.
/// </summary>
[Expose]
[ResourceIdentity( "vmat" )]
internal class SlangMaterialCompiler : ResourceCompiler
{
	protected override async Task<bool> Compile()
	{
		var bytes = Context.ReadSource();
		if ( bytes is null ) return false;

		var material = VmatSource.Parse( System.Text.Encoding.UTF8.GetString( bytes ) );
		var shader = MaterialCompile.ShaderName( material.Shader );
		if ( shader is null )
		{
			Context.Fail( $"The material names no shader (\"{material.Shader}\")" );
			return true;
		}

		var roots = Roots();
		if ( (ModuleOnly( shader, roots ) ?? VfxSource( shader, roots )) is not var (modulePath, standsFor) )
		{
			Context.Fail( $"Cannot find the shader \"{shader}\" (a .shader source) in the game tree" );
			return true;
		}

		if ( ShaderFormat.IsVfxSourceFile( modulePath ) && PassConverter.Refuse( File.ReadAllText( modulePath ) ) is { } refused )
		{
			Context.Fail( $"The shader \"{standsFor}\" can't be read as a module: {refused}" );
			return true;
		}

		// A name standing for another shader (complex for standard) compiles as that one's material
		shader = standsFor;
		var relative = Context.RelativePath.Replace( '\\', '/' );
		Context.AddCompileReference( shader );

		var (module, checksum) = Module( modulePath, roots );
		var (inputs, fingerprint) = Inputs( module, material.Features );

		// The build compiles the material again when what it reads of the shader changes, not whenever the shader's bytes
		// do: an edit to its code alone makes the shader again, not every material using it.
		ContentCompilerHost.AddSpecialDependency( modulePath, ShaderSpecial, checksum, string.Join( '|', [modulePath, fingerprint.ToString( "x8" ), FeatureKey( material.Features ), .. roots] ), fingerprint );

		var compiled = MaterialCompile.Compile( material, relative, shader, inputs, file => roots.Exists( r => File.Exists( Path.Combine( r, file ) ) ), file => ImageSize( file, roots ) );

		foreach ( var prerequisite in compiled.Prerequisites ) Context.AddCompiledReference( prerequisite );
		if ( Context.Describing ) return true;

		// A compiled texture the material names must be in the game tree by now (built first, as a prerequisite), as the
		// native compiler requires: a material pointing at one that isn't fails rather than compiling without it
		foreach ( var prerequisite in compiled.Prerequisites )
		{
			var file = prerequisite + "_c";
			if ( roots.Exists( r => File.Exists( Path.Combine( r, file ) ) ) || FileSystem.Mounted?.FileExists( file ) == true ) continue;

			Context.Fail( $"Cannot find compiled texture \"{file}\" in the game tree" );
			return true;
		}

		// Every generated texture, even after one fails: a build that didn't know this material's generated textures learns
		// them all from one compile
		var root = roots[0];
		var texturesCompiled = true;
		foreach ( var texture in compiled.Generated )
		{
			var child = Context.CreateChild( Path.Combine( root, texture.Path ) );
			child.SetInputData( texture.Definition );

			// On the job's own thread in a content worker, as an embedded resource compiles: the main thread, which every
			// managed compile in the worker runs on, goes on with other materials while this one's textures compress
			if ( !await child.CompileAsync() )
			{
				Context.Fail( $"Couldn't compile {texture.Path} for {shader}" );
				texturesCompiled = false;
			}
		}

		if ( !texturesCompiled ) return true;

		foreach ( var texture in compiled.Textures ) Context.AddRuntimeReference( texture );

		var data = Kv3Binary( compiled.Data );
		if ( data is null )
		{
			Context.Fail( $"Couldn't write the material's data for {shader}" );
			return true;
		}

		// The shader's vertex inputs, which the model compiler lays out the meshes of models using the material by (as the
		// native compiler writes a .shader's): without them a model falls back to the error shader's, position alone
		if ( compiled.VertexSignature is { } signature ) Context.AddEditData( "VSInputSignature", signature );

		Context.ResourceVersion = 1; // VMAT_RESOURCE_VERSION_KV3
		Context.Data.Write( data );
		return true;
	}

	/// <summary>
	/// The folders a material's files are looked for in: its own content folder first, then the other active projects' (a
	/// game's material names a library's shader, textures and the like by their content path, as it does at run time), then
	/// the engine's core.
	/// </summary>
	List<string> Roots()
	{
		var roots = new List<string>();
		var absolute = Context.AbsolutePath.Replace( '\\', '/' );
		var relative = Context.RelativePath.Replace( '\\', '/' );
		if ( absolute.EndsWith( relative, StringComparison.OrdinalIgnoreCase ) ) roots.Add( absolute[..^relative.Length] );

		foreach ( var project in Project.All.Where( p => p.Active && p.HasAssetsPath() ) )
		{
			var folder = project.GetAssetsPath();
			if ( !roots.Exists( r => SameFolder( r, folder ) ) ) roots.Add( folder );
		}

		if ( EngineFileSystem.Root?.GetFullPath( "/core" ) is { } core && !roots.Exists( r => SameFolder( r, core ) ) ) roots.Add( core );
		return roots;
	}

	/// <summary>A relative image's width and height, from the first root that has it; null when none has it or it isn't read.</summary>
	static (int Width, int Height)? ImageSize( string file, List<string> roots )
	{
		var path = roots.Select( r => Path.Combine( r, file ) ).FirstOrDefault( File.Exists );
		if ( path is null ) return null;
		try
		{
			return MaterialCompile.ImageSize( File.ReadAllBytes( path ) );
		}
		catch ( IOException )
		{
			return null;
		}
	}

	static bool SameFolder( string a, string b ) => Path.GetFullPath( a ).TrimEnd( '/', '\\' ).Equals( Path.GetFullPath( b ).TrimEnd( '/', '\\' ), StringComparison.OrdinalIgnoreCase );

	/// <summary>
	/// The module of a shader only a module describes (as materialsystem2's <c>ShaderIsSlangModuleOnly</c> decides it): a
	/// Slang <c>.shader</c> in a root and no VFX one in front of it, where the shader would be or, for a name standing for another
	/// (<see cref="ShaderAliases"/>: complex is standard), where that one would be. With it, the shader the material compiles
	/// for: the one the name stands for. Null otherwise. A <c>.shader_c</c> without its <c>.shader</c> is a leftover (a build
	/// machine's or a checkout's from before the <c>.shader</c> went) and doesn't count, nor does a VFX <c>.shader</c> in the
	/// engine's own content folder: the engine's shaders are all Slang, so one there is left from an older engine.
	/// </summary>
	static (string Path, string Shader)? ModuleOnly( string shader, List<string> roots )
	{
		var standsFor = ShaderAliases.Resolve( shader );
		// A .shader in the way is a VFX source; a Slang one (told by content, ShaderFormat) is the module itself
		if ( roots.Exists( r => !ShaderFormat.IsEngineContent( r ) && (ShaderFormat.IsVfxSourceFile( Path.Combine( r, shader ) ) || ShaderFormat.IsVfxSourceFile( Path.Combine( r, standsFor ) )) ) ) return null;
		return roots.Select( r => ShaderFormat.SlangSourceBeside( Path.Combine( r, standsFor ) ) ).FirstOrDefault( p => p is not null ) is { } path ? (path, standsFor) : null;
	}

	/// <summary>
	/// The VFX <c>.shader</c> of a shader no module describes, in a root that isn't the engine's (one there is left from an
	/// older engine): where the shader would be or, for a name standing for another (<see cref="ShaderAliases"/>), where that
	/// one would be. With it, the shader the material compiles for: the name the file is found under. Null when there's none.
	/// </summary>
	static (string Path, string Shader)? VfxSource( string shader, List<string> roots )
	{
		var standsFor = ShaderAliases.Resolve( shader );
		foreach ( var root in roots.Where( r => !ShaderFormat.IsEngineContent( r ) ) )
		{
			foreach ( var name in new[] { shader, standsFor }.Distinct( StringComparer.OrdinalIgnoreCase ) )
			{
				var path = Path.Combine( root, name );
				if ( ShaderFormat.IsVfxSourceFile( path ) ) return (path, name);
			}
		}

		return null;
	}

	sealed record ModuleInputs( DateTime Written, long Length, string Text, PassModule Module, uint Checksum, (string From, string Name, string Path, string Text)[] Includes );

	static readonly Dictionary<(string Path, string Roots), ModuleInputs> modules = new();

	/// <summary>
	/// A module reused only while its source, ordered search roots and resolved includes are unchanged. A VFX
	/// <c>.shader</c> is read as the standalone module it converts to.
	/// </summary>
	static (PassModule Module, uint Checksum) Module( string path, List<string> roots, string source = null )
	{
		var file = new FileInfo( path );
		var key = (path, string.Join( '|', roots ));
		lock ( modules )
		{
			(string From, string Name, string Path, string Text)[] dependencies = null;
			if ( modules.TryGetValue( key, out var known ) && known.Written == file.LastWriteTimeUtc && known.Length == file.Length && (source is null || known.Text == source) )
			{
				dependencies = known.Module.MaterialSourceInputs();
				if ( dependencies.AsSpan().SequenceEqual( known.Includes ) ) return (known.Module, known.Checksum);
			}
			var folders = roots.SelectMany( r => new[] { Path.Combine( r, "shaders" ), r } ).ToList();
			var text = source ?? File.ReadAllText( path );
			PassModule module;
			if ( ShaderFormat.IsVfxSource( text ) )
			{
				folders.Insert( 0, Path.GetDirectoryName( Path.GetFullPath( path ) ) );
				module = PassModule.FromText( Path.GetFullPath( path ), PassConverter.ConvertStandalone( text, Path.GetFileNameWithoutExtension( path ) ), folders );
			}
			else
			{
				module = PassModule.FromText( Path.GetFullPath( path ), text, folders );
			}

			var checksum = TextChecksum( text );
			modules[key] = new( file.LastWriteTimeUtc, file.Length, text, module, checksum, dependencies ?? module.MaterialSourceInputs() );
			return (module, checksum);
		}
	}

	static uint TextChecksum( string text ) => (uint)XxHash3.HashToUInt64( Encoding.UTF8.GetBytes( text ) );

	/// <summary>
	/// The compiler of the special dependency a material has on its shader.
	/// </summary>
	internal const string ShaderSpecial = "SlangMaterialCompiler";

	static readonly JsonSerializerOptions fingerprintJson = new() { IncludeFields = true, NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };

	/// <summary>
	/// Everything a material reads of its shader, hashed: its inputs serialized, every collection of them in the order it
	/// was read in.
	/// </summary>
	static uint Fingerprint( MaterialInputs inputs ) => (uint)XxHash3.HashToUInt64( JsonSerializer.SerializeToUtf8Bytes( inputs, fingerprintJson ) );

	/// <summary>
	/// Resolves special material dependencies for one query. Compare the current material declarations, not the
	/// top-level shader checksum: an include may have changed even when the shader's own text hasn't.
	/// </summary>
	internal sealed class ShaderFingerprintBatch
	{
		readonly Dictionary<string, string> sources = new( StringComparer.Ordinal );
		readonly Dictionary<(string Path, string Roots), PassModule> checkedModules = new();

		public uint? Get( string name )
		{
			var parts = name.Split( '|' );
			if ( parts.Length < 4 ) return null;

			try
			{
				var key = (parts[0], string.Join( '|', parts, 3, parts.Length - 3 ));
				if ( !checkedModules.TryGetValue( key, out var module ) )
				{
					if ( !sources.TryGetValue( key.Item1, out var text ) ) sources.Add( key.Item1, text = File.ReadAllText( key.Item1 ) );
					module = Module( key.Item1, [.. parts.AsSpan( 3 )], text ).Module;
					checkedModules.Add( key, module );
				}

				var features = parts[2].Split( ';', StringSplitOptions.RemoveEmptyEntries ).Select( f => f.Split( '=' ) ).ToDictionary( f => f[0], f => int.Parse( f[1], CultureInfo.InvariantCulture ) );
				return Inputs( module, features ).Fingerprint;
			}
			catch ( Exception )
			{
				// Gone or unreadable. Ask the build to compile again so it can surface the diagnostic.
				return null;
			}
		}
	}

	static readonly ConditionalWeakTable<PassModule, ConcurrentDictionary<string, (MaterialInputs Inputs, uint Fingerprint)>> inputsByFeatures = new();

	/// <summary>
	/// A module's material inputs for a material's feature values, read once per module and feature values (most of a
	/// shader's materials set the same few): what <see cref="MaterialInputs.Read"/> makes of them depends on nothing else.
	/// </summary>
	static (MaterialInputs Inputs, uint Fingerprint) Inputs( PassModule module, IReadOnlyDictionary<string, int> features )
	{
		return inputsByFeatures.GetOrCreateValue( module ).GetOrAdd( FeatureKey( features ), _ =>
		{
			var inputs = MaterialInputs.Read( module, features );
			return (inputs, Fingerprint( inputs ));
		} );
	}

	static string FeatureKey( IReadOnlyDictionary<string, int> features ) => string.Join( ";", features.OrderBy( f => f.Key, StringComparer.Ordinal ).Select( f => $"{f.Key}={f.Value.ToString( CultureInfo.InvariantCulture )}" ) );

	/// <summary>KV3 text as the binary KV3 native resources keep in their data block.</summary>
	static byte[] Kv3Binary( string text )
	{
		var kv = EngineGlue.LoadKeyValues3( text );
		if ( kv.IsNull ) return null;

		try
		{
			using var buffer = kv.Save();
			var bytes = new byte[buffer.TellMaxPut()];
			Marshal.Copy( buffer.Base(), bytes, 0, bytes.Length );
			return bytes;
		}
		finally
		{
			kv.DeleteThis();
		}
	}
}
