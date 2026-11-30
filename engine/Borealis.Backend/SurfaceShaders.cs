using Borealis.Gpu;
using Borealis.Source2.Shaders;
using Sandbox.ShaderCompiler;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SurfaceManifestRequest = Borealis.Backend.SurfacePipelineManifest.Request;

namespace Borealis.Backend;

/// <summary>
/// New-tier shaders on a <see cref="BackendDevice"/>: compiled from Slang by file name (searched in
/// <see cref="Folders"/>) the first time a <see cref="SurfaceMaterial"/> of theirs draws, with their modules, binding
/// layouts and pipelines, and the material records they read. Only Borealis.Gpu compiles them; old shaders are untouched.
/// </summary>
public sealed partial class SurfaceShaders : IDisposable
{
	readonly BackendDevice device;
	readonly Dictionary<string, SurfaceProgram> programs = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, Task<SurfaceProgram>> compiling = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, CompiledShader> layouts = new( StringComparer.OrdinalIgnoreCase );
	readonly List<string> folders = new();
	SlangCompiler compiler;
	readonly Dictionary<string, List<string>> changedWhileCompiling = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, CompilePriority> priorities = new( StringComparer.OrdinalIgnoreCase );
	bool disposed;

	internal SurfaceShaders( BackendDevice device )
	{
		this.device = device;
		Records = new SurfaceRecords( device.Gpu );
		if ( !BackendDevice.HasSwitch( "-no-pipeline-manifest" ) ) Manifest = new SurfacePipelineManifest( SurfacePipelineManifest.PathBeside( device.Gpu.PipelineCachePath ) );
		device.Gpu.RecordedPartsExhausted += ReplayPartsFailed;
	}

	int refreshReplayGuesses;

	void ReplayPartsFailed()
	{
		if ( !PrepareParts || Interlocked.Exchange( ref refreshReplayGuesses, 1 ) != 0 ) return;
		_ = Task.Run( () =>
		{
			Volatile.Write( ref refreshReplayGuesses, 0 );
			SurfaceProgram[] all;
			lock ( programs )
			{
				if ( disposed || !valuesLookedUp ) return;
				all = [.. programs.Values.Where( p => p is not null )];
			}
			foreach ( var program in all ) program.PrepareParts();
		} );
	}

	/// <summary>
	/// The surface pipelines draws made, kept beside the device's pipeline cache and made again on workers as each program
	/// compiles (<see cref="SurfacePipelineManifest"/>); null without a pipeline cache file or with <c>-no-pipeline-manifest</c>.
	/// </summary>
	internal SurfacePipelineManifest Manifest { get; }

	/// <summary>
	/// Make each program's pipeline parts ahead as it compiles (<see cref="SurfaceProgram.PrepareParts"/>), where the device
	/// links pipelines from parts: the passes its materials draw with (<see cref="NoteMaterial"/>), with the specialization
	/// values draws look up (<see cref="SpecializationValues"/>; nothing is guessed before the first lookup).
	/// <c>-no-prepare-parts</c> turns it off.
	/// </summary>
	public bool PrepareParts { get; set; } = !BackendDevice.HasSwitch( "-no-prepare-parts" );

	/// <summary>
	/// Specialization constants' values by attribute, as draws last looked them up: global settings (shadow filter quality,
	/// DDGI and the like), the same for every program. What parts made ahead take for them.
	/// </summary>
	internal IReadOnlyDictionary<string, int> SpecializationValues => specializationValues;

	readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> specializationValues = new( StringComparer.Ordinal );

	/// <summary>
	/// A draw looked a specialization constant up (<see cref="SpecializationValues"/>): the first has every program compiled
	/// so far guess its parts, on a worker.
	/// </summary>
	internal void SpecializationLookedUp( string attribute, int value )
	{
		if ( specializationValues.TryGetValue( attribute, out var known ) && known == value ) return;
		specializationValues[attribute] = value;

		SurfaceProgram[] all;
		lock ( programs )
		{
			if ( valuesLookedUp || disposed ) return;
			valuesLookedUp = true;
			all = [.. programs.Values.Where( p => p is not null )];
		}

		if ( PrepareParts ) _ = Task.Run( () =>
		{
			foreach ( var program in all ) program.PrepareParts();
		} );
	}

	/// <summary>Whether a draw has looked the specialization values up yet: guesses wait for the first (<see cref="SpecializationLookedUp"/>).</summary>
	internal bool ValuesLookedUp
	{
		get
		{
			lock ( programs ) return valuesLookedUp;
		}
	}

	bool valuesLookedUp;

	// The passes each shader's materials draw with (SurfacePassNotes), by program key: noted as materials load (under the programs lock)
	readonly Dictionary<string, uint> notes = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// A material of <paramref name="file"/> loaded with render state <paramref name="state"/>, to be drawn as
	/// <paramref name="kinds"/> (a model's draw call, or its first draw): its program guesses the parts of those passes
	/// (<see cref="SurfacePassNotes"/>) as well, once it's compiled, on a worker. Once per material and draw call, never per
	/// draw.
	/// </summary>
	internal void NoteMaterial( string file, SurfaceRenderState state, SurfaceDrawKinds kinds )
	{
		if ( file is null ) return;
		var noted = SurfacePassNotes.Of( state, kinds );
		file = Key( file );
		SurfaceProgram program;
		lock ( programs )
		{
			var known = notes.GetValueOrDefault( file );
			if ( (known | noted) == known ) return;
			notes[file] = known | noted;

			// One still compiling reads the notes once it's kept (Start)
			if ( !programs.TryGetValue( file, out program ) || program is null ) return;
		}

		if ( PrepareParts ) _ = Task.Run( program.PrepareParts );
	}

	/// <summary>
	/// A pipeline of <paramref name="program"/> was made for a draw with <paramref name="state"/> as <paramref name="kind"/>
	/// (once per pipeline, never per draw): noted as a material's load is, its guesses made on a worker (the caller holds
	/// the program's lock).
	/// </summary>
	internal void NoteDrawn( SurfaceProgram program, SurfaceRenderState state, SurfaceDrawKinds kind )
	{
		if ( program.SourceFile is not { } file ) return;
		var noted = SurfacePassNotes.Of( state, kind );
		file = Key( file );
		lock ( programs )
		{
			var known = notes.GetValueOrDefault( file );
			if ( disposed || (known | noted) == known ) return;
			notes[file] = known | noted;
		}

		_ = Task.Run( program.PrepareParts );
	}

	/// <summary>The passes the materials of a program's file have noted so far (<see cref="NoteMaterial"/>); every pass for a program of no file.</summary>
	internal uint Notes( string file )
	{
		if ( file is null ) return SurfacePassNotes.All;
		lock ( programs ) return notes.GetValueOrDefault( Key( file ) );
	}

	/// <summary>Folders searched for shaders by file name, in order.</summary>
	public IReadOnlyList<string> Folders => folders;

	/// <summary>Search <paramref name="folder"/> for shaders too.</summary>
	public void AddFolder( string folder )
	{
		folder = Path.GetFullPath( folder );
		lock ( programs ) folders.Add( folder );
		Watch( folder );
	}

	/// <summary>
	/// Draw <c>.vmat</c> materials of the <c>.shader</c> <paramref name="shader"/> (<c>shaders/blendable.shader</c>) with the
	/// surface in <paramref name="file"/> (<c>blendable.shader</c>) instead, from materials loaded after this. Each field
	/// takes the material's value of its <c>[Source]</c>, or of its name with a vfx prefix (<c>g_tColorA</c> for
	/// <c>ColorA</c>); the shader's defaults where the material sets none.
	/// </summary>
	public void Convert( string shader, string file )
	{
		lock ( programs ) conversions[ShaderKey( shader )] = file;
	}

	/// <summary>
	/// Whether <paramref name="shader"/> is a core shader with a surface of its own (standard, complex for it, skin), whether or
	/// not <see cref="ConvertShaders"/> is on: by its whole path (<c>shaders/skin.shader</c>), so a package's
	/// <c>shaders/mygame/skin.shader</c> is its own.
	/// </summary>
	internal static bool IsCoreSurface( string shader ) => !string.IsNullOrEmpty( shader ) && CoreName( shader ) is not null;

	/// <summary>
	/// Whether a lightmapped draw of <paramref name="shader"/>'s materials reads its lightmaps: a core surface, each compiled
	/// with lightmapped passes (<c>ForwardLightmapped</c>), but skin and the eyes, whose <c>.shader</c>s had no
	/// <c>D_BAKED_LIGHTING_FROM_LIGHTMAP</c> combo: a bake lights models of theirs from its probes.
	/// </summary>
	internal static bool ReadsLightmaps( string shader ) => !string.IsNullOrEmpty( shader ) && CoreName( shader ) is { } name && name is not ("skin" or "eyeball" or "citizen_eye");

	/// <summary>The surface standing in for <paramref name="shader"/>, or null.</summary>
	internal string ConversionFor( string shader )
	{
		if ( shader is null ) return null;
		lock ( programs )
		{
			if ( conversions.TryGetValue( ShaderKey( shader ), out var file ) ) return file;
		}

		if ( ConvertShaders && CoreName( shader ) is { } core && !NotConvertedByDefault.Contains( core ) ) return DefaultSurface( core, DefaultSurfaces[core] );
		if ( GameSurface( shader ) is { } game ) return game;
		return null;
	}

	readonly Dictionary<string, string> gameSurfaces = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// A game's own surface or raw module for <paramref name="shader"/> (<c>shaders/rock.shader</c>): that <c>.shader</c> when it's
	/// Slang by content, else its <c>shaders/rock.shader</c> where there's no <c>.shader</c> for it, as native's material system
	/// finds a shader only a module describes, found in
	/// the content and the game's files (<see cref="Borealis.Source2.ContentFiles.FindSource"/>), so its offline compile
	/// (<c>rock.shader_c</c>, which the editor makes) is beside it. Null for anything else: pass modules draw through their
	/// shader (<see cref="PassModules"/>). Kept once found; looked for again while not.
	/// </summary>
	string GameSurface( string shader )
	{
		var name = ShaderPath( shader );
		// The core surfaces are the defaults' business, whose switches (NotConvertedByDefault) keep them on their .shader
		if ( CoreName( name ) is not null ) return null;

		var content = device.Content;
		// The .shader itself when it's Slang (told by content below: a VFX one isn't ours), by its full path as other lookups give it
		if ( content.FindSource( name ) is not { } found ) return null;
		var path = Path.GetFullPath( found );
		lock ( gameSurfaces )
		{
			// Kept by the file found, a surface or not: a pass module's materials ask again on every load
			if ( gameSurfaces.TryGetValue( path, out var known ) ) return known;
		}

		string surface = null;
		try
		{
			var text = File.ReadAllText( path );
			if ( !ShaderFormat.IsVfxSource( text ) && ShaderDeclaration.Parse( text ) is { Kind: not ShaderModuleKind.Pass, HasMaterial: true } ) surface = path;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			return null;
		}

		if ( surface is not null ) Watch( Path.GetDirectoryName( surface ) );
		lock ( gameSurfaces ) gameSurfaces[path] = surface;
		return surface;
	}

	/// <summary>
	/// The shaders drawn as surfaces by default (<see cref="ConvertShaders"/>): by the surface written beside them
	/// (<c>standard.shader</c>; in the core shaders, else in a content folder's, as the citizen's <c>citizen_eye.shader</c>),
	/// or, for null, by what <see cref="ShaderConverter"/> makes of the core <c>.shader</c>. complex, simple and generic are
	/// standard (<see cref="ShaderAliases"/>).
	/// </summary>
	static readonly Dictionary<string, string> DefaultSurfaces = new( StringComparer.OrdinalIgnoreCase )
	{
		["standard"] = "standard.shader",
		["blendable"] = "blendable.shader",
		["vertex_color"] = "vertex_color.shader",
		["static_overlay"] = "static_overlay.shader",
		["glass"] = "glass.shader",
		["foliage"] = "foliage.shader",
		["fur"] = "fur.shader",
		["skin"] = "skin.shader",
		["eyeball"] = "eyeball_surface.shader",
		["citizen_eye"] = "citizen_eye.shader",
		["bark"] = null,
		["terrain_preview"] = "terrain_preview.shader",
		["water_simple"] = "water_simple.shader",
		["terrain"] = "terrain_surface.shader",
		["water"] = "water_surface.shader",
	};

	/// <summary>
	/// Core shaders (by name, <c>eyeball</c>) whose materials load as their <c>.shader</c> even with <see cref="ConvertShaders"/>
	/// on, for comparing one surface against its shader while the others stay surfaces. Read as materials load. Starts with
	/// the names in <c>BOREALIS_SHADER_ROUTE</c> (<c>terrain,water</c>), so a game run can compare them too.
	/// </summary>
	public static HashSet<string> NotConvertedByDefault { get; } = new( (Environment.GetEnvironmentVariable( "BOREALIS_SHADER_ROUTE" ) ?? "").Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ), StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Specialise pipelines for each material's features (<see cref="Sandbox.ShaderCompiler.MaterialLayout.Features"/>), built in the background
	/// while the unspecialised pipeline draws: the default. Read by each device as it's made (<see cref="SpecializeFeatures"/>).
	/// </summary>
	public static bool SpecializeByDefault { get; set; } = true;

	/// <summary>Whether this device specialises surface pipelines for their materials' features; from <see cref="SpecializeByDefault"/>.</summary>
	public bool SpecializeFeatures { get; set; } = SpecializeByDefault;

	/// <summary>
	/// Make specialised pipelines on a worker while the unspecialised one draws (the default), or at once where they're first
	/// asked for: for tests and pictures that must not depend on when a worker finishes.
	/// </summary>
	public bool SpecializeInBackground { get; set; } = true;

	/// <summary>
	/// Prefer Wave32 for opaque surface Forward on supported AMD hardware. The game exposes
	/// <c>r_borealis_forward_wave32</c>; the standalone Lab accepts <c>-no-forward-wave32</c>.
	/// </summary>
	public static bool ForwardWave32
	{
		get => forwardWave32;
		set => forwardWave32 = value;
	}

