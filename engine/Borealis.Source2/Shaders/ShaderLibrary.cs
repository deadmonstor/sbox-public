using Borealis.Gpu;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Borealis.Source2.Shaders;

/// <summary>
/// s&amp;box's compiled shaders on a <see cref="Device"/>: loads <c>.shader_c</c> files by path, picks variants, and
/// owns the shader modules and binding layouts made for them (one module per distinct SPIR-V, one layout per distinct
/// set). Thread-safe.
/// </summary>
public sealed class ShaderLibrary : IDisposable
{
	readonly Device gpu;
	// What a look saw: the files' version (ContentFiles.Version) and how many shader files had been written (FilesGeneration)
	readonly record struct LookedIn( (int Lists, long Sources) Files, long Written );

	// A shader found, with what it was found in, and whether it came from beyond the roots (a mount, a fallback folder, a
	// game's own module) or from its second name (a bare name's shaders/ path), so a mount or a written shader file may change
	// what the path finds: such a hit is looked for again once either moved since. One found in a root under its first name is
	// kept while the roots stay the same (roots are looked in first, and a folder, package or mount added later comes after
	// them), so mounting a package or a map's VPK doesn't reload every engine shader; once a shader file is written, its
	// file's stamp (write time and length of the compiled file and of the .shader beside it, which a module is described
	// from; taken before either was read) says whether it was the one rewritten
	readonly record struct Found( ShaderFile Shader, bool MountDependent, LookedIn In, int Roots = 0, string File = null, long Stamp = 0, long Revision = 0 )
	{
		public bool IsCurrent( LookedIn now, int roots, IShaderModules modules ) => SameModule( modules )
			&& (MountDependent ? In == now : Roots == roots && (In.Written == now.Written || File is null || StampOf( File ) == Stamp));

		public bool SameModule( IShaderModules modules ) => Shader is not { ModuleOnly: true } || (modules?.RevisionOf( Shader ) ?? 0) == Revision;
	}

	// How many times a load is looked for again when a mount, an added folder or a write landed while it looked, before it's
	// kept with what it looked in (the next ask then looks again)
	const int MaxLookAgain = 3;

	// A look's result: the shader, whether a mount or a written file may change it, the file it was read or described from
	// with its stamp, and whether a mount couldn't be read while it looked (ContentFiles.ResolveFailures): a miss then is
	// looked for again soon rather than kept
	readonly record struct Look( ShaderFile Shader, bool MountDependent, string File = null, long Stamp = 0, bool Transient = false );

	// How long a miss is kept when a mount couldn't be read while it looked (a package mounting or unmounting, a source
	// folder that failed to lay out), in milliseconds
	const long TransientMissMilliseconds = 1000;

	/// <summary>
	/// A compiled file's stamp with the <c>.shader</c> beside it (<c>x.shader</c> for <c>x.shader_c</c>), which a module
	/// describes its shader from: a rewrite of either changes it. -1 when neither is there.
	/// </summary>
	static long StampOf( string file )
	{
		var compiled = FileStamp( file );
		var source = file.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ? FileStamp( file[..^2] ) : -1;
		return compiled == -1 && source == -1 ? -1 : HashCode.Combine( compiled, source ) & long.MaxValue;
	}

	static long FileStamp( string file )
	{
		try
		{
			var info = new FileInfo( file );
			return info.Exists ? info.LastWriteTimeUtc.Ticks ^ (info.Length << 1) : -1;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException )
		{
			return -1;
		}
	}

	readonly Dictionary<string, Found> files = new( StringComparer.OrdinalIgnoreCase );

	// Record actual replacements, not writes or mounts that leave a lookup unchanged. The marks own no shader,
	// and checking one never looks up files (including from a worker resolving a variant's fallback).
	readonly ConditionalWeakTable<ShaderFile, object> retiredFiles = new();
	static readonly object retiredFile = new();
	long fileRetirementRevision;

	internal long FileRetirementRevision => System.Threading.Interlocked.Read( ref fileRetirementRevision );
	internal bool IsRetiredFile( ShaderFile shader ) => shader is { ModuleOnly: false } && retiredFiles.TryGetValue( shader, out _ );

	internal bool HasCurrentSource( ShaderVariant variant ) => variant.HasCurrentPassSource && !IsRetiredFile( variant.Shader );
	internal bool HasCurrentSource( ShaderStage stage ) => stage.HasCurrentPassSource && !IsRetiredFile( stage.Program?.Shader );

	void RetireReplacedFile( ShaderFile previous, ShaderFile current )
	{
		if ( previous is not { ModuleOnly: false } || ReferenceEquals( previous, current ) ) return;
		// Serialize against sibling publication; the sibling path never takes the files lock.
		lock ( gpuDriven )
		{
			if ( IsRetiredFile( previous ) ) return;
			retiredFiles.Add( previous, retiredFile );
			if ( gpuDriven.TryGetValue( previous, out var sibling ) && sibling.Variant is { } variant )
				retiredFiles.AddOrUpdate( variant, retiredFile );
			System.Threading.Interlocked.Increment( ref fileRetirementRevision );
		}
	}

	// Loads in progress, with what each started in, so threads asking for the same shader at once (in the same version) load
	// (and recompile) it once
	readonly Dictionary<string, (LookedIn Version, Lazy<Look> Load)> loading = new( StringComparer.OrdinalIgnoreCase );

	// Shaders not found, with what they weren't found in: asked again with nothing mounted, added or written since, they're
	// still not there. A surface shader (complex, blendable, static_overlay, glass) has no compiled file or module of its
	// own, and every material of it looked for one again, through every mounted file system: ~1,800 looks in a Construct
	// load, a third of its models' make time on the main thread. One missed while a mount couldn't be read is kept only
	// until RetryAt (Environment.TickCount64)
	readonly Dictionary<string, (LookedIn In, long RetryAt)> missing = new( StringComparer.OrdinalIgnoreCase );
	long written;

	/// <summary>
	/// A file was written in a folder shaders are found in (created, changed, or renamed to its name: the editor and hotload
	/// drop a <c>.shader</c> or a Slang file into a mounted folder, sometimes empty first): if it's a shader's (<c>.shader</c>,
	/// <c>.shader_c</c>, <c>.slang</c>, <c>.slangh</c>, <c>.slang_c</c>, <c>.hlsl</c>, <c>.fxc</c>), <see cref="FilesGeneration"/> moves and what wasn't
	/// found before is looked for again. Any thread.
	/// </summary>
	public void FileWritten( string path )
	{
		if ( !IsShaderFile( path ) ) return;
		System.Threading.Interlocked.Increment( ref written );
		Modules?.SourceWritten( path );
	}

	/// <summary>
	/// Moves whenever a shader's file is written (<see cref="FileWritten"/>): what remembers a shader, module or source as
	/// not found (here, the device's modules, a renderer's materials) keeps this with it and looks again once it differs.
	/// </summary>
	public long FilesGeneration => System.Threading.Interlocked.Read( ref written );

	static bool IsShaderFile( string path )
	{
		if ( path is null ) return false;
		var extension = Path.GetExtension( path.AsSpan() );
		foreach ( var known in (ReadOnlySpan<string>)[".shader", ".shader_c", ".slang", ".slangh", ".slang_c", ".hlsl", ".fxc"] )
		{
			if ( extension.Equals( known, StringComparison.OrdinalIgnoreCase ) ) return true;
		}

		return false;
	}
	readonly record struct ModuleDigest( ulong A, ulong B, ulong C, ulong D );
	sealed class ModuleHandles
	{
		internal ShaderHandle Original;
		internal Dictionary<uint, ShaderHandle> Fitted;
		internal bool Retiring;
		internal readonly List<WeakReference<object>> Owners = new();

