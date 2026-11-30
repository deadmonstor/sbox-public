using System.Collections.Concurrent;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Sandbox.ShaderCompiler;

/// <summary>What <see cref="SlangCompiler.CompileOfflineAsync"/> did with a source.</summary>
public enum OfflineResult
{
	/// <summary>Its offline compile was made from this source and compiler already: nothing to do.</summary>
	UpToDate,

	/// <summary>Compiled and written.</summary>
	Compiled,

	/// <summary>Not a module this compiles (a library module, a <c>.slangh</c>-style include).</summary>
	Skipped,

	/// <summary>Some of it didn't compile; what did is written, the rest compiles in game.</summary>
	Failed,
}

public sealed partial class SlangCompiler
{
	/// <summary>
	/// Compile the Slang <c>.shader</c> at <paramref name="source"/> offline, into its <see cref="SlangOutput"/> (<paramref name="output"/>,
	/// <c>name.shader_c</c> beside it unless given): a surface's or raw module's every pass and layout, or every stage of a pass
	/// module with every combination of its combos' values that its rules allow and that has an entry point, as vfx compiles
	/// a <c>.shader</c>. Nothing is compiled when the output was made from this source and compiler and every file it read is
	/// unchanged. <see cref="CacheFolder"/> is used for what's already compiled. Errors go to <paramref name="log"/>.
	/// </summary>
	/// <remarks>
	/// With <paramref name="vertexDefines"/>, a pass module's vertex stages are also made with each of them set to 1 (as a
	/// device without wave operations in vertex shaders asks for them: <c>BOREALIS_NO_VERTEX_WAVES</c>), so such a device
	/// reads them too instead of compiling at run time.
	/// </remarks>
	public Task<OfflineResult> CompileOfflineAsync( string source, string output = null, Action<string> log = null, IReadOnlyList<string> vertexDefines = null )
		=> CompileOfflineFromInventoryAsync( OnDiskCasing( Path.GetFullPath( source ) ), output, log, vertexDefines );