	static volatile bool forwardWave32 = !BackendDevice.HasSwitch( "-no-forward-wave32" );

	/// <summary>
	/// Specialised pipelines made on workers at once, at most (<see cref="SpecializeInBackground"/>): a quarter of the logical
	/// processors, one at least. Each starts once no pipeline a draw skips is pending (<see cref="Device.DeferredPipelines"/>),
	/// since the unspecialised one draws meanwhile and the skipped draws draw nothing. With empty caches a map's first frames
	/// asked for dozens at once, each a compile of seconds on a thread-pool thread of its own, and the pipelines its draws
	/// skipped for got so little of the processors that over a hundred were still pending 10 s after the loading screen went
	/// (Construct on an RX 5700 XT).
	/// </summary>
	internal System.Threading.SemaphoreSlim SpecializeSlots { get; } = new( Math.Max( Environment.ProcessorCount / 4, 1 ) );

	/// <summary>Whether specialised pipelines wait to start (<see cref="SpecializeSlots"/>); null: while a pipeline a draw skips is pending. For tests.</summary>
	internal Func<bool> SpecializeHeld { get; set; }

	internal bool HoldsSpecializing => SpecializeHeld?.Invoke() ?? device.Gpu.DeferredPipelines.Pending > 0;

	/// <summary>
	/// The single switch between the surface tier and the <c>.shader</c> route for the core shaders that have a surface:
	/// on (the default), their materials load as surfaces; off, as their <c>.shader</c>, for comparisons. Read by each
	/// device as it's made (<see cref="ConvertShaders"/>).
	/// </summary>
	public static bool ConvertByDefault { get; set; } = true;

	/// <summary>
	/// Whether this device loads the core shaders' materials as the surfaces standing in for them; from
	/// <see cref="ConvertByDefault"/>. Shaders given with <see cref="Convert"/> convert either way.
	/// </summary>
	public bool ConvertShaders { get; set; } = ConvertByDefault;

	readonly Dictionary<string, (string File, string Generated, HashSet<string> Inputs)> defaultPaths = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>A default surface's path: beside its .shader in the core shaders, or the converter's output in the cache.</summary>
	string DefaultSurface( string key, string surface )
	{
		lock ( defaultPaths )
		{
			if ( defaultPaths.TryGetValue( key, out var known ) ) return known.File;
			var converted = Path.Combine( Compiler().CacheFolder, "converted" );
			var generated = surface is null ? Path.Combine( converted, key + ".shader" ) : null;
			string path = null;
			var inputs = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			try
			{
				path = DefaultSurfaceFile( key, surface, CoreShaders(), device.Content.Roots, converted, Error, file => inputs.Add( Path.GetFullPath( file ) ) );
				if ( surface is not null && path is not null ) Watch( Path.GetDirectoryName( path ) );
			}
			catch ( InvalidOperationException e )
			{
				Error?.Invoke( $"{key}.shader: {e.Message}" );
			}

			defaultPaths[key] = (path, generated, inputs);
			return path;
		}
	}

	/// <summary>
	/// The file of the surface <paramref name="surface"/> drawing the core shader <paramref name="key"/> by default: beside it in
	/// <paramref name="shaders"/>, else in a content root's shaders; for a null surface, the core <c>.shader</c> converted
	/// (<see cref="ShaderConverter"/>) and written to <paramref name="converted"/> when it changed. Null when there's none.
	/// </summary>
	internal static string DefaultSurfaceFile( string key, string surface, string shaders, IEnumerable<string> roots, string converted, Action<string> error, Action<string> read = null )
	{
		if ( surface is not null )
		{
			foreach ( var folder in new[] { shaders }.Concat( roots.Select( r => Path.Combine( r, "shaders" ) ) ) )
			{
				var candidate = Path.Combine( folder, surface );
				read?.Invoke( candidate );
				if ( File.Exists( candidate ) ) return candidate;
			}
			return null;
		}

		var source = Path.Combine( shaders, key + ".shader" );
		read?.Invoke( source );
		if ( !File.Exists( source ) ) return null;
		var includes = LegacyShaders.With( [shaders] );
		var result = ShaderConverter.Convert( File.ReadAllText( source ), key, include =>
		{
			foreach ( var folder in includes )
			{
				var candidate = Path.Combine( folder, include );
				read?.Invoke( candidate );
				if ( File.Exists( candidate ) ) return File.ReadAllText( candidate );
			}
			return null;
		} );
		if ( result.Source is null )
		{
			error?.Invoke( $"{key}.shader: not converted ({string.Join( "; ", result.Notes )})" );
			return null;
		}

		// Written only when it changed, so its compile is cached too
		Directory.CreateDirectory( converted );
		var path = Path.Combine( converted, key + ".shader" );
		var text = result.Source.Replace( "\n", "\r\n" );
		if ( !File.Exists( path ) || File.ReadAllText( path ) != text ) File.WriteAllText( path, text );
		return path;
	}

	/// <summary>
	/// Every surface the core shaders' materials are drawn with by default, the converted ones written to
	/// <paramref name="converted"/>: what the build compiles offline (<see cref="OfflineShaders"/>).
	/// </summary>
	internal static List<string> DefaultSurfaceFiles( string shaders, IEnumerable<string> roots, string converted, Action<string> error ) =>
		DefaultSurfaces.Select( s => DefaultSurfaceFile( s.Key, s.Value, shaders, roots, converted, error ) ).Where( p => p is not null ).Distinct( StringComparer.OrdinalIgnoreCase ).ToList();

	/// <summary>
	/// A material of the surface in <paramref name="file"/> filled the way a converted <c>.vmat</c> is (see
	/// <see cref="Convert"/>): <paramref name="textures"/> (compiled texture paths) and <paramref name="values"/> by the
	/// <c>.shader</c>'s variable names. Null when the surface doesn't compile.
	/// </summary>
	public GpuMaterial CreateMaterial( string file, IReadOnlyDictionary<string, string> textures, IReadOnlyDictionary<string, float[]> values, string name = null )
	{
		if ( Compile( file ) is not { } compiled ) return null;
		var material = new Borealis.Source2.Materials.MaterialFile
		{
			Name = name ?? file,
			Shader = file,
			Ints = new Dictionary<string, int>(),
			Floats = new Dictionary<string, float>(),
			Vectors = values?.ToDictionary( v => v.Key, v => v.Value ) ?? new Dictionary<string, float[]>(),
			Textures = textures?.ToDictionary( t => t.Key, t => t.Value ) ?? new Dictionary<string, string>(),
			IntAttributes = new Dictionary<string, int>(),
			ShaderVersion = 1,
		};

		return ConvertedMaterial.Create( compiled, material, name ?? file, texture => device.LoadTexture( texture ) );
	}

	/// <summary>Whether any shader has a surface standing in for it.</summary>
	internal bool HasConversions
	{
		get
		{
			if ( ConvertShaders ) return true;
			lock ( programs ) return conversions.Count > 0;
		}
	}

	/// <summary>Materials loaded as the surface standing in for their shader.</summary>
	public int ConvertedMaterials => convertedMaterials;

	int convertedMaterials;
	readonly List<string> convertedPaths = new();

	/// <summary>Which materials of a converted shader load as the surface, by path; null for all. For comparisons.</summary>
	public Func<string, bool> ConvertMaterial { get; set; }

	/// <summary>The paths of the materials loaded as surfaces, in load order, for reports.</summary>
	public IReadOnlyList<string> ConvertedPaths
	{
		get
		{
			lock ( convertedPaths ) return convertedPaths.ToArray();
		}
	}

	internal void CountConverted( string path )
	{
		System.Threading.Interlocked.Increment( ref convertedMaterials );
		lock ( convertedPaths ) convertedPaths.Add( path );
	}

	/// <summary>Surface batches the GPU-driven path has taken, added up over every frame, for reports.</summary>
	public long GpuDrivenBatches => System.Threading.Interlocked.Read( ref gpuDrivenBatches );

	long gpuDrivenBatches;

	internal void CountGpuDriven() => System.Threading.Interlocked.Increment( ref gpuDrivenBatches );