		internal void UsedBy( object generation )
		{
			for ( int i = Owners.Count - 1; i >= 0; i-- )
			{
				if ( !Owners[i].TryGetTarget( out var owner ) ) Owners.RemoveAt( i );
				else if ( ReferenceEquals( owner, generation ) ) return;
			}
			Owners.Add( new( generation ) );
		}

		internal bool Unowned()
		{
			if ( Owners.Count == 0 ) return false;
			foreach ( var owner in Owners )
				if ( owner.TryGetTarget( out _ ) ) return false;
			return true;
		}
	}
	readonly Dictionary<ModuleDigest, ModuleHandles> modules = new();
	readonly ConditionalWeakTable<byte[], ModuleHandles> modulesByBytes = new();
	readonly ConditionalWeakTable<byte[], SpirvReflection> reflections = new();
	readonly Dictionary<string, BindingLayoutHandle> layouts = new();

	/// <summary>Where shaders are found.</summary>
	public ContentFiles Files { get; }

	/// <summary>The device modules and layouts are made on.</summary>
	public Device Gpu => gpu;

	/// <summary>Load shaders from <paramref name="files"/> onto <paramref name="gpu"/>.</summary>
	public ShaderLibrary( Device gpu, ContentFiles files )
	{
		this.gpu = gpu;
		Files = files;
		if ( gpu.PartManifestEnabled && gpu.PipelineCachePath is { } cache ) moduleManifest = new ShaderModuleManifest( Path.Combine( Path.GetDirectoryName( cache ) ?? ".", "shader-modules.txt" ) );
	}

	// The modules variants made, so the next run makes them as their files load (ShaderModuleManifest): with the device's
	// part manifest only, which makes their pipeline parts once they exist
	readonly ShaderModuleManifest moduleManifest;
	readonly List<Task> modulesAhead = new();

	/// <summary>Write the module manifest beside the pipeline cache if it changed; false when nothing was written.</summary>
	public bool SaveModuleManifest() => moduleManifest?.Save() ?? false;

	/// <summary>What the module manifest held and did, for reports: lines read, modules made ahead, lines dropped, modules recorded.</summary>
	public (int Loaded, int Made, int Dropped, int Recorded) ModuleManifest => moduleManifest is { } m ? (m.Loaded, m.Made, m.Dropped, m.Recorded) : default;

	/// <summary>A variant's stage made its module: kept for the next run (once per module, never per frame).</summary>
	internal void Remember( ShaderProgram program, ulong staticCombo, ulong dynamicCombo )
	{
		if ( moduleManifest is { } m && program.Shader?.Name is { Length: > 0 } file ) m.Use( file, new ShaderModuleManifest.Entry( program.Type, staticCombo, dynamicCombo ) );
	}

	/// <summary>A compiled file loaded: the modules earlier runs' variants made from it are made now, on a worker.</summary>
	void MakeRecordedModules( ShaderFile shader )
	{
		if ( shader is null || moduleManifest?.Take( shader.Name ) is not { } entries ) return;
		var task = Task.Run( () =>
		{
			foreach ( var entry in entries )
			{
				try
				{
					var program = shader[entry.Type];
					var bytecode = program?.LoadCombo( entry.Static ).Dynamic( entry.Dynamic )?.Shader;
					if ( bytecode is null )
					{
						moduleManifest.Drop( shader.Name, entry );
						continue;
					}

					Module( bytecode, $"{shader.Name} {entry.Type}", shader );
					System.Threading.Interlocked.Increment( ref moduleManifest.Made );
				}
				catch ( Exception e ) when ( e is KeyNotFoundException or InvalidDataException or IndexOutOfRangeException )
				{
					moduleManifest.Drop( shader.Name, entry );
				}
				catch ( Exception e ) when ( e is GpuException or ArgumentException or ObjectDisposedException )
				{
					// The device or library went meanwhile
					return;
				}
			}
		} );

		lock ( modulesAhead )
		{
			modulesAhead.RemoveAll( t => t.IsCompleted );
			modulesAhead.Add( task );
		}
	}

	/// <summary>
	/// A shader by path (<c>shaders/complex.shader</c>, with or without <c>_c</c>) or by bare name (<c>downsample_spd</c>),
	/// or null if there's no compiled file for it. Threads asking for one at once share one load.
	/// </summary>
	public ShaderFile Load( string path )
		=> Load( path, out _ );

	/// <summary>Load a shader and report whether a change to the mounted files may change the result.</summary>
	public ShaderFile Load( string path, out bool mountDependent ) => Load( path, out mountDependent, out _ );

	/// <summary>
	/// <see cref="Load(string, out bool)"/>, and whether a miss came of a mount that couldn't be read while it looked
	/// (<see cref="ContentFiles.ResolveFailed"/>): what keeps it should ask again soon, not wait for a mount or a write.
	/// </summary>
	internal ShaderFile Load( string path, out bool mountDependent, out bool retry )
	{
		var key = path.Replace( '\\', '/' );
		if ( key.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) key = key[..^2];
		retry = false;
		for ( var attempt = 0; ; attempt++ )
		{
			Lazy<Look> load;
			// Read before looking: a file that appears after this is counted after it, so what's kept with it is looked at again
			var version = new LookedIn( Files.Version, FilesGeneration );
			var roots = Files.Roots.Count;
			lock ( files )
			{
				var has = files.TryGetValue( key, out var cached );
				if ( has && (added.ContainsKey( key ) || cached.IsCurrent( version, roots, Modules )) )
				{
					// Its file wasn't the one written: kept as of now, so it isn't stamped again until the next write
					if ( cached.In != version && !added.ContainsKey( key ) ) files[key] = cached with { In = version };
					mountDependent = cached.MountDependent;
					return cached.Shader;
				}

				if ( missing.TryGetValue( key, out var miss ) && miss.In == version && Environment.TickCount64 < miss.RetryAt )
				{
					mountDependent = true;
					retry = miss.RetryAt != long.MaxValue;
					return null;
				}

				// A load that started in an earlier version may have looked before a mount this one sees: not joined. What was
				// found before goes with it, so the same file unchanged is the same shader (materials hold the one they drew)
				var before = has ? cached : default;
				if ( loading.TryGetValue( key, out var inFlight ) && inFlight.Version == version ) load = inFlight.Load;
				else loading[key] = (version, load = new( () => LoadUncached( key, before ) ));
			}

			try
			{
				var look = load.Value;
				var (shader, dependent) = (look.Shader, look.MountDependent);
				var revision = shader is { ModuleOnly: true } ? Modules?.RevisionOf( shader ) ?? 0 : 0;
				var found = new Found( shader, dependent, version, roots, look.File, look.Stamp, revision );
				var again = false;
				lock ( files )
				{
					// What's there now, read under the lock that publishes: a mount, an added folder or a write that landed while
					// this looked may change what it finds. A shader added meanwhile, or one a later look found that's still
					// current, wins; a look that's no longer current is looked for again (a few times at most), and never
					// replaces or removes what's kept
					var live = new LookedIn( Files.Version, FilesGeneration );
					var liveRoots = Files.Roots.Count;
					var current = shader is null ? live == version
						: found.IsCurrent( live, liveRoots, Modules ) && (!shader.ModuleOnly || version.Written == live.Written);
					if ( files.TryGetValue( key, out var cached ) && (added.ContainsKey( key ) || cached.IsCurrent( live, liveRoots, Modules )) )
					{
						(shader, dependent) = (cached.Shader, cached.MountDependent);
						look = look with { Transient = false };
					}
					else if ( !current ) again = attempt < MaxLookAgain;

					// A miss while a mount couldn't be read: looked for again at once, then kept a moment only
					else if ( shader is null && look.Transient && attempt < MaxLookAgain ) again = true;
					else if ( shader is not null )
					{
						files[key] = found;
						RetireReplacedFile( cached.Shader, shader );
						missing.Remove( key );
					}
					else
					{
						files.Remove( key );
						RetireReplacedFile( cached.Shader, null );
						missing[key] = (version, look.Transient ? Environment.TickCount64 + TransientMissMilliseconds : long.MaxValue);
					}
				}

				if ( again ) continue;
				MakeRecordedModules( shader );
				mountDependent = dependent;
				retry = shader is null && look.Transient;
				return shader;
			}
			finally
			{
				lock ( files )
				{
					if ( loading.TryGetValue( key, out var inFlight ) && inFlight.Load == load ) loading.Remove( key );
				}
			}
		}
	}

