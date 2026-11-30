using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Borealis.Gpu;
using Borealis.Source2.Shaders;
using Sandbox.ShaderCompiler;

namespace Borealis.Backend;

/// <summary>
/// Pass modules on a device: a Slang <c>.shader</c> that isn't a material (post-processing, UI, tools, compute, the engine's
/// fullscreen passes, including <c>sbox/pass.slangh</c>) draws from its module, compiled per stage and combo values with the engine's Slang. A module
/// that doesn't compile is reported once (<see cref="Error"/>) and its shader draws from its compiled programs, as with
/// <see cref="BackendDevice.SlangPasses"/> off. See docs/reference/borealis-slang-materials.md ("Pass modules").
/// </summary>
public sealed partial class PassModules : IShaderModules
{
	readonly BackendDevice device;
	// Each source path's module (null for none) as of its file's time, when that was last looked at, and the shader files'
	// generation then (ShaderLibrary.FilesGeneration): a shader file written since is looked at again at once
	readonly Dictionary<string, (DateTime Time, long Checked, long Generation, long Revision, PassModule Module)> modules = new( StringComparer.OrdinalIgnoreCase );

	// Each compiled path's module source path, worked out once (draws look their module up every frame); one worked out while
	// no source was there is a guess, kept with the shader files' generation it was made in and worked out again once that moves
	readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Path, long Guessed)> slangPaths = new( StringComparer.OrdinalIgnoreCase );

	long FilesGeneration => device.Shaders?.FilesGeneration ?? 0;

	sealed class WatchedSource
	{
		public long Revision;
		public readonly HashSet<WatchedSource> Readers = new();
	}

	readonly object sourceGate = new();
	readonly Dictionary<string, WatchedSource> sourcePaths = new( StringComparer.OrdinalIgnoreCase );
	readonly System.Runtime.CompilerServices.ConditionalWeakTable<ShaderFile, WatchedSource> shaderSources = new();
	long sourceRevision;

	long retirementRevision;
	internal long RetirementRevision => System.Threading.Volatile.Read( ref retirementRevision );

	WatchedSource SourceOf( string path )
	{
		path = Path.GetFullPath( path );
		if ( !sourcePaths.TryGetValue( path, out var found ) ) sourcePaths.Add( path, found = new() );
		return found;
	}

	/// <inheritdoc/>
	public void SourceWritten( string path )
	{
		SlangCompiler.SourceChanged();
		lock ( sourceGate )
		{
			var source = SourceOf( path );
			System.Threading.Volatile.Write( ref source.Revision, ++sourceRevision );
			foreach ( var reader in source.Readers ) System.Threading.Volatile.Write( ref reader.Revision, sourceRevision );
		}
		// A module which is never drawn again must not retain its old stages until the next lookup.
		lock ( modules )
		{
			foreach ( var (name, entry) in modules )
				if ( entry.Module is { } module && !Current( module ) ) modules.Remove( name );
		}
		lock ( embedded )
		{
			foreach ( var (shader, box) in embedded )
				if ( box.Value is { } module && !Current( module ) ) embedded.Remove( shader );
		}
		System.Threading.Interlocked.Increment( ref retirementRevision );
	}

	/// <inheritdoc/>
	public long RevisionOf( ShaderFile shader ) =>
		shader is not null && shaderSources.TryGetValue( shader, out var source ) ? System.Threading.Volatile.Read( ref source.Revision ) : 0;

	sealed class ModuleRead( WatchedSource source, long revision, long snapshot )
	{
		public WatchedSource Source { get; } = source;
		public long Revision { get; } = revision;
		public long Snapshot { get; } = snapshot;
		public bool Current => Revision == System.Threading.Volatile.Read( ref Source.Revision );
	}

	readonly System.Runtime.CompilerServices.ConditionalWeakTable<PassModule, ModuleRead> moduleReads = new();

	void Track( ModuleRead read, IEnumerable<string> paths )
	{
		lock ( sourceGate )
		{
			foreach ( var path in paths )
			{
				var dependency = SourceOf( path );
				dependency.Readers.Add( read.Source );
				// The source could have changed before the first compile told us it read this include.
				if ( dependency.Revision > read.Snapshot && dependency.Revision > read.Source.Revision )
				{
					System.Threading.Volatile.Write( ref read.Source.Revision, dependency.Revision );
					System.Threading.Interlocked.Increment( ref retirementRevision );
				}
			}
		}
	}

	ModuleRead Reading( string path )
	{
		lock ( sourceGate )
		{
			var source = SourceOf( path );
			return new( source, source.Revision, sourceRevision );
		}
	}

	bool Current( PassModule module ) => !moduleReads.TryGetValue( module, out var read ) || read.Current;

	void TrackShader( ShaderFile shader, PassModule module )
	{
		if ( module is not null && moduleReads.TryGetValue( module, out var read ) )
			shaderSources.AddOrUpdate( shader, read.Source );
	}

	string SlangPathOf( string compiledPath )
	{
		var generation = FilesGeneration;
		if ( slangPaths.TryGetValue( compiledPath, out var known ) && (known.Guessed < 0 || known.Guessed == generation) ) return known.Path;

		// x.shader, Slang or VFX (a VFX one is the module it converts to: ShaderFormat.ModuleText)
		var name = compiledPath;
		if ( name.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) name = name[..^2];
		var path = Path.GetFullPath( ShaderFormat.ModuleSourceBeside( name ) ?? Path.ChangeExtension( name, ".shader" ) );

		// Only its compiled file (a package's SLGC .shader_c, or a .slang_c from before shaders were .shader files): the
		// source it embeds (CompiledAlone)
		if ( !File.Exists( path ) )
		{
			var older = Path.ChangeExtension( path, ".slang" );
			var alone = ShaderFormat.IsSlangCompiledFile( SlangOutput.PathOf( path ) ) ? path : File.Exists( SlangOutput.PathOf( older ) ) ? older : null;
			if ( alone is not null ) path = CompiledAlone.SourceFor( alone, Path.GetDirectoryName( Core ), Error ) ?? path;
		}

		slangPaths[compiledPath] = (path, File.Exists( path ) ? -1 : generation);
		return path;
	}
	readonly object stageGate = new();
	readonly HashSet<Task<CompiledPassStage>> inFlight = new();

	/// <summary>Copies of a stage keyed by the sampler descriptions its features actually selected.</summary>
	readonly System.Runtime.CompilerServices.ConditionalWeakTable<ModuleStage, List<SamplerChoice>> featured = new();
	sealed record SamplerChoice( SamplerInfo[] Samplers, ModuleStage Stage, string Key );
	readonly HashSet<string> reported = new( StringComparer.Ordinal );
	// Failed stages retry after a shader write; each module generation owns its attempts and compiled stages.

	/// <summary>Why this stage failed since the last source write; under the stage lock.</summary>
	ShaderCompileException Failure( ModuleIdentity identity, string key )
	{
		if ( !identity.Failed.TryGetValue( key, out var known ) ) return null;
		if ( known.Generation == FilesGeneration ) return known.Error;
		identity.Failed.Remove( key );
		return null;
	}
	SlangCompiler compiler;

	internal PassModules( BackendDevice device )
	{
		this.device = device;

		// Surfaces' modules for materials keep their reads beside these modules' (the first device's), in a folder of their own
		ConvertedMaterial.ReadsFolder ??= () => KeepDerivedReads ? Path.Combine( DerivedFolder, "materials" ) : null;
	}

	/// <summary>Defined (1) for vertex stages on devices without wave operations there (<see cref="DeviceCapabilities.VertexWaveOps"/>).</summary>
	internal const string NoVertexWaves = "BOREALIS_NO_VERTEX_WAVES";

	/// <summary>Whether vertex stages may use wave operations: the device's (<see cref="DeviceCapabilities.VertexWaveOps"/>) unless set, for tests.</summary>
	internal bool VertexWaves
	{
		get => vertexWaves ?? device.Gpu.Capabilities.VertexWaveOps;
		set => vertexWaves = value;
	}

	bool? vertexWaves;

	/// <summary>
	/// Told once for each module and combo values that don't compile, with the compiler's messages; the console's error
	/// stream unless set.
	/// </summary>
	public Action<string> Error { get; set; } = message => Console.Error.WriteLine( $"Borealis.Gpu: {message}" );

	/// <summary>A draw's wait for a stage to compile longer than this is told (<see cref="Info"/>), with the module and the thread.</summary>
	internal const double SlowWaitMs = 20;

	/// <summary>Stages compiled (or read from the cache) so far.</summary>
	public int StagesCompiled { get; private set; }

	/// <summary>
	/// Whether a variant whose stages are still compiling draws from its shader's compiled programs meanwhile (nothing, for a
	/// shader made from embedded source; a module-only shader's, and Borealis's own passes', are waited for), as with
	/// <c>-no-slang-passes</c>, instead of waiting for them; from <see cref="SurfaceShaders.CompileInBackgroundByDefault"/> as
	/// the device is made.
	/// </summary>
	public bool CompileInBackground { get; set; } = SurfaceShaders.CompileInBackgroundByDefault;

	/// <summary>Variants asked for while their stages compiled in the background, for reports and tests.</summary>
	public int PendingAsks => pendingAsks;

	int pendingAsks;

	int unseen;

	/// <summary>
	/// Mark what's recorded until the scope is disposed as drawn unseen (a loading scene's view behind the loading screen): a
	/// variant whose stages are still compiling starts them on the compile threads and draws nothing meanwhile, a module-only
	/// shader's too, rather than waiting for them. Borealis's own passes are still waited for (<see cref="Compile(ShaderFile, ShaderMode, ReadOnlySpan{int}, Func{string, int?}, Func{string, int?}, bool)"/>).
	/// </summary>
	public UnseenScope Unseen()
	{
		System.Threading.Interlocked.Increment( ref unseen );
		return new UnseenScope( this );
	}

	/// <summary>Ends <see cref="Unseen"/>.</summary>
	public readonly struct UnseenScope( PassModules modules ) : IDisposable
	{
		/// <summary>Ends the scope.</summary>
		public void Dispose() => System.Threading.Interlocked.Decrement( ref modules.unseen );
	}

	/// <summary>
	/// Stages compiling on the compile threads now (started by a draw that didn't wait, or waiting for), for loads and reports;
	/// a mount's (<see cref="CompileMounted(string, IEnumerable{string})"/>) only once a draw has asked for it.
	/// </summary>
	public int Compiling
	{
		get
		{
			int count;
			lock ( stageGate ) count = inFlight.Count( t => !t.IsCompleted && !(mountOnly.TryGetValue( t, out var p ) && !p.Urgent) );
			return count + (prewarming is { IsCompleted: false } ? 1 : 0);
		}
	}

	/// <summary>
	/// Where compiled stages are kept between runs; <c>game/.source2/borealispasses</c> beside the engine's own caches unless
	/// set before the first compile.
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

	/// <summary>The engine's core content folder: the one with <c>shaders/sbox/pass.slangh</c>.</summary>
	string Core => core ??= device.Content.Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) ) ?? device.Content.Roots.FirstOrDefault()
		?? throw new InvalidOperationException( "No content folder to find the engine's shaders in" );

	string core;

	SlangCompiler Compiler()
	{
		lock ( reported )
		{
			if ( compiler is not null ) return compiler;
			var game = Path.GetDirectoryName( Core );
			CompileZones.Install();
			RuntimeShaderCompiles.AddEngineFolder( Path.Combine( Core, "shaders" ) );
			RuntimeShaderCompiles.AddEngineFolder( Path.Combine( game, "addons" ) );
			// Without an editor that knows the game's projects, a device's mounted content is the game's: its shaders include each other's headers by their content path
			if ( SlangCompiler.ContentRoots.Count == 0 ) SlangCompiler.ContentRoots = device.Content.Roots.Where( r => !File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) ).ToList();
			return compiler = new SlangCompiler( EngineFolders.NativeIn( game ), [Path.Combine( Core, "shaders" )] )
			{
				CacheFolder = CacheFolder ?? Path.Combine( game, ".source2", "borealispasses" ),
				UseOffline = UseOffline,
				RecordHeader = (RecordDefinitionsHash.HeaderLf, RecordDefinitionsHash.HeaderCrlf),
				// A module made from a package shader's embedded source never has a _c: told as such
				Compiled = compile => RuntimeShaderCompiles.Record( compile.Cause == RuntimeCompileCause.NoCompiled && IsEmbedded( compile.Path ) ? compile with { Cause = RuntimeCompileCause.EmbeddedSource } : compile, Info ),
				Warning = message => Info?.Invoke( $"Borealis.Gpu: {message}" ),
				// A package shader's module: its author's compiler checked it (an offline package compile checks it again before
				// play: borealislab -package-precompile), so unchecked here unless asked
				Unvalidated = CheckEmbeddedUniformity ? null : IsEmbedded,
			};
		}
	}

	/// <summary>
	/// Read every core pass module on a worker (each parse is milliseconds of regexes and preprocessing), so the first
	/// frames that draw their shaders find them read: the game's device does at start.
	/// </summary>
	public System.Threading.Tasks.Task Warm()
	{
		var core = Core;
		return System.Threading.Tasks.Task.Run( () =>
		{
			using var zone = Zones.PassModulesRead.Start();
			// Prewarm queues the observed startup stages. Everything else opens its archive only if it draws.
			foreach ( var file in WarmSources( core ) ) ModuleBeside( Path.ChangeExtension( file, ".shader_c" ) );
		} );
	}

	/// <summary>The core Slang shaders <see cref="Warm"/> reads: every <c>.shader</c> under its shaders that's Slang by content.</summary>
	internal static IEnumerable<string> WarmSources( string core ) => ShaderFormat.SlangSources( Path.Combine( core, "shaders" ), SearchOption.AllDirectories );

	/// <summary>
	/// The pass module beside a shader's source, or null. Its file is looked at again at most once a second, and read again
	/// when it changed.
	/// </summary>
	public PassModule ModuleOf( ShaderFile shader )
	{
		var module = shader.Outdated is not null ? EmbeddedModule( shader ) : ModuleBeside( shader.Name );
		TrackShader( shader, module );
		return module;
	}

	/// <summary>The pass module of a compiled file's path (the Slang <c>x.shader</c> for <c>x.shader_c</c>), or null.</summary>
	PassModule ModuleBeside( string compiledPath )
	{
		// Read before looking: a file written after this moves it, and what's kept with it is looked at again
		var generation = FilesGeneration;
		var path = SlangPathOf( compiledPath );
		var read = Reading( path );
		var now = Environment.TickCount64;
		lock ( modules )
		{
			if ( modules.TryGetValue( path, out var known ) && known.Revision == read.Revision && now - known.Checked < 1000 && known.Generation == generation ) return known.Module;
		}

		var info = new FileInfo( path );
		lock ( modules )
		{
			if ( !info.Exists )
			{
				if ( read.Current ) modules[path] = (default, now, generation, read.Revision, null);
				return null;
			}

			// Only reuse its parsed declarations if neither the source nor its known includes changed.
			if ( modules.TryGetValue( path, out var known ) && known.Revision == read.Revision && known.Time == info.LastWriteTimeUtc && (known.Module is not null || known.Generation == generation) )
			{
				modules[path] = known with { Checked = now, Generation = generation };
				return known.Module;
			}
		}

		// Read outside the lock: a worker reading ahead (Warm) holds no one up. A VFX .shader is the module it converts to;
		// one the converter refuses has none, and says why once
		string text;
		string original = null;
		try
		{
			original = File.ReadAllText( path );
			text = ShaderFormat.ModuleText( info.FullName, original );
		}
		catch ( ShaderCompileException e )
		{
			bool first;
			lock ( reported ) first = reported.Add( $"{path}|{e.Errors}" );
			if ( first ) Error?.Invoke( $"{Path.GetFileName( path )}: {e.Errors}" );
			text = "";
		}

		var module = ShaderDeclaration.KindOf( text ) == ShaderModuleKind.Pass ? Kept( PassModule.FromText( info.FullName, text, IncludeFolders() ) ) : null;
		ReportNotes( Path.GetFileName( path ), text );
		module?.ReadDerived();
		if ( module is not null )
		{
			module.SourceHash = CompileCache.Hash( original );
			moduleReads.Add( module, read );
			IdentityOf( module ).Read = read;
			Track( read, module.DeclarationSources );
		}

		lock ( modules )
		{
			if ( !read.Current ) return module;
			if ( modules.TryGetValue( path, out var known ) && known.Revision == read.Revision && known.Time == info.LastWriteTimeUtc && known.Module is not null ) return known.Module;
			modules[path] = (info.LastWriteTimeUtc, now, generation, read.Revision, module);
		}
		return module;
	}

	/// <inheritdoc/>
	public ShaderFile Describe( string compiledPath )
	{
		if ( ModuleBeside( compiledPath ) is not { } module ) return null;

		var features = module.Features.Select( ( f, i ) => new ShaderCombo { Name = f.Name, Min = f.Min, Max = f.Max, FeatureIndex = i, Strings = [] } ).ToArray();
		ShaderCombo Combo( PassCombo c, bool isStatic ) => new()
		{
			Name = c.Name,
			Min = c.Min,
			Max = c.Max,
			// Static combos that follow a feature take its value; the rest are the mode's (S_MODE_*) or the system's
			FeatureIndex = c.Feature is null ? -1 : module.Features.ToList().FindIndex( f => f.Name == c.Feature ),
			Source = isStatic && c.Feature is null && !c.Name.StartsWith( "S_MODE_", StringComparison.Ordinal ) ? 1 : 0,
			Strings = [],
		};

		// The GPU-driven form's combo is the module's own: only CompileGpuDriven sets it. A mode's combo no mode sets (an
		// include's S_MODE_DEPTH in a shader without a Depth mode) is always 0, and vfx leaves it out
		var modes = module.Standalone ? Modes( module.Modes ) : Modes( module.Text );

		// A mode that names no combo sets its own where the module has one (Depth sets S_MODE_DEPTH), as vfx does
		var statics = new[] { StageKind.Vertex, StageKind.Pixel, StageKind.Compute }.SelectMany( k => module.Combos( k ) ).Where( c => c.Static ).Select( c => c.Name ).ToHashSet( StringComparer.Ordinal );
		modes = [.. modes.Select( m => m.Settings.Length == 0 && string.IsNullOrEmpty( m.Fallback ) && statics.Contains( $"S_MODE_{m.Name.ToUpperInvariant()}" )
			? new ShaderMode { Name = m.Name, Fallback = "", Settings = [($"S_MODE_{m.Name.ToUpperInvariant()}", 1)] }
			: m )];
		bool Settable( PassCombo c ) => !c.Name.StartsWith( "S_MODE_", StringComparison.Ordinal ) || modes.Any( m => m.Settings.Any( s => s.Combo == c.Name ) );
		var programs = new List<(ShaderProgramType, ShaderCombo[], ShaderCombo[])>();
		foreach ( var (kind, type) in new[] { (StageKind.Vertex, ShaderProgramType.Vertex), (StageKind.Pixel, ShaderProgramType.Pixel), (StageKind.Compute, ShaderProgramType.Compute) } )
		{
			if ( !Describes( module, kind ) ) continue;
			var combos = module.Combos( kind );
			programs.Add( (type, combos.Where( c => c.Static && Settable( c ) ).Select( c => Combo( c, true ) ).ToArray(), combos.Where( c => !c.Static && c.Name != PassModule.GpuDrivenCombo ).Select( c => Combo( c, false ) ).ToArray()) );
		}

		// Its BoolAttribute declarations (ReadsSunShadowsOffSurfaces), which compiled combos would otherwise carry
		var shader = ShaderFile.FromModule( compiledPath, modes, features, programs, () =>
		{
			var declared = new Dictionary<string, bool>( StringComparer.OrdinalIgnoreCase );
			foreach ( var (name, kind, value) in MaterialInputs.ReadAttributes( module, new Dictionary<string, int>() ) )
			{
				if ( kind == "Bool" && value is [var first, ..] ) declared.TryAdd( name, first != 0 );
			}

			return declared;
		} );
		TrackShader( shader, module );
		return shader;
	}

	/// <inheritdoc/>
	public bool Skips( string compiledPath ) => Skip.Count > 0 && Skip.Contains( Path.GetFileName( compiledPath ).Split( '.' )[0] );

	/// <inheritdoc/>
	public ShaderFile DescribeStandalone( string compiledPath ) =>
		!(Skip.Count > 0 && Skip.Contains( Path.GetFileName( compiledPath ).Split( '.' )[0] )) && ModuleBeside( compiledPath ) is { Standalone: true } ? Describe( compiledPath ) : null;

	/// <inheritdoc/>
	public IReadOnlyCollection<string> BindingNames( ShaderFile shader ) => ModuleOf( shader )?.BindingNames() ?? [];

	/// <inheritdoc/>
	public bool HasGpuDriven( ShaderFile shader ) => !Skipped( shader ) && ModuleOf( shader ) is { } module && module.HasGpuDriven( StageKind.Vertex );

	/// <inheritdoc/>
	public ModuleProgram CompileGpuDriven( ShaderFile shader, ShaderMode mode, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos, Func<string, int?> attributes ) =>
		Compile( shader, mode, features, dynamicCombos, attributes, gpuDriven: true );

	/// <summary>
	/// A module's modes, from the <c>// MODES:</c> lines its <c>.shader</c>'s MODES block became (<c>Depth( S_MODE_DEPTH );</c>
	/// sets that combo, <c>ToolsWireframe( "tools_wireframe.shader" );</c> names a fallback); <c>Default</c> without any.
	/// </summary>
	internal static IReadOnlyList<ShaderMode> Modes( string text ) => Modes( PassModule.LegacyModes( text ) );

	/// <summary>
	/// Modes from their names and arguments (a standalone module's <c>Mode( ... )</c> declarations): a combo name sets that
	/// combo (<c>S_MODE_DEPTH</c>), a quoted name is a fallback shader; <c>Default</c> without any.
	/// </summary>
	internal static IReadOnlyList<ShaderMode> Modes( IReadOnlyList<(string Name, string[] Arguments)> declared )
	{
		var modes = new List<ShaderMode>();
		foreach ( var (name, arguments) in declared )
		{
			var fallback = "";
			var settings = new List<(string, int)>();
			foreach ( var argument in arguments )
			{
				if ( argument.StartsWith( '"' ) ) fallback = argument.Trim( '"' );
				else settings.Add( (argument, 1) );
			}

			modes.Add( new ShaderMode { Name = name, Fallback = fallback, Settings = [.. settings] } );
		}

		return modes.Count > 0 ? modes : [new ShaderMode { Name = "Default", Fallback = "", Settings = [] }];
	}

	readonly System.Runtime.CompilerServices.ConditionalWeakTable<ShaderFile, System.Runtime.CompilerServices.StrongBox<PassModule>> embedded = new();

	/// <summary>
	/// Whether a shader an older engine compiled (<see cref="ShaderFile.Outdated"/>, a package's) draws from a module made
	/// from the source embedded in it (on), compiled here like any module; it draws the error shader when the module doesn't
	/// compile, or with this off (<c>-no-embedded-modules</c>, for comparisons).
	/// </summary>
	public bool FromEmbeddedSource { get; set; } = !Environment.GetCommandLineArgs().Any( a => a.Equals( "-no-embedded-modules", StringComparison.OrdinalIgnoreCase ) );

	/// <summary>
	/// Where modules made from shaders' embedded source are written, by name and contents, for the compiler to read and
	/// for looking at; <c>game/.source2/borealisembedded</c> unless set before the first.
	/// </summary>
	public string EmbeddedFolder { get; set; }

	/// <summary>
	/// Whether modules made from package shaders' embedded source compile with Slang's uniformity check (off: their author's
	/// compiler checked them, and an offline package compile checks them again). For measuring what the check costs at load
	/// (<c>borealislab -package-load</c>); set before the first compile.
	/// </summary>
	public bool CheckEmbeddedUniformity { get; set; }

	/// <summary>
	/// The module for an outdated shader's embedded source (<see cref="PassConverter.FromEmbedded"/>), made once per shader;
	/// a stand-in's (<see cref="StandInSource"/>) for one that embeds none or whose embedded source is damaged; null when it's
	/// of a kind modules don't draw (no pixel or compute stage). What the conversion found is told once (<see cref="Tell"/>)
	/// and kept (<see cref="ReportOf"/>).
	/// </summary>
	PassModule EmbeddedModule( ShaderFile shader )
	{
		if ( !FromEmbeddedSource ) return null;
		if ( embedded.TryGetValue( shader, out var known ) && known.Value is { } previous && Current( previous ) ) return previous;
		var folders = IncludeFolders();
		var (file, report) = Conversion( shader, StandIns, folders );
		Tell( report );
		fileReports.AddOrUpdate( shader, report );
		if ( report.Module is null ) return null;
		var module = MakeEmbedded( shader, file, report, folders );
		lock ( embedded )
		{
			if ( Current( module ) ) embedded.AddOrUpdate( shader, new( module ) );
		}
		return module;
	}

	/// <summary>
	/// What converting an outdated shader gives: the module's file name (as <see cref="EmbeddedModuleFile"/> names it; null
	/// without one) and the <see cref="ConversionReport"/> the device, the shader corpus and offline compiles share. Its code
	/// is the embedded source, or with <paramref name="standIns"/> a stand-in (<see cref="StandInSource"/>) when the file has
	/// none (an older compiler's) or the block is damaged (<see cref="ShaderFile.EmbeddedSourceProblem"/>: told apart from
	/// missing in <see cref="ConversionReport.SourceProblem"/>). Includes are resolved in <paramref name="includeFolders"/>.
	/// </summary>
	public static (string FileName, ConversionReport Report) Conversion( ShaderFile shader, bool standIns, IReadOnlyList<string> includeFolders )
	{
		var name = Path.GetFileName( shader.Name ?? "" );
		var embeddedSource = shader.EmbeddedSource;
		var source = embeddedSource ?? (standIns ? StandInSource( shader ) : null);
		var kind = embeddedSource is not null ? ConversionSource.Embedded : source is not null ? ConversionSource.StandIn : ConversionSource.None;
		var problem = shader.EmbeddedSourceProblem;
		if ( source is null )
			return (null, ConversionReport.Of( name, kind, null, includeFolders, problem, standIns ? "it has no embedded source, and no pixel stage for a stand-in" : "it has no embedded source" ));
		if ( PassConverter.RefuseEmbedded( source ) is { } refused ) return (null, ConversionReport.Of( name, kind, null, includeFolders, problem, refused ));

		var (file, text) = EmbeddedModuleFile( shader, source, includeFolders );
		return (file, ConversionReport.Of( name, kind, text, includeFolders, problem ));
	}

	readonly System.Runtime.CompilerServices.ConditionalWeakTable<PassModule, ConversionReport> reports = new();

	// Each file's own report: files with the same module text (two stand-ins) can differ in why their source wasn't used
	readonly System.Runtime.CompilerServices.ConditionalWeakTable<ShaderFile, ConversionReport> fileReports = new();

	/// <summary>
	/// What converting an outdated shader found (<see cref="Conversion"/>), as its module was made; null for a shader that
	/// isn't outdated, or with <see cref="FromEmbeddedSource"/> off.
	/// </summary>
	public ConversionReport ReportOf( ShaderFile shader )
	{
		if ( shader?.Outdated is null || !FromEmbeddedSource ) return null;
		EmbeddedModule( shader );
		if ( fileReports.TryGetValue( shader, out var report ) ) return report;
		return Conversion( shader, StandIns, IncludeFolders() ).Report;
	}

	/// <summary>
	/// A conversion's findings, each told once per shader: a damaged embedded source as an error (the package's file is
	/// broken, and draws a stand-in), the rest (notes, includes not found, why there's no module) as information.
	/// </summary>
	void Tell( ConversionReport report )
	{
		foreach ( var finding in report.Findings() )
		{
			bool first;
			lock ( reported ) first = reported.Add( $"{report.Shader}|{finding}" );
			if ( !first ) continue;
			if ( finding == report.SourceProblem ) Error?.Invoke( $"{report.Shader}: {finding}{(report.Source == ConversionSource.StandIn ? ", so it draws a stand-in" : "")}" );
			else Info?.Invoke( $"Borealis.Gpu: {report.Shader}: {finding}" );
		}
	}

	/// <summary>
	/// Whether an outdated shader with no embedded source draws with a stand-in (<see cref="StandInSource"/>) rather than the
	/// error shader; off with <c>-no-shader-standins</c>, for comparisons.
	/// </summary>
	public bool StandIns { get; set; } = !Environment.GetCommandLineArgs().Any( a => a.Equals( "-no-shader-standins", StringComparison.OrdinalIgnoreCase ) );

	/// <summary>
	/// What stands in for a compiled shader with no embedded source (<see cref="PassConverter.StandIn"/>), from what the file
	/// says of itself: a material shader (its vertex stage reads a normal, or it has features) with a material texture draws as
	/// a plain lit material coloured by it (<c>g_tColor</c>, else one named for colour, else its first); anything else with a
	/// pixel stage (post-processing, and effects with no texture: glows, particles) draws nothing, as does a decal's (named so:
	/// a projected decal drawn opaque would cover the scene with its box). Null for a shader with no pixel stage (compute only).
	/// </summary>
	public static IReadOnlyDictionary<string, string> StandInSource( ShaderFile shader )
	{
		if ( shader?[ShaderProgramType.Pixel] is not { } pixel ) return null;
		var inputs = shader[ShaderProgramType.Vertex]?.InputSignatures.SelectMany( s => s ) ?? [];
		var material = (shader.Features?.StaticCombos.Length ?? 0) > 0 || inputs.Any( e => (e.D3DSemantic ?? "").Contains( "NORMAL", StringComparison.OrdinalIgnoreCase ) || (e.Semantic ?? "").Contains( "Normal", StringComparison.OrdinalIgnoreCase ) );

		var textures = pixel.Variables.Where( v => v.Type == VariableType.Texture2D && v.Source == VariableSource.Material && v.Name.StartsWith( "g_t", StringComparison.Ordinal ) ).Select( v => v.Name ).Distinct().ToList();
		var color = textures.FirstOrDefault( t => t == "g_tColor" )
			?? textures.FirstOrDefault( t => System.Text.RegularExpressions.Regex.IsMatch( t, "color|colour|albedo|diffuse|base|main", System.Text.RegularExpressions.RegexOptions.IgnoreCase ) )
			?? textures.FirstOrDefault();
		// The file says nothing of a decal but its name: older engines' headers gave every material the scene's depth
		var decal = Path.GetFileName( shader.Name ?? "" ).Contains( "decal", StringComparison.OrdinalIgnoreCase );
		return PassConverter.StandIn( material && color is not null && !decal, color );
	}

	/// <summary>
	/// The module made from an outdated shader's embedded source, and the file name it's written as (<c>stem.hash.shader</c>,
	/// by its contents) in <see cref="EmbeddedFolder"/>: where the device compiles it, and where an offline compile of it
	/// (<see cref="CompileEmbeddedOfflineAsync"/>, <c>stem.hash.shader_c</c> beside it) is read from first.
	/// </summary>
	public static (string FileName, string Text) EmbeddedModuleFile( ShaderFile shader, IReadOnlyDictionary<string, string> source, IReadOnlyList<string> includeFolders = null )
	{
		// A package's file is name.hash.shader_c
		var stem = System.Text.RegularExpressions.Regex.Replace( Path.GetFileName( shader.Name ).Split( '.' )[0], "[^a-zA-Z0-9_]", "_" );
		var features = (shader.Features?.StaticCombos ?? []).Select( c => (c.Name, c.Min, c.Max) );
		var text = PassConverter.FromEmbedded( source, features, stem, Found( includeFolders ) );
		var hash = Convert.ToHexString( System.Security.Cryptography.SHA256.HashData( System.Text.Encoding.UTF8.GetBytes( text ) ), 0, 8 ).ToLowerInvariant();
		return ($"{stem}.{hash}.shader", text);
	}

	/// <summary>
	/// Compile a package's outdated shader (<paramref name="compiledFile"/>, its <c>.shader_c</c>) offline, as publishing or a
	/// build service would: the module made from its embedded source written into <paramref name="folder"/>, and its offline
	/// compile beside it (<see cref="SlangCompiler.CompileOfflineAsync"/>: every stage, every combination its rules allow). Put
	/// in a device's <see cref="EmbeddedFolder"/>, its draws read their stages from it and nothing compiles at run time, while
	/// the converter, the compiler and the engine's shaders are the ones it was made with: otherwise it's stale and the
	/// device compiles as before. Null (with why, to <paramref name="log"/>) for a file that isn't outdated or has no module.
	/// </summary>
	public static async Task<OfflineResult?> CompileEmbeddedOfflineAsync( string compiledFile, string folder, SlangCompiler compiler, Action<string> log = null )
	{
		ShaderFile shader;
		try
		{
			shader = ShaderFile.LoadOutdated( compiledFile );
		}
		catch ( Exception e ) when ( e is InvalidDataException or IOException or EndOfStreamException )
		{
			log?.Invoke( $"{Path.GetFileName( compiledFile )}: unreadable, {e.Message}" );
			return null;
		}

		if ( shader.Outdated is null || shader.EmbeddedSource is not { } source || PassConverter.RefuseEmbedded( source ) is { } refused )
		{
			log?.Invoke( $"{Path.GetFileName( compiledFile )}: no module to compile{(shader.Outdated is null ? " (not outdated)" : "")}" );
			return null;
		}

		// The content's headers as the device resolves them (IncludeFolders), so the module is named as the device names it
		var (name, text) = EmbeddedModuleFile( shader, source, [.. SlangCompiler.ContentFolders( SlangCompiler.ContentRoots )] );
		Directory.CreateDirectory( folder );
		var path = Path.Combine( folder, name );
		if ( !File.Exists( path ) ) File.WriteAllText( path, text );
		// Every vertex stage also as a device without vertex wave operations asks for it (NoVertexWaves), so either reads it
		return await compiler.CompileOfflineAsync( path, null, log, [NoVertexWaves] ).ConfigureAwait( false );
	}

	/// <summary>Whether an include is in one of <paramref name="folders"/>; null (nothing is) without any.</summary>
	internal static Func<string, bool> Found( IReadOnlyList<string> folders ) =>
		folders is not { Count: > 0 } ? null : include => folders.Any( f => File.Exists( Path.Combine( f, include ) ) );

	/// <summary>
	/// Where the includes of a module made here are read from: the core shaders, then the content's (a package's or library's
	/// headers, <see cref="SlangCompiler.ContentFolders"/>), as the compiler finds them.
	/// </summary>
	internal IReadOnlyList<string> IncludeFolders()
	{
		// The compiler sets the content roots from the device's content when nothing else has
		Compiler();
		return [Path.Combine( Core, "shaders" ), .. SlangCompiler.ContentFolders( SlangCompiler.ContentRoots )];
	}

	PassModule MakeEmbedded( ShaderFile shader, string name, ConversionReport report, IReadOnlyList<string> folders )
	{
		var text = report.Module;
		var folderPath = EmbeddedFolder ?? Path.Combine( Path.GetDirectoryName( Core ), ".source2", "borealisembedded" );
		var path = Path.Combine( folderPath, name );
		var read = Reading( path );

		try
		{
			Directory.CreateDirectory( folderPath );
			if ( !File.Exists( path ) ) File.WriteAllText( path, text );
		}
		catch ( IOException )
		{
			// Another process is writing the same module
		}
		catch ( UnauthorizedAccessException )
		{
		}

		lock ( embeddedPaths )
		{
			embeddedPaths.Add( Path.GetFullPath( path ) );
			if ( embeddedModules.TryGetValue( path, out var weak ) && weak.TryGetTarget( out var known ) && known.Text == text && Current( known ) ) return known;
		}

		var module = Kept( PassModule.FromText( path, text, folders ) );
		moduleReads.Add( module, read );
		IdentityOf( module ).Read = read;
		Track( read, module.DeclarationSources );
		reports.AddOrUpdate( module, report );
		lock ( embeddedPaths )
		{
			if ( !read.Current ) return module;
			if ( embeddedModules.TryGetValue( path, out var weak ) && weak.TryGetTarget( out var known ) && known.Text == text && Current( known ) ) return known;
			embeddedModules[path] = new( module );
		}
		return module;
	}

	readonly HashSet<string> embeddedPaths = new( StringComparer.OrdinalIgnoreCase );

	// The modules made from embedded source by file (name and contents): a package's mount and its draws read the same
	// .shader_c into two ShaderFiles, which share one module and so one parse
	readonly Dictionary<string, WeakReference<PassModule>> embeddedModules = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// What converting an older shader left out or stubbed (<see cref="PassConverter.Notes"/>: a dropped geometry stage), said
	/// once per shader and note.
	/// </summary>
	void ReportNotes( string name, string module )
	{
		foreach ( var note in PassConverter.Notes( module ) )
		{
			bool first;
			lock ( reported ) first = reported.Add( $"{name}|{note}" );
			if ( first ) Info?.Invoke( $"Borealis.Gpu: {name}: {note}" );
		}
	}

	/// <summary>Whether the module at <paramref name="path"/> was made from a shader's embedded source (<see cref="MakeEmbedded"/>).</summary>
	bool IsEmbedded( string path )
	{
		lock ( embeddedPaths ) return embeddedPaths.Contains( Path.GetFullPath( path ) );
	}

	/// <summary>
	/// A module made here, keeping what's read from its preprocessed lines beside the compiled stages
	/// (<see cref="PassModule.DerivedCacheFolder"/>).
	/// </summary>
	PassModule Kept( PassModule module )
	{
		if ( KeepDerivedReads ) module.DerivedCacheFolder = DerivedFolder;
		return module;
	}

	/// <summary>Where modules made here keep what's read from their preprocessed lines (<see cref="PassModule.DerivedCacheFolder"/>).</summary>
	string DerivedFolder => Path.Combine( CacheFolder ?? Path.Combine( Path.GetDirectoryName( Core ), ".source2", "borealispasses" ), "derived" );

	/// <summary>Whether modules keep their reads between runs; off with <c>-no-derived-reads</c>, for comparisons.</summary>
	public static bool KeepDerivedReads { get; set; } = !Environment.GetCommandLineArgs().Any( a => a.Equals( "-no-derived-reads", StringComparison.OrdinalIgnoreCase ) );

	/// <inheritdoc/>
	public bool Has( ShaderFile shader ) => !Skipped( shader ) && ModuleOf( shader ) is not null;

	/// <inheritdoc/>
	/// <remarks>
	/// A module made from a package shader's embedded source that includes the engine's model vertex and pixel shading
	/// (<c>common/vertex.hlsl</c> and <c>common/pixel.hlsl</c>): Rust Legacy's lit, animal, bark, leaves, rocks and grass, not
	/// its terrain (its own vertex input), sky or post-processing.
	/// </remarks>
	public bool CoveredByStandardSurface( ShaderFile shader )
	{
		if ( shader.Outdated is null || ModuleOf( shader ) is not { } module ) return false;
		return standsIn.GetValue( module, static m => m.Text.Contains( "\"common/vertex.hlsl\"", StringComparison.Ordinal ) && m.Text.Contains( "\"common/pixel.hlsl\"", StringComparison.Ordinal ) ? m : null ) is not null;
	}

	readonly System.Runtime.CompilerServices.ConditionalWeakTable<PassModule, PassModule> standsIn = new();

	/// <summary>
	/// Shaders drawn from their <c>.shader_c</c> although they have a module, by file name without extension, for finding
	/// which module a difference comes from: <c>-no-slang-pass a,b</c> on the command line, or set here.
	/// </summary>
	public HashSet<string> Skip { get; } = new( (Environment.GetCommandLineArgs().SkipWhile( a => !a.Equals( "-no-slang-pass", StringComparison.OrdinalIgnoreCase ) ).Skip( 1 ).FirstOrDefault() ?? "")
		.Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ), StringComparer.OrdinalIgnoreCase );

	readonly HashSet<string> used = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>The modules variants were asked of so far, by file name.</summary>
	public IReadOnlyCollection<string> Used
	{
		get
		{
			lock ( used ) return [.. used];
		}
	}

	/// <summary>Print a line the first time each module draws (<c>-log-slang-passes</c>), to see which a run used.</summary>
	public static bool LogUse { get; set; } = Environment.GetCommandLineArgs().Any( a => a.Equals( "-log-slang-passes", StringComparison.OrdinalIgnoreCase ) );

	bool Skipped( ShaderFile shader ) => Skip.Count > 0 && Skip.Contains( Path.GetFileName( shader.Name ).Split( '.' )[0] );

	/// <summary>
	/// Whether a module's description has a program for the stage: one its combos' extremes find, or one only some values
	/// have where the module isn't of the other kind (a compute stage beside found vertex or pixel ones, or the reverse, is a
	/// definition in an include, not what the module is).
	/// </summary>
	static bool Describes( PassModule module, StageKind kind )
	{
		if ( module.Found( kind ) ) return true;
		if ( !module.Has( kind ) ) return false;
		return kind == StageKind.Compute ? !module.Found( StageKind.Vertex ) && !module.Found( StageKind.Pixel ) : !module.Found( StageKind.Compute );
	}

	/// <inheritdoc/>
	public ModuleProgram Compile( ShaderFile shader, ShaderMode mode, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos, Func<string, int?> attributes ) =>
		Compile( shader, mode, features, dynamicCombos, attributes, gpuDriven: false );

	ModuleProgram Compile( ShaderFile shader, ShaderMode mode, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos, Func<string, int?> attributes, bool gpuDriven )
	{
		var module = ModuleOf( shader );
		if ( module is null ) return null;

		var featureValues = FeatureValues( module, shader, features );
		var settings = Settings( mode );

		// Its GPU-driven form needs one for the vertex stage; compute and mesh pipelines have none. A compute or mesh entry only
		// some values have counts where these values have it
		bool HasFor( StageKind kind ) => module.Found( kind ) || (module.Has( kind ) && module.Has( kind, StageValues( module, kind, settings, featureValues, dynamicCombos ) ));
		if ( gpuDriven && (!module.HasGpuDriven( StageKind.Vertex ) || HasFor( StageKind.Compute ) || HasFor( StageKind.Mesh )) ) return null;

		// The GPU-driven form sets its define; a classic variant never does
		var asked = dynamicCombos;
		if ( module.HasGpuDriven( StageKind.Vertex ) || module.HasGpuDriven( StageKind.Pixel ) )
			dynamicCombos = name => name == PassModule.GpuDrivenCombo ? (gpuDriven ? 1 : 0) : asked?.Invoke( name );
		lock ( used )
		{
			if ( used.Add( Path.GetFileNameWithoutExtension( module.Path ) ) && LogUse ) Console.WriteLine( $"Borealis.Gpu: {Path.GetFileName( module.Path )} draws {Path.GetFileName( shader.Name )}" );
		}

		var waiting = false;
		var samplerKey = "";
		(Dictionary<string, int> Values, bool Entry) Prepare( StageKind kind )
		{
			if ( !module.MayHave( kind ) ) return default;
			// A GPU-driven form where the stage's condition doesn't hold for the values asked (a skinned draw's) is none at all,
			// even where other rules would take those values back
			if ( gpuDriven && module.HasGpuDriven( kind ) && !module.GpuDrivenAllows( kind, AskedValues( module, kind, settings, featureValues, dynamicCombos ) ) ) throw new NoGpuDrivenForm();
			var values = StageValues( module, kind, settings, featureValues, dynamicCombos );
			if ( gpuDriven && module.HasGpuDriven( kind ) && !module.Allows( kind, values ) ) throw new NoGpuDrivenForm();

			// No entry point with these values (a depth pass without a pixel shader): a stage with no code, for the render states
			if ( !module.Has( kind, values ) ) return (values, false);

			// A device without wave operations in vertex shaders (Lavapipe) rejects vertex modules that use them: modules
			// leave them out where this is set
			if ( kind == StageKind.Vertex && !VertexWaves && module.BindingNames().Contains( NoVertexWaves ) ) values[NoVertexWaves] = 1;
			waiting |= Start( module, kind, values ) is { IsCompleted: false };
			return (values, true);
		}

		ModuleStage Stage( StageKind kind, (Dictionary<string, int> Values, bool Entry) ready )
		{
			if ( ready.Values is null ) return null;
			if ( !ready.Entry ) return kind == StageKind.Pixel ? new ModuleStage { Type = ShaderProgramType.Pixel, Name = $"{Path.GetFileName( module.Path )} pixel (none)" } : null;
			var stage = Compiled( shader, module, kind, ready.Values, attributes, featureValues, out var featureKey );
			if ( featureKey is not null ) samplerKey += $"{kind}:{featureKey}|";
			return stage;
		}

		try
		{
			// Every stage it needs compiles at once, on the compile threads; then each is waited for in turn, or, in the
			// background, none is: the shader's programs draw until they're done. Drawn unseen, nothing draws meanwhile
			var vertexRequest = Prepare( StageKind.Vertex );
			var pixelRequest = Prepare( StageKind.Pixel );
			var computeRequest = Prepare( StageKind.Compute );
			var taskRequest = Prepare( StageKind.Task );
			var meshRequest = Prepare( StageKind.Mesh );
			if ( waiting && !Borealis( module ) && (System.Threading.Volatile.Read( ref unseen ) > 0 || (CompileInBackground && !shader.ModuleOnly)) )
			{
				System.Threading.Interlocked.Increment( ref pendingAsks );
				return ModuleProgram.Pending;
			}
			var vertex = Stage( StageKind.Vertex, vertexRequest );
			if ( vertex?.Spirv is not null && module.Expansion( vertexRequest.Values ) is { } expansion )
				vertex = Copy( vertex, expansion: PrimitiveExpansion.Parse( expansion.From, expansion.Vertices, expansion.Topology ) );
			var pixel = Stage( StageKind.Pixel, pixelRequest );
			var compute = Stage( StageKind.Compute, computeRequest );
			var task = Stage( StageKind.Task, taskRequest );
			var mesh = Stage( StageKind.Mesh, meshRequest );
			if ( pixel is not null )
			{
				var all = new Dictionary<string, int>( pixelRequest.Values );
				foreach ( var (name, value) in featureValues ) all[name] = value;
				pixel = WithRenderStates( pixel, module.RenderStates( all ) );
			}

			if ( !Current( module ) ) return ModuleProgram.Pending;

			return new ModuleProgram
			{
				Vertex = vertex,
				Pixel = pixel,
				Compute = compute,
				Task = task,
				Mesh = mesh,
				Generation = IdentityOf( module ),
				Key = $"{IdentityOf( module ).Id}|{(gpuDriven ? "gpudriven|" : "")}{vertex?.Name}|{pixel?.Name}|{compute?.Name}|{task?.Name}|{mesh?.Name}|{Key( pixel?.RenderStates )}|{Key( vertex )}{Key( pixel )}{Key( compute )}{Key( task )}{Key( mesh )}{samplerKey}",
			};
		}
		catch ( NoGpuDrivenForm )
		{
			return null;
		}
		catch ( ShaderCompileException e )
		{
			bool first;
			lock ( reported ) first = reported.Add( $"{module.Path}|{e.Errors}" );
			if ( first ) Error?.Invoke( $"{Path.GetFileName( module.Path )} doesn't compile, so {Path.GetFileName( shader.Name )} {(shader.Outdated is null ? "draws from its compiled programs" : "draws the error shader")}: {e.Errors}" );
			return null;
		}
	}

	/// <summary>Thrown out of a stage's lookup when its GPU-driven form's condition doesn't hold for the values asked.</summary>
	sealed class NoGpuDrivenForm : Exception;

	/// <inheritdoc/>
	public IReadOnlyList<(int State, ShaderVariable Variable)> PixelRenderStates( ShaderFile shader, ShaderMode mode, ReadOnlySpan<int> features )
	{
		var module = ModuleOf( shader );
		if ( module is null ) return null;
		if ( !module.MayHave( StageKind.Pixel ) ) return [];

		var featureValues = FeatureValues( module, shader, features );
		var values = StageValues( module, StageKind.Pixel, Settings( mode ), featureValues, null );
		foreach ( var (name, value) in featureValues ) values[name] = value;
		return Literals( module.RenderStates( values ) );
	}

	/// <summary>A module's features by name, for static combos that follow them and render states that read them.</summary>
	static Dictionary<string, int> FeatureValues( PassModule module, ShaderFile shader, ReadOnlySpan<int> features )
	{
		var values = new Dictionary<string, int>( StringComparer.Ordinal );
		foreach ( var feature in module.Features )
		{
			var index = shader.FeatureIndex( feature.Name );
			values[feature.Name] = index >= 0 && index < features.Length ? features[index] : feature.Min;
		}

		return values;
	}

	/// <summary>The combo values a mode sets (<c>S_MODE_*</c>).</summary>
	static Dictionary<string, int> Settings( ShaderMode mode )
	{
		var settings = new Dictionary<string, int>( StringComparer.Ordinal );
		foreach ( var (combo, value) in mode.Settings ?? [] ) settings[combo] = value;
		return settings;
	}

	/// <summary>A stage's combo values: the mode's settings, static combos from features, dynamic ones as asked.</summary>
	static Dictionary<string, int> StageValues( PassModule module, StageKind kind, Dictionary<string, int> settings, Dictionary<string, int> featureValues, Func<string, int?> dynamicCombos )
	{
		var values = AskedValues( module, kind, settings, featureValues, dynamicCombos );

		// Static combos the rules forbid together (tools_wireframe's Allow1( S_MODE_DEPTH, S_TRANSLUCENT ) in Depth mode) weren't
		// compiled by vfx: the features' combos go back to their first values, the last first, until the rules allow them, as
		// a compiled program's lookup takes the features back (ShaderLibrary.Allowed). A translucent material's depth pass is
		// then an opaque one, which writes depth
		if ( !module.AllowsStatic( kind, values ) )
		{
			var combos = module.Combos( kind );
			for ( int i = combos.Count - 1; i >= 0 && !module.AllowsStatic( kind, values ); i-- )
			{
				var combo = combos[i];
				if ( combo.Static && combo.Feature is not null && !settings.ContainsKey( combo.Name ) ) values[combo.Name] = combo.Min;
			}
		}

		// Combo values the rules forbid weren't compiled by vfx: those draw the first dynamic combo, as a compiled program's lookup does.
		// The GPU-driven form's define stays: whether it's allowed is its own rule's, checked by the caller
		if ( !module.Allows( kind, values ) )
		{
			foreach ( var combo in module.Combos( kind ) )
			{
				if ( !combo.Static && !settings.ContainsKey( combo.Name ) && combo.Name != PassModule.GpuDrivenCombo ) values[combo.Name] = combo.Min;
			}
		}

		return values;
	}

	/// <summary>A stage's combo values as asked, before its rules: the mode's settings, static combos from features, dynamic ones.</summary>
	static Dictionary<string, int> AskedValues( PassModule module, StageKind kind, Dictionary<string, int> settings, Dictionary<string, int> featureValues, Func<string, int?> dynamicCombos )
	{
		var values = new Dictionary<string, int>( settings, StringComparer.Ordinal );
		foreach ( var combo in module.Combos( kind ) )
		{
			int value;
			if ( settings.TryGetValue( combo.Name, out var set ) ) value = set;
			else if ( combo.Static ) value = combo.Feature is not null && featureValues.TryGetValue( combo.Feature, out var f ) ? f : combo.Min;
			else value = dynamicCombos?.Invoke( combo.Name ) ?? combo.Min;
			values[combo.Name] = Math.Clamp( value, combo.Min, combo.Max );
		}

		return values;
	}

	static string Key( IReadOnlyList<(int State, ShaderVariable Variable)> states ) => states is null ? "" : string.Join( ',', states.Select( s => $"{s.State}={s.Variable.FloatDefault[0]}" ) );

	static string Key( ModuleStage stage ) => stage is null ? "|" : string.Join( ',', stage.Constants.Select( c => $"{c.Id}={c.Value}" ) ) + "|";

	/// <summary>
	/// Borealis's own passes (<c>borealis_*</c>: GPU-driven culling, ids, shadow tiles): waited for even in the background,
	/// since the draws that follow read exactly what they write, and their compiled programs may be older than the module.
	/// </summary>
	static bool Borealis( PassModule module ) => Path.GetFileName( module.Path ).StartsWith( "borealis_", StringComparison.OrdinalIgnoreCase );

	static string StageKey( PassModule module, StageKind kind, Dictionary<string, int> values )
	{
		// Runtime identity is local to this read of the source and its includes, not the text of its root alone.
		var identity = IdentityOf( module );
		var valuesKey = module.KeyOf( values );
		return identity.Keys.TryGetValue( (kind, valuesKey), out var key ) ? key : identity.Keys.GetOrAdd( (kind, valuesKey), $"{identity.Id}|{kind}|{valuesKey}" );
	}

	sealed class ModuleIdentity : IShaderModuleGeneration
	{
		public readonly long Id = System.Threading.Interlocked.Increment( ref nextModuleId );
		internal ModuleRead Read;
		public bool IsCurrent => Read?.Current != false;
		public readonly System.Collections.Concurrent.ConcurrentDictionary<(StageKind, string), string> Keys = new();
		public readonly Dictionary<string, (ModuleStage Stage, IReadOnlyList<SpecializationSlot> Slots, (int Resource, Annotations Annotations)[] FeatureSamplers)> Stages = new( StringComparer.Ordinal );
		public readonly Dictionary<string, (ShaderCompileException Error, long Generation)> Failed = new( StringComparer.Ordinal );
		public readonly Dictionary<string, (Task<CompiledPassStage> Task, long Generation)> Running = new( StringComparer.Ordinal );
	}

	static long nextModuleId;
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PassModule, ModuleIdentity> stageKeys = new();
	static ModuleIdentity IdentityOf( PassModule module ) => stageKeys.GetValue( module, static _ => new() );

	/// <summary>
	/// Start compiling a stage on the compile threads unless it's compiled, failed or compiling; its task. A draw's ask
	/// (<paramref name="asked"/>) is kept for the next run's <see cref="Prewarm"/>, and moves the stage ahead of every
	/// background compile (<paramref name="priority"/>: a mount's or a prewarm's) when one is already queued for it.
	/// </summary>
	internal Task<CompiledPassStage> Start( PassModule module, StageKind kind, Dictionary<string, int> values, bool asked = true, CompilePriority priority = null, bool forMount = false )
	{
		var identity = IdentityOf( module );
		var key = StageKey( module, kind, values );
		if ( asked ) Remember( key, module, kind, values );
		var generation = FilesGeneration;
		lock ( stageGate )
		{
			if ( identity.Stages.ContainsKey( key ) || Failure( identity, key ) is not null ) return null;
			if ( identity.Running.TryGetValue( key, out var known ) )
			{
				if ( !(known.Task.IsFaulted && known.Generation != generation) )
				{
					if ( asked && priorities.TryGetValue( known.Task, out var queued ) ) queued.Urgent = true;
					return known.Task;
				}
				identity.Running.Remove( key );
			}
		}

		// The stage's entry is reserved before its compile starts (that can read the cache from disk, so not under the lock):
		// whoever asks meanwhile, a mount or a draw, gets the same task, and one compile runs
		var reserved = new TaskCompletionSource<CompiledPassStage>( TaskCreationOptions.RunContinuationsAsynchronously );
		lock ( stageGate )
		{
			if ( identity.Stages.ContainsKey( key ) || Failure( identity, key ) is not null ) return null;
			if ( identity.Running.TryGetValue( key, out var raced ) && !(raced.Task.IsFaulted && raced.Generation != generation) )
			{
				if ( asked && priorities.TryGetValue( raced.Task, out var queued ) ) queued.Urgent = true;
				return raced.Task;
			}

			identity.Running[key] = (reserved.Task, generation);
			inFlight.Add( reserved.Task );
			if ( priority is not null ) priorities.AddOrUpdate( reserved.Task, priority );

			// Marked a mount's with the reservation, so a load counting Compiling never sees it unmarked
			if ( forMount && priority is { Urgent: false } ) mountOnly.AddOrUpdate( reserved.Task, priority );
		}

		System.Threading.Interlocked.Increment( ref compilesStarted );
		try
		{
			void Forward( Task<CompiledPassStage> t, TaskCompletionSource<CompiledPassStage> to )
			{
				if ( t.IsFaulted ) to.TrySetException( t.Exception.InnerExceptions );
				else if ( t.IsCanceled ) to.TrySetCanceled();
				else
				{
					if ( moduleReads.TryGetValue( module, out var read ) ) Track( read, t.Result.Dependencies );
					to.TrySetResult( t.Result );
				}
				lock ( stageGate ) inFlight.Remove( to.Task );
			}

			// A cache hit comes back finished: the reservation is finished at once, so the draw asking now has it
			var compile = Compiler().CompilePassAsync( module, kind, values, priority );
			if ( compile.IsCompleted ) Forward( compile, reserved );
			else compile.ContinueWith( t => Forward( t, reserved ), TaskScheduler.Default );
		}
		catch ( Exception e )
		{
			reserved.TrySetException( e );
			lock ( stageGate ) inFlight.Remove( reserved.Task );
		}

		return reserved.Task;
	}

	int compilesStarted;

	/// <summary>Stage compiles started here (<see cref="Start"/>), for tests.</summary>
	internal int CompilesStarted => System.Threading.Volatile.Read( ref compilesStarted );

	/// <summary>
	/// <see cref="Start"/> for a mount: at background priority, and not counted in <see cref="Compiling"/> until a draw asks
	/// for it, so stages no draw needs don't hold a load's screen.
	/// </summary>
	internal Task<CompiledPassStage> StartForMount( PassModule module, StageKind kind, Dictionary<string, int> values )
	{
		return Start( module, kind, values, asked: false, priority: CompilePriority.Background(), forMount: true );
	}

	// Mount compiles no draw has asked for yet (their priority still background)
	readonly System.Runtime.CompilerServices.ConditionalWeakTable<Task<CompiledPassStage>, CompilePriority> mountOnly = new();

	// A background compile's priority, by its task, for a draw that comes to want it to raise
	readonly System.Runtime.CompilerServices.ConditionalWeakTable<Task<CompiledPassStage>, CompilePriority> priorities = new();

	ModuleStage Compiled( ShaderFile shader, PassModule module, StageKind kind, Dictionary<string, int> values, Func<string, int?> attributes, Dictionary<string, int> featureValues, out string featureKey )
	{
		featureKey = null;
		var identity = IdentityOf( module );
		var key = StageKey( module, kind, values );
		var generation = FilesGeneration;
		(ModuleStage Stage, IReadOnlyList<SpecializationSlot> Slots, (int Resource, Annotations Annotations)[] FeatureSamplers) entry;
		ShaderCompileException failure;
		lock ( stageGate )
		{
			identity.Stages.TryGetValue( key, out entry );
			failure = Failure( identity, key );
		}

		// Not compiled again each time it's asked for: a changed module is another key, and a shader file written is a retry
		if ( failure is not null ) throw failure;
		if ( entry.Stage is null )
		{
			var task = Start( module, kind, values );
			CompiledPassStage compiled = null;
			try
			{
				if ( task is not null )
				{
					var waitStart = System.Diagnostics.Stopwatch.GetTimestamp();
					using ( Zones.PassCompile.Start() ) compiled = task.GetAwaiter().GetResult();
					var waited = System.Diagnostics.Stopwatch.GetElapsedTime( waitStart ).TotalMilliseconds;
					if ( waited > SlowWaitMs ) Info?.Invoke( $"Borealis.Gpu: {System.Threading.Thread.CurrentThread.Name ?? "a thread"} waited {waited:F1} ms for {Path.GetFileName( module.Path )} {kind} {string.Join( ' ', values.OrderBy( v => v.Key, StringComparer.Ordinal ).Select( v => $"{v.Key}={v.Value}" ) )} to compile, drawing {Path.GetFileName( shader.Name )}" );
				}
			}
			catch ( ShaderCompileException e )
			{
				lock ( stageGate )
				{
					if ( identity.Running.TryGetValue( key, out var running ) && ReferenceEquals( running.Task, task ) )
					{
						identity.Failed[key] = (e, generation);
						identity.Running.Remove( key );
					}
				}

				throw;
			}

			lock ( stageGate )
			{
				if ( identity.Running.TryGetValue( key, out var running ) && ReferenceEquals( running.Task, task ) ) identity.Running.Remove( key );
				if ( compiled is null )
				{
					// Another caller recorded it meanwhile
					if ( Failure( identity, key ) is { } recorded ) throw recorded;
					entry = identity.Stages[key];
				}
				else if ( identity.Stages.TryGetValue( key, out var made ) )
				{
					entry = made;
				}
				else
				{
					var described = Describe( shader, kind, compiled, key, values.GetValueOrDefault( PassModule.GpuDrivenCombo ) == 1, values, out var featureSamplers );
					entry = (described, compiled.Stage.Specializations, featureSamplers);
					identity.Stages[key] = entry;
					StagesCompiled++;
				}
			}
		}

		// Samplers a material's features choose (Material.CommonInputs.hlsl's TextureFiltering) are the material's
		var stage = entry.Stage;
		if ( entry.FeatureSamplers.Length > 0 ) stage = WithFeatureSamplers( entry.Stage, entry.FeatureSamplers, values, featureValues, out featureKey );

		// Specialization constants (SpecializedConstant() globals) take their attributes' values, as for compiled programs
		if ( entry.Slots.Count == 0 || attributes is null ) return stage;
		var constants = entry.Slots.Select( s => attributes( s.Attribute ) is int value
			? new SpecializationConstant( (uint)s.Id, (uint)value )
			: new SpecializationConstant( (uint)s.Id, (uint)(int)(s.Annotations?.Default is { Length: > 0 } d ? d[0] : 0) ) ).ToArray();
		return Copy( stage, constants: constants );
	}

	/// <summary>
	/// A stage with samplers from conditional annotations: materials selecting the same samplers share its resource list.
	/// </summary>
	ModuleStage WithFeatureSamplers( ModuleStage stage, (int Resource, Annotations Annotations)[] samplers, Dictionary<string, int> values, Dictionary<string, int> featureValues, out string featureKey )
	{
		int? Value( string name ) => values.TryGetValue( name, out var combo ) ? combo : featureValues.TryGetValue( name, out var feature ) ? feature : null;
		Span<SamplerInfo> choices = samplers.Length <= 32 ? stackalloc SamplerInfo[samplers.Length] : new SamplerInfo[samplers.Length];
		for ( int i = 0; i < choices.Length; i++ ) choices[i] = BackendContext.SurfaceSampler( samplers[i].Annotations, Value );

		var variants = featured.GetValue( stage, static _ => new() );
		lock ( variants )
		{
			foreach ( var known in variants )
			{
				if ( !choices.SequenceEqual( known.Samplers ) ) continue;
				featureKey = known.Key;
				return known.Stage;
			}

			var resources = stage.Resources.ToArray();
			for ( int i = 0; i < choices.Length; i++ )
			{
				var index = samplers[i].Resource;
				resources[index] = resources[index] with { Sampler = choices[i] };
			}
			var made = Copy( stage, resources: resources );
			featureKey = variants.Count.ToString( System.Globalization.CultureInfo.InvariantCulture );
			variants.Add( new( choices.ToArray(), made, featureKey ) );
			return made;
		}
	}

	static ModuleStage WithRenderStates( ModuleStage stage, IReadOnlyList<(string State, string Value)> states ) => Copy( stage, renderStates: Literals( states ) );

	/// <summary>A module's render states as the literal variables a stage carries.</summary>
	static List<(int State, ShaderVariable Variable)> Literals( IReadOnlyList<(string State, string Value)> states )
	{
		var literals = new List<(int, ShaderVariable)>();
		foreach ( var (state, value) in states )
		{
			if ( RenderStateNames.TryParse( state, value, out var id, out var variable ) ) literals.Add( (id, variable) );
		}

		return literals;
	}

	static ModuleStage Copy( ModuleStage stage, SpecializationConstant[] constants = null, IReadOnlyList<(int, ShaderVariable)> renderStates = null, PrimitiveExpansion? expansion = null, IReadOnlyList<ModuleResource> resources = null ) => new()
	{
		Expansion = expansion ?? stage.Expansion,
		Type = stage.Type,
		Name = stage.Name,
		Spirv = stage.Spirv,
		AttributeMap = stage.AttributeMap,
		ThreadGroupSize = stage.ThreadGroupSize,
		Constants = constants ?? stage.Constants,
		Resources = resources ?? stage.Resources,
		Globals = stage.Globals,
		GlobalMembers = stage.GlobalMembers,
		ConstantBuffers = stage.ConstantBuffers,
		RenderStates = renderStates ?? stage.RenderStates,
		GpuDriven = stage.GpuDriven,
	};

	/// <summary>A compiled stage as a shader file's tables would say it: each binding's variable, the <c>$Globals</c> members' sources.</summary>
	static ModuleStage Describe( ShaderFile shader, StageKind kind, CompiledPassStage compiled, string key, bool gpuDriven, Dictionary<string, int> values, out (int Resource, Annotations Annotations)[] featureSamplers )
	{
		var stage = compiled.Stage;
		var resources = new List<ModuleResource>();
		var chosen = new List<(int, Annotations)>();
		int? Value( string name ) => values.TryGetValue( name, out var value ) ? value : null;
		var buffers = new List<ConstantBufferLayout>();
		(int, int, int) globals = (-1, -1, 0);
		foreach ( var b in stage.Bindings )
		{
			if ( b.Set >= ShaderAbi.BindlessSet ) continue;
			switch ( b.Kind )
			{
				case BindingKind.Globals:
					globals = (b.Set, b.Binding, stage.Globals?.Size ?? 0);
					continue;
				case BindingKind.Sampler:
					// One whose annotations are conditional is made again with each material's features
					if ( Conditional( b.Annotations ) ) chosen.Add( (resources.Count, b.Annotations) );
					resources.Add( new ModuleResource( b.Set, b.Binding, Variable( b, VariableType.SamplerState, RegisterType.SamplerState ), BackendContext.SurfaceSampler( b.Annotations, Value ) ) );
					continue;
				case BindingKind.ConstantBuffer:
					buffers.Add( new ConstantBufferLayout { Name = b.Name, Size = b.Size, Members = [] } );
					resources.Add( new ModuleResource( b.Set, b.Binding, Variable( b, VariableType.ConstantBuffer, RegisterType.ConstantBuffer ) ) );
					continue;
				case BindingKind.Buffer:
				case BindingKind.MaterialRecords:
					// An append buffer's counter (X.counter, SlangCompiler.AppendBuffers) names no variable but its buffer's
					if ( b.Variable.EndsWith( CounterSuffix, StringComparison.Ordinal ) )
					{
						resources.Add( new ModuleResource( b.Set, b.Binding, null, CounterOf: b.Variable[..^CounterSuffix.Length] ) );
						continue;
					}

					resources.Add( new ModuleResource( b.Set, b.Binding, b.Variable.Length == 0 ? null : Variable( b, b.BufferType switch
					{
						BufferBindingKind.ByteAddress => VariableType.ByteAddressBuffer,
						BufferBindingKind.Structured => VariableType.StructuredBuffer,
						_ => VariableType.Undefined,
					}, RegisterType.Uav ) ) );
					continue;
				case BindingKind.StorageTexture:
					resources.Add( new ModuleResource( b.Set, b.Binding, Variable( b, VariableType.RWTexture2D, RegisterType.Uav ) ) );
					continue;
				default:
					resources.Add( new ModuleResource( b.Set, b.Binding, Variable( b, b.Shape switch
					{
						TextureShape.Cube => VariableType.TextureCube,
						TextureShape.CubeArray => VariableType.TextureCubeArray,
						TextureShape.Texture3D => VariableType.Texture3D,
						TextureShape.Texture2DArray => VariableType.Texture2DArray,
						_ => VariableType.Texture2D,
					}, RegisterType.Texture ) ) );
					continue;
			}
		}

		var members = new List<(ShaderVariable, int)>();
		foreach ( var member in stage.Globals?.Members ?? [] )
		{
			var a = member.Annotations;
			var source = a?.Attribute is not null ? VariableSource.Attribute : VariableSource.Material;
			var sourceIndex = -1;
			switch ( a?.Source?.Trim() )
			{
				case "Viewport": source = VariableSource.Viewport; break;
				case "InvViewportSize": source = VariableSource.InvViewportSize; break;
				case "TextureDim": source = VariableSource.TextureDimensions; break;
				case "InvTextureDim": source = VariableSource.InvTextureDimensions; break;
				case "TextureDimLog2": source = VariableSource.TextureDimensionsLog2; break;
				case "ShadingComplexity": source = VariableSource.ShadingComplexity; break;
				case "ShaderIdColor" or "ShaderIDColor": source = VariableSource.ShaderIdColor; break;
			}

			// A texture-derived value names its texture by the texture's index in the stage's variables (its named resources first)
			if ( a?.SourceArg is { } argument )
				sourceIndex = resources.Where( r => r.Variable is not null ).ToList().FindIndex( r => r.Variable.Name == argument.Trim() );

			var defaults = a?.Default ?? [];
			members.Add( (new ShaderVariable
			{
				Name = member.Name,
				Attribute = a?.Attribute ?? "",
				Source = source,
				SourceIndex = sourceIndex,
				Type = Type( member ),
				Register = member.Kind == ScalarKind.Float ? RegisterType.Float4 : member.Kind == ScalarKind.Bool ? RegisterType.Bool : RegisterType.Int4,
				IntDefault = [.. Enumerable.Range( 0, 4 ).Select( i => i < defaults.Length ? (int)MathF.Round( defaults[i] ) : 0 )],
				FloatDefault = [.. Enumerable.Range( 0, 4 ).Select( i => i < defaults.Length ? defaults[i] : 0f )],
			}, member.Offset) );
		}

		// Vertex inputs' semantics as a compiled program's attribute map: usage << 4 | index, by location
		byte[] map = [];
		if ( kind == StageKind.Vertex && stage.Inputs.Count > 0 )
		{
			map = new byte[stage.Inputs.Max( i => i.Location ) + 1];
			foreach ( var input in stage.Inputs )
			{
				var usage = Array.IndexOf( Usages, input.Semantic );
				map[input.Location] = (byte)((Math.Max( usage, 0 ) << 4) | (input.SemanticIndex & 15));
			}
		}

		featureSamplers = [.. chosen];
		return new ModuleStage
		{
			Type = kind switch { StageKind.Vertex => ShaderProgramType.Vertex, StageKind.Compute => ShaderProgramType.Compute, StageKind.Task => ShaderProgramType.Task, StageKind.Mesh => ShaderProgramType.Mesh, _ => ShaderProgramType.Pixel },
			Name = $"{Path.GetFileName( shader.Name )} {stage.Entry} ({key.GetHashCode():x8})",
			Spirv = stage.Spirv,
			AttributeMap = map,
			ThreadGroupSize = compiled.ThreadGroupSize,
			Constants = [.. stage.Specializations.Select( s => new SpecializationConstant( (uint)s.Id, (uint)(int)(s.Annotations?.Default is { Length: > 0 } d ? d[0] : 0) ) )],
			Resources = resources,
			Globals = globals,
			GlobalMembers = members,
			ConstantBuffers = buffers,
			GpuDriven = gpuDriven,
		};
	}

	/// <summary>Whether a sampler's state depends on values (a conditional in its filter or address modes).</summary>
	static bool Conditional( Annotations a ) => a is not null && ((a.Filter?.Contains( '?' ) ?? false) || (a.AddressU?.Contains( '?' ) ?? false) || (a.AddressV?.Contains( '?' ) ?? false) || (a.AddressW?.Contains( '?' ) ?? false));

	/// <summary>Usages in <c>SemanticUsageVulkan_t</c> order.</summary>
	static readonly string[] Usages = ["POSITION", "BLENDWEIGHT", "BLENDINDICES", "NORMAL", "PSIZE", "TEXCOORD", "TANGENT", "BINORMAL", "POSITIONT", "COLOR"];

	const string CounterSuffix = ".counter";

	static ShaderVariable Variable( ShaderBinding b, VariableType type, RegisterType register ) => new()
	{
		Name = b.Variable,
		Attribute = b.Annotations?.Attribute ?? "",
		Source = b.Annotations?.Attribute is not null ? VariableSource.Attribute : VariableSource.Material,
		Type = type,
		Register = register,
		RenderStateId = register == RegisterType.Texture && (b.Annotations?.SrgbRead ?? false) ? 1 : 0,
		IntDefault = [0, 0, 0, 0],
		FloatDefault = [0, 0, 0, 0],
	};

	static VariableType Type( GlobalMember member )
	{
		var components = Math.Clamp( member.Components, 1, 16 );
		if ( components > 4 ) return components == 9 ? VariableType.Matrix3x3 : components == 12 ? VariableType.Matrix3x4 : VariableType.Matrix4x4;
		var first = member.Kind switch { ScalarKind.Float => VariableType.Float, ScalarKind.Bool => VariableType.Bool, _ => VariableType.Int };
		return first + (components - 1);
	}
}