	/// <summary>
	/// A shader as the resource path its materials name it by (<c>shaders/rock.shader</c>), whichever way it's written: a bare
	/// name (<c>rock</c>) is under <c>shaders/</c>, and <c>.shader_c</c>, <c>.vfx</c> or no extension are <c>.shader</c>.
	/// </summary>
	internal static string ShaderPath( string shader )
	{
		var path = shader.Replace( '\\', '/' ).TrimStart( '/' );
		if ( path.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) path = path[..^2];
		if ( !path.Contains( '/' ) ) path = "shaders/" + path;
		return path.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase ) ? path : Path.ChangeExtension( path, ".shader" );
	}

	/// <summary>
	/// A shader's path (<see cref="ShaderPath"/>), as the one it stands for when it's an alias (<see cref="ShaderAliases"/>:
	/// <c>shaders/complex.shader</c> is <c>shaders/standard.shader</c>), lower case: what conversions are kept by.
	/// </summary>
	static string ShaderKey( string shader ) => ShaderAliases.Resolve( ShaderPath( shader ) ).ToLowerInvariant();

	/// <summary>
	/// The core shader <paramref name="shader"/> is (<c>standard</c> for <c>shaders/complex.shader</c>), by its whole path: a
	/// core shader's is <c>shaders/name.shader</c>, and one in a folder of its own (a package's <c>shaders/mygame/water.shader</c>)
	/// is never one, whatever its name. Null for any other.
	/// </summary>
	static string CoreName( string shader )
	{
		var key = ShaderKey( shader );
		const string folder = "shaders/";
		if ( !key.StartsWith( folder, StringComparison.Ordinal ) || key.IndexOf( '/', folder.Length ) >= 0 ) return null;
		var name = key[folder.Length..^".shader".Length];
		return DefaultSurfaces.ContainsKey( name ) ? name : null;
	}

	readonly Dictionary<string, string> conversions = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Called with a shader's compile errors; the material then draws nothing.</summary>
	public Action<string> Error { get; set; } = message => Console.Error.WriteLine( message );

	/// <summary>
	/// Compile surfaces on the compile threads while their materials draw as the <c>.shader</c> they stand in for (the
	/// game's, unless <c>-wait-for-shaders</c>), or where first drawn, waiting (off, the default): for tests and pictures
	/// that must not depend on when a compile finishes. Read by each device as it's made (<see cref="CompileInBackground"/>).
	/// </summary>
	public static bool CompileInBackgroundByDefault { get; set; }

	/// <summary>Whether this device's draws wait for a surface to compile; from <see cref="CompileInBackgroundByDefault"/>.</summary>
	public bool CompileInBackground { get; set; } = CompileInBackgroundByDefault;

	/// <summary>Raised each time a program compiled in the background is ready, so what passed over its materials looks again.</summary>
	public int ReadyVersion => System.Threading.Volatile.Read( ref readyVersion );

	int readyVersion;

	/// <summary>Surfaces compiling now, for reports and tests.</summary>
	public int Compiling
	{
		get
		{
			lock ( programs ) return compiling.Count;
		}
	}

	/// <summary>
	/// Wait until no surface is compiling (one that starts meanwhile too), for tests and captures that need every material
	/// drawn as its surface; false if <paramref name="timeout"/> passed first.
	/// </summary>
	public bool WaitForCompiles( TimeSpan timeout )
	{
		var clock = System.Diagnostics.Stopwatch.StartNew();
		while ( true )
		{
			Task[] running;
			lock ( programs ) running = [.. compiling.Values];
			if ( running.Length == 0 ) return true;
			var left = timeout - clock.Elapsed;
			if ( left <= TimeSpan.Zero || !Task.WaitAll( running, left ) ) return false;
		}
	}

	/// <summary>
	/// Start compiling, in the background, every surface the core shaders' materials are drawn with by default
	/// (<see cref="ConvertShaders"/>), so a map's first draws find them ready or nearly so. Does nothing when the surfaces are
	/// compiled where first drawn instead.
	/// </summary>
	public void Warm()
	{
		if ( !ConvertShaders || !CompileInBackground ) return;
		var paths = new List<string>();
		foreach ( var (key, surface) in DefaultSurfaces )
		{
			if ( NotConvertedByDefault.Contains( key ) || DefaultSurface( key, surface ) is not { } found ) continue;
			var path = Key( found );
			paths.Add( path );
			lock ( programs )
			{
				if ( !programs.ContainsKey( path ) && !compiling.ContainsKey( path ) ) compiling[path] = Start( path, background: true );
			}
		}

		// Their modules too (ConvertedMaterial.RulesFor): reading one reflects its [Material] struct with Slang, 0.1-0.4 s that
		// the thread converting its first material waited for, the main thread when that's a model first drawn after a load
		WarmingModules = Task.Run( () =>
		{
			foreach ( var path in paths ) ConvertedMaterial.WarmModule( path );
		} );
	}

	/// <summary>The default surfaces' modules being read by <see cref="Warm"/>, for tests.</summary>
	internal Task WarmingModules { get; private set; }

	/// <summary>
	/// Whether a classic draw's pixel stage reads its material's record at the offset the vertex stage passes on (on) or at
	/// the draw's own (off, the default: uniform, so the record and its texture slots are read with scalar loads and no
	/// texture sample loops over the slots in a wave). GPU-driven passes always take the offset per pixel: one bucket draws
	/// many materials and has no push constant per draw. A specialization constant: both forms are compiled into every surface.
	/// </summary>
	public bool MaterialOffsetPerPixel { get; set; }

	/// <summary>The records every surface material's fields are in.</summary>
	internal SurfaceRecords Records { get; }

	/// <summary>The engine's Slang and core shaders, beside the content's <c>core</c> folder.</summary>
	SlangCompiler Compiler()
	{
		lock ( folders )
		{
			if ( compiler is not null ) return compiler;
			var shaders = CoreShaders();
			var game = Path.GetDirectoryName( Path.GetDirectoryName( shaders ) );
			Watch( shaders );
			CompileZones.Install();
			var cache = CacheFolder ?? Path.Combine( game, ".source2", "borealissurfaces" );
			RuntimeShaderCompiles.AddEngineFolder( shaders );
			RuntimeShaderCompiles.AddEngineFolder( Path.Combine( game, "addons" ) );
			// The core shaders converted to surfaces (DefaultSurface): build-shaders compiles them into the core shaders
			RuntimeShaderCompiles.AddEngineFolder( Path.Combine( cache, "converted" ) );
			return compiler = new SlangCompiler( EngineFolders.NativeIn( game ), [shaders] )
			{
				CacheFolder = cache,
				UseOffline = UseOffline,
				RecordHeader = (RecordDefinitionsHash.HeaderLf, RecordDefinitionsHash.HeaderCrlf),
				Compiled = compile => RuntimeShaderCompiles.Record( compile, Info ),
				Warning = message => Info?.Invoke( $"Borealis.Gpu: {message}" ),
			};
		}
	}

	/// <summary>The engine's core shaders: in the content root with the surface library (a map's own package comes first in its content).</summary>
	string CoreShaders()
	{
		var core = device.Content.Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "surface.slang" ) ) ) ?? device.Content.Roots.FirstOrDefault()
			?? throw new InvalidOperationException( "No content folder to find the engine's shaders in" );
		return Path.Combine( core, "shaders" );
	}

	/// <summary>
	/// Where compiled surfaces are kept between runs; <c>game/.source2/borealissurfaces</c> beside the engine's own caches
	/// unless set before the first compile.
	/// </summary>
	public string CacheFolder { get; set; }

	/// <summary>
	/// Whether compiles read the build's offline compile of each source (<see cref="SlangOutput"/>) first; set before the
	/// first compile. Off, for tests of compiling itself, and with <c>-no-offline-shaders</c> to compare against run-time
	/// compiles.
	/// </summary>
	public bool UseOffline { get; set; } = !Environment.GetCommandLineArgs().Any( a => a.Equals( "-no-offline-shaders", StringComparison.OrdinalIgnoreCase ) );

	/// <summary>
	/// Told of each Slang compile here at run time, which the build's offline compile didn't cover (hotload, game code's
	/// shaders, package shaders), one line each with why and how long (<see cref="RuntimeShaderCompiles"/>). The console's
	/// output unless set.
	/// </summary>
	public Action<string> Info { get; set; } = message => Console.WriteLine( message );

	readonly List<FileSystemWatcher> watchers = new();
	readonly List<SurfaceProgram> retired = new();

	/// <summary>
	/// Hotload: a change to any file a program was compiled from (its module, a module it imports, a core include) drops
	/// the program, so the next draw of its materials compiles it again (from the cache when nothing it read changed).
	/// The dropped program draws on while that compile runs, and goes (its pipelines and modules) once its file has had no
	/// compile running for <see cref="RetireFrames"/> frames (<see cref="BeginFrame"/>): frames in flight may still draw with it.
	/// </summary>
	void Watch( string folder )
	{
		if ( !Directory.Exists( folder ) ) return;
		lock ( watchers )
		{
			if ( watchers.Exists( w => string.Equals( w.Path, folder, StringComparison.OrdinalIgnoreCase ) ) ) return;
			var watcher = new FileSystemWatcher( folder ) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size };
			watcher.Changed += ( _, e ) => Changed( e.FullPath );
			watcher.Created += ( _, e ) => Changed( e.FullPath );
			watcher.Deleted += ( _, e ) => Changed( e.FullPath, deleted: true );
			watcher.Renamed += ( _, e ) =>
			{
				Changed( e.OldFullPath, deleted: true );
				Changed( e.FullPath );
			};
			watcher.EnableRaisingEvents = true;
			watchers.Add( watcher );
		}
	}

	/// <summary>Programs compiled again after a source change, for reports and tests.</summary>
	public int Hotloads => hotloads;

	int hotloads;
	long sourceChanges;
	internal long SourceRevision => Volatile.Read( ref sourceChanges );
	readonly Dictionary<string, (long Revision, Lazy<CompiledShader> Reflection)> reflecting = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<string> removedSources = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>A file changed on disk (what the watchers call): the programs that read it are dropped.</summary>
	internal void Changed( string path, bool deleted = false )
	{
		path = Path.GetFullPath( path );
		SlangCompiler.SourceChanged();
		List<(string Key, string Output)> regenerate = null;
		lock ( defaultPaths )
		{
			foreach ( var (key, entry) in defaultPaths )
			{
				if ( !entry.Inputs.Contains( path ) ) continue;
				defaultPaths.Remove( key );
				if ( entry.Generated is { } output ) (regenerate ??= new()).Add( (key, output) );
			}
		}

		// Existing converted materials still name the generated file. Rewrite it before invalidating its program.
		if ( regenerate is not null )
		{
			foreach ( var (key, output) in regenerate )
			{
				var generated = DefaultSurface( key, null );
				InvalidateSource( output, generated is null );
			}
		}
		InvalidateSource( path, deleted );
	}

	void InvalidateSource( string path, bool deleted )
	{
		lock ( programs )
		{
			++sourceChanges;
			if ( deleted ) removedSources.Add( path );
			else removedSources.Remove( path );
			// A compile in flight may have read what was there before: it looks when it's done (Start)
			foreach ( var changes in changedWhileCompiling.Values ) changes.Add( path );
			foreach ( var (file, layout) in layouts.ToArray() )
			{
				if ( layout is null || layout.Dependencies.Contains( path, StringComparer.OrdinalIgnoreCase ) ) layouts.Remove( file );
			}

			foreach ( var (file, program) in programs.ToArray() )
			{
				if ( program is null )
				{
					// One that failed: try again after any change
					programs.Remove( file );
					continue;
				}

				if ( !program.Compiled.Dependencies.Contains( path, StringComparer.OrdinalIgnoreCase ) ) continue;
				programs.Remove( file );
				program.Stale = true;
				program.QuietSince = 0;
				retired.Add( program );
				hotloads++;
			}
		}
	}

	/// <summary>
	/// A package's shader folder: searched like <see cref="AddFolder"/>, watched for changes, and every surface and raw
	/// module in it compiled now on a worker, so its materials' first draws find them ready. A module shipped compiled alone
	/// (<c>.slang_c</c>, or a <c>.shader_c</c> that's a Slang compile) compiles from the source it embeds when this compiler didn't make it (<see cref="CompiledAlone"/>).
	/// Errors go to <see cref="Error"/>, naming <paramref name="package"/> when given.
	/// </summary>
	public System.Threading.Tasks.Task Mount( string folder, string package = null )
	{
		folder = Path.GetFullPath( folder );
		if ( package is not null )
		{
			lock ( programs ) packages[folder] = package;
		}

		AddFolder( folder );
		Watch( folder );
		var files = MountFiles( folder );
		Task<SurfaceProgram>[] started;
		lock ( programs )
		{
			// By path, as its materials' surfaces are found (GameSurface): by name, one in a subfolder wouldn't be found, and one
			// named as another package's or a core surface would compile that one instead
			started = files.Select( Key ).Where( f => !programs.ContainsKey( f ) ).Select( f => compiling.TryGetValue( f, out var running ) ? running : compiling[f] = Start( f, background: true ) ).ToArray();
		}

		return Task.WhenAll( started );
	}

	/// <summary>
	/// What <see cref="Mount"/> compiles in <paramref name="folder"/>: its Slang shaders (each <c>.shader</c> that's Slang by
	/// content) and the sources its compiles shipped alone stand for (<c>x.shader</c> for a <c>SLGC</c> <c>x.shader_c</c>,
	/// <c>x.slang</c> for an older <c>x.slang_c</c>), but pass modules (<c>sbox/pass.slangh</c>), which aren't surfaces
	/// and compile per variant where their shader draws.
	/// </summary>
	internal static string[] MountFiles( string folder )
	{
		// One rule for both: a loose source by its text, one compiled alone by the source it embeds
		var sources = ShaderFormat.SlangSources( folder ).Where( f => !IsPassModule( ReadText( f ) ) );
		var alone = ShaderFormat.CompiledAlone( folder ).Where( f => !IsPassModule( SlangOutput.At( f ) is { Sources: [var module, ..] } ? module.Text : null ) );
		return sources.Concat( alone.Select( f => f[..^SlangOutput.Suffix.Length] ) ).ToArray();
	}

	/// <summary>Whether a module's text (null: unknown) is a pass module's, which compiles per variant where it draws, not as a surface.</summary>
	static bool IsPassModule( string text ) => text is not null && ShaderDeclaration.KindOf( text ) == ShaderModuleKind.Pass;

	static string ReadText( string file )
	{
		try
		{
			return File.ReadAllText( file );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			return null;
		}
	}

	/// <summary>Compile a shader by file name (or path) and keep it, waiting for it; null, after reporting, when it doesn't compile.</summary>
	public CompiledShader Compile( string file ) => Program( file )?.Compiled;

	/// <summary>
	/// A shader's name and material layout (no passes), for loading its materials: its program's when it's compiled, else
	/// reflected alone (from the cache when it's there) while the program compiles in the background. Null, after
	/// reporting, when it doesn't reflect. Waits for the program instead when surfaces compile where first drawn.
	/// </summary>
	internal CompiledShader Layout( string file )
	{
		if ( !CompileInBackground ) return Compile( file );
		file = Key( file );
		while ( true )
		{
			long revision;
			Lazy<CompiledShader> read;
			lock ( programs )
			{
				if ( disposed ) return null;
				if ( programs.TryGetValue( file, out var known ) ) return known?.Compiled;
				if ( layouts.TryGetValue( file, out var layout ) ) return layout;
				revision = sourceChanges;
				if ( reflecting.TryGetValue( file, out var inFlight ) && inFlight.Revision == revision ) read = inFlight.Reflection;
				else reflecting[file] = (revision, read = new( () => Reflect( file ) ));
			}

			var reflected = read.Value;
			lock ( programs )
			{
				if ( reflecting.TryGetValue( file, out var inFlight ) && ReferenceEquals( inFlight.Reflection, read ) )
					reflecting.Remove( file );
				if ( disposed ) return null;
				if ( revision != sourceChanges ) continue;
				if ( programs.TryGetValue( file, out var known ) ) return known?.Compiled;
				layouts[file] = reflected;
				if ( reflected is not null && !compiling.ContainsKey( file ) ) compiling[file] = Start( file, background: false );
				Hurry( file );
				return reflected;
			}
		}
	}

	CompiledShader Reflect( string file )
	{
		var path = Find( file );
		if ( path is null ) return Compile( file );
		try
		{
			using ( Zones.SurfaceCompile.Start() ) return Compiler().ReflectAsync( path ).GetAwaiter().GetResult();
		}
		catch ( ShaderCompileException e )
		{
			Error?.Invoke( $"{file}: {e.Errors}" );
			return null;
		}
	}

	/// <summary>
	/// A material's program, compiled on first use; null when it can't draw, and while it compiles in the background (the
	/// material then draws as the <c>.shader</c> it stands in for, or not at all).
	/// </summary>
	internal SurfaceProgram For( SurfaceMaterial material )
	{
		// Kept on the material once found: draws ask for it every frame
		var known = material.Program;
		if ( known is { Stale: false } && ReferenceEquals( known.Device, device ) ) return known;

		// A material no model noted (one a game draws itself) notes its passes at its first draw, as static or classic: once,
		// not on every draw while its program compiles
		if ( known is null && !material.PassesNoted )
		{
			material.PassesNoted = true;
			NoteMaterial( material.Shader, material.RenderState, SurfaceDrawKinds.Static | SurfaceDrawKinds.Dynamic );
		}

		var program = CompileInBackground ? Ready( material.Shader ) : Program( material.Shader );

		// One a hotload dropped draws on while its source compiles again, until BeginFrame lets it go
		if ( program is null ) return known is { Released: false } && ReferenceEquals( known.Device, device ) && IsCompiling( material.Shader ) ? known : null;
		if ( program.LayoutHash != material.LayoutHash || program.Compiled.Material.Size != material.RecordSize )
		{
			var type = material.GetType();
			bool report;
			lock ( program.Mismatched ) report = program.Mismatched.Add( type );
			if ( report ) Error?.Invoke( $"{material.Shader}: {type.Name} was generated for another layout of {program.Compiled.Material.Type}; regenerate it" );
			return null;
		}

		material.Program = program;
		return program;
	}

	/// <summary>
	/// A shader's file: <paramref name="file"/> itself when it's a path, else the first of <see cref="Folders"/> that has it.
	/// Where there's only its compiled file (a package's <c>.slang_c</c>), the source it embeds (<see cref="CompiledAlone"/>).
	/// </summary>
	string Find( string file )
	{
		if ( File.Exists( file ) && !Removed( file ) ) return file;
		string[] searched;
		lock ( programs ) searched = folders.ToArray();
		var candidates = Path.IsPathRooted( file ) ? new[] { file } : searched.Select( f => Path.Combine( f, file ) ).ToArray();
		if ( candidates.FirstOrDefault( c => File.Exists( c ) && !Removed( c ) ) is { } found ) return found;

		var alone = candidates.FirstOrDefault( c => !Removed( c ) && File.Exists( SlangOutput.PathOf( c ) ) );
		if ( alone is null ) return null;
		string package;
		lock ( programs ) package = packages.GetValueOrDefault( Path.GetDirectoryName( Path.GetFullPath( alone ) ) );
		return CompiledAlone.SourceFor( alone, Path.GetDirectoryName( Path.GetDirectoryName( CoreShaders() ) ), Error, package );
	}

	bool Removed( string path )
	{
		lock ( programs ) return removedSources.Contains( Path.GetFullPath( path ) );
	}

	/// <summary>Whether a shader has only its compiled file (<c>.slang_c</c>) where <see cref="Find"/> looks.</summary>
	bool CompiledOnly( string file )
	{
		string[] searched;
		lock ( programs ) searched = folders.ToArray();
		return (Path.IsPathRooted( file ) ? new[] { file } : searched.Select( f => Path.Combine( f, file ) )).Any( c => File.Exists( SlangOutput.PathOf( c ) ) );
	}

	/// <summary>The package each mounted folder is (<see cref="Mount"/>), for naming it in messages.</summary>
	readonly Dictionary<string, string> packages = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Programs are kept by full path, or by file name for one found in <see cref="Folders"/>.</summary>
	static string Key( string file ) => Path.IsPathRooted( file ) ? Path.GetFullPath( file ) : file;

	bool IsCompiling( string file )
	{
		lock ( programs ) return compiling.ContainsKey( Key( file ) );
	}

	/// <summary>A shader's program, compiled now if it isn't, or waited for if it's compiling: null when it doesn't compile.</summary>
	SurfaceProgram Program( string file )
	{
		file = Key( file );
		Task<SurfaceProgram> task;
		lock ( programs )
		{
			if ( programs.TryGetValue( file, out var known ) ) return known;
			if ( !compiling.TryGetValue( file, out task ) ) compiling[file] = task = Start( file, background: false );
			Hurry( file );
		}

		using ( Zones.SurfaceCompile.Start() ) return task.GetAwaiter().GetResult();
	}

	/// <summary>A shader's program if it's ready (null when it doesn't compile); null while it compiles, which this starts.</summary>
	SurfaceProgram Ready( string file )
	{
		file = Key( file );
		lock ( programs )
		{
			if ( programs.TryGetValue( file, out var known ) ) return known;
			if ( !compiling.ContainsKey( file ) ) compiling[file] = Start( file, background: false );
			Hurry( file );
			return null;
		}
	}

	/// <summary>A compile warming in the background that a draw now waits for goes ahead of the other background work. Under the programs lock.</summary>
	void Hurry( string file )
	{
		if ( priorities.TryGetValue( file, out var priority ) ) priority.Urgent = true;
	}

	/// <summary>
	/// Compile a shader on the compile threads and make its program; kept in <see cref="programs"/> when done, unless a
	/// file it read changed meanwhile (<see cref="Changed"/>): then it's dropped, and the next draw starts again. Called
	/// under the programs lock.
	/// </summary>
	Task<SurfaceProgram> Start( string file, bool background )
	{
		changedWhileCompiling[file] = new List<string>();
		var priority = priorities[file] = background ? CompilePriority.Background() : new CompilePriority { Urgent = true };
		var compiler = Compiler();
		return Task.Run( async () =>
		{
			SurfaceProgram program = null;
			try
			{
				var path = Find( file );
				if ( path is null )
				{
					// One shipped compiled alone that can't be used was reported by name already (CompiledAlone)
					if ( !CompiledOnly( file ) ) Error?.Invoke( $"{file}: no such shader in {string.Join( ", ", folders )}" );
				}
				else
				{
					var raw = ShaderDeclaration.KindOf( File.ReadAllText( path ) ) == ShaderModuleKind.Raw;
					var compiled = await (raw ? compiler.CompileRawAsync( path, priority ) : compiler.CompileSurfaceAsync( path, priority )).ConfigureAwait( false );
					program = new SurfaceProgram( device, compiled ) { SourceFile = file };
					if ( Manifest?.Take( file, program ) is { Count: > 0 } requests ) program.Prewarm( requests );
					if ( compiled.GpuDrivenError is { } gpuDrivenError ) Error?.Invoke( $"{file}: no GPU-driven passes, its draws go the classic way: {gpuDrivenError}" );
				}
			}
			catch ( ShaderCompileException e )
			{
				Error?.Invoke( $"{file}: {e.Errors}" );
			}
			catch ( Exception e )
			{
				// Draws go on without it, as for a compile error
				Error?.Invoke( $"{file}: {e.Message}" );
			}
			finally
			{
				lock ( programs )
				{
					compiling.Remove( file );
					priorities.Remove( file );
					var changes = changedWhileCompiling.Remove( file, out var changed ) ? changed : [];

					// One that failed tries again after any change, as Changed has it
					var stale = program is null ? changes.Count > 0 : changes.Exists( c => program.Compiled.Dependencies.Contains( c, StringComparer.OrdinalIgnoreCase ) );
					if ( disposed || stale )
					{
						if ( program is not null ) retired.Add( program );
						program = null;
					}
					else
					{
						programs[file] = program;
					}
				}
			}

			// Its guesses once it's kept: a material noted from now on finds it there (NoteMaterial), one before is in the notes.
			// Its own render state (the [Material] struct's defaults) on static geometry is noted first: what most of its
			// materials draw as, guessed now rather than when they load, which in a streaming map is a frame before they draw
			if ( program is not null && PrepareParts )
			{
				if ( program.Compiled.Tier == ShaderTier.Surface ) NoteMaterial( file, program.Compiled.Material.States().Resolve( new byte[program.Compiled.Material.Size] ), SurfaceDrawKinds.Static | SurfaceDrawKinds.StaticLightmapped );
				program.PrepareParts();
			}
			System.Threading.Interlocked.Increment( ref readyVersion );
			return program;
		} );
	}

	/// <summary>Frames a dropped program's file goes without a compile running before the program goes.</summary>
	internal const int RetireFrames = 3;

	long frame;
	readonly List<Task> releasing = new();

	/// <summary>
	/// The start of a device frame, before anything records: programs a hotload dropped (or that a change made stale as they
	/// compiled) go once their file has had no compile running for <see cref="RetireFrames"/> frames, so no draw takes them
	/// up again (<see cref="For"/>) and no frame still recording has them; their pipelines' builders finish first, on a worker.
	/// </summary>
	internal void BeginFrame()
	{
		List<SurfaceProgram> going = null;
		lock ( programs )
		{
			frame++;
			for ( int i = retired.Count - 1; i >= 0; i-- )
			{
				var program = retired[i];
				if ( program.SourceFile is { } file && compiling.ContainsKey( Key( file ) ) )
				{
					program.QuietSince = 0;
					continue;
				}

				if ( program.QuietSince == 0 ) program.QuietSince = frame;
				if ( frame - program.QuietSince < RetireFrames ) continue;
				program.Released = true;
				retired.RemoveAt( i );
				(going ??= new()).Add( program );
			}
		}

		if ( going is null ) return;
		var task = Task.Run( () =>
		{
			foreach ( var program in going ) Release( program );
		} );
		lock ( releasing )
		{
			releasing.RemoveAll( t => t.IsCompleted );
			releasing.Add( task );
		}
	}

	void Release( SurfaceProgram program )
	{
		if ( program is null ) return;
		try
		{
			program.Dispose();
		}
		catch ( Exception e )
		{
			Error?.Invoke( $"{program.Compiled.Name}: could not release its surface program: {e}" );
		}
	}

	/// <summary>Programs dropped and not yet gone (<see cref="BeginFrame"/>), for tests.</summary>
	internal int Retired
	{
		get
		{
			lock ( programs ) return retired.Count;
		}
	}

	/// <summary>Wait for the programs <see cref="BeginFrame"/> let go to be destroyed, for tests.</summary>
	internal void WaitForReleased()
	{
		Task[] running;
		lock ( releasing ) running = [.. releasing];
		Task.WaitAll( running );
	}

	/// <summary>Destroy what was made, once the compiles in flight are done.</summary>
	public void Dispose()
	{
		device.Gpu.RecordedPartsExhausted -= ReplayPartsFailed;
		lock ( watchers )
		{
			foreach ( var watcher in watchers ) watcher.Dispose();
			watchers.Clear();
		}

		Task[] running;
		lock ( programs )
		{
			disposed = true;
			running = [.. compiling.Values];
		}

		try
		{
			Task.WaitAll( running );
		}
		catch ( AggregateException )
		{
			// Each one's failure was reported
		}

		WaitForReleased();

		lock ( programs )
		{
			foreach ( var program in programs.Values ) Release( program );
			foreach ( var program in retired ) Release( program );
			programs.Clear();
			retired.Clear();
		}

		Manifest?.Save();
		Records.Dispose();
	}
}