	// Inventory enumeration already gives every component below the canonicalized root its on-disk spelling.
	internal async Task<OfflineResult> CompileOfflineFromInventoryAsync( string source, string output, Action<string> log, IReadOnlyList<string> vertexDefines = null )
	{
		vertexDefines ??= [];
		output ??= SlangOutput.PathOf( source );
		// A VFX .shader compiles as the module it converts to; one the converter refuses fails with its reason
		string text;
		string original;
		try
		{
			original = File.ReadAllText( source );
			text = ShaderFormat.ModuleText( source, original );
		}
		catch ( ShaderCompileException e )
		{
			log?.Invoke( $"{Path.GetFileName( source )}: {e.Errors}" );
			return OfflineResult.Failed;
		}

		// Read once: its kind and the salt of its identity
		var declaration = ShaderDeclaration.Parse( text );
		var kind = declaration.Kind;
		if ( kind == ShaderModuleKind.None ) return OfflineResult.Skipped;
		var pass = kind == ShaderModuleKind.Pass;
		var raw = kind == ShaderModuleKind.Raw;

		var paths = Paths( source );
		// A compiler that tells checked from unchecked (Unvalidated set) says which made it: an unchecked compile, or one from
		// before this was recorded, isn't a checked one, and a checked run compiles it again. One that never sets it (the
		// engine's own shaders, always checked) keeps the identity it always had
		var checking = Unvalidated is null ? "" : Unvalidated( source ) ? "|unchecked" : "|checked";
		var vertexVariants = !pass || vertexDefines.Count == 0 ? "" : $"|vertex {string.Join( ',', vertexDefines )}";
		// A text the compiler read differently before comments and strings stopped counting keeps no compile from then
		// A surface's offline compile names which passes it holds (SurfaceStages): one made before a change to them is compiled
		// again by build-shaders and the editor, while its entries (keyed by the compiler's identity alone) still serve players
		// A pass module's says how its stages were found (PassStages): one made before is compiled again once, while one made
		// since is current without reading the module, its stages' files among what it read
		var identity = $"{CompileCache.Identity( slangDirectory )}|{(pass ? PassStages : raw ? "raw" : SurfaceStages)}{checking}{vertexVariants}{ShaderDeclaration.CacheSalt( declaration )}|{ShaderCacheFile.DependencyPolicy}";
		if ( SlangOutput.At( output ) is { } existing && existing.Current( identity, text, paths ) )
		{
			// Current, but it may embed less than the package's files it read (made before they were embedded by where they
			// are): its compiles stand, its source is written again whole
			var whole = EmbeddedSources( source, text, paths, existing.DependencyNames );
			if ( existing.Embeds( whole ) ) return OfflineResult.UpToDate;
			existing.Reseal( output, text, whole );
			return OfflineResult.Compiled;
		}

		var entries = new ConcurrentDictionary<string, byte[]>( StringComparer.Ordinal );
		var read = new ConcurrentDictionary<(string, string), bool>();
		var failed = 0;
		var collector = new Action<string, byte[], List<(string Name, string Hash)>>( ( key, bytes, dependencies ) =>
		{
			entries[key] = bytes;
			foreach ( var dependency in dependencies ) read[dependency] = true;
		} );

		// One collector per compiler: an offline compile runs one source at a time per compiler
		// Checked where the caller tells checked from unchecked: a stage cached by an unchecked compile (its key doesn't say)
		// isn't taken, so the check runs and what it finds is told
		var offline = new SlangCompiler( slangDirectory, engineFolders ) { CacheFolder = CacheFolder, UseOffline = false, Warning = Warning, Unvalidated = Unvalidated, ReadsCache = checking != "|checked" };
		offline.saved = collector;
		var jobs = new List<Task>();
		var module = pass ? PassModule.FromText( source, original, searchPaths ) : null;
		if ( pass )
		{
			var vertexFlags = vertexDefines.Where( define => define != "BOREALIS_NO_VERTEX_WAVES" || module.BindingNames().Contains( define ) ).ToArray();
			foreach ( var stage in Enum.GetValues<StageKind>() )
			{
				foreach ( var values in OfflineCombinations( module, stage ) )
				{
					jobs.Add( Report( offline.CompilePassAsync( module, stage, values, CompilePriority.Background() ), stage, values ) );
					if ( stage == StageKind.Vertex )
					{
						foreach ( var define in vertexFlags )
						{
							var with = new Dictionary<string, int>( values ) { [define] = 1 };
							jobs.Add( Report( offline.CompilePassAsync( module, stage, with, CompilePriority.Background() ), stage, with ) );
						}
					}

					if ( jobs.Count < MaxQueuedStages ) continue;
					await Task.WhenAll( jobs ).ConfigureAwait( false );
					jobs.Clear();
				}
			}
		}
		else
		{
			jobs.Add( Report( raw ? offline.CompileRawAsync( source, CompilePriority.Background() ) : offline.CompileSurfaceAsync( source, CompilePriority.Background() ) ) );
		}

		await Task.WhenAll( jobs ).ConfigureAwait( false );
		if ( entries.IsEmpty ) return OfflineResult.Failed;

		// The files that decide which stages it has, whether a compile read them or not (a header whose only entry is under an
		// #if no combination takes yet): an edit to one makes it out of date
		if ( module is not null )
		{
			foreach ( var file in module.StageSources() )
			{
				if ( paths.Name( file ) is { } name ) read[(name, PassCache.FileHash( file ))] = true;
			}
		}

		SlangOutput.Write( output, identity, text, failed == 0, read.Keys, entries, module?.Declarations(), EmbeddedSources( source, text, paths, read.Keys.Select( k => k.Item1 ) ) );
		return failed > 0 ? OfflineResult.Failed : OfflineResult.Compiled;

		async Task Report<T>( Task<T> job, StageKind? stage = null, Dictionary<string, int> values = null )
		{
			try
			{
				await job.ConfigureAwait( false );
			}
			catch ( ShaderCompileException e )
			{
				System.Threading.Interlocked.Increment( ref failed );
				if ( log is not null )
				{
					var what = stage is null ? Path.GetFileName( source ) : $"{Path.GetFileName( source )} {stage} {string.Join( ' ', values.Select( v => $"{v.Key}={v.Value}" ) )}";
					log( $"{what}: {e.Errors}" );
				}
			}
		}
	}

	// Bound the number of stage jobs and their retained inputs per source, independently of the number of sources compiling.
	const int MaxQueuedStages = 32;