	readonly Dictionary<string, byte[]> added = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// A shader compiled while running (the engine's <c>Shader.CompileAsync</c>, a hotloaded <c>.shader</c>), by the path its
	/// materials name, from its compiled bytes: it replaces whatever was loaded or added under that path, so later lookups
	/// and variants draw the new one. False when these bytes are already the ones there. Throws as
	/// <see cref="ShaderFile.Read"/> does for bytes that aren't a shader this engine reads.
	/// </summary>
	public bool Add( string path, byte[] compiled )
	{
		ArgumentNullException.ThrowIfNull( compiled );
		var key = path.Replace( '\\', '/' );
		if ( key.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) key = key[..^2];
		var hash = System.Security.Cryptography.SHA256.HashData( compiled );
		lock ( files )
		{
			if ( added.TryGetValue( key, out var known ) && known.AsSpan().SequenceEqual( hash ) ) return false;
		}

		var shader = ShaderFile.Read( compiled, key );
		lock ( files )
		{
			if ( added.TryGetValue( key, out var known ) && known.AsSpan().SequenceEqual( hash ) ) return false;
			var previous = files.GetValueOrDefault( key ).Shader;
			files[key] = new Found( shader, false, default );
			RetireReplacedFile( previous, shader );
			added[key] = hash;
			missing.Remove( key );
		}

		return true;
	}

	// What a path finds (see Look). The same file unchanged since before (its path and stamp) is the shader found then, not
	// read again: a remount that finds what it found keeps the shader its materials hold
	Look LoadUncached( string key, Found before )
	{
		var failures = Files.ResolveFailures;
		var look = LookUp( key, before );
		return Files.ResolveFailures != failures ? look with { Transient = true } : look;
	}

	Look LookUp( string key, Found before )
	{
		bool Same( string file, long stamp ) => before.Shader is not null && stamp != -1 && stamp == before.Stamp
			&& string.Equals( file, before.File, StringComparison.OrdinalIgnoreCase ) && before.SameModule( Modules );

		// A bare name (downsample_spd), as the engine's Material.FromShader takes one, is a shader under shaders/
		var bare = !key.Contains( '/' ) && !key.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase );
		var shaderPath = bare ? $"shaders/{key}.shader" : key;

		// With no .shader in any root and a Slang module or surface in its place, any compiled file is a leftover (a
		// package's copy of an engine shader the module replaced, or a stale local one) and the module's is used, as native's
		// ShaderIsSlangModuleOnly decides. So the compiled file isn't looked for: that asks every mounted file system, and
		// a surface-only shader (standard) finds nothing to keep, so every material of it would ask again
		var moduleOnly = Modules is { } m && !m.Skips( shaderPath + "_c" ) && Leftover( shaderPath );
		string full = null;

		// Only a file in a root under the path's first name can't be shadowed by a mount: a bare name found under shaders/
		// could be found under its own name in a package mounted later
		var fromRoot = false;
		if ( !moduleOnly )
		{
			full = Files.Find( key, out fromRoot );
			if ( full is null && bare ) full = Files.Find( shaderPath );

			// Found where its name is skipped (its module isn't used) but its file's isn't: a package's, named by its hash
			if ( full is not null && Modules is not null && !Modules.Skips( full ) && Leftover( shaderPath ) ) full = null;
		}

		if ( full is not null )
		{
			// Stamped before it's read: a rewrite while it's read stamps it differently, so it's read again
			var stamp = StampOf( full );
			if ( Same( full, stamp ) ) return new( before.Shader, !fromRoot, full, stamp );

			// A Slang compile (SLGC, told by content) named .shader_c: its module describes it, never a vfx resource read
			ShaderFile shader;
			if ( IsSlangCompiled( full ) ) shader = Modules?.Describe( full );

			// A standalone module describes its shader itself: the compiled file beside it is only Source 2's renderer's
			else shader = (!CompiledFirst ? Modules?.DescribeStandalone( full ) : null) ?? LoadCompiled( full );
			return new( shader, shader is null || !fromRoot, full, stamp );
		}

		// No compiled file: a shader with only a Slang module, where its .shader_c would be. Without a module only (a leftover
		// check), a compiled file mounted later is found first
		if ( Modules is not { } modules ) return new( null, true );
		foreach ( var root in Files.Roots )
		{
			var compiled = Path.GetFullPath( Path.Combine( root, shaderPath.TrimStart( '/' ) + "_c" ) );
			var stamp = StampOf( compiled );
			if ( Same( compiled, stamp ) ) return new( before.Shader, !moduleOnly, compiled, stamp );
			if ( modules.Describe( compiled ) is { } described ) return new( described, !moduleOnly, compiled, stamp );
		}