/// <summary>A compiled new-tier shader on a device: per pass, its modules and binding layouts, and pipelines made once.</summary>
internal sealed class SurfaceProgram : IDisposable
{
	readonly BackendDevice device;
	readonly Dictionary<string, PassObjects> passes = new();
	// Pipelines' keys are record structs, not tuples: a tuple of eight or more keeps the rest in a tuple of its own, which its
	// hash and equality box until the JIT has optimised them, so every draw's lookup allocated in a run's first seconds
	readonly record struct PipelineKey( PassObjects Pass, VertexLayout Layout, Format Color, Format Depth, int Samples, StageConstants Constants, bool Ids, bool OpaqueFade, SurfaceRenderState State, bool DepthEqual, ulong Features, bool Normals, OverlayStencil Stencil, bool FragmentWave32 );
	readonly record struct ImmediateKey( PassObjects Pass, VertexLayout Layout, Format Color, Format Depth, int Samples, SpecializationConstant[] VertexConstants, SpecializationConstant[] PixelConstants, SurfaceRenderState State, PrimitiveTopology Topology, bool Ids, bool OpaqueFade, ToolsPass Tools, OverlayStencil Stencil, bool FragmentWave32, bool Redrawn );
	readonly record struct ToolsKey( PassObjects Pass, VertexLayout Layout, Format Color, Format Depth, int Samples, StageConstants Constants, bool OpaqueFade, SurfaceRenderState State, bool DepthEqual, bool Normals, ToolsPass Tools, OverlayStencil Stencil );

	// The manifest already records both stage arrays. Its numeric key accelerates the lookup, never decides equality.
	readonly struct StageConstants( ulong hash, SpecializationConstant[] vertex, SpecializationConstant[] pixel ) : IEquatable<StageConstants>
	{
		readonly ulong hash = hash;
		readonly SpecializationConstant[] vertex = vertex, pixel = pixel;

		public bool Equals( StageConstants other ) => hash == other.hash && Same( vertex, other.vertex ) && Same( pixel, other.pixel );
		public override bool Equals( object obj ) => obj is StageConstants other && Equals( other );
		public override int GetHashCode() => hash.GetHashCode();

		static bool Same( SpecializationConstant[] a, SpecializationConstant[] b ) => ReferenceEquals( a, b ) || a.AsSpan().SequenceEqual( b );
	}

	readonly ConcurrentDictionary<PipelineKey, PipelineHandle> pipelines = new();
	readonly HashSet<PipelineKey> building = new();
	readonly HashSet<PipelineKey> failedSpecializations = new();
	readonly Dictionary<ulong, SurfaceFeatures> features = new();
	readonly List<System.Threading.Tasks.Task> builds = new();
	bool disposed;

	/// <summary>Material classes already reported as generated for another layout.</summary>
	public readonly HashSet<Type> Mismatched = new();

	public CompiledShader Compiled { get; }
	public uint LayoutHash { get; }

	/// <summary>The file it was compiled from, which the pipeline manifest names it by; null for one made otherwise.</summary>
	public string SourceFile { get; init; }

	/// <summary>Pipelines being made ahead from the manifest (<see cref="Prewarm"/>), by key, and whether a worker has started each.</summary>
	readonly Dictionary<PipelineKey, Prewarming> prewarming = new();

	sealed class Prewarming
	{
		public volatile bool Started;
		public System.Threading.Tasks.Task Task;
	}

	/// <summary>Pipelines made ahead from the manifest, for reports and the tests.</summary>
	public int Prewarmed;

	public sealed class PassObjects
	{
		public CompiledPass Pass;
		public ShaderHandle Vertex, Pixel;
		public BindingLayoutHandle[] Sets;
		internal bool SupportsForwardWave32;

		/// <summary>The pixel stage's outputs, read once (<see cref="FitOutputs"/>); its modules without some of them, by locations.</summary>
		internal IReadOnlyList<SpirvInput> PixelOutputs;
		internal readonly Dictionary<uint, ShaderHandle> PixelWithoutOutputs = new();

		/// <summary>Whether the vertex stage reads its instance's index (<see cref="SpirvReflection.ReadsInstanceIndex"/>), read once.</summary>
		internal bool ReadsInstanceIndex => readsInstanceIndex ??= Pass.Vertex?.Spirv is not { } spirv || SpirvReflection.Read( spirv ).ReadsInstanceIndex;

		bool? readsInstanceIndex;
	}

	/// <summary>The device it's made on.</summary>
	public BackendDevice Device => device;

	/// <summary>Dropped by a hotload: its materials look their program up again.</summary>
	public bool Stale
	{
		get => System.Threading.Volatile.Read( ref stale );
		set
		{
			System.Threading.Volatile.Write( ref stale, value );
			GpuMaterial.DepthOnlyMayHaveChanged(); // Its materials' depth-only answer reads it
		}
	}

	bool stale;

	// Its passes' vertex and pixel modules, one per stage however many passes share it: its own, destroyed with it
	readonly Dictionary<CompiledStage, ShaderHandle> modules = new( ReferenceEqualityComparer.Instance );

	/// <summary>Disposed, or about to be (<see cref="SurfaceShaders.BeginFrame"/>): no draw may take it up again.</summary>
	public bool Released
	{
		get => System.Threading.Volatile.Read( ref released );
		set => System.Threading.Volatile.Write( ref released, value );
	}

	bool released;

	/// <summary>Dropped: the frame since which its file has had no compile running, or 0 (<see cref="SurfaceShaders.BeginFrame"/>, under its programs lock).</summary>
	internal long QuietSince;