	/// <summary><paramref name="path"/> with each part spelled as it is on disk, as far as it exists; as given past that.</summary>
	internal static string OnDiskCasing( string path )
	{
		var root = Path.GetPathRoot( path );
		if ( string.IsNullOrEmpty( root ) ) return path;
		var resolved = root;
		foreach ( var part in path[root.Length..].Split( [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries ) )
		{
			var found = Directory.Exists( resolved ) ? Directory.EnumerateFileSystemEntries( resolved, part ).FirstOrDefault() : null;
			resolved = found ?? Path.Combine( resolved, part );
		}

		return resolved;
	}

	/// <summary>
	/// The kind a surface's offline compile is made as, with the passes it holds: raised with any change to which passes a
	/// surface compiles (2: no translucent colour passes where no material of it can draw translucent).
	/// </summary>
	const string SurfaceStages = "surface;stages 2";

	/// <summary>
	/// What an offline compile embeds (<see cref="SlangOutput.Sources"/>): the module's text, then every file of its package that
	/// its compiles read, so the compiled file alone can be compiled again (<see cref="SlangOutput.SourceOf"/>). Each is named
	/// by its path from the package's root (<see cref="PackageRoot"/>), the module first, so written out they keep the tree
	/// they were in: an include beside it, below it, above it or through the package's content folders finds the same file
	/// (<see cref="PackageFolders"/>). A file is the package's by where it is, not by the name the compile found it under.
	/// Files the engine ships (its folders') aren't: the install has them.
	/// </summary>
	internal List<(string Name, string Text)> EmbeddedSources( string source, string text, DependencyPaths paths, IEnumerable<string> read )
	{
		var root = PackageRoot( source );
		var sources = new List<(string Name, string Text)> { (DependencyPaths.Under( source, root ), text) };
		var names = new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { sources[0].Name };
		foreach ( var name in read.Distinct( StringComparer.Ordinal ).Order( StringComparer.Ordinal ) )
		{
			if ( paths.Resolve( name ) is not { } resolved || !File.Exists( resolved ) ) continue;
			var file = Path.GetFullPath( resolved );
			if ( engineFolders.Exists( f => DependencyPaths.Under( file, f ) is not null ) || DependencyPaths.Under( file, legacyFolder ) is not null ) continue;
			if ( DependencyPaths.Under( file, root ) is not { } embedded || !names.Add( embedded ) ) continue;
			sources.Add( (embedded, File.ReadAllText( file )) );
		}

		return sources;
	}

	/// <summary>
	/// The root of the package the module at <paramref name="source"/> is in: the innermost content root holding it (a
	/// project's assets), or, outside every one, its own folder.
	/// </summary>
	static string PackageRoot( string source ) =>
		ContentRoots.Where( r => !string.IsNullOrEmpty( r ) && DependencyPaths.Under( source, r ) is not null ).Select( r => Path.GetFullPath( r ).TrimEnd( '\\', '/' ) ).OrderByDescending( r => r.Length ).FirstOrDefault()
		?? Path.GetDirectoryName( source );

	/// <summary>
	/// The combinations of a pass module's combos that <see cref="CompileOfflineAsync"/> compiles for a stage: one mode at a
	/// time, what the rules allow, with an entry point.
	/// </summary>
	public static IEnumerable<Dictionary<string, int>> OfflineCombinations( PassModule module, StageKind stage )
	{
		if ( !module.MayHave( stage ) ) yield break;
		var combos = module.Combos( stage );
		var values = combos.ToDictionary( c => c.Name, c => c.Min );
		var modes = combos.Where( IsMode ).ToArray();
		var other = combos.Where( c => !IsMode( c ) ).ToArray();

		// The default mode, then each non-default mode value individually. No tuple with two active modes is legal.
		foreach ( var legal in InMode() ) yield return legal;
		foreach ( var mode in modes )
		{
			for ( int value = mode.Min; value < mode.Max; )
			{
				values[mode.Name] = ++value;
				foreach ( var legal in InMode() ) yield return legal;
			}
			values[mode.Name] = mode.Min;
		}

		// A mode can define a macro that this stage reads without declaring it as a combo.
		var extraModes = new HashSet<string>( StringComparer.Ordinal );
		var ranges = combos.ToDictionary( c => c.Name );
		foreach ( var (_, arguments) in module.Standalone ? module.Modes : PassModule.LegacyModes( module.Text ) )
		{
			if ( arguments.Any( a => a.StartsWith( '"' ) ) || arguments.All( values.ContainsKey ) ) continue;
			var fixedValues = arguments.ToHashSet( StringComparer.Ordinal );
			if ( !extraModes.Add( string.Join( ';', fixedValues.Order( StringComparer.Ordinal ) ) ) ) continue;
			foreach ( var name in fixedValues )
				values[name] = ranges.TryGetValue( name, out var declared ) ? Math.Clamp( 1, declared.Min, declared.Max ) : 1;
			foreach ( var legal in InMode( fixedValues ) ) yield return legal;
			foreach ( var name in fixedValues ) values.Remove( name );
			foreach ( var combo in combos )
				if ( fixedValues.Contains( combo.Name ) ) values[combo.Name] = combo.Min;
		}

		IEnumerable<Dictionary<string, int>> InMode( HashSet<string> fixedValues = null )
		{
			var choices = fixedValues is null ? other : other.Where( c => !fixedValues.Contains( c.Name ) ).ToArray();
			var rules = OfflineRules( module, stage, choices );
			if ( !Possible( rules, values, -1 ) ) yield break;

			var advance = new bool[choices.Length];
			for ( int depth = 0; depth >= 0; )
			{
				if ( depth == choices.Length )
				{
					if ( module.Has( stage, values ) ) yield return new( values );
					depth--;
					continue;
				}

				var combo = choices[depth];
				if ( advance[depth] )
				{
					var value = values[combo.Name];
					if ( value == combo.Max )
					{
						values[combo.Name] = combo.Min;
						advance[depth--] = false;
						continue;
					}
					values[combo.Name] = value + 1;
				}
				advance[depth] = true;
				if ( Possible( rules, values, depth ) ) depth++;
			}
		}
	}

	readonly record struct OfflineRuleArgument( string Expression, int Depth, bool Plain )
	{
		internal bool True( IReadOnlyDictionary<string, int> values ) =>
			Plain && values.TryGetValue( Expression, out var value ) ? value != 0 : PassPreprocessor.Evaluate( Expression, values ) is { } result && result != "0";
	}

	[GeneratedRegex( @"[\p{L}_][\p{L}\p{Nd}_]*" )]
	private static partial Regex RuleSymbol();

	// An expression is conclusive only after every mutable combo it reads has been assigned.
	static (bool Requires, OfflineRuleArgument[] Arguments)[] OfflineRules( PassModule module, StageKind stage, PassCombo[] choices )
	{
		var source = module.DynamicRules( stage );
		if ( source.Count == 0 ) return [];
		var depth = new Dictionary<string, int>( choices.Length, StringComparer.Ordinal );
		for ( int i = 0; i < choices.Length; i++ ) depth.Add( choices[i].Name, i );

		var result = new List<(bool, OfflineRuleArgument[])>( source.Count );
		foreach ( var (kind, arguments) in source )
		{
			if ( kind is not ("Allow1" or "Requires1") || arguments.Length == 0 ) continue;
			var checks = new OfflineRuleArgument[arguments.Length];
			for ( int i = 0; i < checks.Length; i++ )
			{
				var expression = arguments[i];
				var last = -1;
				var plain = false;
				foreach ( Match word in RuleSymbol().Matches( expression ) )
				{
					last = Math.Max( last, depth.GetValueOrDefault( word.Value, -1 ) );
					plain |= word.Length == expression.Length;
				}
				checks[i] = new( expression, last, plain );
			}
			result.Add( (kind == "Requires1", checks) );
		}
		return result.ToArray();
	}

	static bool Possible( (bool Requires, OfflineRuleArgument[] Arguments)[] rules, IReadOnlyDictionary<string, int> values, int depth )
	{
		foreach ( var (requires, args) in rules )
		{
			if ( requires )
			{
				if ( args[0].Depth > depth || !args[0].True( values ) ) continue;
				for ( int i = 1; i < args.Length; i++ )
					if ( args[i].Depth <= depth && !args[i].True( values ) ) return false;
			}
			else
			{
				var set = 0;
				foreach ( var arg in args )
					if ( arg.Depth <= depth && arg.True( values ) && ++set > 1 ) return false;
			}
		}
		return true;
	}

	/// <summary>
	/// The kind a pass module's offline compile records in its identity: how its stages were found. <c>pass</c> before stages
	/// only combinations between the combo extremes have were found, <c>pass+stages</c> while only vertex and pixel ones were
	/// and the files deciding them weren't recorded; each of those is compiled again once.
	/// </summary>
	internal const string PassStages = "pass+stages2";

	/// <summary>Whether more than one mode's combo (<c>S_MODE_*</c>) is set: no mode draws with two.</summary>
	internal static bool OtherModes( IReadOnlyList<PassCombo> combos, Dictionary<string, int> values ) =>
		combos.Count( c => IsMode( c ) && values[c.Name] != c.Min ) > 1;

	static bool IsMode( PassCombo combo ) => combo.Feature is null && combo.Name.StartsWith( "S_MODE_", StringComparison.Ordinal );
}
