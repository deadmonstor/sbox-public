using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Borealis.Source2.Materials;
using Borealis.Source2.Shaders;
using Sandbox.ShaderCompiler;

namespace Borealis.Backend;

public sealed partial class PassModules
{
	/// <summary>What <see cref="CompileMounted(string, IEnumerable{string})"/> did with a package's shaders.</summary>
	public sealed record MountedShaders( int Files, int Modules, int Stages, int Failed, int NoModule, TimeSpan Elapsed );

	/// <summary>The most stages a mount starts: past it, the rest compile when they first draw.</summary>
	public static int MaxMountStages { get; set; } = 512;

	/// <summary>The most feature combinations of one shader a mount starts, the ones most of the package's materials use first.</summary>
	public const int MaxMountFeatureSets = 8;

	/// <summary>The most materials a mount reads to learn which feature combinations its shaders draw.</summary>
	const int MaxMountMaterials = 4096;

	/// <summary>
	/// Start compiling, on the compile threads, what a package's outdated shaders (<see cref="ShaderFile.Outdated"/>, compiled by
	/// an older engine) draw first. <paramref name="files"/> are the package's <c>.shader_c</c> files and its <c>.vmat_c</c>
	/// materials: for each shader, the module made from its embedded source, and its stages for each feature combination
	/// the package's materials give it (the most used first; features at their first values when none does), every game mode's
	/// (the default mode first, then depth, then the rest; never the tools' modes) with dynamic combos at their first values,
	/// at most <see cref="MaxMountStages"/> in all. They queue behind compiles a draw is waiting for, and a draw that asks for
	/// one still queued moves it ahead of the rest and takes its result: the first frames draw what the mount compiled, with
	/// nothing compiled twice. A package calls it as it mounts, so its shaders compile behind the loading screen
	/// (<see cref="Compiling"/> counts them) instead of on first draw. A stage that doesn't compile is told once
	/// (<see cref="Error"/>) and its shader draws the error shader, as on draw. Files that aren't outdated, can't be read or
	/// have no module are left alone. The task ends when every stage is compiled or failed.
	/// </summary>
	public Task<MountedShaders> CompileMounted( string package, IEnumerable<string> files )
	{
		var all = files.ToList();
		var materials = all.Where( IsMaterial ).Take( MaxMountMaterials ).ToList();
		return CompileMounted( package, all.Where( f => !IsMaterial( f ) ).ToList(), () => ReadMaterials( materials ) );
	}

	static bool IsMaterial( string file ) => file.EndsWith( ".vmat_c", StringComparison.OrdinalIgnoreCase );

	static IEnumerable<MaterialFile> ReadMaterials( IEnumerable<string> files )
	{
		foreach ( var file in files )
		{
			MaterialFile material;
			try
			{
				material = MaterialFile.Load( file );
			}
			catch ( Exception e ) when ( e is InvalidDataException or IOException or EndOfStreamException or UnauthorizedAccessException or FormatException or ArgumentException )
			{
				continue;
			}

			if ( material?.Shader is not null ) yield return material;
		}
	}