	public SurfaceProgram( BackendDevice device, CompiledShader compiled )
	{
		this.device = device;
		Compiled = compiled;
		LayoutHash = MaterialClassWriter.Hash( compiled.Material );
		PlacesVertices = compiled.Hooks.HasFlag( SurfaceHooks.VertexStage );
		Displaces = PlacesVertices || compiled.Hooks.HasFlag( SurfaceHooks.Displaces );

		ShaderHandle Module( CompiledStage stage )
		{
			if ( stage is null ) return default;
			if ( !modules.TryGetValue( stage, out var module ) ) modules[stage] = module = device.Gpu.CreateShader( stage.Spirv, $"{compiled.Name} {stage.Entry}" );
			return module;
		}

		try
		{
			var forwardWave32 = device.Gpu.Adapter.VendorId == 0x1002 && device.Gpu.Capabilities.FragmentWave32;
			foreach ( var (name, pass) in compiled.Passes )
			{
				var sets = new BindingLayoutHandle[ShaderAbi.BindlessSet];
				foreach ( var (stage, flags) in new[] { (pass.Vertex, ShaderStages.Vertex), (pass.Pixel, ShaderStages.Fragment) } )
				{
					if ( stage is null ) continue;
					var bySet = stage.Bindings.Where( b => b.Set < ShaderAbi.BindlessSet ).GroupBy( b => b.Set );
					foreach ( var group in bySet )
					{
						// Layouts describe slots, not resource names, and are owned by the material cache.
						var slots = group.OrderBy( b => b.Binding ).Select( b => SurfaceSlot( compiled, stage, b, flags ) ).ToList();
						sets[group.Key] = device.MaterialCache.Layout( slots );
					}
				}

				var objects = passes[name] = new PassObjects { Pass = pass, Vertex = Module( pass.Vertex ), Pixel = Module( pass.Pixel ), Sets = sets };
				objects.SupportsForwardWave32 = forwardWave32 && WritesNormals( objects );
				WithoutOutputsAhead( objects );
			}
		}
		catch
		{
			DestroyModules();
			throw;
		}
	}

	static BindingSlot SurfaceSlot( CompiledShader shader, CompiledStage stage, ShaderBinding binding, ShaderStages flags )
	{
		if ( binding.Count != 1 )
			throw new ShaderCompileException( shader.Path, $"{stage.Entry}: descriptor array '{binding.Name}' is not supported for surface draws; use the bindless set instead" );
		if ( binding.Kind == BindingKind.StorageTexture )
			throw new ShaderCompileException( shader.Path, $"{stage.Entry}: storage texture '{binding.Name}' is not supported for surface draws; write it from a standalone pass instead" );
		return new BindingSlot( binding.Binding, Type( binding ), flags );
	}

	/// <summary>
	/// A pass's pixel module without every output past location 0, made with the program (on the compile threads) rather than
	/// by the first pipeline that leaves them out (<see cref="FitOutputs"/>): a view with no normals target, a cube capture's
	/// face, leaves out a forward pass's normals, and a driver making that module took 110-250 ms of the render thread with an
	/// empty cache while the builders compiled. Other combinations of outputs are made where they're first needed.
	/// </summary>
	void WithoutOutputsAhead( PassObjects pass )
	{
		if ( !pass.Pixel.IsValid || pass.Pass.Pixel?.Spirv is not { } spirv ) return;
		pass.PixelOutputs = SpirvReflection.Read( spirv ).Outputs;
		var past = 0u;
		foreach ( var output in pass.PixelOutputs )
		{
			if ( output.Location is >= 1 and < 32 ) past |= 1u << output.Location;
		}

		if ( past == 0 ) return;
		pass.PixelWithoutOutputs[past] = SpirvReflection.WithoutOutputs( spirv, past ) is { } changed ? device.Gpu.CreateShader( changed, $"{Compiled.Name} {pass.Pass.Pixel.Entry} without outputs {past:x}" ) : default;
	}

	static BindingType Type( ShaderBinding binding ) => binding.Kind switch
	{
		BindingKind.ConstantBuffer or BindingKind.Globals => BindingType.UniformBuffer,
		BindingKind.Buffer or BindingKind.MaterialRecords => BindingType.StorageBuffer,
		BindingKind.Sampler => BindingType.Sampler,
		BindingKind.StorageTexture => BindingType.StorageTexture,
		_ => BindingType.SampledTexture,
	};

	/// <summary>A pass by name, or null.</summary>
	public PassObjects Pass( string name ) => passes.TryGetValue( name, out var pass ) ? pass : null;

	/// <summary>
	/// What pipelines for <paramref name="material"/> are specialised for: its feature values, the same object for every
	/// material with the same values. Null when the shader has no features or the device doesn't specialise.
	/// </summary>
	public SurfaceFeatures Features( SurfaceMaterial material )
	{
		if ( !device.Surfaces.SpecializeFeatures ) return null;
		var fields = Compiled.Material.Features;
		if ( fields.Count == 0 ) return null;

		// Kept on the material until a field its features read changes: buckets ask for every batch
		var version = material.StateVersion;
		if ( material.Specialization is { } cached && cached.Version == version && ReferenceEquals( cached.Program, this ) ) return cached.Features;

		var (key, values) = material.Features( fields );
		SurfaceFeatures found;
		lock ( features )
		{
			if ( !features.TryGetValue( key, out found ) )
			{
				var constants = new SpecializationConstant[values.Length + 1];
				constants[0] = new SpecializationConstant( Sandbox.ShaderCompiler.MaterialLayout.SpecializedId, 1 );
				for ( int i = 0; i < values.Length; i++ ) constants[i + 1] = new SpecializationConstant( (uint)(Sandbox.ShaderCompiler.MaterialLayout.FirstFeatureId + i), (uint)values[i] );
				features[key] = found = new SurfaceFeatures( key, constants );
			}
		}

		material.Specialization = new SurfaceMaterial.SpecializedFor( version, this, found );
		return found;
	}

	/// <summary>
	/// What pipelines are specialised for with these feature values (as <see cref="Features"/> gives them), as the pipeline
	/// manifest kept them; null when the device doesn't specialise or the shader has another number of features now.
	/// </summary>
	internal SurfaceFeatures FeaturesOf( int[] values )
	{
		if ( !device.Surfaces.SpecializeFeatures || values is null || Compiled.Material.Features.Count != values.Length || values.Length == 0 ) return null;
		var key = SurfaceMaterial.FeatureKey( values );
		lock ( features )
		{
			if ( features.TryGetValue( key, out var found ) ) return found;
			var constants = new SpecializationConstant[values.Length + 1];
			constants[0] = new SpecializationConstant( Sandbox.ShaderCompiler.MaterialLayout.SpecializedId, 1 );
			for ( int i = 0; i < values.Length; i++ ) constants[i + 1] = new SpecializationConstant( (uint)(Sandbox.ShaderCompiler.MaterialLayout.FirstFeatureId + i), (uint)values[i] );
			return features[key] = new SurfaceFeatures( key, constants );
		}
	}

	/// <summary>Specialised pipelines made so far, and being made, for reports.</summary>
	public (int Made, int Building) Specialized
	{
		get
		{
			lock ( pipelines )
			{
				var made = 0;
				foreach ( var (key, _) in pipelines )
					if ( key.Features != 0 ) made++;
				return (made, building.Count);
			}
		}
	}

	readonly PassObjects[] gpuDrivenPasses = new PassObjects[32];
	readonly bool[] gpuDrivenLooked = new bool[32];

	/// <summary>
	/// A GPU-driven pass (<c>[Depth|Forward][AlphaTest|Translucent]GpuDriven[Lightmapped|Skinned]</c>), found once; null when
	/// there's none. <paramref name="translucent"/> is the colour pass of blended materials (S_TRANSLUCENT);
	/// <paramref name="vertexCache"/> draws skinned vertices from the vertex cache, and has no fallback.
	/// </summary>
	public PassObjects GpuDrivenPass( bool noColor, bool alphaTest, bool lightmapped, bool translucent = false, bool vertexCache = false )
	{
		translucent &= !noColor;
		var index = (vertexCache ? 16 : 0) | (translucent ? 8 : 0) | (noColor ? 4 : 0) | (alphaTest && !translucent ? 2 : 0) | (lightmapped && !vertexCache ? 1 : 0);
		if ( System.Threading.Volatile.Read( ref gpuDrivenLooked[index] ) ) return gpuDrivenPasses[index];

		var name = (noColor ? (alphaTest ? ShaderPasses.DepthAlphaTest : ShaderPasses.Depth) : translucent ? ShaderPasses.Forward + "Translucent" : (alphaTest ? ShaderPasses.Forward + "AlphaTest" : ShaderPasses.Forward)) + ShaderPasses.GpuDriven;
		var found = vertexCache ? Pass( name + ShaderPasses.Skinned ) : (lightmapped ? Pass( name + ShaderPasses.Lightmapped ) : null) ?? Pass( name );
		gpuDrivenPasses[index] = found;
		System.Threading.Volatile.Write( ref gpuDrivenLooked[index], true );
		return found;
	}

	/// <summary>
	/// Whether its vertex stage moves vertices (<c>IVertexSurface</c>, <c>IInterpolatedVertexSurface</c>) or is its own
	/// (<c>IVertexStageSurface</c>): when not, its positions alone place them.
	/// </summary>
	public bool Displaces { get; }

	/// <summary>
	/// Whether its vertex stage is its own (<c>IVertexStageSurface</c>), which places vertices from what they hold: their
	/// positions needn't be where they draw (a water surface's clipmap cells).
	/// </summary>
	public bool PlacesVertices { get; }

	/// <summary>
	/// A pipeline for a pass drawing vertices laid out as <paramref name="layout"/> into these formats, with a material's
	/// resolved render state <paramref name="state"/> in colour passes (its blending, depth test and write, culling);
	/// depth is tested greater-or-equal (reverse Z) and alpha-tested passes use alpha to coverage with multisampling, as
	/// today's shaders do. Depth-only passes cull by the state's two-sidedness and test and write depth.
	/// Mesh vertices are stream 0, instance ids stream 1, the default stream 2, as for classic draws. Specialization
	/// constants (<c>SpecializedConstant()</c> globals) are per pipeline, <paramref name="constantsKey"/> their values.
	/// With <paramref name="ids"/>, the visibility-driven forward pass's id prepass: target 0 an R8 scratch (its alpha drives
	/// alpha to coverage), target 1 the ids, as BackendDevice.Pipeline makes them. With <paramref name="depthEqual"/>, a
	/// colour pass whose depth a prepass already wrote: not written; tested equal when alpha-tested (the prepass drew it with
	/// the same vertex stage), greater-or-equal otherwise.
	/// With <paramref name="normals"/>, the opaque pass's normals target follows colour: an opaque forward pass of a surface
	/// writes its normal and roughness there (<see cref="WritesNormals"/>), any other leaves it as it is.
	/// With <paramref name="specialized"/>, the pipeline specialised for those feature values once a worker has made it; the
	/// unspecialised one until then, so nothing waits for it.
	/// In a tools pass (<paramref name="tools"/>) a colour pass draws with the engine's pixel stage instead
	/// (<see cref="ToolsViewStage"/>), unspecialised and not kept for the next run.
	/// </summary>
	public PipelineHandle Pipeline( PassObjects pass, VertexLayout layout, Format color, Format depth, int samples, SpecializationConstant[] vertexConstants, SpecializationConstant[] pixelConstants, ulong constantsKey, SurfaceRenderState state, bool ids = false, bool opaqueFade = false, bool depthEqual = false, SurfaceFeatures specialized = null, bool normals = false, ToolsPass tools = ToolsPass.None, OverlayStencil stencil = OverlayStencil.None )
	{
		// Only a pixel stage reads the features
		if ( !pass.Pixel.IsValid ) specialized = null;
		normals &= color != Format.Unknown && !ids;
		if ( !depth.HasStencil() ) stencil = OverlayStencil.None;

		// An ids pipeline is keyed by the ids target's format it draws into (VisibilityView.IdsFormat)
		if ( ids && !BackendDevice.IsIdsFormat( color ) ) color = Format.R32Uint;
		tools = ids || color == Format.Unknown ? ToolsPass.None : ToolsViewStage.ReadyPass( device.Shaders, tools );
		if ( tools != ToolsPass.None ) return ToolsPipeline( pass, layout, color, depth, samples, vertexConstants, constantsKey, state, opaqueFade, depthEqual, normals, tools, stencil );
		var wave32 = WantsForwardWave32( pass, color, ids, state );
		var key = new PipelineKey( pass, layout, color, depth, samples, new( constantsKey, vertexConstants, pixelConstants ), ids, opaqueFade, state, depthEqual, specialized?.Key ?? 0, normals, stencil, wave32 );

		// Most draws hit a published pipeline. Keep misses and prewarming serialized without blocking those readers.
		if ( pipelines.TryGetValue( key, out var pipeline ) ) return pipeline;

		// Never waited for: one a worker is making from the manifest is asked for again here, its draws skipped until made
		// (GraphicsPipelineInfo.SkipUntilReady); the worker finds it made and drops its own
		lock ( pipelines )
		{
			if ( pipelines.TryGetValue( key, out pipeline ) ) return pipeline;
			return MakePipeline( key, pass, layout, color, depth, samples, vertexConstants, pixelConstants, constantsKey, state, ids, opaqueFade, depthEqual, specialized, normals );
		}
	}

	readonly Dictionary<ImmediateKey, PipelineHandle> immediatePipelines = new();
	readonly HashSet<ImmediateKey> immediateRetries = new();