		// A game's own module (in its files, not a content folder): the .shader itself, Slang or VFX (converted as it's read), as native decides
		if ( shaderPath.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase )
			&& Files.FindSource( shaderPath ) is { } source
			&& !Files.Roots.Any( r => source.StartsWith( r, StringComparison.OrdinalIgnoreCase ) ) )
		{
			var described = Path.ChangeExtension( source, ".shader_c" );
			var stamp = StampOf( described );
			if ( Same( described, stamp ) ) return new( before.Shader, true, described, stamp );
			if ( modules.Describe( described ) is { } game ) return new( game, true, described, stamp );
		}

		return new( null, true );
	}

	/// <summary>
	/// Whether a root has a module for <paramref name="shader"/>, or for the shader it stands for (<see cref="ShaderAliases"/>:
	/// complex's is standard's): its <c>.shader</c>, Slang or VFX (every <c>.shader</c> is a module; a VFX one is converted as
	/// it's read), or a Slang compile shipped alone. Then any vfx compiled file is a leftover.
	/// </summary>
	bool Leftover( string shader )
	{
		var relative = shader.Replace( '\\', '/' ).TrimStart( '/' );
		if ( relative.EndsWith( ".shader_c", StringComparison.OrdinalIgnoreCase ) ) relative = relative[..^2];
		if ( !relative.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase ) ) return false;
		var standsFor = ShaderAliases.Resolve( relative );
		// A compile from before shaders were .shader files, shipped alone
		var older = standsFor[..^".shader".Length] + ".slang_c";
		var module = false;
		foreach ( var root in Files.Roots )
		{
			module |= File.Exists( Path.Combine( root, relative ) ) || File.Exists( Path.Combine( root, standsFor ) ) || File.Exists( Path.Combine( root, older ) ) || IsSlangCompiled( Path.Combine( root, standsFor + "_c" ) );
		}

		return module;
	}

	/// <summary>
	/// Whether the compiled file at a path is a Slang compile (<c>SLGC</c>) rather than a vfx resource, by its content: one that
	/// starts <c>SLGC</c>, as <c>ShaderFormat.IsSlangCompiled</c> tells it (the device sets <c>ShaderFormat.IsSlangCompiledFile</c>).
	/// </summary>
	public Func<string, bool> IsSlangCompiled { get; set; } = StartsSlgc;

	/// <summary>Whether the file at <paramref name="path"/> starts <c>SLGC</c> (a Slang compile); false when it can't be read.</summary>
	static bool StartsSlgc( string path )
	{
		try
		{
			using var stream = File.OpenRead( path );
			Span<byte> start = stackalloc byte[4];
			return stream.Read( start ) == 4 && start[0] == (byte)'S' && start[1] == (byte)'L' && start[2] == (byte)'G' && start[3] == (byte)'C';
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			return false;
		}
	}

	/// <summary>
	/// Told once for each shader that won't load (one an older engine compiled that nothing recompiles, or whose recompile
	/// failed), with why: its materials draw the error shader, as native's do.
	/// </summary>
	public Action<string> Unloaded { get; set; }

	readonly HashSet<string> unloaded = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// What a material whose shader won't load draws with, as native's material system draws it: the error shader, in its one
	/// mode (it stands in for every mode). Null without one.
	/// </summary>
	ShaderVariant ErrorVariant( Func<string, int?> dynamicCombos, Func<string, int?> attributes, ShaderFile requested = null )
	{
		if ( Load( ErrorShader ) is not { Outdated: null } error || error.Modes.Count == 0 || ReferenceEquals( requested, error ) ) return null;
		return Variant( error, error.Modes[0].Name, [], dynamicCombos, attributes );
	}

	/// <summary>The shader native's material system falls back to.</summary>
	public const string ErrorShader = "shaders/error.shader";

	ShaderFile NotLoaded( string path, string why )
	{
		bool first;
		lock ( unloaded ) first = unloaded.Add( path );
		if ( first ) Unloaded?.Invoke( $"{path} won't load, so its materials draw the error shader: {why}" );
		return null;
	}

	ShaderFile LoadCompiled( string path )
	{
		try
		{
			return ShaderFile.Load( path );
		}
		catch ( ShaderOutdatedException outdated )
		{
			// Its stages from a module made from the source embedded in it, compiled here: nothing recompiles the file
			if ( Modules is { } modules )
			{
				ShaderFile old = null;
				try
				{
					old = ShaderFile.LoadOutdated( path );
				}
				catch ( InvalidDataException )
				{
				}

				if ( old is not null && modules.Has( old ) ) return old;
			}

			return NotLoaded( path, $"{outdated.Message}, and its embedded source makes no module here" );
		}
	}

	/// <summary>
	/// A GPU-driven variant's material textures are texture variables at this register plus their word in the material
	/// record (<c>BOREALIS_GPU_DRIVEN_TEXTURE_REGISTER</c>, <c>src/vfx/vfx_vulkan/borealis_gpu_driven.h</c>).
	/// </summary>
	public const int GpuDrivenTextureRegister = 1024;

	// A held classic file also owns its last sibling, even once both have been replaced in new lookups.
	sealed record GpuDrivenSibling( ShaderFile Variant, long Stamp, long Generation );
	readonly ConditionalWeakTable<ShaderFile, GpuDrivenSibling> gpuDriven = new();

	/// <summary>
	/// A shader's GPU-driven variant: its module's GPU-driven form (<see cref="IShaderModules.HasGpuDriven"/>) for a shader with
	/// only a module, else <c>name.gpudriven.shader_c</c> beside its <c>.shader_c</c> (an older engine's compile);
	/// null when there's none, and its draws are classic (a package's shader). Same modes, features and combos as the shader.
	/// </summary>
	public ShaderFile GpuDriven( ShaderFile shader )
	{
		if ( shader is null ) return null;

		// A shader with only a module has its GPU-driven form there, if any (a .gpudriven.shader_c beside it is Source 2's
		// compile's, unread like its .shader_c)
		if ( shader.ModuleOnly ) return Modules?.HasGpuDriven( shader ) == true ? shader : null;

		const string suffix = ".shader_c";
		if ( !shader.Name.EndsWith( suffix, StringComparison.OrdinalIgnoreCase ) ) return null;
		for ( int attempt = 0; ; attempt++ )
		{
			var generation = FilesGeneration;
			GpuDrivenSibling cached;
			lock ( gpuDriven )
			{
				gpuDriven.TryGetValue( shader, out cached );
				if ( IsRetiredFile( shader ) || cached?.Generation == generation ) return cached?.Variant;
			}

			var path = shader.Name[..^suffix.Length] + ".gpudriven" + suffix;
			var stamp = StampOf( path );
			ShaderFile variant = null;
			if ( cached is not null && cached.Stamp == stamp ) variant = cached.Variant;
			else if ( stamp != -1 )
			{
				try
				{
					variant = ShaderFile.Load( path );
				}
				catch ( Exception e ) when ( e is ShaderOutdatedException or InvalidDataException or FileNotFoundException or DirectoryNotFoundException )
				{
					// An older compile, a damaged file, or one moved out of place while looking: draw classic.
				}
			}

			lock ( gpuDriven )
			{
				gpuDriven.TryGetValue( shader, out var earlier );
				if ( IsRetiredFile( shader ) ) return earlier?.Variant;
				if ( generation == FilesGeneration )
				{
					if ( earlier?.Generation == generation ) return earlier.Variant;
					gpuDriven.Remove( shader );
					gpuDriven.Add( shader, new( variant, stamp, generation ) );
					RetireReplacedFile( earlier?.Variant, variant );
				}
				else if ( attempt < MaxLookAgain ) continue;
			}

			if ( !ReferenceEquals( variant, cached?.Variant ) ) MakeRecordedModules( variant );
			return variant;
		}
	}

	const int MaxFallbackFeatures = 64;

	/// <summary>
	/// A material's feature values for a mode's fallback shader (<c>Depth( "depth_only.shader" )</c>), by name: each of the
	/// fallback's features takes the value of the feature of the same name in <paramref name="shader"/>, 0 where it has none,
	/// as native's material carries its features over. depth_only's <c>F_ALPHA_TEST</c> then cuts an alpha-tested material's
	/// depth where its own shader has no Depth mode (Jumper's plant leaves, a package shader with only VrForward).
	/// </summary>
	static void FallbackFeatures( ShaderFile shader, ReadOnlySpan<int> features, ShaderFile fallback, Span<int> carried )
	{
		carried.Clear();
		var names = fallback.Features?.StaticCombos;
		for ( int i = 0; i < carried.Length; i++ )
		{
			var index = shader.FeatureIndex( names[i].Name );
			if ( index >= 0 && index < features.Length ) carried[i] = features[index];
		}
	}

	int ResolveFallbacks( ref ShaderFile shader, ref ShaderMode drawMode, string mode, ReadOnlySpan<int> features, Span<int> carried )
		=> ResolveFallbacks( loadFallback ??= Load, ref shader, ref drawMode, mode, features, carried );

	Func<string, ShaderFile> loadFallback;

	/// <summary>The shader whose GPU-driven form draws this mode, before looking up that form.</summary>
	internal ShaderFile GpuDrivenOwner( ShaderFile shader, string mode )
	{
		if ( shader?.Mode( mode ) is not { } drawMode ) return null;
		if ( !string.IsNullOrEmpty( drawMode.Fallback ) && ResolveFallbacks( ref shader, ref drawMode, mode, default, default ) < 0 ) return null;
		return shader.Outdated is null ? shader : null;
	}

	/// <summary>
	/// Follow a mode's fallbacks (<c>Depth( "depth_only.shader" )</c>, whose own mode may fall back again) from
	/// <paramref name="shader"/> to the shader that draws <paramref name="mode"/>, carrying the material's features over at
	/// each hop (<see cref="FallbackFeatures"/>) into <paramref name="carried"/>: how many it holds, or -1 when a fallback
	/// doesn't load, has no such mode, or leads back to a shader already passed (a cycle draws nothing rather than recursing).
	/// Pass an empty <paramref name="carried"/> to follow only the shader and mode without mapping features.
	/// </summary>
	internal static int ResolveFallbacks( Func<string, ShaderFile> load, ref ShaderFile shader, ref ShaderMode drawMode, string mode, ReadOnlySpan<int> features, Span<int> carried )
	{
		var first = shader;
		HashSet<ShaderFile> visited = null;
		Span<int> mapped = carried.IsEmpty ? default : stackalloc int[MaxFallbackFeatures];
		var count = 0;
		while ( !string.IsNullOrEmpty( drawMode.Fallback ) )
		{
			var fallback = load( drawMode.Fallback.Contains( '/' ) ? drawMode.Fallback : $"shaders/{drawMode.Fallback}" );
			if ( fallback is null || ReferenceEquals( fallback, first ) || fallback.Mode( mode ) is not { } nextMode ) return -1;
			if ( !ReferenceEquals( shader, first ) )
			{
				visited ??= new( ReferenceEqualityComparer.Instance ) { shader };
				if ( !visited.Add( fallback ) ) return -1;
			}

			if ( !carried.IsEmpty )
			{
				count = Math.Min( fallback.Features?.StaticCombos.Length ?? 0, MaxFallbackFeatures );
				FallbackFeatures( shader, features, fallback, mapped[..count] );
				mapped[..count].CopyTo( carried );
				features = carried[..count];
			}
			shader = fallback;
			drawMode = nextMode;
		}

		return count;
	}

	/// <summary>
	/// The variant of <paramref name="shader"/> that draws <paramref name="mode"/> for a material with these feature
	/// values (by feature index; see <see cref="ShaderFile.FeatureIndex"/>), with dynamic combos from
	/// <paramref name="dynamicCombos"/> and specialization attributes from <paramref name="attributes"/>. Null when the
	/// shader has no such mode. Throws if the combo was never compiled. With <paramref name="gpuDriven"/>, from the
	/// shader's GPU-driven file (a mode's fallback shader's too); null when there's none.
	/// </summary>
	public ShaderVariant Variant( ShaderFile shader, string mode, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos = null, Func<string, int?> attributes = null, bool gpuDriven = false )
		=> Variant( shader, mode, features, dynamicCombos, attributes, gpuDriven, out _ );

	/// <summary>
	/// <see cref="Variant(ShaderFile, string, ReadOnlySpan{int}, Func{string, int?}, Func{string, int?}, bool)"/>, saying
	/// with <paramref name="pending"/> that the shader's module is still compiling (<see cref="ModuleProgram.Pending"/>):
	/// the variant is then its compiled programs', or null when it has none, and isn't the one to keep.
	/// </summary>
	public ShaderVariant Variant( ShaderFile shader, string mode, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos, Func<string, int?> attributes, bool gpuDriven, out bool pending )
	{
		pending = false;
		var requested = shader;
		var drawMode = shader.Mode( mode );
		if ( drawMode is null ) return null;
		scoped Span<int> carried = default;
		scoped ReadOnlySpan<int> selectedFeatures = features;
		if ( !string.IsNullOrEmpty( drawMode.Fallback ) )
		{
			carried = stackalloc int[MaxFallbackFeatures];
			var count = ResolveFallbacks( ref shader, ref drawMode, mode, features, carried );
			if ( count < 0 ) return null;
			selectedFeatures = carried[..count];
		}

		// A shader with a module draws from it; one whose module doesn't compile draws from its programs, and so does one
		// whose module is compiling in the background (one with no programs to draw from draws nothing meanwhile)
		if ( !gpuDriven && Modules is { } modules && (!CompiledFirst || shader.ModuleOnly) && modules.Has( shader ) && modules.Compile( shader, drawMode, selectedFeatures, dynamicCombos, attributes ) is { } compiled )
		{
			if ( !ReferenceEquals( compiled, ModuleProgram.Pending ) ) return ModuleVariant( shader, drawMode, compiled );
			pending = true;
			if ( shader.Outdated is not null || shader.ModuleOnly ) return null;
		}

		// An outdated shader's programs follow other bindings: one whose module made from its embedded source doesn't compile
		// here (or with modules off) draws the error shader, and has no GPU-driven form
		if ( shader.Outdated is not null )
		{
			if ( gpuDriven ) return null;
			NotLoaded( shader.Name, $"{shader.Outdated}, and the module made from its embedded source doesn't compile here" );
			return ErrorVariant( dynamicCombos, attributes, requested );
		}

		// A shader with only a module has no programs to fall back to (modules off, or its module doesn't compile); its
		// GPU-driven form is the module's
		if ( shader.ModuleOnly )
		{
			if ( !gpuDriven || Modules is not { } own || !own.HasGpuDriven( shader ) ) return null;
			var form = own.CompileGpuDriven( shader, drawMode, selectedFeatures, dynamicCombos, attributes );
			if ( ReferenceEquals( form, ModuleProgram.Pending ) )
			{
				pending = true;
				return null;
			}

			return form is null ? null : ModuleVariant( shader, drawMode, form );
		}

		if ( gpuDriven )
		{
			shader = GpuDriven( shader );
			if ( shader is null ) return null;
			drawMode = shader.Mode( mode );
			if ( drawMode is null ) return null;
		}

		// A shader with a geometry stage draws only from its module, whose vertex stage makes the primitives instead: its
		// programs' vertex stage alone would draw what it's given (points as points), so it draws nothing until then
		if ( shader[ShaderProgramType.Geometry] is not null && !GeometryPrograms ) return null;

		StageSelection Select( ShaderProgramType type, ReadOnlySpan<int> values )
		{
			var program = shader[type];
			if ( program is null ) return default;
			var (combo, dynamic) = Combos( shader, drawMode, program, values, dynamicCombos );
			return new( combo, dynamic );
		}

		var vertex = Select( ShaderProgramType.Vertex, selectedFeatures );
		var pixel = Select( ShaderProgramType.Pixel, selectedFeatures );
		var compute = Select( ShaderProgramType.Compute, selectedFeatures );
		if ( !ShareVariants && !gpuDriven )
			return new ShaderVariant( this, shader, drawMode, vertex.Build( this, selectedFeatures, attributes ), pixel.Build( this, selectedFeatures, attributes ), compute.Build( this, selectedFeatures, attributes ) );

		var key = new ComboKey( drawMode, vertex.Dynamic, pixel.Dynamic, compute.Dynamic );
		var byCombo = variants.GetValue( shader, static _ => new() );
		CompiledVariants cache;
		lock ( byCombo )
		{
			if ( !byCombo.TryGetValue( key, out cache ) )
				byCombo.Add( key, cache = new( vertex, pixel, compute ) );
		}

		return cache.Get( this, shader, drawMode, vertex, pixel, compute, selectedFeatures, attributes );
	}

	/// <summary>
	/// A static and dynamic combo of one of <paramref name="shader"/>'s programs for a mode and feature values; with
	/// <paramref name="statesOnly"/>, without their shaders (<see cref="ShaderProgram.LoadComboStates"/>). Throws if the
	/// static combo was never compiled.
	/// </summary>
	static (StaticCombo Static, DynamicCombo Dynamic) Combos( ShaderFile shader, ShaderMode drawMode, ShaderProgram program, ReadOnlySpan<int> features, Func<string, int?> dynamicCombos, bool statesOnly = false )
	{
		var staticId = shader.StaticComboId( program, drawMode, features );
		if ( !program.HasCombo( staticId ) ) staticId = Allowed( shader, drawMode, program, features, staticId );
		if ( !program.HasCombo( staticId ) ) throw new InvalidDataException( $"{shader.Name}: {program.Type} static combo {staticId} for mode {drawMode.Name} wasn't compiled (skipped by its rules)" );
		var combo = statesOnly ? program.LoadComboStates( staticId ) : program.LoadCombo( staticId );

		var dynamicId = ShaderFile.DynamicComboId( program, dynamicCombos, features );
		var dynamic = combo.Dynamic( dynamicId ) ?? combo.Dynamic( 0 ) ?? throw new InvalidDataException( $"{shader.Name}: {program.Type} has no dynamic combo {dynamicId}" );
		return (combo, dynamic);
	}

	/// <summary>
	/// A combo its rules skip (eyeball.shader's Allow1( S_MODE_DEPTH, S_SPECULAR_CUBE_MAP ) in Depth mode): the feature
	/// combos the rules forbid there taken back to 0, the last first, as the rule leaves only one of them set.
	/// </summary>
	static ulong Allowed( ShaderFile shader, ShaderMode drawMode, ShaderProgram program, ReadOnlySpan<int> features, ulong id )
	{
		var values = features.ToArray();
		var combos = program.StaticCombos;
		for ( int c = combos.Length - 1; c >= 0; c-- )
		{
			var feature = combos[c].FeatureIndex;
			if ( combos[c].Source != 0 || feature < 0 || feature >= values.Length || values[feature] == 0 ) continue;
			values[feature] = 0;
			var allowed = shader.StaticComboId( program, drawMode, values );
			if ( program.HasCombo( allowed ) ) return allowed;
		}

		return id;
	}

	/// <summary>
	/// The render state of <see cref="Variant(ShaderFile, string, ReadOnlySpan{int}, Func{string, int?}, Func{string, int?}, bool)"/>'s
	/// variant for <paramref name="mode"/> with these feature values and no dynamic combos set (<see cref="ShaderVariant.State"/>),
	/// read without making it: no shaders read (the shared modules they reference stay compressed), no shader modules,
	/// layouts or reflection, and no module compile where the shader's module gives its render states
	/// (<see cref="IShaderModules.PixelRenderStates"/>). Null when the shader has no such mode. Throws as the variant does
	/// when the combo was never compiled.
	/// </summary>
	public ShaderPipelineState PixelState( ShaderFile shader, string mode, ReadOnlySpan<int> features ) => PixelState( shader, mode, features, out _ );

	/// <summary>
	/// <see cref="PixelState(ShaderFile, string, ReadOnlySpan{int})"/>, saying with <paramref name="pending"/> that the shader
	/// is still compiling in the background: null then, and asked again later.
	/// </summary>
	public ShaderPipelineState PixelState( ShaderFile shader, string mode, ReadOnlySpan<int> features, out bool pending )
	{
		pending = false;
		var drawMode = shader.Mode( mode );
		if ( drawMode is null ) return null;
		scoped Span<int> carried = default;
		scoped ReadOnlySpan<int> selectedFeatures = features;
		if ( !string.IsNullOrEmpty( drawMode.Fallback ) )
		{
			carried = stackalloc int[MaxFallbackFeatures];
			var count = ResolveFallbacks( ref shader, ref drawMode, mode, features, carried );
			if ( count < 0 ) return null;
			selectedFeatures = carried[..count];
		}

		if ( Modules is { } modules && (!CompiledFirst || shader.ModuleOnly) && modules.Has( shader ) )
		{
			if ( modules.PixelRenderStates( shader, drawMode, selectedFeatures ) is { } states ) return ShaderPipelineState.Resolve( null, states, null );
			return Variant( shader, mode, selectedFeatures )?.State;
		}

		if ( shader.Outdated is not null ) return ErrorVariant( null, null )?.State;
		if ( shader.ModuleOnly ) return null;

		var program = shader[ShaderProgramType.Pixel];
		if ( program is null ) return ShaderPipelineState.Resolve( null );
		var (combo, dynamic) = Combos( shader, drawMode, program, selectedFeatures, null, statesOnly: true );
		return ShaderStage.PixelState( program, combo, dynamic, selectedFeatures );
	}

	/// <summary>
	/// Whether <see cref="PixelState(ShaderFile, string, ReadOnlySpan{int})"/>'s state needs a stencil
	/// (<see cref="ShaderPipelineState.NeedsStencil"/>). Throws as it does.
	/// </summary>
	public bool NeedsStencil( ShaderFile shader, string mode, ReadOnlySpan<int> features ) => NeedsStencil( shader, mode, features, out _ );

	/// <summary>
	/// <see cref="NeedsStencil(ShaderFile, string, ReadOnlySpan{int})"/>, false with <paramref name="pending"/> while the shader
	/// recompiles in the background: the answer isn't known yet.
	/// </summary>
	public bool NeedsStencil( ShaderFile shader, string mode, ReadOnlySpan<int> features, out bool pending ) => PixelState( shader, mode, features, out pending )?.NeedsStencil == true;

	/// <summary>
	/// Where shaders that have source modules are compiled from (pass modules: docs/reference/borealis-slang-materials.md);
	/// null draws every shader from its compiled programs.
	/// </summary>
	public IShaderModules Modules { get; set; }

	/// <summary>
	/// Draw every shader that has compiled programs from them, not from its module (comparisons against the compiled route):
	/// a shader only a module describes still draws from it, having nothing else.
	/// </summary>
	public bool CompiledFirst { get; set; }

	/// <summary>
	/// Whether a shader with a geometry stage gives variants from its programs (their vertex and pixel stages, without it),
	/// for comparing them with its module's; off, it draws only from its module.
	/// </summary>
	public bool GeometryPrograms { get; set; }

	readonly ConditionalWeakTable<object, Dictionary<(ShaderFile, ShaderMode, string), ShaderVariant>> moduleVariants = new();

	ShaderVariant ModuleVariant( ShaderFile shader, ShaderMode mode, ModuleProgram program )
	{
		var entries = moduleVariants.GetValue( (object)program.Generation ?? program, static _ => new() );
		var key = (shader, mode, program.Key);
		lock ( entries )
		{
			if ( entries.TryGetValue( key, out var known ) ) return known;
			ShaderStage Stage( ModuleStage stage ) => stage is null ? null : new ShaderStage( this, shader, stage, program.Generation );
			var variant = new ShaderVariant( this, shader, mode, Stage( program.Vertex ), Stage( program.Pixel ), Stage( program.Compute ), fromModule: true, task: Stage( program.Task ), mesh: Stage( program.Mesh ) );
			entries.Add( key, variant );
			return variant;
		}
	}

	readonly record struct ComboKey( ShaderMode Mode, DynamicCombo Vertex, DynamicCombo Pixel, DynamicCombo Compute );
	const int StackOverrideLimit = 64;

	readonly record struct StageSelection( StaticCombo Static, DynamicCombo Dynamic )
	{
		internal ShaderStage Build( ShaderLibrary library, ReadOnlySpan<int> features, Func<string, int?> attributes )
		{
			if ( Static?.Program is null ) return null;
			var capacity = Dynamic.Variables.Length + 1;
			ShaderStage.CompiledOverride[] rented = null;
			Span<ShaderStage.CompiledOverride> overrides = capacity <= StackOverrideLimit
				? stackalloc ShaderStage.CompiledOverride[capacity]
				: (rented = ArrayPool<ShaderStage.CompiledOverride>.Shared.Rent( capacity ));
			try
			{
				var count = ResolveOverrides( features, overrides, attributes );
				return Build( library, overrides[..count] );
			}
			finally
			{
				if ( rented is not null ) ArrayPool<ShaderStage.CompiledOverride>.Shared.Return( rented );
			}
		}

		internal int ResolveOverrides( ReadOnlySpan<int> features, Span<ShaderStage.CompiledOverride> overrides,
			Func<string, int?> readAttribute = null, ReadOnlySpan<string> names = default, ReadOnlySpan<int?> values = default ) =>
			overrides.IsEmpty || Static?.Program is null ? 0 : ShaderStage.ResolveOverrides( Static, Dynamic, features, overrides, readAttribute, names, values );

		internal ShaderStage Build( ShaderLibrary library, ReadOnlySpan<ShaderStage.CompiledOverride> overrides ) =>
			Static is { Program: { } program } ? new( library, program.Type, program, Static, Dynamic, overrides ) : null;
	}

	// Neither a variant nor its combo keeps a retired file alive by pointing back to its weak-table key.
	readonly ConditionalWeakTable<ShaderFile, Dictionary<ComboKey, CompiledVariants>> variants = new();

	sealed class CompiledVariants
	{
		const int ExactInputLimit = 4;
		readonly bool readsFeatures;
		readonly string[] attributes;
		readonly int overrideCapacity;
		readonly Dictionary<ConstantsKey, ShaderVariant> byOverrides = new( ConstantsKey.Comparer.Instance );
		ExactInput last;
		ExactInput[] previous;

		readonly record struct ExactInput( int[] Features, int?[] Attributes, ShaderVariant Variant )
		{
			internal bool Matches( ReadOnlySpan<int> features, ReadOnlySpan<int?> values )
			{
				if ( Variant is null || !features.SequenceEqual( Features ) ) return false;
				for ( int i = 0; i < values.Length; i++ )
				{
					if ( values[i] != Attributes[i] ) return false;
				}
				return true;
			}
		}

		internal CompiledVariants( StageSelection vertex, StageSelection pixel, StageSelection compute )
		{
			HashSet<string> names = null;
			foreach ( var stage in (ReadOnlySpan<StageSelection>)[vertex, pixel, compute] )
			{
				if ( stage.Static is not { Program: { } program } ) continue;
				var specialized = false;
				foreach ( var binding in stage.Dynamic.Variables )
				{
					var variable = program.Variables[binding.Variable];
					if ( variable.Register == RegisterType.Specialization )
					{
						specialized = true;
						if ( variable.Source == VariableSource.Attribute )
						{
							(names ??= new( StringComparer.Ordinal )).Add( variable.Attribute );
							overrideCapacity++;
						}
					}
					if ( (variable.Register is RegisterType.SamplerState or RegisterType.RenderState)
						&& (variable.Source is VariableSource.Expression or VariableSource.MaterialAndExpression) )
					{
						readsFeatures = true;
						overrideCapacity++;
					}
				}
				if ( specialized ) overrideCapacity++;
			}
			attributes = names is null ? [] : [.. names];
		}

		// Keep a few hot raw inputs per combo; only distinct resolved outputs go in the variant table.
		void RememberExact( ReadOnlySpan<int> features, ReadOnlySpan<int?> values, ShaderVariant variant )
		{
			ExactInput evicted = default;
			if ( last.Variant is not null )
			{
				previous ??= new ExactInput[ExactInputLimit - 1];
				evicted = previous[^1];
				previous.AsSpan( 0, previous.Length - 1 ).CopyTo( previous.AsSpan( 1 ) );
				previous[0] = last;
			}
			last = new( Snapshot( features, evicted.Features ), Snapshot( values, evicted.Attributes ), variant );
		}

		static T[] Snapshot<T>( ReadOnlySpan<T> values, T[] reuse )
		{
			if ( reuse is null || reuse.Length != values.Length ) return values.ToArray();
			values.CopyTo( reuse );
			return reuse;
		}

		internal ShaderVariant Get( ShaderLibrary library, ShaderFile shader, ShaderMode mode, StageSelection vertex, StageSelection pixel, StageSelection compute,
			ReadOnlySpan<int> features, Func<string, int?> readAttribute )
		{
			Span<int?> values = attributes.Length <= 64 ? stackalloc int?[attributes.Length] : new int?[attributes.Length];
			for ( int i = 0; i < values.Length; ++i ) values[i] = readAttribute?.Invoke( attributes[i] );
			var featureInputs = readsFeatures ? features : default;
			lock ( byOverrides )
			{
				if ( last.Matches( featureInputs, values ) ) return last.Variant;
				if ( previous is not null )
				{
					for ( int i = 0; i < previous.Length && previous[i].Variant is not null; i++ )
					{
						var hit = previous[i];
						if ( !hit.Matches( featureInputs, values ) ) continue;
						previous.AsSpan( 0, i ).CopyTo( previous.AsSpan( 1 ) );
						previous[0] = last;
						last = hit;
						return hit.Variant;
					}
				}

				var variant = GetResolved( library, shader, mode, vertex, pixel, compute, features, values );
				RememberExact( featureInputs, values, variant );
				return variant;
			}
		}

		ShaderVariant GetResolved( ShaderLibrary library, ShaderFile shader, ShaderMode mode, StageSelection vertex, StageSelection pixel, StageSelection compute,
			ReadOnlySpan<int> features, ReadOnlySpan<int?> values )
		{
			ShaderStage.CompiledOverride[] rented = null;
			Span<ShaderStage.CompiledOverride> scratch = overrideCapacity <= StackOverrideLimit
				? stackalloc ShaderStage.CompiledOverride[overrideCapacity]
				: (rented = ArrayPool<ShaderStage.CompiledOverride>.Shared.Rent( overrideCapacity ));
			try
			{
				var vs = vertex.ResolveOverrides( features, scratch, names: attributes, values: values );
				var ps = pixel.ResolveOverrides( features, scratch[vs..], names: attributes, values: values );
				var vertexAndPixel = vs + ps;
				var cs = compute.ResolveOverrides( features, scratch[vertexAndPixel..], names: attributes, values: values );
				var key = new ResolvedOverrides( scratch[..(vertexAndPixel + cs)], vs, ps );
				if ( byOverrides.GetAlternateLookup<ResolvedOverrides>().TryGetValue( key, out var variant ) ) return variant;

				variant = new ShaderVariant( library, shader, mode, vertex.Build( library, scratch[..vs] ),
					pixel.Build( library, scratch[vs..vertexAndPixel] ), compute.Build( library, scratch.Slice( vertexAndPixel, cs ) ) );
				byOverrides.Add( new ConstantsKey( key ), variant );
				return variant;
			}
			finally
			{
				if ( rented is not null ) ArrayPool<ShaderStage.CompiledOverride>.Shared.Return( rented );
			}
		}

		internal int Count
		{
			get { lock ( byOverrides ) return byOverrides.Count; }
		}
	}

	/// <summary>Whether materials that resolve to the same variant share it (on); off, each asks for its own. For comparisons.</summary>
	public bool ShareVariants { get; set; } = true;

	/// <summary>Live compiled variants, one per distinct mode, combos and specialization constants.</summary>
	public int VariantCount
	{
		get
		{
			var count = 0;
			foreach ( var (_, entries) in variants )
			{
				lock ( entries )
				{
					foreach ( var cache in entries.Values ) count += cache.Count;
				}
			}
			return count;
		}
	}

	// Mode and combos already match. Only the resolved overrides, with stage boundaries, can differ.
	readonly ref struct ResolvedOverrides
	{
		internal readonly ReadOnlySpan<ShaderStage.CompiledOverride> Values;
		internal readonly int VertexCount, PixelCount, Hash;

		internal ResolvedOverrides( ReadOnlySpan<ShaderStage.CompiledOverride> values, int vertexCount, int pixelCount )
		{
			Values = values;
			VertexCount = vertexCount;
			PixelCount = pixelCount;
			var hash = new HashCode();
			hash.Add( vertexCount );
			hash.Add( pixelCount );
			hash.AddBytes( MemoryMarshal.AsBytes( values ) );
			Hash = hash.ToHashCode();
		}
	}

	sealed class ConstantsKey
	{
		readonly ShaderStage.CompiledOverride[] values;
		readonly int vertexCount, pixelCount, hash;

		internal ConstantsKey( ResolvedOverrides resolved )
		{
			values = resolved.Values.ToArray();
			vertexCount = resolved.VertexCount;
			pixelCount = resolved.PixelCount;
			hash = resolved.Hash;
		}

		internal sealed class Comparer : IEqualityComparer<ConstantsKey>, IAlternateEqualityComparer<ResolvedOverrides, ConstantsKey>
		{
			internal static readonly Comparer Instance = new();
			public bool Equals( ConstantsKey x, ConstantsKey y ) => ReferenceEquals( x, y ) ||
				x.hash == y.hash && x.vertexCount == y.vertexCount && x.pixelCount == y.pixelCount && x.values.AsSpan().SequenceEqual( y.values );
			public bool Equals( ResolvedOverrides x, ConstantsKey y ) =>
				x.VertexCount == y.vertexCount && x.PixelCount == y.pixelCount && x.Values.SequenceEqual( y.values );
			public int GetHashCode( ConstantsKey key ) => key.hash;
			public int GetHashCode( ResolvedOverrides key ) => key.Hash;
			public ConstantsKey Create( ResolvedOverrides key ) => new( key );
		}
	}

	/// <summary>The device module for a shader's SPIR-V, made once per distinct module.</summary>
	internal ShaderHandle Module( ShaderBytecode bytecode, string name, object generation )
	{
		var spirv = bytecode.Shared.Spirv;
		lock ( modules )
		{
			var handles = ModuleEntry( spirv, generation );
			if ( !handles.Original.IsValid ) handles.Original = gpu.CreateShader( spirv, name );
			return handles.Original.WithLifetime( generation );
		}
	}

	ModuleHandles ModuleEntry( byte[] spirv, object generation )
	{
		if ( modulesByBytes.TryGetValue( spirv, out var entry ) )
		{
			if ( !entry.Retiring )
			{
				entry.UsedBy( generation );
				return entry;
			}
			modulesByBytes.Remove( spirv );
		}
		Span<byte> hash = stackalloc byte[32];
		System.Security.Cryptography.SHA256.HashData( spirv, hash );
		var key = new ModuleDigest(
			System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian( hash ),
			System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian( hash[8..] ),
			System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian( hash[16..] ),
			System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian( hash[24..] ) );
		if ( !modules.TryGetValue( key, out entry ) ) modules.Add( key, entry = new() );
		entry.UsedBy( generation );
		modulesByBytes.Add( spirv, entry );
		return entry;
	}

	/// <summary>
	/// A stage's module without its outputs at <paramref name="locations"/> (a bit per location; <see cref="SpirvReflection.WithoutOutputs"/>),
	/// made once per module and locations: for a pipeline whose targets don't take them. The stage's own module where it
	/// has none there or they can't be left out.
	/// </summary>
	public ShaderHandle ModuleWithoutOutputs( ShaderStage stage, uint locations )
	{
		if ( stage?.Bytecode?.Shared.Spirv is not { } spirv || locations == 0 ) return stage?.Module ?? default;
		lock ( modules )
		{
			var handles = ModuleEntry( spirv, (object)stage.Generation ?? stage.Program.Shader );
			var fitted = handles.Fitted ??= new();
			// None made: the stage's own
			if ( !fitted.TryGetValue( locations, out var module ) )
			{
				module = SpirvReflection.WithoutOutputs( spirv, locations ) is { } changed ? gpu.CreateShader( changed, $"{stage} without outputs {locations:x}" ) : default;
				fitted[locations] = module;
			}

			return module.IsValid ? module.WithLifetime( (object)stage.Generation ?? stage.Program.Shader ) : stage.Module;
		}
	}

	/// <summary>A shader's reflection, made once per distinct module.</summary>
	internal SpirvReflection Reflect( ShaderBytecode bytecode ) => reflections.GetValue( bytecode.Shared.Spirv, spirv => SpirvReflection.Read( spirv ) );

	/// <summary>A binding layout for these slots, shared by every variant that has the same set.</summary>
	internal BindingLayoutHandle Layout( List<BindingSlot> slots )
	{
		var key = string.Join( ';', slots.ConvertAll( s => $"{s.Binding},{(int)s.Type},{(int)s.Stages},{s.Count}" ) );
		lock ( layouts )
		{
			if ( layouts.TryGetValue( key, out var layout ) ) return layout;
			layout = gpu.CreateBindingLayout( [.. slots] );
			layouts[key] = layout;
			return layout;
		}
	}

	int moduleSweepGen0 = -1;

	/// <summary>Release shader modules with no remaining source owner, once deferred native builders are idle.</summary>
	public void CollectRetiredShaderModules()
	{
		var collection = GC.CollectionCount( 0 );
		if ( collection == moduleSweepGen0 ) return;
		lock ( modules )
		{
			// Deferred pipeline requests store raw ShaderHandles, not ShaderStages. Never invalidate a queued request.
			bool ready = false;
			foreach ( var (digest, handles) in modules )
			{
				if ( !handles.Unowned() ) continue;
				if ( !ready && !(ready = gpu.WaitForPendingPipelines( TimeSpan.Zero )) ) return;
				modules.Remove( digest );
				handles.Retiring = true;
				DestroyModules( handles );
			}
			moduleSweepGen0 = collection;
		}
	}

	void DestroyModules( ModuleHandles handles )
	{
		if ( handles.Original.IsValid ) gpu.Destroy( handles.Original );
		if ( handles.Fitted is not { } fitted ) return;
		foreach ( var module in fitted.Values )
			if ( module.IsValid ) gpu.Destroy( module );
	}

	/// <summary>Destroy every module and layout made here.</summary>
	public void Dispose()
	{
		Task[] ahead;
		lock ( modulesAhead ) ahead = [.. modulesAhead];
		Task.WaitAll( ahead );
		SaveModuleManifest();
		lock ( modules )
		{
			foreach ( var handles in modules.Values ) DestroyModules( handles );
			modules.Clear();
			modulesByBytes.Clear();
		}

		lock ( layouts )
		{
			foreach ( var layout in layouts.Values ) gpu.Destroy( layout );
			layouts.Clear();
		}
	}
}