	/// <summary>
	/// <see cref="CompileMounted(string, IEnumerable{string})"/> with the package's materials given (read on the worker, by
	/// <paramref name="materials"/>).
	/// </summary>
	internal Task<MountedShaders> CompileMounted( string package, IReadOnlyList<string> compiledFiles, Func<IEnumerable<MaterialFile>> materials )
	{
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		var generation = FilesGeneration;
		return Task.Run( async () =>
		{
			// Each shader's feature combinations, by the name its materials give it, with how many materials use each
			var used = new Dictionary<string, List<MaterialFile>>( StringComparer.OrdinalIgnoreCase );
			foreach ( var material in materials?.Invoke() ?? [] )
			{
				var stem = Stem( material.Shader );
				if ( !used.TryGetValue( stem, out var list ) ) used[stem] = list = [];
				list.Add( material );
			}

			var planned = new List<(int Rank, int Set, PassModule Module, string Shader, StageKind Kind, Dictionary<string, int> Values)>();
			var best = new Dictionary<string, int>( StringComparer.Ordinal );
			int modules = 0, noModule = 0;
			foreach ( var file in compiledFiles )
			{
				ShaderFile shader;
				try
				{
					shader = ShaderFile.LoadOutdated( file );
				}
				catch ( Exception e ) when ( e is InvalidDataException or IOException or EndOfStreamException )
				{
					continue;
				}

				if ( shader.Outdated is null ) continue;
				if ( EmbeddedModule( shader ) is not { } module )
				{
					noModule++;
					continue;
				}

				modules++;
				// A shader no material names is compiled at its features' first values, after every combination a material uses
				var materialsOf = used.GetValueOrDefault( Stem( file ) );
				var sets = FeatureSets( shader, materialsOf );
				var offset = materialsOf is { Count: > 0 } ? 0 : MaxMountFeatureSets;
				for ( int set = 0; set < sets.Count; set++ )
				{
					foreach ( var (rank, kind, values) in MountStages( module, shader, VertexWaves, sets[set] ) )
					{
						// A stage two combinations or modes share keeps the earliest place either gives it
						var key = StageKey( module, kind, values );
						var entry = (rank, set + offset, module, Path.GetFileName( file ), kind, values);
						if ( !best.TryGetValue( key, out var at ) )
						{
							best[key] = planned.Count;
							planned.Add( entry );
						}
						else if ( Order( entry ).CompareTo( Order( planned[at] ) ) < 0 ) planned[at] = entry;
					}
				}
			}

			// The default mode of every shader's most used combination first, so a first frame's draws are the first done
			var started = new List<(PassModule Module, string Shader, string Key, Task<CompiledPassStage> Task)>();
			foreach ( var (_, _, module, shader, kind, values) in planned.OrderBy( Order ).Take( MaxMountStages ) )
			{
				var key = StageKey( module, kind, values );
				if ( StartForMount( module, kind, values ) is { } task ) started.Add( (module, shader, key, task) );
			}

			var failedStages = 0;
			foreach ( var (module, shader, key, task) in started )
			{
				try
				{
					await task.ConfigureAwait( false );
				}
				catch ( ShaderCompileException e )
				{
					failedStages++;
					var identity = IdentityOf( module );
					lock ( stageGate )
					{
						if ( identity.Running.TryGetValue( key, out var running ) && ReferenceEquals( running.Task, task ) )
						{
							identity.Failed[key] = (e, generation);
							identity.Running.Remove( key );
						}
					}

					bool first;
					lock ( reported ) first = reported.Add( $"{module.Path}|{e.Errors}" );
					if ( first ) Error?.Invoke( $"{package}: {shader} doesn't compile from its embedded source, so it draws the error shader: {FirstLine( e.Errors )}" );
				}
			}

			return new MountedShaders( compiledFiles.Count, modules, started.Count, failedStages, noModule, System.Diagnostics.Stopwatch.GetElapsedTime( start ) );
		} );
	}

	/// <summary>
	/// Where a planned stage comes in a mount: every stage of a combination some material uses (any mode) before any of a
	/// shader no material names, then by mode (default, depth, the rest), then by how many materials use the combination.
	/// </summary>
	internal static (int Speculative, int Rank, int Set) Order( (int Rank, int Set, PassModule Module, string Shader, StageKind Kind, Dictionary<string, int> Values) p ) =>
		(p.Set >= MaxMountFeatureSets ? 1 : 0, p.Rank, p.Set);

	/// <summary>A shader's name as a package's files and materials both give it: <c>shaders/x.shader</c> and <c>x.0123abcd.shader_c</c> are <c>x</c>.</summary>
	static string Stem( string path ) => Path.GetFileName( path.Replace( '\\', '/' ) ).Split( '.' )[0];