	/// <summary>
	/// A pipeline for the engine's own drawing (<see cref="ShaderDrawer.DrawSurface"/>: <c>Graphics.Draw</c>, models drawn in
	/// code, custom objects) of a pass with vertices laid out as <paramref name="layout"/> drawn as <paramref name="topology"/>,
	/// made at once. Instance ids are stream 1, per instance where the draw has them (<paramref name="ids"/>), else read from
	/// the start of the default stream as a classic draw's are; the default stream is 2. In a tools pass the colour pass draws
	/// with the engine's pixel stage, as scene draws do. For draws <paramref name="redrawn"/> every frame (a custom object's,
	/// <see cref="RedrawnEveryFrame"/>) one not made yet is made on the device's workers and its draws skipped meanwhile, as
	/// <see cref="ShaderDrawer"/>'s own pipelines are: made here, a terrain's grass took 870 ms of the render thread in a load.
	/// </summary>
	public PipelineHandle ImmediatePipeline( PassObjects pass, VertexLayout layout, Format color, Format depth, int samples, SpecializationConstant[] vertexConstants, SpecializationConstant[] pixelConstants, SurfaceRenderState state, PrimitiveTopology topology, bool ids, bool opaqueFade, ToolsPass tools, OverlayStencil stencil, bool redrawn = false )
	{
		tools = color == Format.Unknown ? ToolsPass.None : ToolsViewStage.ReadyPass( device.Shaders, tools );
		if ( !depth.HasStencil() ) stencil = OverlayStencil.None;
		var wave32 = tools == ToolsPass.None && WantsForwardWave32( pass, color, false, state );
		var key = new ImmediateKey( pass, layout, color, depth, samples, vertexConstants, pixelConstants, state, topology, ids, opaqueFade, tools, stencil, wave32, redrawn );
		lock ( pipelines )
		{
			var retry = immediatePipelines.TryGetValue( key, out var made );
			var old = made;
			if ( retry )
			{
				if ( !redrawn || device.Gpu.GetPipelineFailure( made ) is not { } failure ) return made;
				if ( failure is GpuException { IsDeviceLost: true } || !immediateRetries.Add( key ) )
					throw new InvalidOperationException( $"Could not create surface pipeline '{Compiled.Name}'", failure );
			}
			var info = Info( pass, layout, color, depth, samples, vertexConstants, pixelConstants, state, false, opaqueFade, false, false, stencil );
			info = info with { SkipUntilReady = redrawn && !retry, Topology = topology, FragmentWave32 = wave32 };
			if ( !ids ) info.VertexBuffers[1] = new VertexBufferLayout( 0, VertexStepRate.Instance );
			if ( tools != ToolsPass.None ) ToolsViewStage.Apply( device.Shaders, ref info, tools, ToolsViews.ShaderColor( Compiled.Name ) );
			using ( Zones.PipelineCreate.Start() ) made = device.Gpu.CreateGraphicsPipeline( info );
			if ( retry ) device.Gpu.Destroy( old );
			return immediatePipelines[key] = made;
		}
	}

	readonly Dictionary<ToolsKey, PipelineHandle> toolsPipelines = new();

	PipelineHandle ToolsPipeline( PassObjects pass, VertexLayout layout, Format color, Format depth, int samples, SpecializationConstant[] vertexConstants, ulong constantsKey, SurfaceRenderState state, bool opaqueFade, bool depthEqual, bool normals, ToolsPass tools, OverlayStencil stencil )
	{
		var key = new ToolsKey( pass, layout, color, depth, samples, new( constantsKey, vertexConstants, null ), opaqueFade, state, depthEqual, normals, tools, stencil );
		lock ( pipelines )
		{
			if ( toolsPipelines.TryGetValue( key, out var made ) ) return made;
			var info = Info( pass, layout, color, depth, samples, vertexConstants, null, state, false, opaqueFade, depthEqual, normals, stencil );
			ToolsViewStage.Apply( device.Shaders, ref info, tools, ToolsViews.ShaderColor( Compiled.Name ) );
			using ( Zones.PipelineCreate.Start() ) made = device.Gpu.CreateGraphicsPipeline( info );
			return toolsPipelines[key] = made;
		}
	}

	/// <summary>
	/// Queue the shader parts of the passes its materials draw with (<see cref="SurfaceShaders.NoteMaterial"/>) for the
	/// device's builder threads (pre-rasterisation from its vertex stage, fragment from its pixel stage), with the
	/// specialization constants its draws most likely have (once a draw has looked them up), where the device links
	/// pipelines from parts (<see cref="DeviceCapabilities.PipelineLibraries"/>): a first draw's pipeline is then a fast
	/// link. Guess only a pass's stages that have no earlier recipes. When failed recipes are dropped, the same notes can
	/// rearm those stages without queuing duplicate guesses for other stages.
	/// </summary>
	public void PrepareParts()
	{
		if ( !device.Gpu.Capabilities.PipelineLibraries ) return;
		var wanted = device.Surfaces.Notes( SourceFile );
		if ( wanted == 0 || !device.Surfaces.ValuesLookedUp ) return;
		lock ( pipelines )
		{
			if ( disposed ) return;
			List<(PassObjects Pass, PipelineParts Parts)> chosen = null;
			foreach ( var (pass, _) in SurfacePassNotes.Resolve( wanted, this, device.GpuDriven ) )
			{
				if ( pass.Pass.Vertex is null || !pass.Vertex.IsValid ) continue;
				var parts = (device.Gpu.PartsRecorded( pass.Vertex ) ? PipelineParts.None : PipelineParts.PreRasterization)
					| (pass.Pixel.IsValid && !device.Gpu.PartsRecorded( pass.Pixel ) ? PipelineParts.FragmentShader : PipelineParts.None);
				var guessed = guessedParts?.GetValueOrDefault( pass ) ?? PipelineParts.None;
				var fresh = parts & ~guessed;
				if ( fresh == PipelineParts.None ) continue;
				(guessedParts ??= new())[pass] = guessed | fresh;
				(chosen ??= new()).Add( (pass, fresh) );
			}
			if ( chosen is null ) return;
			builds.RemoveAll( b => b.IsCompleted );
			builds.Add( System.Threading.Tasks.Task.Run( () =>
			{
				foreach ( var (pass, parts) in chosen )
				{
					if ( System.Threading.Volatile.Read( ref disposed ) ) return;
					var perPixel = pass.Pass.Name.Contains( ShaderPasses.GpuDriven, StringComparison.Ordinal ) || device.Surfaces.MaterialOffsetPerPixel;
					var pixel = pass.Pixel.IsValid;
					var info = new GraphicsPipelineInfo
					{
						VertexShader = pass.Vertex,
						VertexEntry = pass.Pass.Vertex.Entry,
						VertexConstants = BackendContext.LikelySurfaceConstants( pass.Pass.Vertex, perPixel, device.Surfaces.SpecializationValues ),
						FragmentShader = pixel ? pass.Pixel : default,
						FragmentEntry = pixel ? pass.Pass.Pixel.Entry : null,
						FragmentConstants = pixel ? BackendContext.LikelySurfaceConstants( pass.Pass.Pixel, perPixel, device.Surfaces.SpecializationValues ) : null,
						FragmentWave32 = pass.SupportsForwardWave32 && SurfaceShaders.ForwardWave32,
						Sets = pass.Sets,
						Name = $"{Compiled.Name} {pass.Pass.Name}",
					};

					try
					{
						// GPU-driven passes first (most of what a map draws), then skinned ones, then the rest, across programs
						var order = pass.Pass.Name.Contains( ShaderPasses.GpuDriven, StringComparison.Ordinal ) ? 0 : pass.Pass.Name.Contains( ShaderPasses.Skinned, StringComparison.Ordinal ) ? 1 : 2;
						device.Gpu.QueuePipelineParts( info, parts, speculative: true, order );
					}
					catch ( Exception e ) when ( e is GpuException or ArgumentException or InvalidOperationException )
					{
						// Made again by the draw that needs it, which reports it
					}
				}
			} ) );
		}
	}

	// Each pass's stages already guessed from material notes, under the pipelines' lock.
	Dictionary<PassObjects, PipelineParts> guessedParts;

	/// <summary>
	/// Make the manifest's pipelines for this program on workers (<see cref="SurfacePipelineManifest"/>), each through the
	/// building set as a specialised pipeline is: a draw that asks for one meanwhile waits for it if a worker has started
	/// it, or makes it itself. One that fails to make is dropped from the manifest.
	/// </summary>
	public void Prewarm( IReadOnlyList<SurfacePipelineManifest.Request> requests )
	{
		lock ( pipelines )
		{
			if ( disposed ) return;
			foreach ( var request in requests )
			{
				var r = request;
				var normals = r.Normals && r.Color != Format.Unknown && !r.Ids;
				var wave32 = WantsForwardWave32( r.Pass, r.Color, r.Ids, r.State );
				var specialized = r.Features is { } values && r.Pass.Pixel.IsValid ? FeaturesOf( values ) : null;
				if ( r.Features is not null && specialized is null ) continue;
				var key = new PipelineKey( r.Pass, r.Layout, r.Color, r.Depth, r.Samples, new( r.ConstantsKey, r.VertexConstants, r.PixelConstants ), r.Ids, r.OpaqueFade, r.State, r.DepthEqual, specialized?.Key ?? 0ul, normals, r.Stencil, wave32 );
				if ( pipelines.ContainsKey( key ) || building.Contains( key ) ) continue;

				// A specialised one, and any without pipeline libraries (made whole, as on NVIDIA): made ahead on the device's
				// builders, behind any pipeline a draw waits for, into the pipeline cache (its parts with libraries), so the
				// draw's own is quick; a worker each made a hundred whole pipelines at once at startup, the menu 1.5 s later
				if ( specialized is not null || !device.Gpu.Capabilities.PipelineLibraries )
				{
					var pixel = specialized is null ? r.PixelConstants : [.. r.PixelConstants ?? [], .. specialized.Constants];
					var warm = Info( r.Pass, r.Layout, r.Color, r.Depth, r.Samples, r.VertexConstants, pixel, r.State, r.Ids, r.OpaqueFade, r.DepthEqual, normals, r.Stencil );
					device.Gpu.WarmGraphicsPipeline( warm with { FragmentWave32 = wave32 } );
					Prewarmed++;
					continue;
				}

				if ( !building.Add( key ) ) continue;

				var ahead = new Prewarming();
				prewarming[key] = ahead;
				builds.RemoveAll( b => b.IsCompleted );
				builds.Add( ahead.Task = System.Threading.Tasks.Task.Run( () => MakeAhead( key, r, normals, ahead ) ) );
			}
		}
	}

	void MakeAhead( PipelineKey key, SurfaceManifestRequest r, bool normals, Prewarming ahead )
	{
		lock ( pipelines )
		{
			// Made by a draw that didn't wait, or no longer wanted
			if ( disposed || pipelines.ContainsKey( key ) )
			{
				building.Remove( key );
				prewarming.Remove( key );
				return;
			}

			ahead.Started = true;
		}

		var made = default( PipelineHandle );
		try
		{
			using ( Zones.PipelineCreate.Start() )
			{
				var info = Info( r.Pass, r.Layout, r.Color, r.Depth, r.Samples, r.VertexConstants, r.PixelConstants, r.State, r.Ids, r.OpaqueFade, r.DepthEqual, normals, r.Stencil );
				made = device.Gpu.CreateGraphicsPipeline( info with { SkipUntilReady = false, FragmentWave32 = key.FragmentWave32 } );
			}
		}
		catch ( Exception e ) when ( e is GpuException or InvalidOperationException or ArgumentException )
		{
			device.Surfaces.Manifest?.Drop( r, SourceFile );
		}

		lock ( pipelines )
		{
			building.Remove( key );
			prewarming.Remove( key );
			if ( !made.IsValid ) return;
			if ( disposed || pipelines.ContainsKey( key ) ) device.Gpu.Destroy( made );
			else
			{
				pipelines[key] = made;
				Prewarmed++;
			}
		}
	}

	// Pipeline's miss, apart so the hit (every draw) doesn't allocate the background build's closure. Under the pipelines' lock
	PipelineHandle MakePipeline( PipelineKey key, PassObjects pass, VertexLayout layout, Format color, Format depth, int samples, SpecializationConstant[] vertexConstants, SpecializationConstant[] pixelConstants, ulong constantsKey, SurfaceRenderState state, bool ids, bool opaqueFade, bool depthEqual, SurfaceFeatures specialized, bool normals )
	{
		// What it draws, noted too, so the passes that go with it (its depth passes) are guessed
		if ( specialized is null && device.Surfaces.PrepareParts && device.Gpu.Capabilities.PipelineLibraries ) device.Surfaces.NoteDrawn( this, state, SurfacePassNotes.KindOf( pass.Pass.Name ) );

		PipelineHandle pipeline;
		{
			if ( specialized is not null )
			{
				if ( failedSpecializations.Contains( key ) )
					return Pipeline( pass, layout, color, depth, samples, vertexConstants, pixelConstants, constantsKey, state, ids, opaqueFade, depthEqual, normals: normals, stencil: key.Stencil );
				var info = Info( pass, layout, color, depth, samples, vertexConstants, [.. pixelConstants ?? [], .. specialized.Constants], state, ids, opaqueFade, depthEqual, normals, key.Stencil );
				info = info with { FragmentWave32 = key.FragmentWave32 };
				if ( !device.Surfaces.SpecializeInBackground )
				{
					if ( TrySpecialized( pass, info, specialized ) is { IsValid: true } made ) return pipelines[key] = made;
					failedSpecializations.Add( key );
				}

				// Behind a loading screen nobody sees the draws: the specialised one is made on the builders as the one they draw
				// with, skipped until it's made as any pipeline then, rather than the unspecialised one first and this one after it.
				// With empty caches each is a compile of most of a second: Construct's standard surfaces made 58 unspecialised
				// pipelines and then 57 specialised ones, 21 s and 19 s of the processors in its load.
				else if ( device.Loading && !building.Contains( key ) )
				{
					RecordSpecialized( key, pass, layout, vertexConstants, pixelConstants, constantsKey, state, ids, opaqueFade, depthEqual, specialized, normals );
					if ( TrySpecialized( pass, info, specialized ) is { IsValid: true } made ) return pipelines[key] = made;
					failedSpecializations.Add( key );
				}

				var unspecialized = Pipeline( pass, layout, color, depth, samples, vertexConstants, pixelConstants, constantsKey, state, ids, opaqueFade, depthEqual, normals: normals, stencil: key.Stencil );
				if ( !disposed && !failedSpecializations.Contains( key ) && building.Add( key ) )
				{
					RecordSpecialized( key, pass, layout, vertexConstants, pixelConstants, constantsKey, state, ids, opaqueFade, depthEqual, specialized, normals );
					builds.RemoveAll( b => b.IsCompleted );
					// On a worker from the start: run where it's asked for, it made the pipeline there when a slot was free and
					// nothing held it (it awaited nothing), under the pipelines' lock, 0.3-1.5 s of a frame on a cold cache
					builds.Add( Task.Run( () => Specialize( key, pass, info, specialized ) ) );
				}

				return unspecialized;
			}

			using ( Zones.PipelineCreate.Start() )
			{
				var info = Info( pass, layout, color, depth, samples, vertexConstants, pixelConstants, state, ids, opaqueFade, depthEqual, normals, key.Stencil );
				pipeline = device.Gpu.CreateGraphicsPipeline( info with { FragmentWave32 = key.FragmentWave32 } );
			}
			pipelines[key] = pipeline;

			// A miss, never a frame's every draw: kept for the next run to make ahead
			device.Surfaces.Manifest?.Record( SourceFile, new SurfaceManifestRequest( pass, layout, color, depth, samples, vertexConstants, pixelConstants, constantsKey, state, ids, opaqueFade, depthEqual, normals, key.Stencil ) );
			return pipeline;
		}
	}

	// A specialised pipeline asked for (never per frame: a miss), kept for the next run to make ahead with its feature values
	void RecordSpecialized( PipelineKey key, PassObjects pass, VertexLayout layout, SpecializationConstant[] vertexConstants, SpecializationConstant[] pixelConstants, ulong constantsKey, SurfaceRenderState state, bool ids, bool opaqueFade, bool depthEqual, SurfaceFeatures specialized, bool normals )
		=> device.Surfaces.Manifest?.Record( SourceFile, new SurfaceManifestRequest( pass, layout, key.Color, key.Depth, key.Samples, vertexConstants, pixelConstants, constantsKey, state, ids, opaqueFade, depthEqual, normals, key.Stencil, specialized.Values() ) );

	// A specialised pipeline, made on a worker while the unspecialised one draws: in one of the device's slots for them, once
	// no pipeline a draw skips is pending (SurfaceShaders.SpecializeSlots)
	async Task Specialize( PipelineKey key, PassObjects pass, GraphicsPipelineInfo info, SurfaceFeatures specialized )
	{
		var slots = device.Surfaces.SpecializeSlots;
		await slots.WaitAsync().ConfigureAwait( false );
		PipelineHandle made;
		try
		{
			while ( device.Surfaces.HoldsSpecializing && !System.Threading.Volatile.Read( ref disposed ) ) await Task.Delay( 20 ).ConfigureAwait( false );
			if ( System.Threading.Volatile.Read( ref disposed ) ) return;
			made = TrySpecialized( pass, info with { SkipUntilReady = false }, specialized );
		}
		finally
		{
			slots.Release();
		}

		// A failed specialization stays on the unspecialised pipeline for the lifetime of this source revision.
		lock ( pipelines )
		{
			building.Remove( key );
			if ( !made.IsValid ) failedSpecializations.Add( key );
			else if ( disposed ) device.Gpu.Destroy( made );
			else pipelines[key] = made;
		}
	}

	PipelineHandle TrySpecialized( PassObjects pass, GraphicsPipelineInfo info, SurfaceFeatures specialized )
	{
		try
		{
			if ( BackendDevice.DumpSurfaceShaders is { } dump ) Dump( dump, pass, info.FragmentConstants, specialized );
			using ( Zones.PipelineCreate.Start() ) return device.Gpu.CreateGraphicsPipeline( info );
		}
		catch ( Exception e ) when ( e is GpuException or InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException )
		{
			device.Surfaces.Error?.Invoke( $"{Compiled.Name} {pass.Pass.Name}: pipeline specialization failed; drawing unspecialized: {e}" );
			return default;
		}
	}

	void Dump( string folder, PassObjects pass, SpecializationConstant[] constants, SurfaceFeatures specialized )
	{
		var name = Path.Combine( folder, $"{Compiled.Name}_{pass.Pass.Name}_{specialized.Key:x16}" );
		if ( File.Exists( name + ".spv" ) || BackendDevice.Specialized( pass.Pass.Pixel.Spirv, constants ) is not { } spirv ) return;
		Directory.CreateDirectory( folder );
		File.WriteAllBytes( name + ".spv", spirv );
		var fields = Compiled.Material.Features;
		File.WriteAllText( name + ".txt", string.Join( ' ', specialized.Constants.Skip( 1 ).Select( ( c, i ) => $"{fields[i].Name}={c.Value}" ) ) );
	}

	/// <summary>
	/// Whether a pass's pixel stage writes the opaque pass's normals and roughness (<c>ForwardOutput</c>): a surface's
	/// opaque forward entries, which the engine generates. A raw module's entries are its author's, and write none.
	/// </summary>
	public bool WritesNormals( PassObjects pass ) => Compiled.Tier == ShaderTier.Surface
		&& pass.Pass.Pixel?.Entry is "ForwardPs" or "ForwardAlphaTestPs" or "ForwardPsGpuDriven" or "ForwardAlphaTestPsGpuDriven";

	/// <summary>Whether a surface's render state biases its depth in its colour passes (<c>[DepthBias]</c>).</summary>
	internal static bool HasDepthBias( SurfaceRenderState state ) => state.DepthBias != 0 || state.SlopeDepthBias != 0;

	/// <summary>
	/// Set a colour draw's depth bias to its surface's own (<see cref="HasDepthBias"/>), which its pipeline enables; one
	/// without leaves the list's values alone, as its pipeline doesn't use them.
	/// </summary>
	internal static void ColorDepthBias( CommandList list, SurfaceRenderState state )
	{
		if ( HasDepthBias( state ) ) list.SetDepthBias( state.DepthBias, state.SlopeDepthBias );
	}

	static bool WantsForwardWave32( PassObjects pass, Format color, bool ids, in SurfaceRenderState state ) =>
		pass.SupportsForwardWave32 && SurfaceShaders.ForwardWave32 && color != Format.Unknown && !ids && !state.DrawsTranslucent;

	internal GraphicsPipelineInfo Info( PassObjects pass, VertexLayout layout, Format color, Format depth, int samples, SpecializationConstant[] vertexConstants, SpecializationConstant[] pixelConstants, SurfaceRenderState state, bool ids, bool opaqueFade, bool depthEqual, bool normals, OverlayStencil stencil = OverlayStencil.None )
	{
		// A vertex-cache draw reads its vertex ids from streams 2 and 3, as floats, and the default stream from 4, as
		// BackendDevice.Pipeline maps classic variants
		var vertexCache = layout.VertexCache;
		var inputs = pass.Pass.Vertex.Inputs.Select( i => new VertexInput( i.Location, Semantic( i.Semantic ), i.SemanticIndex, i.Kind == ScalarKind.Float ? SpirvScalar.Float : i.Kind == ScalarKind.Int ? SpirvScalar.Int : SpirvScalar.UInt, i.Components ) ).ToList();
		var attributes = ShaderDefaults.MapVertices( inputs, input =>
		{
			if ( input.Semantic == VertexSemantic.TexCoord && input.SemanticIndex == 13 ) return new VertexAttribute( 0, 1, VertexFormat.UInt, 0 );
			if ( vertexCache && input.Semantic == VertexSemantic.TexCoord && input.SemanticIndex is 14 or 15 ) return new VertexAttribute( 0, input.SemanticIndex == 14 ? 2 : 3, VertexFormat.Float, 0 );
			if ( layout.Find( input.Semantic, input.SemanticIndex ) is not { } field ) return null;
			if ( field.Format.IsInteger() != (input.Kind != SpirvScalar.Float) ) return null;
			return new VertexAttribute( 0, 0, field.Format, field.Offset );
		}, defaultBuffer: vertexCache ? 4 : 2 );

		var depthOnly = color == Format.Unknown && !ids;
		var pixel = pass.Pixel.IsValid;
		var info = new GraphicsPipelineInfo
		{
			VertexShader = pass.Vertex,
			VertexEntry = pass.Pass.Vertex.Entry,
			VertexConstants = vertexConstants,
			FragmentConstants = pixel ? pixelConstants : null,
			FragmentShader = pixel ? pass.Pixel : default,
			FragmentEntry = pixel ? pass.Pass.Pixel.Entry : null,
			Sets = pass.Sets,
			VertexBuffers = vertexCache
				? [new( layout.Stride ), new( 4, VertexStepRate.Instance ), new( 4 ), new( 4 ), new( 0 )]
				: [new( layout.Stride ), new( 4, VertexStepRate.Instance ), new( 0 )],
			Attributes = attributes,
			Topology = PrimitiveTopology.TriangleList,
			CullMode = state.TwoSided ? CullMode.None : CullMode.Back,
			FrontFace = FrontFace.CounterClockwise,
			// Into depth alone, the view's bias (a shadow map's); with colour, the material's own (DepthBias)
			DepthBias = depthOnly || ids || state.HasDepthBias,
			DepthTest = depth != Format.Unknown,
			DepthWrite = depth != Format.Unknown,
			DepthCompare = CompareFunction.GreaterEqual,
			Blend = ids ? [BackendDevice.IdsScratchBlend, BlendState.Opaque] : [BlendState.Opaque],

			// Alpha-tested passes write today's alpha-to-coverage alpha (S_ALPHA_TEST), with multisampling only, as the
			// .shaders' AlphaToCoverageEnable render state does; so does a fading object's (D_OPAQUE_FADE), unless it blends
			AlphaToCoverage = samples > 1 && !state.DrawsTranslucent && (opaqueFade || pass.Pass.Name.Contains( "AlphaTest", StringComparison.Ordinal )),
			ColorFormats = ids ? [Format.R8Unorm, BackendDevice.IsIdsFormat( color ) ? color : Format.R32Uint] : depthOnly ? [] : [color],
			DepthFormat = depth,
			Samples = samples,
			Name = $"{Compiled.Name} {pass.Pass.Name}",

			// A draw never waits for it: skipped until workers have made it
			SkipUntilReady = true,
		};

		if ( !depthOnly && !ids )
		{
			info.Blend = [Blend( state.Blend )];
			info.DepthTest = depth != Format.Unknown && state.DepthTest;
			info.DepthWrite = depth != Format.Unknown && state.DepthWrite;

			// The material's own depth bias (a static overlay's [DepthBias( 250, 0.5 )]), as its render state gives it: what keeps
			// it over the surface it lies on. Its values are set while recording (ColorDepthBias)
			info.DepthBias = depth != Format.Unknown && HasDepthBias( state );

			// Colour after a prepass that drew the same triangles: their depth isn't written again. An alpha-tested pass, whose
			// prepass drew them with the same vertex stage, tests it equal, as foliage.shader's colour pass, so it keeps early
			// depth testing; an opaque one keeps greater-or-equal, as its prepass may have pulled positions with another shader.
			// So does a cut-out whose colour biases its depth ([DepthBias]): the prepass drew it unbiased, so equal would fail.
			// Testing equal, the prepass's alpha to coverage has decided the cut-out's samples: colour takes them as they are,
			// without a second alpha to coverage of its own, which left some of them uncoloured and coloured others they lack
			if ( depthEqual )
			{
				info.DepthWrite = false;
				if ( state.AlphaTest && !HasDepthBias( state ) )
				{
					info.DepthCompare = CompareFunction.Equal;
					info.AlphaToCoverage = false;
				}
			}

			// The opaque pass's normals: written by an opaque surface (its pixel stage's output switched on), kept otherwise
			if ( normals ) BackendDevice.AddNormalsTarget( ref info, pixel && !state.DrawsTranslucent && WritesNormals( pass ) );
		}

		BackendDevice.ApplyOverlayStencil( ref info, stencil );
		FitOutputs( ref info, pass );
		return info;
	}

	/// <summary>
	/// Leave out of a pipeline's pixel stage the outputs its colour targets don't take, at a location with no target or one
	/// of the other numeric type, as <c>BackendDevice.FitOutputs</c> does for compiled variants: a forward pass's normals
	/// output at target 1 where the pass has no normals target. Location 0 stays (alpha to coverage reads its alpha).
	/// </summary>
	void FitOutputs( ref GraphicsPipelineInfo info, PassObjects pass )
	{
		if ( !info.FragmentShader.IsValid || info.FragmentShader != pass.Pixel || pass.Pass.Pixel?.Spirv is not { } spirv ) return;

		var colors = info.ColorFormats ?? [];
		lock ( pass.PixelWithoutOutputs )
		{
			pass.PixelOutputs ??= SpirvReflection.Read( spirv ).Outputs;
			var unused = 0u;
			foreach ( var output in pass.PixelOutputs )
			{
				if ( output.Location is < 1 or >= 32 ) continue;
				var fits = output.Location < colors.Length && colors[output.Location] != Format.Unknown && colors[output.Location].IsInteger() == (output.Kind != SpirvScalar.Float);
				if ( !fits ) unused |= 1u << output.Location;
			}

			if ( unused == 0 ) return;

			// None made (an output reached other than by whole loads and stores): the stage's own
			if ( !pass.PixelWithoutOutputs.TryGetValue( unused, out var module ) )
				pass.PixelWithoutOutputs[unused] = module = SpirvReflection.WithoutOutputs( spirv, unused ) is { } changed ? device.Gpu.CreateShader( changed, $"{Compiled.Name} {pass.Pass.Pixel.Entry} without outputs {unused:x}" ) : default;
			if ( module.IsValid ) info.FragmentShader = module;
		}
	}

	/// <summary>
	/// A blend mode's colour blending; alpha is blended as today's shaders leave it (source alpha, one), premultiplied
	/// alpha as glass sets it (one, one minus source alpha).
	/// </summary>
	internal static BlendState Blend( SurfaceBlend blend )
	{
		var (source, destination) = blend switch
		{
			SurfaceBlend.Alpha => (BlendFactor.SourceAlpha, BlendFactor.OneMinusSourceAlpha),
			SurfaceBlend.Premultiplied => (BlendFactor.One, BlendFactor.OneMinusSourceAlpha),
			SurfaceBlend.Additive => (BlendFactor.SourceAlpha, BlendFactor.One),
			SurfaceBlend.Multiply => (BlendFactor.Zero, BlendFactor.SourceColor),
			SurfaceBlend.Mod2x => (BlendFactor.DestinationColor, BlendFactor.SourceColor),
			SurfaceBlend.ModulateAdd => (BlendFactor.DestinationColor, BlendFactor.One),
			_ => (BlendFactor.One, BlendFactor.Zero),
		};

		if ( blend == SurfaceBlend.Opaque ) return BlendState.Opaque;
		var premultiplied = blend == SurfaceBlend.Premultiplied;
		return new BlendState
		{
			Enable = true,
			SourceColor = source,
			DestinationColor = destination,
			SourceAlpha = premultiplied ? BlendFactor.One : BlendFactor.SourceAlpha,
			DestinationAlpha = premultiplied ? BlendFactor.OneMinusSourceAlpha : BlendFactor.One,
		};
	}