	/// <summary>
	/// The feature combinations a mount compiles a shader for: each distinct one of <paramref name="materials"/> (after the
	/// shader's feature rules, as a material takes them), the most used first, at most <see cref="MaxMountFeatureSets"/>;
	/// every feature at its first value when no material names the shader.
	/// </summary>
	internal static List<int[]> FeatureSets( ShaderFile shader, IReadOnlyList<MaterialFile> materials )
	{
		if ( materials is not { Count: > 0 } ) return [[]];
		return materials.Select( m => BackendMaterial.FeatureValues( shader, m ) )
			.GroupBy( f => string.Join( ',', f ) )
			.OrderByDescending( g => g.Count() )
			.Take( MaxMountFeatureSets )
			.Select( g => g.First() )
			.ToList();
	}

	/// <summary>
	/// Each mode's stages of a module with features and dynamic combos at their first values, as a first draw asks for them;
	/// <paramref name="vertexWaves"/> is whether the device has wave operations in vertex shaders (<see cref="NoVertexWaves"/>).
	/// </summary>
	public static IEnumerable<(StageKind Kind, Dictionary<string, int> Values)> FirstStages( PassModule module, ShaderFile shader, bool vertexWaves ) =>
		MountStages( module, shader, vertexWaves, [] ).Select( s => (s.Kind, s.Values) );

	/// <summary>
	/// A module's stages for one feature combination (<paramref name="features"/>, by the shader's feature index; missing ones
	/// at their first values) in each game mode, with dynamic combos at their first values, and each mode's rank: 0 for the
	/// default mode, 1 for depth, 2 for the rest. The tools' modes (<c>Tools*</c>: wireframe, visualisers) aren't drawn by a
	/// game and are left to their first draw.
	/// </summary>
	internal static IEnumerable<(int Rank, StageKind Kind, Dictionary<string, int> Values)> MountStages( PassModule module, ShaderFile shader, bool vertexWaves, int[] features )
	{
		var featureValues = FeatureValues( module, shader, features );
		// A stage two modes share (a vertex stage of Depth and Default) is given once, with the better mode's rank
		var found = new List<(int Rank, StageKind Kind, Dictionary<string, int> Values)>();
		var at = new Dictionary<string, int>( StringComparer.Ordinal );
		foreach ( var mode in shader.Modes.Count > 0 ? shader.Modes : [new ShaderMode { Name = "Default", Fallback = "", Settings = [] }] )
		{
			if ( ModeRank( mode ) is not { } rank ) continue;
			var settings = Settings( mode );
			foreach ( var kind in new[] { StageKind.Vertex, StageKind.Pixel, StageKind.Compute } )
			{
				if ( !module.Has( kind ) ) continue;
				var values = StageValues( module, kind, settings, featureValues, null );
				if ( !module.Has( kind, values ) ) continue;
				if ( kind == StageKind.Vertex && !vertexWaves && module.BindingNames().Contains( NoVertexWaves ) ) values[NoVertexWaves] = 1;
				var key = StageKey( module, kind, values );
				if ( !at.TryGetValue( key, out var i ) )
				{
					at[key] = found.Count;
					found.Add( (rank, kind, values) );
				}
				else if ( rank < found[i].Rank ) found[i] = (rank, kind, values);
			}
		}

		return found;
	}

	/// <summary>When a mount compiles a mode's stages (<see cref="MountStages"/>): 0 first; null not at all.</summary>
	static int? ModeRank( ShaderMode mode ) => mode.Name switch
	{
		_ when mode.Name.StartsWith( "Tools", StringComparison.OrdinalIgnoreCase ) => null,
		_ when mode.Name.Equals( "Default", StringComparison.OrdinalIgnoreCase ) || mode.Name.Equals( "Forward", StringComparison.OrdinalIgnoreCase ) => 0,
		_ when mode.Name.Equals( "Depth", StringComparison.OrdinalIgnoreCase ) => 1,
		_ => 2,
	};

	static string FirstLine( string errors ) =>
		(errors.Split( '\n' ).FirstOrDefault( l => l.Contains( "error", StringComparison.OrdinalIgnoreCase ) ) ?? errors.Split( '\n' ).FirstOrDefault( l => l.Trim().Length > 0 ) ?? "").Trim();
}