	internal static VertexSemantic Semantic( string name ) => name switch
	{
		"POSITION" => VertexSemantic.Position,
		"BLENDWEIGHT" => VertexSemantic.BlendWeight,
		"BLENDINDICES" => VertexSemantic.BlendIndices,
		"NORMAL" => VertexSemantic.Normal,
		"TANGENT" => VertexSemantic.Tangent,
		"BINORMAL" => VertexSemantic.Binormal,
		"COLOR" => VertexSemantic.Color,
		_ => VertexSemantic.TexCoord,
	};

	public void Dispose()
	{
		// Pipelines still being made finish first: the device they're made on may go next
		System.Threading.Tasks.Task[] running;
		lock ( pipelines )
		{
			if ( disposed ) return;
			disposed = true;
			running = builds.ToArray();
		}

		AggregateException failure = null;
		try
		{
			System.Threading.Tasks.Task.WaitAll( running );
		}
		catch ( AggregateException e )
		{
			failure = e;
		}
		lock ( pipelines )
		{
			foreach ( var (_, pipeline) in pipelines ) device.Gpu.Destroy( pipeline );
			foreach ( var pipeline in toolsPipelines.Values ) device.Gpu.Destroy( pipeline );
			foreach ( var pipeline in immediatePipelines.Values ) device.Gpu.Destroy( pipeline );
			pipelines.Clear();
			toolsPipelines.Clear();
			immediatePipelines.Clear();
		}

		DestroyModules();
		if ( failure is not null ) throw failure;
	}

	void DestroyModules()
	{
		// The pixel modules made without some outputs, now no pipeline is made with them
		foreach ( var pass in passes.Values )
		{
			lock ( pass.PixelWithoutOutputs )
			{
				foreach ( var module in pass.PixelWithoutOutputs.Values.Where( m => m.IsValid ) ) device.Gpu.Destroy( module );
				pass.PixelWithoutOutputs.Clear();
			}
		}

		// And its own modules (the device lets a pipeline being made from one finish first)
		foreach ( var module in modules.Values ) device.Gpu.Destroy( module );
		modules.Clear();
	}
}

/// <summary>
/// Feature values surface pipelines are specialised for (<see cref="SurfaceProgram.Features"/>): a key, and the
/// specialization constants that say so and carry the values.
/// </summary>
internal sealed class SurfaceFeatures( ulong key, SpecializationConstant[] constants )
{
	/// <summary>Tells value sets apart; never 0.</summary>
	public ulong Key { get; } = key;

	/// <summary>The specialised flag and each feature's value.</summary>
	public SpecializationConstant[] Constants { get; } = constants;

	/// <summary>Each feature's value, as the pipeline manifest keeps them (a new array).</summary>
	public int[] Values() => [.. Constants.Skip( 1 ).Select( c => (int)c.Value )];
}

/// <summary>
/// Every surface material's record, in one storage buffer the shaders read at a per-draw offset
/// (<c>g_SurfaceMaterials</c>, <c>sbox/material.slang</c>). A record is written when its material is first drawn and again,
/// at a new offset, when it changes; within a buffer records are only appended, so frames in flight keep reading what they
/// bound. When the buffer is over half full and most of it holds records no draw has used for <see cref="IdleFrames"/>
/// frames (a closed map's materials, a changing material's old records), <see cref="BeginFrame"/> starts a buffer sized for the rest, which are written again as they next draw,
/// and lets the old one go. This is the one place that knows where records live: gpudriven's material table (binding 63)
/// replaces it when it lands.
/// </summary>
internal sealed class SurfaceRecords( Device gpu ) : IDisposable
{
	/// <summary>
	/// A material's record. Its version, offset and generation are written under the records' lock between two moves of
	/// <see cref="Sequence"/> (odd while they're being written), so a draw reads them without the lock (<see cref="TryCurrent"/>).
	/// </summary>
	internal sealed class Written
	{
		/// <summary>The records' <see cref="identity"/>: not the records themselves, which a material drawn on another device then kept.</summary>
		public object Owner;
		public int Sequence;
		public int Version;
		public uint Offset;
		public int Generation;
		public int Bytes;
		public long Frame;

		public void Set( int version, uint offset, int generation )
		{
			Volatile.Write( ref Sequence, Sequence + 1 );
			Interlocked.MemoryBarrier();
			Version = version;
			Offset = offset;
			Generation = generation;
			Volatile.Write( ref Sequence, Sequence + 1 );
		}
	}

	/// <summary>The buffer the records are in and its generation, replaced whole when the records move (<see cref="Grow"/>, a restart).</summary>
	sealed class Place( BufferHandle buffer, int generation )
	{
		public readonly BufferHandle Buffer = buffer;
		public readonly int Generation = generation;
	}

	Place place = new( default, 0 );

	/// <summary>What this store's records name as their owner (<see cref="Written.Owner"/>).</summary>
	readonly object identity = new();

	/// <summary>
	/// Draws find a material's current record without the lock (on: the default), or take the lock for every draw (off), for
	/// the benchmark's comparison.
	/// </summary>
	internal static bool LockFreeReads { get; set; } = true;

	/// <summary>
	/// <paramref name="material"/>'s record without the lock: when it was written at the material's version into the buffer
	/// the records are in now. False when it wasn't, or was being written: the caller takes the lock.
	/// </summary>
	bool TryCurrent( SurfaceMaterial material, out uint offset, out BufferHandle holder )
	{
		offset = 0;
		holder = default;
		if ( Volatile.Read( ref material.RecordSlot ) is not Written known || known.Owner != identity ) return false;
		var now = Volatile.Read( ref place );
		var before = Volatile.Read( ref known.Sequence );
		if ( (before & 1) != 0 ) return false;
		var version = known.Version;
		offset = known.Offset;
		var generation = known.Generation;
		Interlocked.MemoryBarrier();
		if ( Volatile.Read( ref known.Sequence ) != before || version != material.Version || generation != now.Generation ) return false;
		known.Frame = Volatile.Read( ref frame );
		holder = now.Buffer;
		return true;
	}

	readonly Dictionary<SurfaceMaterial, Written> written = new( ReferenceEqualityComparer.Instance );
	readonly List<(BufferHandle Buffer, long Frame)> retired = new();
	BufferHandle buffer;
	long size, used, frame;

	/// <summary>Frames a record goes undrawn before it counts as unused.</summary>
	internal const int IdleFrames = 600;

	/// <summary>Frames a buffer the records moved out of is kept: draws recorded into it before then may not be submitted yet.</summary>
	internal const int RetireFrames = 3;

	const long MinimumSize = 64 * 1024;

	/// <summary>The buffer, valid once a record is written.</summary>
	public BufferHandle Buffer
	{
		get
		{
			lock ( written ) return buffer;
		}
	}

	/// <summary>Where <paramref name="material"/>'s current record is, written now if it changed.</summary>
	public uint Offset( SurfaceMaterial material ) => Offset( material, out _ );

	/// <summary>
	/// Where <paramref name="material"/>'s current record is, written now if it changed, and the buffer that holds it: the one
	/// a draw of it binds, since writing it may have grown the records into a new buffer.
	/// </summary>
	public uint Offset( SurfaceMaterial material, out BufferHandle holder )
	{
		if ( LockFreeReads && TryCurrent( material, out var current, out holder ) ) return current;
		var asked = TimeLock ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
		lock ( written )
		{
			if ( asked != 0 ) LockWaitTicks += System.Diagnostics.Stopwatch.GetTimestamp() - asked;
			LockedLookups++;
			var version = material.Version;
			if ( written.TryGetValue( material, out var known ) && known.Version == version )
			{
				known.Frame = frame;
				holder = buffer;
				if ( known.Generation != place.Generation ) known.Set( version, known.Offset, place.Generation );

				// Drawn on another device's records since: this one's record is the one its next draws here find without the lock
				if ( !ReferenceEquals( Volatile.Read( ref material.RecordSlot ), known ) ) Volatile.Write( ref material.RecordSlot, known );
				return known.Offset;
			}

			var bytes = (Math.Max( material.RecordSize, 4 ) + 15) & ~15;
			if ( !buffer.IsValid || used + bytes > size ) Grow( used + bytes );

			var offset = (uint)used;
			Span<byte> record = stackalloc byte[bytes];
			record.Clear();
			material.WriteRecord( record, static ( texture, srgb ) => texture.ViewIndex( srgb, TextureViewDimension.Default ) );
			record.CopyTo( gpu.Map( buffer )[(int)offset..] );
			used += bytes;
			BytesWritten += bytes;
			if ( known is null )
			{
				known = written[material] = new Written { Owner = identity };
			}

			if ( !ReferenceEquals( Volatile.Read( ref material.RecordSlot ), known ) ) Volatile.Write( ref material.RecordSlot, known );

			known.Set( version, offset, place.Generation );
			known.Bytes = bytes;
			known.Frame = frame;
			holder = buffer;
			return offset;
		}
	}

	/// <summary>
	/// Forget the records of freed surfaces (<paramref name="freed"/>), which their keys held for good: what's written stays in
	/// the buffer for draws already recorded, and one drawn again writes its record again.
	/// </summary>
	public void Forget( IReadOnlySet<GpuMaterial> freed )
	{
		lock ( written )
		{
			if ( written.Count == 0 ) return;
			foreach ( var material in freed )
			{
				if ( material is SurfaceMaterial surface ) written.Remove( surface );
			}
		}
	}

	void Grow( long needed )
	{
		var next = Math.Max( MinimumSize, size * 2 );
		while ( next < needed ) next *= 2;
		var grown = gpu.CreateBuffer( new BufferInfo { Size = next, Usage = BufferUsage.Storage, Memory = MemoryLocation.Upload, Name = "Borealis surface material records" } );
		if ( buffer.IsValid )
		{
			// The old buffer is kept a few frames: draws recorded earlier this frame bound it, and a destroy is only deferred
			// past what's been submitted
			gpu.Map( buffer )[..(int)used].CopyTo( gpu.Map( grown ) );
			BytesCopied += used;
			retired.Add( (buffer, frame) );
		}

		buffer = grown;
		size = next;
		Grows++;

		// Records found without the lock are read from the new buffer once they're written in it (or seen again under the lock)
		Volatile.Write( ref place, new Place( buffer, place.Generation + 1 ) );
	}

	/// <summary>
	/// The start of a device frame, before anything records: buffers the records moved out of <see cref="RetireFrames"/>
	/// frames ago go, and when under a quarter of the buffer holds records drawn in the last <see cref="IdleFrames"/>
	/// frames and it's over half full, the records start again in a buffer twice the size of those (the rest are forgotten,
	/// and the materials with them).
	/// </summary>
	public void BeginFrame()
	{
		lock ( written )
		{
			frame++;
			for ( int i = retired.Count - 1; i >= 0; i-- )
			{
				if ( frame - retired[i].Frame < RetireFrames ) continue;
				gpu.Destroy( retired[i].Buffer );
				retired.RemoveAt( i );
			}

			// Only once it's over half full: a material whose record changes every frame appends one every frame, and starting
			// again then stands in for growing rather than coming round every check
			if ( !buffer.IsValid || frame % 60 != 0 || used * 2 <= size ) return;

			long live = 0;
			foreach ( var record in written.Values )
				if ( frame - record.Frame < IdleFrames ) live += record.Bytes;
			if ( live * 4 >= used ) return;

			written.Clear();
			retired.Add( (buffer, frame) );
			buffer = default;
			size = 0;
			used = 0;
			Grow( live * 2 );
			Restarts++;
		}
	}

	/// <summary>Times the records moved into a bigger buffer, for tests.</summary>
	internal int Grows { get; private set; }

	/// <summary>Bytes of records written, and bytes copied into a bigger buffer as the records grew, for benchmarks.</summary>
	internal long BytesWritten { get; private set; }

	/// <inheritdoc cref="BytesWritten"/>
	internal long BytesCopied { get; private set; }

	/// <summary>Whether <see cref="LockWaitTicks"/> is counted (off: the benchmark turns it on).</summary>
	internal static bool TimeLock { get; set; }

	/// <summary>Stopwatch ticks threads waited to take the records' lock while <see cref="TimeLock"/> is on, for benchmarks.</summary>
	internal long LockWaitTicks { get; private set; }

	/// <summary>Lookups that took the lock (not found current without it, <see cref="TryCurrent"/>), for tests.</summary>
	internal long LockedLookups { get; private set; }

	/// <summary>Times the records started again in a smaller buffer, for tests.</summary>
	internal int Restarts { get; private set; }

	/// <summary>The current buffer's size and the bytes written in it, for tests.</summary>
	internal (long Size, long Used) Use
	{
		get
		{
			lock ( written ) return (size, used);
		}
	}

	/// <summary>Buffers the records moved out of, still waiting to go, for tests.</summary>
	internal int Retired
	{
		get
		{
			lock ( written ) return retired.Count;
		}
	}

	/// <summary>Materials with a record, for tests.</summary>
	internal int Materials
	{
		get
		{
			lock ( written ) return written.Count;
		}
	}

	public void Dispose()
	{
		lock ( written )
		{
			if ( buffer.IsValid ) gpu.Destroy( buffer );
			foreach ( var old in retired ) gpu.Destroy( old.Buffer );
			retired.Clear();
			written.Clear();
			buffer = default;
		}
	}
}
