using Borealis.Gpu;
using Borealis.Source2;
using Borealis.Source2.Materials;
using Borealis.Source2.Shaders;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Borealis.Backend;

/// <summary>
/// Borealis's <see cref="GpuDevice"/> on <see cref="Borealis.Gpu.Device"/>: resources map one-to-one onto Borealis.Gpu's, and
/// materials are s&amp;box's own - compiled shaders, materials and textures read by Borealis.Source2 from the game's
/// content. What it can't do yet (morphs, engine compute shaders with parameters) draws nothing. See
/// docs/reference/borealis-gpu.md.
/// </summary>
public sealed partial class BackendDevice : GpuDevice, IDisposable
{
	readonly Stopwatch clock = Stopwatch.StartNew();
	readonly Dictionary<string, GpuTexture> loadedTextures = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, GpuMaterial> sharedMaterials = new( StringComparer.OrdinalIgnoreCase );

	// Materials freed since the last frame's start, whose GPU-driven records are forgotten then (GpuDrivenTables.ForgetMaterials)
	readonly HashSet<GpuMaterial> freedMaterials = new( ReferenceEqualityComparer.Instance );
	// Materials their owners let go of on any thread (ReleaseMaterial, from a finalizer), freed with those at the next frame's
	// start. Detached when the device is disposed: a release racing the disposal lands in a queue nothing holds any more
	System.Collections.Concurrent.ConcurrentQueue<GpuMaterial> releasedMaterials = new();
	readonly List<GpuMaterial> freedFallbacks = new();

	/// <summary>Set by tests: every material freed at a frame's start (its records forgotten, its objects retired) is added.</summary>
	internal List<GpuMaterial> RetiredMaterials { get; set; }

	/// <summary>Released materials waiting for the next frame's start, for the tests.</summary>
	internal int PendingMaterialReleases => Volatile.Read( ref releasedMaterials )?.Count ?? 0;
	readonly Dictionary<IntPtr, SyncPoint> semaphores = new();
	readonly Dictionary<IntPtr, BufferHandle> constantBuffers = new();
	readonly List<(SyncPoint Point, BufferHandle Buffer, int Bytes, GpuReadback Callback)> readbacks = new();
	readonly System.Collections.Concurrent.ConcurrentDictionary<PipelineKey, Lazy<PipelineHandle>> pipelines = new();
	readonly System.Collections.Concurrent.ConcurrentQueue<(ShaderFile Shader, ShaderVariant Variant)> retiredPipelines = new();
	readonly Dictionary<VertexLayout, VertexLayout> layouts = new();
	long nextHandle;
	int vertexCache;

	/// <summary>The Borealis.Gpu device it renders with.</summary>
	public Device Gpu { get; }

	/// <summary>Where compiled shaders, materials and textures are read from.</summary>
	public ContentFiles Content { get; }

	/// <summary>s&amp;box's compiled shaders, their modules and binding layouts.</summary>
	internal ShaderLibrary Shaders { get; }

	/// <summary>What's bound where nothing else is: black textures, zeroed buffers, the default vertex stream.</summary>
	internal ShaderDefaults Defaults { get; }

	/// <summary>
	/// Draw models and dispatch compute through material objects (persistent sets, constants written once), which is the
	/// default. Off binds by reflection every draw: the reference the tests compare against. See
	/// docs/reference/borealis-materials.md.
	/// </summary>
	public bool MaterialObjects { get; set; } = true;

	/// <summary>
	/// Depth-only draws whose vertex shader reads nothing but positions fetch them from a positions-only copy of the mesh's
	/// vertices (12 bytes a vertex) rather than the full vertices: on Construct the prepass reads 72 MB instead of 158 MB and
	/// is 0.15 ms faster. Models loaded while it's on get the copy (<see cref="PositionStreamBytes"/>). Off unless
	/// <c>-position-streams</c>: on Aftera the copies took 564 MiB of video memory, and drawing from them was no faster than
	/// from the full vertices (GPU time within a millisecond's noise either way, at the same view).
	/// </summary>
	public bool PositionStreams { get; set; } = HasSwitch( "-position-streams" );

	/// <summary>Bytes of positions-only vertex copies made (<see cref="PositionStreams"/>).</summary>
	public long PositionStreamBytes;

	/// <summary>The material objects drawn so far: the one material binding service of this device.</summary>
	internal MaterialObjectCache MaterialCache
	{
		get
		{
			if ( materialCache is { } cache ) return cache;
			lock ( pipelines ) return materialCache ??= new MaterialObjectCache( Gpu, Defaults );
		}
	}

	MaterialObjectCache materialCache;

	/// <summary>Material objects made so far and descriptor sets they wrote, for benchmarks and tests.</summary>
	public (int Objects, int SetsWritten) MaterialObjectStats => materialCache is null ? default : (materialCache.Count, materialCache.SetsWritten);

	/// <summary>Drop a material's objects; they're made again when it next draws. Changing a material does this itself.</summary>
	public void InvalidateMaterial( GpuMaterial material ) => materialCache?.Invalidate( material );

	/// <summary>
	/// Read a loaded material's compiled file (and its shader and textures) again, after it changed on disk; draws pick
	/// the new one up. Values set in code stay. Call between frames. False when it isn't loaded.
	/// </summary>
	public bool ReloadMaterial( string path )
	{
		materialReadRevisions.AddOrUpdate( path, 1, static ( _, previous ) => unchecked(previous + 1) );
		readMaterials.TryRemove( path, out _ );
		// Asked of every reloaded material path: read only those loaded here
		lock ( sharedMaterials )
		{
			if ( !sharedMaterials.ContainsKey( path ) ) return false;
		}

		var file = Content.TryRead( path ) is { } data ? ReadMaterial( data ) : null;
		if ( file is not null )
			foreach ( var texture in file.Textures.Values )
				if ( !string.IsNullOrEmpty( texture ) ) QueueTextureRefresh( texture );
		return ReloadMaterialFrom( path, file );
	}

	/// <summary>
	/// <see cref="ReloadMaterial(string)"/> with the file read (null when it isn't there or can't be read). The textures the
	/// reload reads are held by the material and its two-sided copy each, and replace the ones they held once it took them.
	/// </summary>
	internal bool ReloadMaterialFrom( string path, MaterialFile file )
	{
		GpuMaterial loaded, twoSided;
		ContentLife life;
		lock ( sharedMaterials )
		{
			if ( !sharedMaterials.TryGetValue( path, out loaded ) ) return false;
			twoSidedMaterials.TryGetValue( path, out twoSided );
			life = LifeOf( path );
		}

		// Read outside the lock, each into its own set, so a reload that fails or a material released meanwhile lets go of
		// what it read
		var holds = new List<string>();
		var twoSidedHolds = twoSided is null ? null : new List<string>();
		Reloaded reloaded;
		try
		{
			reloaded = ReloadFileMaterial( path, file, loaded, twoSided, holds, twoSidedHolds );
		}
		catch
		{
			// A texture that couldn't be read (thrown once, then drawn as the placeholder): nothing took what was read
			ReleaseTextures( [.. holds, .. twoSidedHolds ?? []] );
			throw;
		}

		List<string> release = null;
		lock ( sharedMaterials )
		{
			if ( reloaded != Reloaded.None && materialLives.GetValueOrDefault( path ) == life && sharedMaterials.GetValueOrDefault( path ) == loaded )
			{
				release = life.Textures;
				life.Textures = holds;
				holds = null;
				Retire( life, (loaded as SurfaceMaterial)?.Fallback, ref release );
				if ( reloaded == Reloaded.Both && twoSidedMaterials.GetValueOrDefault( path ) == twoSided )
				{
					Retire( life, twoSided, ref release );
					Retire( life, (twoSided as SurfaceMaterial)?.Fallback, ref release );
					(life.Holds ??= new())[twoSided] = twoSidedHolds;
					twoSidedHolds = null;
				}
			}
		}

		ReleaseTextures( [.. release ?? [], .. holds ?? [], .. twoSidedHolds ?? []] );
		return reloaded != Reloaded.None;
	}

	// Under sharedMaterials' lock: an owner's own holds, added to what's let go
	static void Retire( ContentLife life, GpuMaterial owner, ref List<string> release )
	{
		if ( owner is null || life.Holds is null || !life.Holds.Remove( owner, out var held ) ) return;
		(release ??= new()).AddRange( held );
	}

	enum Reloaded { None, One, Both }

	/// <summary>
	/// <paramref name="loaded"/> and its two-sided copy from <paramref name="file"/>: the textures each reads held in
	/// <paramref name="holds"/> and <paramref name="twoSidedHolds"/>. Which of them took it.
	/// </summary>
	Reloaded ReloadFileMaterial( string path, MaterialFile file, GpuMaterial loaded, GpuMaterial twoSided, List<string> holds, List<string> twoSidedHolds )
	{
		if ( loaded is ConvertedMaterial converted ) return ReloadConverted( path, file, converted, twoSided as ConvertedMaterial, holds, twoSidedHolds );
		if ( loaded is not BackendMaterial material ) return Reloaded.None;
		var asked = file is null ? null : new AskedFor( path, file );
		ShaderFile shader = null;
		string why = file is null ? "isn't there or can't be read here, so it draws nothing" : null;
		if ( file is not null ) file = WithShader( path, file, out shader, ref why );

		// Every texture read before either takes any, so one that can't be read leaves both as they were
		var copy = twoSided as BackendMaterial;
		var textures = file is null ? null : HeldTextures( file, holds );
		var copyTextures = file is null || copy is null ? null : HeldTextures( file, twoSidedHolds );
		material.Reload( shader, file, textures );
		material.FellBack = why;
		lock ( tracked ) tracked.AddOrUpdate( material, asked );

		// Its two-sided copy (LoadTwoSidedMaterial) with it, keeping the feature set in code
		if ( copy is null ) return Reloaded.One;
		copy.Reload( shader, file, copyTextures );
		copy.FellBack = why;
		lock ( tracked ) tracked.AddOrUpdate( copy, asked );
		return Reloaded.Both;
	}

	/// <summary>
	/// <see cref="ReloadMaterial(string)"/> of a material drawn as a surface: its fields and textures from the file again, in place,
	/// and its <c>.shader</c> material for what the surface can't draw with it; its two-sided copy with it, when that's drawn
	/// as the same surface. Only the textures a field takes are read. None when the file can't be read or names a shader
	/// drawn as another surface, or none: what holds it keeps drawing what it had.
	/// </summary>
	Reloaded ReloadConverted( string path, MaterialFile file, ConvertedMaterial converted, ConvertedMaterial twoSided, List<string> holds, List<string> twoSidedHolds )
	{
		if ( file is null ) return Reloaded.None;
		var tier = Surfaces;
		if ( tier.ConversionFor( file.Shader ) is not { } surface || tier.Layout( surface ) is not { } compiled || compiled.Path != converted.Shader ) return Reloaded.None;

		var ruled = WithFeatureRules( file );
		var rules = ConvertedMaterial.RulesFor( compiled, ruled.Shader );
		var shader = converted.Fallback is not null || twoSided?.Fallback is not null ? Shaders.Load( file.Shader ) : null;
		if ( twoSided?.Shader != compiled.Path ) twoSided = null;

		// Every texture the fields take, and the .shader materials', read before any material takes one: one that can't be
		// read leaves them all as they were
		var textures = Prepare( converted, holds );
		var twoSidedTextures = twoSided is null ? default : Prepare( twoSided, twoSidedHolds );
		Apply( converted, textures );
		if ( twoSided is null ) return Reloaded.One;
		Apply( twoSided, twoSidedTextures );
		return Reloaded.Both;

		(Dictionary<string, GpuTexture> Fields, Dictionary<string, BackendTexture> Fallback) Prepare( ConvertedMaterial material, List<string> held )
		{
			var fields = new Dictionary<string, GpuTexture>( StringComparer.OrdinalIgnoreCase );
			var outer = collectingTextures;
			collectingTextures = held;
			try
			{
				foreach ( var texture in ConvertedMaterial.TexturesTaken( ruled, compiled.Material ) )
				{
					if ( !fields.ContainsKey( texture ) ) fields[texture] = MaterialTextureFile( texture );
				}
			}
			finally
			{
				collectingTextures = outer;
			}

			return (fields, material.Fallback is null || shader is null ? null : HeldTextures( file, held ));
		}

		void Apply( ConvertedMaterial material, (Dictionary<string, GpuTexture> Fields, Dictionary<string, BackendTexture> Fallback) textures )
		{
			material.Reload( compiled, ruled, rules, textures.Fields.GetValueOrDefault );
			if ( material.Fallback is not { } fallback ) return;
			fallback.Reload( shader, file, textures.Fallback );
			lock ( tracked ) tracked.AddOrUpdate( fallback, new AskedFor( path, file ) );
		}
	}

	long refreshedSurfaceSchemas;

	void RefreshConvertedMaterials( SurfaceShaders tier )
	{
		var revision = tier.SourceRevision;
		if ( refreshedSurfaceSchemas == revision ) return;
		refreshedSurfaceSchemas = revision;
		List<(string Path, ConvertedMaterial Material)> candidates = null;
		lock ( sharedMaterials )
		{
			foreach ( var (path, material) in sharedMaterials )
				if ( material is ConvertedMaterial converted ) (candidates ??= new()).Add( (path, converted) );
		}
		if ( candidates is null ) return;
		foreach ( var (path, material) in candidates )
		{
			var file = material.File;
			if ( tier.ConversionFor( file.Shader ) is not { } surface || tier.Layout( surface ) is not { } compiled || ReferenceEquals( material.Schema, compiled ) ) continue;
			ReloadMaterialFrom( path, file );
		}
	}

	// A file's textures, each held in holds (pinned when it's null)
	Dictionary<string, BackendTexture> HeldTextures( MaterialFile file, List<string> holds )
	{
		var outer = collectingTextures;
		collectingTextures = holds;
		try
		{
			return Textures( file );
		}
		finally
		{
			collectingTextures = outer;
		}
	}

	/// <summary>
	/// Every material this device made that draws with <paramref name="shaderPath"/>'s shader takes it again, after that shader
	/// was compiled again while running (<see cref="ShaderLibrary.Add"/>): they hold the shader they loaded, not its path.
	/// Their files, textures and values set in code stay. Materials whose file names the shader but that fell back to the
	/// error material when it wouldn't load are made from their file again. How many. Call between frames.
	/// </summary>
	public int ReloadMaterialsOfShader( string shaderPath )
	{
		var key = shaderPath.Replace( '\\', '/' );
		if ( key.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) key = key[..^2];
		if ( Shaders.Load( key ) is not { } shader ) return 0;

		// A file shader is named by its full path, an added one by its relative path
		static bool Names( string name, string key )
		{
			name = name.Replace( '\\', '/' );
			if ( name.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) name = name[..^2];
			return name.Equals( key, StringComparison.OrdinalIgnoreCase ) || name.EndsWith( "/" + key, StringComparison.OrdinalIgnoreCase );
		}

		List<BackendMaterial> reload = null;
		List<(BackendMaterial Material, AskedFor Asked)> remake = null;
		lock ( tracked )
		{
			foreach ( var (material, value) in tracked )
			{
				if ( ReferenceEquals( material.Shader, shader ) ) continue;
				if ( value is AskedFor { File.Shader: { } wanted } asked && Names( wanted, key ) && (material.Shader is null || !ReferenceEquals( material.File, asked.File )) ) (remake ??= new()).Add( (material, asked) );
				else if ( material.Shader is { Name: { } name } && Names( name, key ) ) (reload ??= new()).Add( material );
			}
		}

		foreach ( var material in reload ?? [] )
		{
			retiredPipelines.Enqueue( (material.Shader, null) );
			material.Reload( shader, material.File, material.Textures );
		}
		foreach ( var (material, asked) in remake ?? [] )
		{
			var file = WithShader( asked.Path, asked.File, out var loaded );
			if ( ReferenceEquals( file, asked.File ) ) MaterialFallbacks.TryRemove( asked.Path, out _ );

			// A material a path's draws hold (it, its two-sided copy or their .shader materials) holds the textures it reads
			// now in place of the ones it read before; any other pins them, as it did when it was made
			var life = HeldBy( asked.Path, material );
			var holds = life is null ? null : new List<string>();
			Dictionary<string, BackendTexture> textures;
			try
			{
				textures = HeldTextures( file, holds );
			}
			catch
			{
				if ( holds is not null ) ReleaseTextures( holds );
				throw;
			}

			material.Reload( loaded, file, textures );
			if ( holds is null ) continue;
			List<string> release = holds;
			lock ( sharedMaterials )
			{
				if ( HeldBy( asked.Path, material ) == life )
				{
					// The path's own .shader material's are the ones it was made with; any other's are its own
					if ( ReferenceEquals( sharedMaterials.GetValueOrDefault( asked.Path ), material ) ) (release, life.Textures) = (life.Textures, holds);
					else
					{
						release = null;
						Retire( life, material, ref release );
						(life.Holds ??= new())[material] = holds;
					}
				}
			}

			if ( release is not null ) ReleaseTextures( release );
		}

		return (reload?.Count ?? 0) + (remake?.Count ?? 0);
	}

	/// <summary>
	/// Every material this device made that draws with <paramref name="replaced"/> takes <paramref name="now"/> in its place
	/// (its path found another shader: a mount changed what it finds, or its file was rewritten). Their files, textures and
	/// values set in code stay. How many.
	/// </summary>
	internal int ReloadMaterialsOfShader( ShaderFile replaced, ShaderFile now )
	{
		if ( replaced is null || now is null || ReferenceEquals( replaced, now ) ) return 0;
		List<BackendMaterial> reload = null;
		lock ( tracked )
		{
			foreach ( var (material, _) in tracked )
			{
				if ( ReferenceEquals( material.Shader, replaced ) ) (reload ??= new()).Add( material );
			}
		}

		retiredPipelines.Enqueue( (replaced, null) );
		foreach ( var material in reload ?? [] ) material.Reload( now, material.File, material.Textures );
		return reload?.Count ?? 0;
	}

	// What a material made from the file at path holds its textures with: the path's when its draws hold the material, its
	// two-sided copy, or their .shader materials; null for any other
	ContentLife HeldBy( string path, BackendMaterial material )
	{
		if ( string.IsNullOrEmpty( path ) ) return null;
		lock ( sharedMaterials )
		{
			var owner = sharedMaterials.GetValueOrDefault( path );
			var twoSided = twoSidedMaterials.GetValueOrDefault( path );
			var held = ReferenceEquals( owner, material ) || ReferenceEquals( (owner as SurfaceMaterial)?.Fallback, material )
				|| ReferenceEquals( twoSided, material ) || ReferenceEquals( (twoSided as SurfaceMaterial)?.Fallback, material );
			return held ? materialLives.GetValueOrDefault( path ) : null;
		}
	}

	// Every material Track saw, so a recompiled shader reaches materials set in code as well as shared ones, with the file
	// a material was loaded from when it has one (AskedFor)
	readonly ConditionalWeakTable<BackendMaterial, object> tracked = new();

	sealed record AskedFor( string Path, MaterialFile File );

	Dictionary<string, BackendTexture> Textures( MaterialFile file )
	{
		var textures = new Dictionary<string, BackendTexture>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (variable, texture) in file.Textures )
		{
			if ( MaterialTextureFile( texture ) is BackendTexture loaded ) textures[variable] = loaded;
		}

		return textures;
	}

	BackendMaterial Track( BackendMaterial material, AskedFor asked = null )
	{
		material.Disposing = m => materialCache?.Invalidate( m );
		material.Library = Shaders;
		material.RetireVariant = variant => retiredPipelines.Enqueue( (null, variant) );
		lock ( tracked ) tracked.AddOrUpdate( material, asked );
		return material;
	}

	/// <summary>
	/// New-tier shaders (Slang surfaces and raw modules) and their materials' records, compiled when a
	/// <see cref="SurfaceMaterial"/> of theirs first draws. See docs/reference/borealis-slang-materials.md.
	/// </summary>
	public SurfaceShaders Surfaces
	{
		get
		{
			if ( surfaces is { } made ) return made;
			lock ( pipelines ) return surfaces ??= new SurfaceShaders( this );
		}
	}

	SurfaceShaders surfaces;

	/// <summary>Write the surface pipeline manifest beside the pipeline cache if it changed (<see cref="SurfacePipelineManifest"/>).</summary>
	internal bool SavePipelineManifest() => (surfaces?.Manifest?.Save() ?? false) | Shaders.SaveModuleManifest();

	/// <summary>What the surface pipeline manifest held and did, for reports.</summary>
	internal string PipelineManifestReport => surfaces?.Manifest is not { } m ? "surface pipeline manifest: off" : $"surface pipeline manifest: {m.Loaded} read, {m.Replayed} made ahead, {m.Dropped} dropped, {m.Recorded} recorded";

	/// <summary>
	/// Keep static models' geometry in GPU-driven pages as they load (<see cref="GpuDrivenTables"/>), so
	/// <see cref="GpuDriven"/> can draw them; the classic path draws from the same pages. Set before loading models; on
	/// from the start with <see cref="GpuDrivenByDefault"/>.
	/// </summary>
	public bool GpuDrivenGeometry
	{
		get => gpuDrivenTables is not null;
		set
		{
			if ( value && gpuDrivenTables is null ) gpuDrivenTables = new GpuDrivenTables( Gpu ) { LevelRoom = GeneratedLods && Borealis.Backend.Meshlets.MeshOptimizer.Available ? LodLevelRoom : 0 };
		}
	}

	GpuDrivenTables gpuDrivenTables;

	/// <summary>The GPU-driven pages and tables, or null when <see cref="GpuDrivenGeometry"/> is off.</summary>
	internal GpuDrivenTables GpuDrivenTables => gpuDrivenTables;

	/// <summary>
	/// Draw aggregates GPU-driven: shaders' <c>.gpudriven.shader_c</c> variants, per-draw data in tables, one multi-draw
	/// per pipeline and pass state (docs/reference/borealis-gpu-driven.md). Needs <see cref="GpuDrivenGeometry"/> and material
	/// objects; anything it can't draw goes the classic way. On by default (<see cref="GpuDrivenByDefault"/>).
	/// </summary>
	public bool GpuDriven { get; set; }

	/// <summary>The GPU-driven tables' records and bytes, and what their pages hold (<see cref="GpuDrivenTables.Census"/>), for reports.</summary>
	public string GpuDrivenReport => gpuDrivenTables is not { } t ? "off" : $"{t.Records.Geometry} geometry, {t.Records.Draws} draw and {t.Records.Materials} material records ({t.Bytes.Geometry / 1024} + {t.Bytes.Draws / 1024} + {t.Bytes.Materials / 1024} KiB), {t.Bytes.Pages / (1 << 20)} MiB of pages; visibility {t.VisibilityUse.Bits / 8 / (1 << 20)} of {t.OwnerVisibilityBits / 8 / (1 << 20)} MiB of owners' vertex bits ({t.VisibilityGrowths} growths), {t.VisibilityNoRoom} requests without room, {t.VisibilityRunsAged} runs let go unnamed; pages: {t.Census()}"
		+ (GpuDrivenLeftClassic.IsEmpty ? "" : "; aggregate batches left classic (batch draws while timed, shader, mode, why): " + string.Join( ", ", GpuDrivenLeftClassic.OrderByDescending( x => x.Value ).Select( x => $"{x.Value} {x.Key}" ) ));

	/// <summary>While <see cref="TimeDraws"/>, aggregate batches the GPU-driven path left to the classic one, by shader, mode and why.</summary>
	internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> GpuDrivenLeftClassic = new();

	/// <summary>The vertex layout GPU-driven pipelines are made with: none, their vertex shaders pull their inputs.</summary>
	internal VertexLayout PulledLayout => pulledLayout ??= Layout( new VertexLayout( 4, [] ) );

	/// <summary>The same for pipelines whose pixel shader reads its bucket's one material (a layout of its own keeps their material objects apart).</summary>
	internal VertexLayout PulledLayoutMaterialPerDraw => pulledLayoutPerDraw ??= Layout( new VertexLayout( 8, [] ) );

	VertexLayout pulledLayout, pulledLayoutPerDraw;

	/// <summary>
	/// Split GPU-driven buckets whose pixel shader reads its material (forward, alpha-tested depth) by material, so the
	/// pixel shader reads the record at an offset the compiler knows is uniform (specialization constant 120) rather than
	/// one carried per pixel: more multi-draws, no binds between them, and the classic shader's registers. Off by default:
	/// one multi-draw for every material of a pipeline costs complex 1 to 13 registers but draws Construct faster on CPU
	/// and GPU; on is for a shader whose registers matter more than its draws.
	/// </summary>
	public bool GpuDrivenMaterialBuckets { get; set; }

	/// <summary>
	/// Keep each view's GPU-culled batch records between frames (<see cref="Backend.GpuDrivenRecordMemo"/>), so a batch drawn
	/// again with the same material, geometry, attributes and lighting finds its records without the tables' lookups. On by
	/// default; tests turn it off to compare against the records looked up.
	/// </summary>
	internal bool GpuDrivenRecordMemo { get; set; } = true;

	/// <summary>Batches whose records came from the memo, for tests.</summary>
	internal long GpuDrivenRecordMemoHits;

	/// <summary>Surface draws that bound a records buffer other than the one their record was written in, for tests: none.</summary>
	internal long StaleRecordBindings;

	/// <summary>
	/// Keep what a call of resident aggregates makes (<see cref="GpuDrivenPlan"/>: its buckets, batch records and
	/// multi-draws) between frames and views of the same kind, so a view pays per frame only for its own culling record, a
	/// check per bucket and its multi-draws (docs/reference/borealis-gpu-driven.md, "Resident aggregates"). On by default;
	/// <c>-no-resident</c> turns it off, and views then prepare their own batches.
	/// </summary>
	public bool GpuDrivenResident { get; set; } = !HasSwitch( "-no-resident" );

	internal override bool DrawsAggregatesResident => GpuDrivenResident && CullsAggregatesGpuDriven && GpuDrivenCompaction && SupportsDrawIndirectCount && !GpuDrivenMaterialBuckets;

	/// <summary>
	/// Make static meshes resident with the aggregates (<see cref="GpuContext.ResidentMeshes"/>): the GPU culls them and picks
	/// their LODs. On by default with <see cref="GpuDrivenResident"/> and <see cref="GpuDrivenMeshes"/>; <c>-no-resident-meshes</c>
	/// turns it off, and views then prepare them.
	/// </summary>
	public bool GpuDrivenResidentMeshes { get; set; } = !HasSwitch( "-no-resident-meshes" );

	internal override bool DrawsMeshesResident => GpuDrivenResidentMeshes && DrawsAggregatesResident && DrawsMeshesGpuDriven;

	/// <summary>
	/// Make a map's static overlays resident with the meshes: a list per render order, culled on the GPU with its order kept.
	/// On by default with <see cref="GpuDrivenResidentMeshes"/> and <see cref="GpuDrivenOverlays"/>; <c>-no-resident-overlays</c>
	/// turns it off, and views then prepare them.
	/// </summary>
	public bool GpuDrivenResidentOverlays { get; set; } = !HasSwitch( "-no-resident-overlays" );

	/// <summary>
	/// Resolve what a surface stage binds from the pass once per pass state, and only what objects' attributes set for each
	/// draw, so its draws bind the same set (<see cref="Device.ReusesTransientSets"/>); <c>-no-pass-bindings</c> turns both off.
	/// </summary>
	public bool SurfacePassBindings
	{
		get => surfacePassBindings;
		set => Gpu.ReusesTransientSets = surfacePassBindings = value;
	}

	bool surfacePassBindings = true;

	internal override bool DrawsOverlaysResident => GpuDrivenResidentOverlays && DrawsMeshesResident && DrawsOverlaysGpuDriven;

	/// <summary>
	/// Give the sun's far cascade cache and what's drawn over it resident lists of the casters that aren't static too, which
	/// the GPU takes by when each last moved (<see cref="GpuContext.ResidentFilter"/>). On by default with
	/// <see cref="GpuDrivenResident"/>; <c>-no-resident-settled</c> turns it off, and those views draw their static casters
	/// from a list and the rest their own way.
	/// </summary>
	public bool GpuDrivenResidentSettled { get; set; } = !HasSwitch( "-no-resident-settled" );

	internal override bool DrawsSettledResident => GpuDrivenResidentSettled && DrawsAggregatesResident;

	/// <summary>
	/// Cull every view's resident plans in setup, in one dispatch of <c>borealis_resident_cull_cs</c> (a thread per entry looping
	/// over the views), for the calls to draw from (<see cref="BackendContext.CullResident"/>). On by default;
	/// <c>-no-resident-cull</c> turns it off, and each call culls its own.
	/// </summary>
	public bool GpuDrivenResidentCull { get; set; } = !HasSwitch( "-no-resident-cull" );

	/// <summary>
	/// Sun shadow views' resident culls wait for their receiver masks, dispatched after the depth prepass instead of in setup
	/// (<c>BackendContext.DispatchDeferredResidentCulls</c>), so the masks cull their resident casters too. <c>-no-deferred-resident-culls</c> turns it off.
	/// </summary>
	public bool DeferredResidentCulls { get; set; } = !HasSwitch( "-no-deferred-resident-culls" );

	/// <summary>
	/// In the resident cull, a forward pass that compacts lists what its prepass draws ids for from its plan's records, in the
	/// same dispatch (<see cref="GpuDrivenPlan.IdsFrom"/>). On by default; <c>-resident-cull-stamps</c> turns it off, and such
	/// passes cull in a second dispatch that reads the stamps their prepass's culling wrote.
	/// </summary>
	public bool GpuDrivenResidentListsFromIds { get; set; } = !HasSwitch( "-resident-cull-stamps" );

	/// <summary>The resident cull's kept calls, this frame's assignments and plans' records.</summary>
	internal readonly ResidentCullState ResidentCulls = new();

	/// <summary>Calls drawn from the resident cull, and its dispatches, items, views and entries, for tests and reports.</summary>
	internal long ResidentCullCalls, ResidentCullDispatches, ResidentCullItems, ResidentCullViews, ResidentCullEntries, ResidentCullCandidates, ResidentCullListsFromIds;

	/// <summary>Prepass calls culled in two phases (<see cref="HiZOcclusion"/>), and those that tested against a Hi-Z.</summary>
	internal long HiZCalls, HiZTested;

	/// <summary>Cull regions made in host memory rather than video memory (an integrated GPU, the census, the figure), for tests.</summary>
	internal long HostCullRegions;

	/// <summary>Calls that ran the meshlet pass (<c>borealis_meshlet_cull_cs</c>'s test and copy), for tests.</summary>
	internal long MeshletPasses;

	/// <summary>Calls whose forward pass compacted its listed fragments (<c>borealis_gpu_driven_compact_cs</c>), for tests.</summary>
	internal long ForwardCompactions;

	/// <summary>
	/// Parts of large fragments a forward compaction may list, at most its view's room (<see cref="VisibilityView.CompactParts"/>):
	/// tests lower it to overflow it. The parts asked for past it take their fragments' own groups.
	/// </summary>
	internal int CompactPartLimit { get; set; } = int.MaxValue;

	/// <summary>Indices the meshlet pass may use of its compacted buffers, at most their room: tests lower it to an exact fit.</summary>
	internal int MeshletCompactedLimit { get; set; } = int.MaxValue;

	/// <summary>Marks left out by <see cref="MergedMarks"/>: a resident call's ids marked with the next call's, for tests.</summary>
	internal long MarksMerged;

	/// <summary>Two-phase calls a frame whose counts are kept, frames of them in <see cref="hizReadback"/>, and its bytes a call.</summary>
	const int HiZCountCalls = 64, HiZCountFrames = 4, HiZCountBytes = 16;

	/// <summary>
	/// Each two-phase call's counts (<see cref="HiZCandidates"/>' four words from <see cref="HiZCandidates.CountOffset"/>: candidates,
	/// occluded, and their indices), copied there after its Hi-Z cull: a slice of <see cref="HiZCountCalls"/> calls for each of
	/// the last <see cref="HiZCountFrames"/> GPU-driven frames, and the view each call was of.
	/// </summary>
	BufferHandle hizReadback;
	readonly uint[] hizCountFrame = new uint[HiZCountFrames];
	readonly int[] hizCountCalls = new int[HiZCountFrames];

	// The device frame each slot's copies were recorded in (read once it's complete), and whether it's been read
	readonly ulong[] hizCountDeviceFrame = new ulong[HiZCountFrames];
	readonly bool[] hizCountTaken = new bool[HiZCountFrames];
	readonly VisibilityView[] hizCountViews = new VisibilityView[HiZCountFrames * HiZCountCalls];
	(long Candidates, long Occluded, uint Frame) hizLastCounts;
	(long Candidates, long Occluded) hizLastIndices;

	/// <summary>
	/// A two-phase call of <paramref name="view"/> (<see cref="HiZOcclusion"/>), counted: where its Hi-Z cull is to copy its
	/// counts (<see cref="HiZCountBytes"/>, for <see cref="HiZCounts"/> and the view's <see cref="VisibilityView.HiZPays"/>), or
	/// no buffer once the frame has <see cref="HiZCountCalls"/>.
	/// </summary>
	internal (BufferHandle Buffer, long Offset) CountHiZ( bool tested, VisibilityView view )
	{
		System.Threading.Interlocked.Increment( ref HiZCalls );
		if ( tested ) System.Threading.Interlocked.Increment( ref HiZTested );
		lock ( hizCountFrame )
		{
			if ( !hizReadback.IsValid ) hizReadback = Gpu.CreateBuffer( new BufferInfo { Size = HiZCountFrames * HiZCountCalls * HiZCountBytes, Usage = BufferUsage.CopyDestination, Memory = MemoryLocation.Readback, Name = "Borealis Hi-Z counts readback" } );
			var at = (int)(GpuDrivenFrame % HiZCountFrames);
			if ( hizCountFrame[at] != GpuDrivenFrame ) (hizCountFrame[at], hizCountCalls[at], hizCountDeviceFrame[at], hizCountTaken[at]) = (GpuDrivenFrame, 0, Gpu.FrameNumber, false);
			if ( hizCountCalls[at] >= HiZCountCalls ) return default;
			var call = at * HiZCountCalls + hizCountCalls[at]++;
			hizCountViews[call] = view;
			return (hizReadback, (long)call * HiZCountBytes);
		}
	}

	/// <summary>A GPU-driven frame's counted calls' words in the readback ring (four a call); empty when it has none kept there.</summary>
	ReadOnlySpan<uint> HiZWordsOf( uint frame )
	{
		var at = (int)(frame % HiZCountFrames);
		if ( !hizReadback.IsValid || hizCountFrame[at] != frame ) return default;
		return System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( Gpu.Map( hizReadback ).Slice( at * HiZCountCalls * HiZCountBytes, hizCountCalls[at] * HiZCountBytes ) );
	}

	/// <summary>A GPU-driven frame's two-phase calls' counts, summed from the readback ring; nothing when it has none kept there.</summary>
	(long Candidates, long Occluded, long CandidateIndices, long OccludedIndices) HiZCountsOf( uint frame )
	{
		var words = HiZWordsOf( frame );
		var (candidates, occluded, candidateIndices, occludedIndices) = (0L, 0L, 0L, 0L);
		for ( int i = 0; i + 3 < words.Length; i += 4 )
			(candidates, occluded, occludedIndices, candidateIndices) = (candidates + words[i], occluded + words[i + 1], occludedIndices + words[i + 2], candidateIndices + words[i + 3]);
		return (candidates, occluded, candidateIndices, occludedIndices);
	}

	/// <summary>
	/// The last GPU-driven frame's two-phase calls' candidates (fragments its prepasses left for the second phase) and how many
	/// of them the Hi-Z culled: only once the GPU is done with it, before the next frame.
	/// </summary>
	internal (long Candidates, long Occluded) HiZCounts()
	{
		lock ( hizCountFrame )
		{
			var counts = HiZCountsOf( GpuDrivenFrame );
			return (counts.Candidates, counts.Occluded);
		}
	}

	/// <summary>The indices (three a triangle) of <see cref="HiZCounts"/>' candidates and of those occluded.</summary>
	internal (long Candidates, long Occluded) HiZIndices()
	{
		lock ( hizCountFrame )
		{
			var counts = HiZCountsOf( GpuDrivenFrame );
			return (counts.CandidateIndices, counts.OccludedIndices);
		}
	}

	/// <summary>
	/// The counts of <see cref="HiZCounts"/> for the latest frame read once the GPU had finished it (at a frame's start), and
	/// which frame that was; 0 when it had no two-phase calls.
	/// </summary>
	internal (long Candidates, long Occluded, uint Frame) HiZLastCounts => hizLastCounts;

	/// <summary>The indices (three a triangle) of <see cref="HiZLastCounts"/>' candidates and of those occluded.</summary>
	internal (long Candidates, long Occluded) HiZLastIndices => hizLastIndices;

	/// <summary>
	/// At a frame's start: the counts of each earlier frame the GPU has finished since (<see cref="Device.IsFrameComplete"/>),
	/// oldest first, summed (<see cref="HiZLastCounts"/>) and given to each view whose calls they were
	/// (<see cref="VisibilityView.HiZMeasured"/>). A frame whose slot is used again before it finished isn't read.
	/// </summary>
	void TakeHiZCounts()
	{
		lock ( hizCountFrame )
		{
			for ( var frame = GpuDrivenFrame - Math.Min( GpuDrivenFrame, HiZCountFrames ); frame < GpuDrivenFrame; frame++ )
			{
				var at = (int)(frame % HiZCountFrames);
				if ( frame == 0 || hizCountFrame[at] != frame || hizCountTaken[at] || !DeviceFrameDone( hizCountDeviceFrame[at] ) ) continue;
				hizCountTaken[at] = true;
				var counts = HiZCountsOf( frame );
				hizLastCounts = (counts.Candidates, counts.Occluded, frame);
				hizLastIndices = (counts.CandidateIndices, counts.OccludedIndices);

				var words = HiZWordsOf( frame );
				var first = at * HiZCountCalls;
				for ( int i = 0; i * 4 + 3 < words.Length; i++ ) hizCountViews[first + i]?.AddHiZCount( frame, words[i * 4 + 2] );
				for ( int i = 0; i * 4 + 3 < words.Length; i++ )
				{
					hizCountViews[first + i]?.HiZMeasured( frame, GpuDrivenFrame, HiZPayIndices );
					hizCountViews[first + i] = null;
				}
			}
		}
	}

	// Device frames below it are complete: the queues finish frames in order
	ulong deviceFramesDone;

	/// <summary>Whether the GPU has finished device frame <paramref name="frame"/> (<see cref="Device.IsFrameComplete"/>), without waiting.</summary>
	bool DeviceFrameDone( ulong frame )
	{
		if ( frame < deviceFramesDone ) return true;
		if ( !Gpu.IsFrameComplete( frame ) ) return false;
		deviceFramesDone = frame + 1;
		return true;
	}

	/// <summary>Counts a resident cull dispatch: its items, views, entries (threads) and candidates (each entry for each view of its item).</summary>
	internal void CountResidentCull( int items, int views, long entries, long candidates )
	{
		System.Threading.Interlocked.Add( ref ResidentCullCandidates, candidates );
		System.Threading.Interlocked.Increment( ref ResidentCullDispatches );
		System.Threading.Interlocked.Add( ref ResidentCullItems, items );
		System.Threading.Interlocked.Add( ref ResidentCullViews, views );
		System.Threading.Interlocked.Add( ref ResidentCullEntries, entries );
	}

	/// <summary>The resident cull's compute shader, or null when it isn't built.</summary>
	internal ShaderFile ResidentCullShader
	{
		get
		{
			if ( !residentCullShaderLoaded )
			{
				residentCullShader = Shaders.Load( "shaders/borealis_resident_cull_cs.shader" );
				residentCullShaderLoaded = true;
			}

			return residentCullShader;
		}
	}

	ShaderFile residentCullShader;
	bool residentCullShaderLoaded;

	internal override long LightingFreeKey( ShaderParameters attributes ) => attributes is BackendParameters parameters ? parameters.LightingFreeKey : base.LightingFreeKey( attributes );

	/// <summary>The resident cull's calls and assignments of the view.</summary>
	internal override void ReleaseView( object view ) => ResidentCulls.ForgetView( view );

	/// <summary>A resident owner's fragment records and its draws' (tinted records, each mesh's draw records), for reuse.</summary>
	internal override void ReleaseResident( object owner )
	{
		if ( gpuDrivenTables is not { } tables ) return;
		tables.ReleaseFragments( owner );
		if ( owner is not GpuContext.ResidentMeshes meshes ) return;
		foreach ( var keys in meshes.VisibilityKeys )
		{
			foreach ( var key in keys ) tables.ReleaseFragments( key );
		}
	}

	// Surface programs finishing can make a material GPU-driven
	internal override int ProgramsVersion => surfaces?.ReadyVersion ?? 0;

	internal override bool TakesResident( GpuMaterial material ) => material switch
	{
		SurfaceMaterial surface => !surface.RenderState.DrawsTranslucent && surface.RenderState.DepthWrite && surface.RenderState.DepthTest && Surfaces.For( surface ) is { } program
			&& program.GpuDrivenPass( false, surface.RenderState.AlphaTest, false ) is not null && program.GpuDrivenPass( true, surface.RenderState.AlphaTest, false ) is not null,
		BackendMaterial { Shader: { } shader } => Shaders.GpuDriven( shader ) is not null,
		_ => false,
	};

	internal override bool TakesOverlay( GpuMaterial material ) => material switch
	{
		SurfaceMaterial surface => Surfaces.For( surface ) is { } program && program.GpuDrivenPass( false, surface.RenderState.AlphaTest, false, surface.RenderState.DrawsTranslucent ) is not null
			&& program.GpuDrivenPass( false, surface.RenderState.AlphaTest, true, surface.RenderState.DrawsTranslucent ) is not null,
		BackendMaterial { Shader: { } shader } => Shaders.GpuDriven( shader ) is not null,
		_ => false,
	};

	/// <summary>Resident calls drawn from a kept plan, and plans made, for tests and reports.</summary>
	internal long GpuDrivenPlanHits, GpuDrivenPlanBuilds;

	readonly ConditionalWeakTable<object, GpuDrivenPlans> gpuDrivenPlans = new();

	/// <summary>The plans kept for a resident list, made the first time.</summary>
	internal GpuDrivenPlans PlansFor( object list ) => gpuDrivenPlans.GetValue( list, static _ => new() );

	/// <summary>When set, a copy of each GPU-culled call's batch records, for tests.</summary>
	internal List<uint[]> GpuDrivenRecordLog { get; set; }

	readonly ConditionalWeakTable<object, GpuDrivenRecordMemos> gpuDrivenRecordMemos = new();

	/// <summary>A view's record memos, made the first time.</summary>
	internal GpuDrivenRecordMemos RecordMemosFor( object view ) => gpuDrivenRecordMemos.GetValue( view, static _ => new() );

	readonly System.Collections.Concurrent.ConcurrentDictionary<uint, BackendParameters> gpuDrivenMaterialParameters = new();
	static readonly StringToken GpuDrivenMaterialName = new( "BorealisGpuDrivenMaterial_t" );

	/// <summary>
	/// The object attributes a bucket of one material draws with: <c>BorealisGpuDrivenMaterial_t</c> holding its pixel
	/// material record, made once per record, so buckets of other materials differ only in a dynamic offset.
	/// </summary>
	internal BackendParameters GpuDrivenMaterialParameters( uint pixelMaterial ) => gpuDrivenMaterialParameters.GetOrAdd( pixelMaterial, static record =>
	{
		var parameters = new BackendParameters();
		parameters.SetData( GpuDrivenMaterialName, new System.Numerics.Vector4( BitConverter.UInt32BitsToSingle( record ), 0, 0, 0 ) );
		return parameters;
	} );

	/// <summary>
	/// Diagnostics (<c>BOREALIS_DRAW_SCOPES=&lt;layer name&gt;</c>): with a <see cref="PassTimer"/>, each classic model draw and
	/// GPU-driven multi-draw inside that layer's GPU scope gets a scope of its own, named by its shader, to see where the
	/// layer's time goes. Null (off) by default: the timestamps between draws keep them from overlapping, so the layer takes longer.
	/// </summary>
	internal static string DrawScopesLayer { get; set; } = Environment.GetEnvironmentVariable( "BOREALIS_DRAW_SCOPES" );

	/// <summary>
	/// Opaque surface colour whose depth the layer before drew (<see cref="GpuContext.DepthDrawnFirst"/>, the game overlay)
	/// tests it without writing it again. Off for comparisons.
	/// </summary>
	internal static bool ColourAfterDepthDrawn { get; set; } = true;

	/// <summary>Time every model draw's binding and recording into <see cref="DrawTimes"/>, for benchmarks.</summary>
	public bool TimeDraws { get; set; }

	/// <summary>Model draws timed with <see cref="TimeDraws"/> on.</summary>
	public DrawTimings DrawTimes { get; } = new();

	/// <summary>
	/// While set, contexts that begin recording count every draw into it (<c>borealislab -drawcensus</c>, debug only): set it
	/// for one frame, then clear it. Null by default.
	/// </summary>
	internal DrawCensus Census { get; set; }

	/// <summary>The unit box the 2D sky draws (native's well-known box shape, half a unit each way), made once.</summary>
	internal RenderMesh SkyBox => skyBox ??= MakeSkyBox();

	RenderMesh skyBox;

	RenderMesh MakeSkyBox()
	{
		var vertices = new MeshVertex[8];
		for ( int i = 0; i < 8; i++ ) vertices[i] = new MeshVertex( new Vector3( (i & 1) != 0 ? 0.5f : -0.5f, (i & 2) != 0 ? 0.5f : -0.5f, (i & 4) != 0 ? 0.5f : -0.5f ), Vector3.Up, default );

		// Two triangles a face; the sky draws with culling off, so the winding doesn't matter
		uint[] indices = [0, 1, 3, 0, 3, 2, 4, 6, 7, 4, 7, 5, 0, 4, 5, 0, 5, 1, 2, 3, 7, 2, 7, 6, 0, 2, 6, 0, 6, 4, 1, 5, 7, 1, 7, 3];
		return BackendMesh.Create( this, vertices, indices, null, "Sky box", pooled: false );
	}

	/// <summary>
	/// A quad covering clip space at depth 0.5, with <c>Graphics.Blit</c>'s uvs: what full-screen draws draw
	/// (<see cref="BackendContext.DrawFullscreen"/>).
	/// </summary>
	internal RenderMesh FullscreenQuad => fullscreenQuad ??= BackendMesh.Create( this,
		[
			new MeshVertex( new Vector3( -1, -1, 0.5f ), new Vector3( 0, 0, -1 ), new Vector2( 0, 1 ) ),
			new MeshVertex( new Vector3( 1, -1, 0.5f ), new Vector3( 0, 0, -1 ), new Vector2( 1, 1 ) ),
			new MeshVertex( new Vector3( -1, 1, 0.5f ), new Vector3( 0, 0, -1 ), new Vector2( 0, 0 ) ),
			new MeshVertex( new Vector3( 1, 1, 0.5f ), new Vector3( 0, 0, -1 ), new Vector2( 1, 0 ) ),
		], [0, 1, 2, 2, 1, 3], null, "Fullscreen quad", pooled: false );

	RenderMesh fullscreenQuad;

	/// <summary>
	/// When set, the next frame context to begin a list of its own resets timestamps <c>Index</c> and <c>Index + 1</c> of
	/// <c>Queries</c> and writes the first at the start of its list, so a frame's GPU time can be read from there to a
	/// timestamp the caller writes after it; cleared once used. For benchmarks.
	/// </summary>
	internal (TimestampQueries Queries, int Index)? FrameStartTimestamp { get; set; }

	/// <summary>
	/// When set, every GPU scope Borealis records (its layers and setup) and every list a context submits is timed, and
	/// counted with <see cref="PassTimer.Statistics"/>. For benchmarks.
	/// </summary>
	internal PassTimer PassTimer { get; set; }

	/// <summary>
	/// Submit a frame's lists together, in one submission (<see cref="Device.SubmitLater"/>), rather than one submission
	/// each: on an RX 7900 XTX each submission drains the GPU, which cost Construct's frame recorded on workers (40
	/// lists) 0.66 ms of GPU time. Sent on when the render system has submitted the frame (<see cref="EndSubmitting"/>).
	/// </summary>
	internal bool BatchSubmits { get; set; } = true;

	/// <summary>
	/// Barriers wait for and block only the stages and accesses of the uses on either side (a texture's layouts, a buffer
	/// barrier's given stages) rather than every stage and access. Off for comparisons.
	/// </summary>
	internal bool ExactBarriers { get; set; } = true;

	/// <summary>
	/// The frame buffer copy gets native's depth-aware mask and blurred mips (<c>BackendContext.GenerateFrameBufferCopyMips</c>).
	/// Off for comparisons.
	/// </summary>
	internal bool FrameBufferCopyMips { get; set; } = true;

	/// <summary>
	/// The frame buffer copy and its depth-aware mask are one compute pass, which reads the frame only where the mask keeps it
	/// (<c>BackendContext.CopyFrameBufferMasked</c>). Off for comparisons: a transfer copy, then the mask over it.
	/// </summary>
	internal bool FrameBufferCopyMasked { get; set; } = true;

	/// <summary>
	/// The frame buffer copy's gaussian mips are made a 16x16 tile a group (<c>framecopy_mips_cs</c>), the same texels as
	/// <c>downsample_cs</c> makes them a texel a thread. Off for comparisons.
	/// </summary>
	internal bool FrameBufferCopyTiledMips { get; set; } = true;

	/// <summary>
	/// A 3D skybox's frame buffer copy is made, with its mask and mips, only around its readers (<see cref="GpuContext.FrameBufferReadArea"/>).
	/// Off for comparisons.
	/// </summary>
	internal bool FrameBufferCopyRegions { get; set; } = true;

	/// <summary>
	/// A layer's draws split over lists recorded apart keep one rendering scope on the GPU: each list suspends its last scope
	/// and the next resumes it (<see cref="RenderingFlags"/>), when the plan says the next carries on its draws. Needs
	/// <see cref="BatchSubmits"/>. Off by default: on Construct it made no measurable GPU difference, and the 1.4.321
	/// validation layer reports a scope that both resumes and suspends (a chain of three lists or more) as resuming nothing.
	/// </summary>
	internal bool CarryScopes { get; set; }

	/// <summary>
	/// A list recorded beside others starts from where the lists before leave its textures, as learnt the last time the frame
	/// had the same shape (<see cref="GpuContext.PlanLayouts"/>), and moves them itself, rather than by a fix-up list at
	/// submission. Off for comparisons.
	/// </summary>
	internal bool LayoutPlans { get; set; } = true;

	/// <summary>Send the frame's lists held for one submission (<see cref="BatchSubmits"/>) to the GPU.</summary>
	public override void EndSubmitting() => Gpu.Flush();

	readonly BackendTexture black;
	readonly BackendTexture sheetMetadata;

	/// <summary>
	/// Render Borealis on <paramref name="gpu"/>, which stays the caller's, with compiled content from
	/// <paramref name="content"/> (by default the checkout's <c>game/core</c> above the application).
	/// </summary>
	public BackendDevice( Device gpu, ContentFiles content = null )
	{
		Gpu = gpu;
		Uploads = new UploadBudget( gpu );
		MeshletCopyWidth = meshletCopyWidth;
		CullRowGroups = cullRowGroups;
		ListedFragmentLimit = (int)Math.Min( int.MaxValue, gpu.Capabilities.MaxComputeGroups.X );
		workItems = new WorkerLifetime( gpu, "backend work item" );
		SurfacePassBindings = !HasSwitch( "-no-pass-bindings" );
		Content = content ?? ContentFiles.FindGame();
		textureMountVersion = Content.Version;
		CheckRecords( Content );
		Shaders = new ShaderLibrary( gpu, Content );
		Passes = new PassModules( this );
		Shaders.Modules = Passes;
		Shaders.IsSlangCompiled = Sandbox.ShaderCompiler.ShaderFormat.IsSlangCompiledFile;
		SlangPasses = SlangPassesByDefault;
		Defaults = new ShaderDefaults( gpu );

		black = Placeholder( "Black", cube: false );
		sheetMetadata = Placeholder( "Sheet metadata", cube: false );

		// GPU-driven by default: the pages before any model loads, which the classic path draws from too
		if ( GpuDrivenByDefault )
		{
			GpuDrivenGeometry = true;
			GpuDriven = true;
		}
	}

	/// <summary>
	/// Throw when the core shaders' record definitions (<c>sbox/records.slangh</c>) or the offsets made from them
	/// (<c>sbox/record_offsets.slangh</c>) aren't what this build's record structs (Records.g.cs) were generated from: the
	/// backend would write records its shaders read at other offsets, which reads garbage on the GPU or loses the device.
	/// Nothing where the content has no definitions.
	/// </summary>
	internal static void CheckRecords( ContentFiles content )
	{
		var core = content.Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", Sandbox.ShaderCompiler.RecordDefinitions.File ) ) );
		if ( core is null ) return;

		var shaders = Path.Combine( core, "shaders" );
		var definitions = Sandbox.ShaderCompiler.RecordDefinitions.HashOf( File.ReadAllText( Path.Combine( shaders, Sandbox.ShaderCompiler.RecordDefinitions.File ) ) );
		var header = Path.Combine( shaders, Sandbox.ShaderCompiler.RecordWriter.HlslFile );
		string problem = null;
		if ( definitions != RecordDefinitionsHash.Value ) problem = $"{Sandbox.ShaderCompiler.RecordDefinitions.File} (hash {definitions}) isn't what this build's record structs were generated from ({RecordDefinitionsHash.Value})";
		else if ( !File.Exists( header ) || !File.ReadAllText( header ).Contains( $"Definitions hash {definitions}.", StringComparison.Ordinal ) ) problem = $"{Sandbox.ShaderCompiler.RecordWriter.HlslFile} wasn't generated from {Sandbox.ShaderCompiler.RecordDefinitions.File}";
		if ( problem is not null ) throw new InvalidOperationException( $"Borealis records: {problem}. Run ShaderCompiler -records in the game folder (build-shaders does), then build managed." );
	}

	/// <summary>
	/// Whether a new device draws GPU-driven (<see cref="GpuDriven"/> and <see cref="GpuDrivenGeometry"/>): on unless the
	/// process was started with <c>-no-gpudriven</c>, for comparisons.
	/// </summary>
	public static bool GpuDrivenByDefault { get; } = !HasSwitch( "-no-gpudriven" );

	/// <summary>
	/// A progress marker before each classic draw, named for its shader variant or material, so a device-loss report names
	/// the draw the GPU stopped in (<c>-borealisgpu-drawmarkers</c>; with the device's progress markers). Off by default: it
	/// costs two marker writes a draw, for diagnosing hangs.
	/// </summary>
	internal static bool DrawMarkers { get; set; } = HasSwitch( "-borealisgpu-drawmarkers" );

	static readonly ConditionalWeakTable<object, string> drawMarkerNames = new();

	/// <summary>A draw marker's name for a shader variant or material, made once for each.</summary>
	internal static string DrawMarkerName( object what ) => drawMarkerNames.GetValue( what, static w => $"draw {(w is GpuMaterial m ? m.Name : w.ToString())}" );

	internal static bool HasSwitch( string name ) => Environment.GetCommandLineArgs().Any( x => x.Equals( name, StringComparison.OrdinalIgnoreCase ) );

	/// <summary>The value after a switch on the command line, or null.</summary>
	static string SwitchValue( string name )
	{
		var args = Environment.GetCommandLineArgs();
		for ( int i = 0; i + 1 < args.Length; i++ )
		{
			if ( args[i].Equals( name, StringComparison.OrdinalIgnoreCase ) ) return args[i + 1];
		}

		return null;
	}

	/// <summary>
	/// Meshlet culling in GPU-driven depth prepasses (docs/reference/borealis-gpu-driven.md, "Meshlets"): index ranges are cut
	/// into meshlets after they load, and a prepass draws only the meshlets that can reach a sample. On by default;
	/// <c>-no-meshlets</c> turns it off, <c>-meshlets 32x32</c> picks the meshlet size (64x124 by default).
	/// </summary>
	public bool Meshlets { get; set; } = !HasSwitch( "-no-meshlets" );

	/// <summary>
	/// Meshlet culling in GPU-driven shadow views too (docs/reference/borealis-gpu-driven.md, "Meshlets"): their depth-only
	/// buckets draw only the meshlets inside the view. Off by default (a meshlet pass per shadow call costs more GPU time
	/// than the triangles it saves in SS2 and Construct); <c>-shadow-meshlets</c> turns it on, with <see cref="Meshlets"/>.
	/// </summary>
	public bool ShadowMeshlets { get; set; } = HasSwitch( "-shadow-meshlets" );

	/// <summary>
	/// Two-phase Hi-Z occlusion in GPU-driven depth prepasses that draw ids (docs/reference/borealis-gpu-driven.md, "Hi-Z
	/// occlusion"): the fragments forward found visible last frame draw first, a Hi-Z is built from their depth, and the rest
	/// draw only where they pass it. Each view goes two-phase only while its own counts say it pays (<see cref="VisibilityView.DecideHiZ"/>).
	/// On by default; <c>-no-hiz-occlusion</c> turns it off (diagnostics).
	/// </summary>
	public bool HiZOcclusion { get; set; } = !HasSwitch( "-no-hiz-occlusion" );

	/// <summary>
	/// Diagnostics: every view that can goes two-phase every frame with <see cref="HiZOcclusion"/>, whether it pays or not
	/// (<c>-hiz-always</c>).
	/// </summary>
	internal bool HiZAlways { get; set; } = HasSwitch( "-hiz-always" );

	/// <summary>
	/// Occluded indices (three a triangle, its meshlets' included) a two-phase frame of a view needs for two-phase to pay: a
	/// view goes on with a frame that occludes this many and off with one that doesn't (<see cref="VisibilityView.DecideHiZ"/>).
	/// <c>-hiz-pay N</c> sets it.
	/// </summary>
	internal int HiZPayIndices { get; set; } = int.TryParse( SwitchValue( "-hiz-pay" ), out var indices ) && indices > 0 ? indices : 3_000_000;

	/// <summary>Frames between a view's test frames while two-phase doesn't pay.</summary>
	internal const uint HiZTestFrames = 30;

	/// <summary>
	/// Normals from the visibility ids (docs/reference/borealis-gpu-driven.md, "Normals from the ids"): the ids target gets
	/// a second word, each sample's instance record, a view's ids hold its whole prepass, and a resolve after the depth chain
	/// finds each pixel's triangle and writes its normal for ambient occlusion. Off by default; <c>-ids-normals</c> turns it
	/// on. Set before the first frame: the ids targets and pipelines are made for it.
	/// </summary>
	public bool IdsNormals { get; set; } = HasSwitch( "-ids-normals" );

	/// <summary>Views resolved into normals from their ids, and asked for but left to depth, for reports and the tests.</summary>
	public int IdsNormalsResolved, IdsNormalsSkipped;

	/// <summary>Views whose ids were resolved into object motion, for reports and the tests.</summary>
	public int ObjectMotionResolved;

	/// <summary>
	/// Whether this frame's views keep ids that object motion can be resolved from (two words, the whole prepass's, and the
	/// table of the calls that drew them), as with <see cref="IdsNormals"/>: while a view's frame reads motion
	/// (<see cref="WantObjectMotion"/>), from the frame after it asks to two frames after it last did. Set at the frame's
	/// start, so every call of a frame decides the same; off, the views draw their ids as they do without it.
	/// </summary>
	internal bool ObjectMotionIds { get; private set; }

	uint objectMotionFrame;

	/// <summary>
	/// A frame read object motion this frame (<c>BackendContext.WantObjectMotion</c>): skinned base entries track their last
	/// slots from the next frame to two after the last that did (<see cref="ObjectMotionIds"/>). What each view's ids hold is
	/// its own frame's request (<see cref="DecideIds"/>).
	/// </summary>
	internal void WantObjectMotion( object view ) => Volatile.Write( ref objectMotionFrame, GpuDrivenFrame );

	/// <summary>
	/// Frames a view's two-word ids target and owner depth are kept after its frames stop reading them, so a reader that comes
	/// and goes doesn't make them again each time; what's written each frame follows that frame's reads alone.
	/// </summary>
	internal const uint IdsHoldFrames = 30;

	/// <summary>Whether any view's ids may be resolved this frame: into normals (<see cref="IdsNormals"/>) or object motion (<see cref="ObjectMotionIds"/>).</summary>
	internal bool ResolvingIds => IdsNormals || ObjectMotionIds;

	/// <summary>
	/// What a view's ids hold this frame, decided as its frame begins (<c>BackendContext.BeginGpuDrivenView</c>, before any of
	/// its calls record) from what this frame of that view reads (<paramref name="reads"/>): resolved
	/// (<see cref="VisibilityView.Resolves"/>, with their calls' table) for its normals or object motion; kept whole
	/// (<see cref="VisibilityView.Whole"/>: cleared once a frame and loaded by every call that draws them) when resolved or
	/// shown by a tools view (docs/reference/borealis.md, "Visibility ids views"); with the instance record as a second word
	/// when resolved or when a tools view shows records. The target stays two words for <see cref="IdsHoldFrames"/> after
	/// the last frame that needed it (<see cref="VisibilityView.Wide"/>). Other views keep what they read, whatever another
	/// view reads.
	/// </summary>
	internal void DecideIds( VisibilityView state, IdsReads reads )
	{
		var frame = GpuDrivenFrame;
		if ( state.ReadsFrame == frame ) reads |= state.Reads;
		var normals = (reads & IdsReads.Normals) != 0 && IdsNormals && ResolvesIds;
		state.Motion = (reads & IdsReads.Motion) != 0 && ResolvesIds;
		state.Resolves = normals || state.Motion;
		state.Whole = state.Resolves || (reads & (IdsReads.Triangles | IdsReads.Records)) != 0;
		if ( state.Motion ) state.MotionFrame = frame;
		if ( state.Resolves || (reads & IdsReads.Records) != 0 ) state.WideFrame = frame;
		state.Wide = state.WideFrame != 0 && frame - state.WideFrame <= IdsHoldFrames;
	}

	/// <summary>What this frame of <paramref name="view"/> reads of its ids, said before its frame begins it (<see cref="DecideIds"/>).</summary>
	internal void ReadIds( object view, IdsReads reads )
	{
		if ( ExistingVisibility( view ) is not { } state ) return;
		(state.Reads, state.ReadsFrame) = (reads, GpuDrivenFrame);
	}

	/// <summary>The format of the ids <paramref name="view"/>'s calls draw this frame (<see cref="VisibilityView.IdsFormat"/>), for tests and reports.</summary>
	internal Format IdsFormatOf( object view ) => ExistingVisibility( view ) is { } visibility ? visibility.IdsFormat : Format.R32Uint;

	/// <summary>The visibility ids views' shader (<c>borealis_ids_view_cs</c>), or null when it isn't built.</summary>
	internal ShaderFile IdsViewShader
	{
		get
		{
			if ( !SlangPasses ) return null;
			if ( Volatile.Read( ref idsViewShaderLoaded ) ) return idsViewShader;
			lock ( visibilityViews )
			{
				if ( !idsViewShaderLoaded )
				{
					var shader = Shaders.Load( "shaders/borealis_ids_view_cs.shader" );
					idsViewShader = shader is not null && Passes.ModuleOf( shader ) is not null ? shader : null;
					Volatile.Write( ref idsViewShaderLoaded, true );
				}
			}

			return idsViewShader;
		}
	}

	ShaderFile idsViewShader;
	bool idsViewShaderLoaded;

	/// <summary>
	/// Fragments under which a prepass call draws in one phase with <see cref="HiZOcclusion"/>: a Hi-Z build and a second ids
	/// pass cost more than a call this small (the 3D skybox's) can save.
	/// </summary>
	internal int HiZMinFragments { get; set; } = 2048;

	/// <summary>Threads building this device's meshlets at once: a quarter of the cores, so the frame keeps the rest. Set before the first model loads.</summary>
	public int MeshletThreads { get; set; } = Math.Max( 1, Environment.ProcessorCount / 4 );

	/// <summary>
	/// Whether ranges the resource compiler cooked take its meshlets and levels rather than being built (on;
	/// <c>-no-cooked-meshlets</c> builds every range, for comparisons). Set before the first model loads.
	/// </summary>
	internal bool CookedMeshlets { get; set; } = !HasSwitch( "-no-cooked-meshlets" );

	/// <summary>
	/// The scratch arrays of this device's LOD and meshlet builds and cache reads, kept between uses (<see cref="ScratchPools"/>):
	/// its own, so two devices in one process don't share their builders' arrays.
	/// </summary>
	public ScratchPools Scratch { get; } = new();

	Borealis.Backend.Meshlets.MeshletStore meshletStore;
	bool meshletStoreTried;
	readonly object meshletStoreLock = new();

	/// <summary>The meshlets of GPU-driven ranges, or null when <see cref="Meshlets"/> is off or the library isn't there.</summary>
	internal Borealis.Backend.Meshlets.MeshletStore MeshletStore
	{
		get
		{
			if ( !Meshlets || gpuDrivenTables is null ) return null;
			if ( Volatile.Read( ref meshletStoreTried ) ) return meshletStore;
			lock ( meshletStoreLock )
			{
				if ( !meshletStoreTried )
				{
					meshletStore = Borealis.Backend.Meshlets.MeshOptimizer.Available ? new Borealis.Backend.Meshlets.MeshletStore( Gpu, Borealis.Backend.Meshlets.MeshletConfig.Parse( SwitchValue( "-meshlets" ) ), MeshletThreads, MeshletCacheFolder() ) { LocalData = MeshletTasks && Gpu.Capabilities.MeshShaders, CornerData = IdsNormals, UseCooked = CookedMeshlets, Scratch = Scratch, Uploads = Uploads } : null;
					if ( meshletStore is not null ) gpuDrivenTables.Meshlets = meshletStore;
					Volatile.Write( ref meshletStoreTried, true );
				}
			}

			return meshletStore;
		}
	}

	/// <summary>
	/// Generated LODs for GPU-driven aggregates (docs/reference/borealis-gpu-driven.md, "Generated LODs"): coarser levels of
	/// each fragment's range are simplified after load, and the culls draw each fragment at the coarsest whose error stays
	/// under <see cref="LodPixels"/>. On by default; <c>-no-lodgen</c> turns it off. Set before loading models: index pages
	/// keep room for the levels (<see cref="LodLevelRoom"/>).
	/// </summary>
	public bool GeneratedLods { get; set; } = !HasSwitch( "-no-lodgen" );

	/// <summary>
	/// Whether resident meshes of models without LODs of their own get generated levels too, as aggregate fragments do (on);
	/// <c>-no-mesh-lodgen</c> leaves them whole, for comparisons.
	/// </summary>
	public bool MeshLods { get; set; } = !HasSwitch( "-no-mesh-lodgen" );

	/// <summary>
	/// Seconds a resident instanced mesh (<c>SceneModelInstances</c>) cross-fades between LODs after it switches, the two
	/// dithered in complementary halves (<c>sbox/lod_fade.slangh</c>), in the view that owns the fades (<see cref="OwnsLodFade"/>);
	/// 0 switches at once; at most 32. Only draws whose material dithers it fade (<see cref="GpuMaterial.DithersLodFade"/>), the rest switch.
	/// <c>-no-lod-fade</c> sets it to 0.
	/// </summary>
	public float LodFadeTime { get; set; } = HasSwitch( "-no-lod-fade" ) ? 0 : 1;

	/// <summary>Transform slots the LOD fades keep a state word for; meshes in slots past them switch at once.</summary>
	internal const int LodFadeSlots = 1 << 20;

	BufferHandle lodFade;
	readonly WeakReference<object> lodFadeView = new( null );
	uint lodFadeSeen;
	bool wantsLodFade;
	readonly object lodFadeGate = new();
	volatile bool lodFadeMade;

	/// <summary>
	/// This frame's stamp for LOD fades, as a state word keeps one (<c>sbox/lod_fade.slangh</c>): its time in ticks of
	/// 1/256 s (bits 0-13, wrapping every 64 s) and its frame (bits 14-23): one for every cull of the frame.
	/// </summary>
	internal uint LodFadeNow { get; private set; }

	/// <summary>Seconds LOD fades take as the time instead of the device's clock (a recording's frame times); null: the clock.</summary>
	internal double? LodFadeClock { get; set; }

	/// <summary>A group that can fade is drawn: the culls get the fades' states from now on.</summary>
	internal void WantLodFade() => Volatile.Write( ref wantsLodFade, true );

	/// <summary>
	/// The LOD fades' states, a word per transform slot (made zeroed, every mesh unseen, at the start of the frame after a
	/// group that can fade is first drawn), and a fade's length in ticks; 0 ticks and no buffer while nothing fades.
	/// </summary>
	internal (BufferHandle States, uint Ticks) LodFades()
		=> LodFadeTime > 0 && lodFadeMade ? (lodFade, (uint)Math.Clamp( MathF.Round( LodFadeTime * 256 ), 1, 1 << 13 )) : (default, 0);

	/// <summary>At a frame's start: make the fades' states once a group that can fade has been drawn, cleared on the GPU.</summary>
	void MakeLodFades()
	{
		if ( lodFadeMade || LodFadeTime <= 0 || !Volatile.Read( ref wantsLodFade ) ) return;
		lodFade = Gpu.CreateBuffer( new BufferInfo { Size = LodFadeSlots * 4, Usage = BufferUsage.Storage | BufferUsage.CopyDestination, Name = "Borealis LOD fades" } );
		var list = Gpu.BeginCommandList( QueueType.Graphics, "LOD fades clear" );
		list.FillBuffer( lodFade, 0 );
		list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
		Gpu.Submit( list );
		lodFadeMade = true;
	}

	/// <summary>
	/// Whether <paramref name="view"/> owns this frame's LOD fades: the first main view to ask keeps them while it draws, and
	/// another takes them once it has stopped. Two views fading the same meshes towards their own LODs would restart each
	/// other's fades every frame. shortcut: one owner per device, so a second viewport's meshes switch at once and a second
	/// world's share slot numbers with the first's; keep a state buffer per render system if both ever need fades. The owner
	/// is held weakly, as views' other state is, so a view that has gone isn't kept.
	/// </summary>
	internal bool OwnsLodFade( object view )
	{
		if ( view is null ) return false;
		lock ( lodFadeGate )
		{
			if ( !lodFadeView.TryGetTarget( out var owner ) || GpuDrivenFrame - lodFadeSeen > 8 ) lodFadeView.SetTarget( owner = view );
			if ( !ReferenceEquals( owner, view ) ) return false;
			lodFadeSeen = GpuDrivenFrame;
			return true;
		}
	}

	/// <inheritdoc/>
	internal override float LevelPixels => MeshLods && LodStore is not null ? LodPixels : 0;

	/// <inheritdoc/>
	internal override int LevelsVersion => lodStore?.PublishVersion ?? 0;

	/// <summary>
	/// Room index pages keep for generated levels, as a fraction of the indices of the draws that may get them (draws of
	/// enough triangles in models without LODs of their own).
	/// </summary>
	public static float LodLevelRoom { get; set; } = 0.75f;

	/// <summary>
	/// The room pages keep for generated levels while <see cref="PermissiveLods"/> is on: a permissive chain holds about as
	/// many triangles as its range, and a level without room is left out with the coarser ones.
	/// </summary>
	public static float PermissiveLodLevelRoom { get; set; } = 1.0f;

	/// <summary>
	/// Whether generated levels collapse across attribute seams (<see cref="Borealis.Backend.Lods.LodConfig.Permissive"/>):
	/// the low preset's (<c>r.lod.permissive</c>). Read when the first range asks for levels, so a change applies after a
	/// restart; until then it sets the room pages keep for levels as they're made.
	/// </summary>
	public bool PermissiveLods
	{
		get => permissiveLods;
		set
		{
			if ( value == permissiveLods || Volatile.Read( ref lodStoreTried ) ) return;
			permissiveLods = value;
			if ( gpuDrivenTables is { LevelRoom: > 0 } tables ) tables.LevelRoom = value ? PermissiveLodLevelRoom : LodLevelRoom;
		}
	}
	bool permissiveLods;

	/// <summary>The error a generated level may have, in pixels at the fragment's nearest point (texels in a texel-sized cascade); <c>-lodgen-pixels</c>.</summary>
	public float LodPixels { get; set; } = float.TryParse( SwitchValue( "-lodgen-pixels" ), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pixels ) && pixels > 0 ? pixels : 1.0f;

	/// <summary>Threads simplifying this device's ranges at once: a quarter of the cores, as meshlets take. Set before the first model loads.</summary>
	public int LodThreads { get; set; } = Math.Max( 1, Environment.ProcessorCount / 4 );

	Borealis.Backend.Lods.LodStore lodStore;
	bool lodStoreTried;

	/// <summary>The generated levels of GPU-driven ranges, or null when <see cref="GeneratedLods"/> is off or the library isn't there.</summary>
	internal Borealis.Backend.Lods.LodStore LodStore
	{
		get
		{
			if ( !GeneratedLods || gpuDrivenTables is null || gpuDrivenTables.LevelRoom <= 0 ) return null;
			if ( Volatile.Read( ref lodStoreTried ) ) return lodStore;
			lock ( meshletStoreLock )
			{
				if ( !lodStoreTried )
				{
					lodStore = new Borealis.Backend.Lods.LodStore( Gpu, gpuDrivenTables, Borealis.Backend.Lods.LodConfig.Default with { Permissive = permissiveLods }, LodThreads, CacheFolder( "-no-lod-cache", "borealislods" ) ) { UseCooked = CookedMeshlets, Scratch = Scratch, Uploads = Uploads };
					gpuDrivenTables.Lods = lodStore;
					Volatile.Write( ref lodStoreTried, true );
				}
			}

			// Outside the lock: the meshlet store takes it too
			if ( lodStore is not null && lodStore.Meshlets is null ) lodStore.Meshlets = MeshletStore;
			return lodStore;
		}
	}

	/// <summary>Ranges whose meshlets or generated levels are still being built or waiting to be published.</summary>
	public int BuildsPending => (meshletStore?.Pending ?? 0) + (lodStore?.Pending ?? 0);

	/// <summary>Ranges asked for meshlets or generated levels so far: still moving while draws find their GPU-driven variants.</summary>
	public long BuildsRequested => (meshletStore?.Requested ?? 0) + (meshletStore?.Refused ?? 0) + (lodStore?.Requested ?? 0);

	/// <summary>View records written, by how they pick generated levels (<c>LodMode</c>: none, by distance, by texels, kept).</summary>
	internal readonly long[] LodModes = new long[4];

	/// <summary>
	/// Count the culls' level changes in views that keep levels (borealislab's <c>-lod-shimmer</c>): every change, those
	/// against the fragment's last change, to coarser and to finer levels, as of a few frames ago; null without generated LODs.
	/// </summary>
	public bool CountLodChanges
	{
		get => lodStore?.CountChanges ?? false;
		set
		{
			if ( LodStore is { } store ) store.CountChanges = value;
		}
	}

	/// <summary>The level changes counted so far (<see cref="CountLodChanges"/>).</summary>
	public (long Changes, long Reversals, long Coarser, long Finer)? LodChanges => lodStore?.Changes;

	/// <summary>What generated LODs have been built, for reports.</summary>
	public string LodReport
	{
		get
		{
			if ( lodStore is not { } s ) return GeneratedLods ? "generated LODs: none (meshopt not found or no GPU-driven geometry)" : "generated LODs: off";
			var (room, used) = gpuDrivenTables.LevelBytes;
			return $"generated LODs ({s.Config}, {LodPixels:0.##} px; view records by mode {string.Join( '/', LodModes )}, {s.SlicesTaken} views keeping levels): {s.Published:N0} ranges published of {s.Requested:N0} asked for ({s.Simplest:N0} simplify no further, {s.Dropped:N0} without room, {s.Pending:N0} pending, {s.WaitingForColor.Ranges:N0} of {s.WaitingForColor.Triangles:N0} triangles drawn in no GPU-driven colour pass), {s.Levels:N0} levels, {s.LevelTriangles:N0} level triangles over {s.BaseTriangles:N0}, {s.NoRoom:N0} levels without room; built in {s.BuildTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:0} ms of worker time ({s.CacheHits:N0} from the cache, {s.CookedHits:N0} cooked into their models, {s.CookedMisses:N0} in them made anyway); level indices {used / 1048576.0:0.0} MB ({room / 1048576.0:0.0} MB still kept for levels), tables {s.Bytes / 1048576.0:0.0} MB; {gpuDrivenTables.DescribeIndexPages()}; layouts {string.Join( "; ", s.FieldsSeen.OrderByDescending( f => f.Value ).Take( 4 ).Select( f => $"{f.Value} x {f.Key}" ) )}";
		}
	}

	/// <summary>The pass modules shaders without a material draw from (<see cref="SlangPasses"/>).</summary>
	public PassModules Passes { get; }

	/// <summary>
	/// Whether shaders that have a pass module beside them (post-processing, UI, tools, compute, the engine's fullscreen
	/// passes) draw from it, compiled with Slang (on), or from their compiled <c>.shader_c</c> programs. A shader only its
	/// module describes (no <c>.shader_c</c>) draws from it either way. Set it before drawing: variants already made keep
	/// their stages.
	/// </summary>
	public bool SlangPasses
	{
		get => !Shaders.CompiledFirst;
		set => Shaders.CompiledFirst = !value;
	}

	/// <summary>
	/// Whether a new device draws pass modules (<see cref="SlangPasses"/>): on unless the process was started with
	/// <c>-no-slang-passes</c> (or with <c>BOREALIS_NO_SLANG_PASSES=1</c>, for test runs), which draws every shader from its
	/// compiled programs, for comparisons.
	/// </summary>
	public static bool SlangPassesByDefault { get; } = !HasSwitch( "-no-slang-passes" ) && Environment.GetEnvironmentVariable( "BOREALIS_NO_SLANG_PASSES" ) != "1";

	BackendTexture Placeholder( string name, bool cube )
	{
		var texture = (BackendTexture)CreateTexture( new TextureDesc { Width = 1, Height = 1, Depth = 1, Format = TextureFormat.RGBA8888, Samples = 1, Mips = 1, Cube = cube, RenderTarget = cube }, name );
		Clear( texture, Color.Black );
		return texture;
	}

	static Format Map( TextureFormat format ) => format switch
	{
		TextureFormat.RGBA8888 => Format.RGBA8Unorm,
		TextureFormat.BGRA8888 => Format.BGRA8Unorm,
		TextureFormat.A8 => Format.R8Unorm,
		TextureFormat.R16F => Format.R16Float,
		TextureFormat.R32F => Format.R32Float,
		TextureFormat.R32_UINT => Format.R32Uint,
		TextureFormat.RG1616F => Format.RG16Float,
		TextureFormat.RG3232F => Format.RG32Float,
		TextureFormat.R11G11B10F => Format.RG11B10Float,
		TextureFormat.RGB323232F => Format.RGB32Float,
		TextureFormat.RGBA16161616 => Format.RGBA16Unorm,
		TextureFormat.RGBA16161616F => Format.RGBA16Float,
		TextureFormat.RGBA32323232F => Format.RGBA32Float,
		TextureFormat.RGBA1010102 => Format.RGB10A2Unorm,
		TextureFormat.BGRA1010102 => Format.BGR10A2Unorm,
		TextureFormat.D16 => Format.D16Unorm,
		TextureFormat.D32 => Format.D32Float,
		TextureFormat.D24S8 => Format.D24UnormS8Uint,
		TextureFormat.D32FS8 => Format.D32FloatS8Uint,
		_ => Format.RGBA8Unorm,
	};

	static TextureFormat Map( Format format ) => format.Linear() switch
	{
		Format.RGBA8Unorm => TextureFormat.RGBA8888,
		Format.BGRA8Unorm => TextureFormat.BGRA8888,
		Format.R8Unorm => TextureFormat.A8,
		Format.R16Float => TextureFormat.R16F,
		Format.R32Float => TextureFormat.R32F,
		Format.R32Uint => TextureFormat.R32_UINT,
		Format.RG16Float => TextureFormat.RG1616F,
		Format.RG32Float => TextureFormat.RG3232F,
		Format.RG11B10Float => TextureFormat.R11G11B10F,
		Format.RGB32Float => TextureFormat.RGB323232F,
		Format.RGBA16Unorm => TextureFormat.RGBA16161616,
		Format.RGBA16Float => TextureFormat.RGBA16161616F,
		Format.RGBA32Float => TextureFormat.RGBA32323232F,
		Format.RGB10A2Unorm => TextureFormat.RGBA1010102,
		Format.BGR10A2Unorm => TextureFormat.BGRA1010102,
		_ => TextureFormat.Unknown,
	};

	/// <summary>The format a texture is in on the GPU (D24S8 may be D32S8 there, as <see cref="Device"/> makes it).</summary>
	internal static Format FormatOf( BackendTexture texture ) => Map( texture.Format );

	/// <inheritdoc/>
	public override GpuTexture CreateTexture( in TextureDesc desc, string name )
	{
		var format = Map( desc.Format );
		var samples = Math.Max( desc.Samples, 1 );
		var usage = TextureUsage.CopySource | TextureUsage.CopyDestination;
		// Multisampled targets aren't sampled, except depth (a frame's depth chain reads it, D_MSAA, as Source 2's targets
		// allow) and those that ask (the opaque pass's normals, which reflections read)
		if ( samples == 1 || format.IsDepth() || desc.SampledMultisampled ) usage |= TextureUsage.Sampled;
		if ( desc.RenderTarget ) usage |= format.IsDepth() ? TextureUsage.DepthTarget : TextureUsage.ColorTarget;
		if ( desc.Storage ) usage |= TextureUsage.Storage;

		var info = new TextureInfo
		{
			Width = desc.Width,
			Height = desc.Height,
			Depth = desc.Depth > 1 ? desc.Depth : 1,
			Layers = 1,
			Mips = Math.Max( desc.Mips, 1 ),
			Samples = samples,
			Dimension = desc.Cube ? TextureDimension.TextureCube : desc.Depth > 1 ? TextureDimension.Texture3D : TextureDimension.Texture2D,
			Format = format,
			Usage = usage,
			Name = name,
		};

		// Initial pixels for mip 0: a 2D texture's, or every slice of a volume's
		var texture = new BackendTexture( this, Gpu.CreateTexture( info ), desc, name );
		if ( !desc.Data.IsEmpty && !desc.Cube )
		{
			Gpu.WriteTexture( texture.Handle, desc.Data.Span );
			texture.Layout = ImageLayout.ShaderRead;
		}

		return texture;
	}

	/// <summary>
	/// A compiled texture (<c>.vtex_c</c>) from the content, loaded once; a black 1x1 stand-in (a cube for cube paths)
	/// when it isn't there or its format has no Borealis.Gpu form.
	/// </summary>
	public override GpuTexture LoadTexture( string path ) => LoadOnce( path, streamed: false );

	/// <summary>
	/// A material's texture: with <see cref="StreamTextures"/>, its tail first, and the mips its draws ask for streamed
	/// in later; otherwise as <see cref="LoadTexture(string)"/> loads it.
	/// </summary>
	internal GpuTexture MaterialTextureFile( string path )
	{
		var texture = LoadOnce( path, streamed: StreamTextures, hold: collectingTextures is not null );
		if ( !string.IsNullOrEmpty( path ) ) collectingTextures?.Add( path );
		return texture;
	}

	// Same-path callers join the load; neither file I/O nor the upload's wait holds the cache monitor.
	readonly HashSet<string> makingTextures = new( StringComparer.OrdinalIgnoreCase );

	GpuTexture LoadOnce( string path, bool streamed, bool hold = false )
		=> LoadOnce( path, streamed, hold, readyOnly: false, out _ );

	GpuTexture LoadOnce( string path, bool streamed, bool hold, bool readyOnly, out bool pending )
	{
		pending = false;
		AheadTexture ahead = null;
		lock ( loadedTextures )
		{
			while ( makingTextures.Contains( path ) )
			{
				if ( readyOnly )
				{
					pending = true;
					return null;
				}
				Monitor.Wait( loadedTextures );
			}

			if ( loadedTextures.TryGetValue( path, out var texture ) )
			{
				// Asked for whole by something that doesn't ask for mips
				if ( !streamed && texture is BackendTexture { Stream: { } stream } ) stream.Pinned = true;
				TakeTextureHold( path, hold );
				return texture;
			}

			if ( readyOnly && (!HasReadTexture( path, tail: streamed ) ||
				!(readTextures[path].Uploaded || readTextures[path].File is null || readTextures[path].File.Format == Format.Unknown)) )
			{
				pending = true;
				return null;
			}

			if ( readTextures.Remove( path, out ahead ) ) CountAhead( ahead, -1 );
			makingTextures.Add( path );
		}

		BackendTexture made = null;
		InvalidDataException invalid = null;
		var placeholder = false;
		try
		{
			try { made = Load( path, streamed, ahead, readyOnly ); }
			catch ( InvalidDataException e ) { invalid = e; }
			// A failed transactional acquisition has no owner. Publishing a placeholder here would make the next
			// acquisition succeed without reading the invalid file and would commit an otherwise rejected reload.
			if ( invalid is null || !hold )
			{
				placeholder = made is null;
				made ??= Placeholder( path, cube: IsCubePath( path ) );
			}
		}
		finally
		{
			lock ( loadedTextures )
			{
				if ( made is not null )
				{
					made.ContentPath = path;
					loadedTextures[path] = made;
					if ( placeholder ) negativeTextures.Add( path );
					if ( invalid is null ) TakeTextureHold( path, hold );
				}
				makingTextures.Remove( path );
				Monitor.PulseAll( loadedTextures );
			}
		}

		if ( invalid is not null ) throw new InvalidDataException( $"{path}: {invalid.Message}", invalid );
		return made;
	}

	void TakeTextureHold( string path, bool hold )
	{
		if ( string.IsNullOrEmpty( path ) ) return;
		if ( !textureLives.TryGetValue( path, out var life ) ) textureLives[path] = life = new ContentLife();
		if ( hold ) life.Holders++;
		else life.Pinned = true;
	}

	/// <summary>
	/// The texture at <paramref name="path"/> when it's loaded, whole, and pinned for good (<see cref="LoadTexture"/>'s, the
	/// view's lookup tables), so the engine's own <c>Texture.Load</c> of the same file can borrow it rather than read a second
	/// copy; null otherwise. Its handle stays its own: moves out of a draining block swap the copy in under it.
	/// </summary>
	internal BackendTexture PinnedTexture( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return null;
		lock ( loadedTextures )
		{
			if ( !textureLives.TryGetValue( path, out var life ) || !life.Pinned ) return null;
			return loadedTextures.TryGetValue( path, out var loaded ) && loaded is BackendTexture { Stream: null } texture ? texture : null;
		}
	}

	static bool IsCubePath( string path ) => path.Contains( "cube", StringComparison.OrdinalIgnoreCase );

	BackendTexture Load( string path, bool streamed, AheadTexture ahead, bool readyOnly )
	{
		// Read ahead on a worker for a model loading asynchronously (LoadModelAsync), else from the content's folders or
		// packages (a map's VPK); a streamed texture's tail, unless it doesn't stream. Its mips are pooled until written.
		try
		{
			if ( !readyOnly && ahead is not null && ((!streamed && !ahead.Whole) || ahead.Version != Content.Version) )
			{
				ReleaseAhead( ahead );
				ahead = null;
			}

			if ( ahead?.Error is { } invalid ) throw invalid;
			if ( ahead is null )
			{
				ahead = new AheadTexture();
				ahead.File = streamed ? TextureStreamer.ReadMips( Content, path, TextureFile.Tail ) : null;
				if ( ahead.File is null || (ahead.File.TopMip > 0 && !TextureStreamer.Streams( ahead.File )) )
				{
					ahead.File?.Release();
					ahead.File = null;
					ahead.File = TextureStreamer.ReadWhole( Content, path );
				}
			}

			var made = Make( path, streamed, ahead.File, ahead.Image, ahead.Staged, ahead.Uploaded );
			if ( made is not null && ahead.Image.IsValid )
			{
				// Its image is the texture's now: no longer held ahead
				ReleaseAheadImageCredit( ahead );
				ahead.Image = default;
			}
			return made;
		}
		finally
		{
			ReleaseAhead( ahead );
		}
	}

	BackendTexture Make( string path, bool streamed, TextureFile texture, TextureHandle image, BufferHandle staged, bool uploaded )
	{
		if ( texture is null ) return null;
		if ( texture.Format == Format.Unknown ) return null;
		if ( texture.TopMip > 0 && !TextureStreamer.Streams( texture ) ) return null;

		var desc = new TextureDesc
		{
			Width = texture.Width,
			Height = texture.Height,
			Depth = texture.Depth,
			Mips = texture.Mips,
			Samples = 1,
			Cube = texture.Dimension is TextureDimension.TextureCube or TextureDimension.TextureCubeArray,
			Format = Map( texture.Format ),
		};

		var made = new BackendTexture( this, uploaded ? image : CreateTexture( texture, path, image, staged ), desc, path ) { Layout = ImageLayout.ShaderRead, Dimension = texture.Dimension };
		// Kept where the streamer can move it out of a block being emptied whether or not it streams: textures read whole
		// (a map's lightmaps and probe volumes) stayed put, and the blocks they were in never drained
		if ( streamed && TextureStreamer.Streams( texture ) ) made.Stream = Streamer.Add( made, path, texture );
		else Streamer.Keep( made );
		return made;
	}

	// A texture file's image with every mip written: the one its read made ahead (ImageAheadBytes) when it's for this file,
	// copied from the mips its read staged (StageAheadBytes)
	TextureHandle CreateTexture( TextureFile texture, string path, TextureHandle image, BufferHandle staged )
	{
		if ( !image.IsValid )
		{
			if ( Gpu.HasDeferredUploads ) return texture.Create( Gpu, path );
			var list = Gpu.BeginCommandList( QueueType.Graphics, "Load texture" );
			TextureHandle made = default;
			try
			{
				made = texture.Create( Gpu, path, list );
				Gpu.Wait( Gpu.Submit( list ) );
				return made;
			}
			catch
			{
				list.Discard();
				if ( made.IsValid ) Gpu.Destroy( made );
				throw;
			}
		}

		if ( staged.IsValid )
		{
			// Its read let go of its mips once they were staged: copied from there, in a list of its own outside a deferred scope
			if ( Gpu.HasDeferredUploads ) texture.CopyStaged( Gpu.DeferredTextureTransfer( image, staged ), staged );
			else
			{
				var list = Gpu.BeginCommandList( QueueType.Graphics, "Staged texture" );
				texture.CopyStaged( list, staged, image );
				if ( BatchSubmits ) Gpu.SubmitLater( list );
				else Gpu.Submit( list );
			}

			// The copy from its staging is its upload: counted in the models' share once, here (it isn't a deferred write, and its
			// staging stopped being held as it was taken to be made)
			Uploads.Charge( UploadUse.Models, Gpu.SizeOf( staged ) );
			StagedTextures++;
		}
		else
		{
			for ( int mip = texture.TopMip; mip < texture.Mips; mip++ ) texture.Write( Gpu, image, mip );
		}

		return image;
	}

	/// <summary>Textures made from mips staged on the worker that read them (<see cref="StageAheadBytes"/>), for tests.</summary>
	internal int StagedTextures { get; private set; }

	/// <inheritdoc/>
	public override GpuTexture Black => black;

	/// <inheritdoc/>
	public override int MissingTextureViewIndex( bool srgb ) => black.ViewIndex( srgb, TextureViewDimension.Default );

	/// <inheritdoc/>
	public override void Clear( GpuTexture texture, Color color )
	{
		var t = (BackendTexture)texture;

		// In a DeferUploads scope (the mirror applying a frame's changes: a map's capture cubes, made at once), with the
		// scope's list rather than a list each
		var deferred = Gpu.DeferredTextureTransfer( t.Handle );
		var list = deferred.IsValid ? null : Gpu.BeginCommandList( QueueType.Graphics, "Clear texture" );
		var transfer = deferred.IsValid ? deferred : new Device.TextureTransfer( list, t.Handle );
		transfer.Barrier( TextureBarrier.Transition( default, t.Layout, ImageLayout.CopyDestination, PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
		transfer.Clear( new System.Numerics.Vector4( color.r, color.g, color.b, color.a ) );
		transfer.Barrier( TextureBarrier.Transition( default, ImageLayout.CopyDestination, ImageLayout.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead ) );
		t.Layout = ImageLayout.ShaderRead;
		if ( deferred.IsValid ) return;

		// In order with what's submitted after it, as MakeReadable: not waited for, which held the main thread for the GPU
		if ( BatchSubmits ) Gpu.SubmitLater( list );
		else Gpu.Submit( list );
	}

	/// <summary>
	/// Move a target a frame drew into to where shaders sample it, in a list of its own that reaches the GPU before anything
	/// submitted after: a view rendered for another's draws to read (a water body's refraction).
	/// </summary>
	public void MakeReadable( GpuTexture texture )
	{
		if ( texture is not BackendTexture t || t.Layout == ImageLayout.ShaderRead ) return;

		var list = Gpu.BeginCommandList( QueueType.Graphics, "Borealis readable" );
		list.Barrier( TextureBarrier.Transition( t.Handle, t.Layout, ImageLayout.ShaderRead, PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead ) );
		if ( BatchSubmits ) Gpu.SubmitLater( list );
		else Gpu.Submit( list );
		t.Layout = ImageLayout.ShaderRead;
	}

	/// <summary>
	/// Someone else's buffer on this device (the engine's copy of a game's buffer) as a <see cref="GpuBuffer"/> draws can
	/// bind by attribute. Disposing it leaves the buffer alone; its owner keeps it alive while it's bound.
	/// </summary>
	public GpuBuffer BorrowBuffer( BufferHandle handle, int elementCount, int elementSize, string name )
	{
		var size = Math.Max( (long)elementCount * elementSize, 16 );
#pragma warning disable CA2000 // Returned, and disposing it frees nothing
		return new GpuBuffer( this, new BackendBuffer( this, handle, size, name, owned: false ), Math.Max( elementCount, 1 ), Math.Max( elementSize, 1 ) );
#pragma warning restore CA2000
	}

	/// <summary>Whether <paramref name="buffer"/> is bound as <paramref name="handle"/>.</summary>
	public static bool Binds( GpuBuffer buffer, BufferHandle handle ) => buffer?.Resource is BackendBuffer backing && backing.Handle.Equals( handle );

	/// <inheritdoc/>
	public override IDisposable CreateBuffer( int elementCount, int elementSize, GpuBuffer.UsageFlags usage, string name )
	{
		var bufferUsage = BufferUsage.Storage;
		if ( (usage & GpuBuffer.UsageFlags.Vertex) != 0 ) bufferUsage |= BufferUsage.Vertex;
		if ( (usage & GpuBuffer.UsageFlags.Index) != 0 ) bufferUsage |= BufferUsage.Index;
		if ( (usage & GpuBuffer.UsageFlags.IndirectDrawArguments) != 0 ) bufferUsage |= BufferUsage.Indirect;

		var size = (long)elementCount * elementSize;
		return new BackendBuffer( this, Gpu.CreateBuffer( new BufferInfo { Size = size, Usage = bufferUsage, Name = name } ), size, name );
	}

	/// <inheritdoc/>
	public override void SetData( GpuBuffer buffer, ReadOnlySpan<byte> data ) => Gpu.WriteBuffer( Own( (BackendBuffer)buffer.Resource ).Handle, data );

	/// <summary><paramref name="buffer"/>, if this device made it; another device's handle would name one of this device's buffers.</summary>
	internal BackendBuffer Own( BackendBuffer buffer )
		=> buffer.Device == this ? buffer : throw new ArgumentException( $"Buffer {buffer.Name} belongs to another device", nameof( buffer ) );

	/// <inheritdoc/>
	public override ShaderParameters CreateParameters() => new BackendParameters();

	/// <summary>
	/// A light probe volume's attributes here: <c>PerBatchLightProbeVolumeConstantBuffer_t</c> as
	/// <c>CSceneLightProbeVolumeObject::CreateConstants</c> makes it - world to the box's [0, 1] through the volume's
	/// transform, the probe texture's texel-centre range, its three textures' bindless indices - and the flags for baked
	/// lighting from a probe. Null unless <paramref name="probe"/> is a 3D texture here; an index or scalar texture that
	/// isn't is the probe's, as the shader samples each as 3D. When volumes share an atlas, <paramref name="atlasZScale"/> is
	/// the fraction of the textures' depth that is this volume's and <paramref name="atlasZOffset"/> where it starts: the
	/// texel range covers that part's first face, and they go in the range's w (scale in min, offset in max), where the shader
	/// reads them.
	/// </summary>
	public ShaderParameters LightProbeVolumeParameters( GpuTexture probe, GpuTexture indices, GpuTexture scalars, Transform transform, Vector3 mins, Vector3 maxs,
		float atlasZScale = 1.0f, float atlasZOffset = 0.0f )
	{
		if ( probe is not BackendTexture { Dimension: TextureDimension.Texture3D } ) return null;
		if ( indices is not BackendTexture { Dimension: TextureDimension.Texture3D } ) indices = probe;
		if ( scalars is not BackendTexture { Dimension: TextureDimension.Texture3D } ) scalars = probe;

		var size = maxs - mins;
		var position = transform.Position;
		Vector3[] axes = [transform.Rotation.Forward, transform.Rotation.Left, transform.Rotation.Up];
		float[] boxMins = [mins.x, mins.y, mins.z];
		float[] boxSizes = [size.x, size.y, size.z];
		var rows = new Vector4[3];
		for ( int i = 0; i < 3; i++ )
		{
			var a = axes[i] / boxSizes[i];
			rows[i] = new Vector4( a.x, a.y, a.z, -(Vector3.Dot( axes[i], position ) + boxMins[i]) / boxSizes[i] );
		}

		const int Layers = 6;
		var info = Gpu.InfoOf( ((BackendTexture)probe).Handle );
		var half = new Vector3( 0.5f / info.Width, 0.5f / info.Height, 0.5f / Math.Max( info.Depth, 1 ) );
		var constants = new LightProbeVolumeConstants
		{
			Row0 = rows[0],
			Row1 = rows[1],
			Row2 = rows[2],
			TextureMin = new Vector4( half.x, half.y, atlasZOffset + half.z, atlasZScale ),
			TextureMax = new Vector4( 1 - half.x, 1 - half.y, atlasZOffset + atlasZScale / Layers - half.z, atlasZOffset ),
			Colour = new Vector4( 1, 1, 1, 0 ),
			Probe = probe.BindlessIndex,
			Indices = indices.BindlessIndex,
			Scalars = scalars.BindlessIndex,
		};

		var attributes = CreateParameters();
		attributes.SetData( "PerBatchLightProbeVolumeConstantBuffer_t", constants );
		attributes.Set( "UsesBakedLightmaps", false );
		attributes.Set( "UsesBakedLightingFromProbe", true );
		attributes.SetCombo( "D_BAKED_LIGHTING_FROM_PROBE", 1 );
		attributes.SetCombo( "D_BAKED_LIGHTING_FROM_LIGHTMAP", 0 );
		return attributes;
	}

	/// <summary><c>PerBatchLightProbeVolumeConstantBuffer_t</c>.</summary>
	struct LightProbeVolumeConstants
	{
		public Vector4 Row0, Row1, Row2;
		public Vector4 TextureMin, TextureMax, Colour;
		public int Probe, Indices, Scalars;
	}

	/// <summary>
	/// Lightmap attributes over <paramref name="lightmaps"/> (texture paths), as native's <c>SetSceneObjectLightmapAttributes</c>
	/// binds a world's: the textures by their base names, their bindless indices and <paramref name="uvScale"/> in
	/// <c>BakedLightingConstantBuffer_t</c>, and the lightmap combo. Null when none is readable; those that aren't go in
	/// <paramref name="problems"/>.
	/// </summary>
	public ShaderParameters LightmapParameters( IEnumerable<string> lightmaps, System.Numerics.Vector2 uvScale, List<string> problems = null )
	{
		var textures = new List<(string Name, GpuTexture Texture)>();
		foreach ( var path in lightmaps )
		{
			var name = Path.GetFileNameWithoutExtension( path );
			if ( name == "debug_chart_color" ) continue;
			if ( LoadTexture( path ) is BackendTexture { Dimension: TextureDimension.Texture2DArray } texture ) textures.Add( (name, texture) );
			else problems?.Add( $"lightmap {path} isn't readable" );
		}
		return LightmapParameters( textures, uvScale );
	}

	ShaderParameters LightmapParameters( List<(string Name, GpuTexture Texture)> textures, System.Numerics.Vector2 uvScale )
	{
		if ( textures.Count == 0 ) return null;

		var constants = new LightmapConstants { UvScale = new Vector4( uvScale.X > 0 ? uvScale.X : 1, uvScale.Y > 0 ? uvScale.Y : 1, 0, 0 ) };
		var attributes = CreateParameters();
		for ( int i = 0; i < textures.Count && i < 8; i++ )
		{
			attributes.Set( textures[i].Name, textures[i].Texture );
			constants.Indices[i] = textures[i].Texture.BindlessIndex;
		}

		attributes.SetData( "BakedLightingConstantBuffer_t", constants );
		attributes.Set( "UsesBakedLightmaps", true );
		attributes.Set( "UsesBakedLightingFromProbe", false );
		attributes.SetCombo( "D_BAKED_LIGHTING_FROM_PROBE", 0 );
		attributes.SetCombo( "D_BAKED_LIGHTING_FROM_LIGHTMAP", 1 );
		return attributes;
	}

	/// <summary>
	/// Lightmap attributes over a bake's textures (<c>SceneObject.SetLightmap</c>: indices, strengths, irradiance, direction, in
	/// that order), as native's <c>SetSceneObjectLightmapAttributes</c> binds them: each texture's bindless index through a 2D
	/// array view (the lightmap shaders read a map's arrays; a bake's are plain 2D), <paramref name="uvScale"/> (one over the
	/// lightmap's size: the mesh's lightmap coordinates are in luxels) in <c>BakedLightingConstantBuffer_t</c>, the textures
	/// themselves, so a draw reading them has them ready, and the lightmap combo.
	/// </summary>
	public ShaderParameters BakedLightmapParameters( ReadOnlySpan<GpuTexture> textures, System.Numerics.Vector2 uvScale )
	{
		var constants = new LightmapConstants { UvScale = new Vector4( uvScale.X, uvScale.Y, 0, 0 ) };
		var attributes = CreateParameters();
		for ( int i = 0; i < textures.Length && i < BakedLightmapNames.Length; i++ )
		{
			attributes.Set( BakedLightmapNames[i], textures[i] );
			constants.Indices[i] = textures[i].ViewIndex( false, TextureViewDimension.Texture2DArray );
		}

		attributes.SetData( "BakedLightingConstantBuffer_t", constants );
		attributes.Set( "UsesBakedLightmaps", true );
		attributes.Set( "UsesBakedLightingFromProbe", false );
		attributes.SetCombo( "D_BAKED_LIGHTING_FROM_PROBE", 0 );
		attributes.SetCombo( "D_BAKED_LIGHTING_FROM_LIGHTMAP", 1 );
		return attributes;
	}

	// What a bake's textures are bound as beside their indices: names no shader declares, so they only keep them ready
	static readonly StringToken[] BakedLightmapNames = [new( "BakedLightmapIndices" ), new( "BakedLightmapStrengths" ), new( "BakedLightmapIrradiance" ), new( "BakedLightmapDirection" )];

	readonly Dictionary<string, ShaderParameters> mapLightmaps = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<string> lightmapReads = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, MapLightmapBuild> mapLightmapBuilds = new( StringComparer.OrdinalIgnoreCase );

	sealed class MapLightmapBuild
	{
		public int Next;
		public (int, long) Version;
		public bool Failed;
		public readonly List<string> Holds = new();
		public readonly List<(string Name, GpuTexture Texture)> Textures = new();
	}

	/// <summary>
	/// Read a map's lighting manifest and prefetch its textures without retaining the parsed world.
	/// </summary>
	public void ReadMapLightmapsAhead( string folder )
	{
		if ( string.IsNullOrEmpty( folder ) ) return;
		lock ( mapLightmaps )
		{
			if ( mapLightmaps.ContainsKey( folder ) || !lightmapReads.Add( folder ) ) return;
			QueueWorkItem();
			_ = System.Threading.Tasks.Task.Run( () =>
			{
				var admitted = false;
				try
				{
					if ( !(admitted = StartWorkItem( "lightmaps" )) ) return;
					var (paths, _) = Borealis.Source2.World.WorldFile.LoadLighting( Content, $"{folder}/world.vwrld" );
					foreach ( var path in paths ) _ = RequestTexture( path, tail: false );
				}
				catch ( Exception e ) when ( e is IOException or InvalidDataException or KeyNotFoundException )
				{
					// A prefetch is optional; the scene already has its own lighting manifest.
				}
				finally
				{
					lock ( mapLightmaps ) lightmapReads.Remove( folder );
					EndWorkItem( admitted );
				}
			} );
		}
	}

	/// <summary>
	/// Whether <see cref="MapLightmapParameters"/> waits for each lightmap write, as it did, rather than deferring them into
	/// the frame's submission. For comparisons.
	/// </summary>
	internal static bool WaitForLightmapUploads { get; set; }

	/// <summary>
	/// Load the map's lightmaps synchronously, for callers that explicitly need them now. The scene uses
	/// <see cref="MapLightmapParametersAsync"/> instead.
	/// </summary>
	public ShaderParameters MapLightmapParameters( string folder )
	{
		if ( string.IsNullOrEmpty( folder ) ) return null;
		lock ( mapLightmaps )
		{
			if ( mapLightmaps.TryGetValue( folder, out var cached ) ) return cached;
		}
		try
		{
			var (paths, scale) = Borealis.Source2.World.WorldFile.LoadLighting( Content, $"{folder}/world.vwrld" );
			return MakeMapLightmaps( folder, paths, scale, async: false, out _ );
		}
		catch ( Exception e ) when ( e is IOException or InvalidDataException or KeyNotFoundException )
		{
			return null;
		}
	}

	/// <summary>Make the lightmaps named by an already read world, without waiting on file reads or an entire set of uploads.</summary>
	public ShaderParameters MapLightmapParametersAsync( string folder, IReadOnlyList<string> paths, System.Numerics.Vector2 uvScale, out bool pending )
		=> MakeMapLightmaps( folder, paths, uvScale, async: true, out pending );

	ShaderParameters MakeMapLightmaps( string folder, IReadOnlyList<string> paths, System.Numerics.Vector2 uvScale, bool async, out bool pending )
	{
		pending = false;
		if ( string.IsNullOrEmpty( folder ) ) return null;
		lock ( mapLightmaps )
		{
			if ( mapLightmaps.TryGetValue( folder, out var cached ) ) return cached;
			var version = Content.Version;
			if ( mapLightmapBuilds.TryGetValue( folder, out var build ) && build.Version != version )
			{
				ReleaseTextures( build.Holds );
				mapLightmapBuilds.Remove( folder );
				build = null;
			}

			if ( build is null ) mapLightmapBuilds[folder] = build = new MapLightmapBuild { Version = version };
			if ( build.Failed ) return null;
			try
			{
				using var zone = Zones.MapLightmaps.Start();
				using var uploads = !async && !WaitForLightmapUploads ? Gpu.DeferUploads() : default;
				for ( ; build.Next < paths.Count; build.Next++ )
				{
					var path = paths[build.Next];
					var name = Path.GetFileNameWithoutExtension( path );
					if ( string.IsNullOrEmpty( path ) || name == "debug_chart_color" ) continue;

					var texture = async ? LoadTextureAsync( path, out pending, hold: true ) : HoldTexture( path );

					if ( pending ) return null;
					build.Holds.Add( path );
					if ( texture is BackendTexture { Dimension: TextureDimension.Texture2DArray } ) build.Textures.Add( (name, texture) );
				}

				return mapLightmaps[folder] = LightmapParameters( build.Textures, uvScale );
			}
			catch ( Exception e ) when ( e is IOException or InvalidDataException or KeyNotFoundException )
			{
				ReleaseTextures( build.Holds );
				build.Holds.Clear();
				build.Textures.Clear();
				build.Failed = true;
				// Keep the failed build's version, so a content change can try again.
				return null;
			}
		}
	}

	// Mirrors drawing each map's lightmaps (HoldMapLightmaps)
	readonly Dictionary<string, int> mapLightmapHolders = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>A world drawing the map in <paramref name="folder"/>'s lightmaps; <see cref="ReleaseMapLightmaps"/> when it's gone.</summary>
	public void HoldMapLightmaps( string folder )
	{
		lock ( mapLightmaps ) mapLightmapHolders[folder] = mapLightmapHolders.GetValueOrDefault( folder ) + 1;
	}

	/// <summary>Map lightmap sets freed once no world drew them, for soaks and tests.</summary>
	public int MapLightmapsReleased { get; private set; }

	/// <summary>
	/// A world no longer draws these lightmaps. The last world releases the set's holds without affecting other texture owners.
	/// </summary>
	public void ReleaseMapLightmaps( string folder )
	{
		MapLightmapBuild build;
		lock ( mapLightmaps )
		{
			if ( !mapLightmapHolders.TryGetValue( folder, out var holders ) ) return;
			if ( --holders > 0 )
			{
				mapLightmapHolders[folder] = holders;
				return;
			}

			mapLightmapHolders.Remove( folder );
			mapLightmaps.Remove( folder );
			mapLightmapBuilds.Remove( folder, out build );
		}

		if ( build is not null ) ReleaseTextures( build.Holds );

		MapLightmapsReleased++;
	}

	/// <summary>Eight lightmap bindless indices (six used), as two int4s.</summary>
	[InlineArray( 8 )]
	struct LightmapIndices
	{
		int element;
	}

	/// <summary><c>BakedLightingConstantBuffer_t</c>: the uv scale and the lightmaps' bindless indices.</summary>
	struct LightmapConstants
	{
		public Vector4 UvScale;
		public LightmapIndices Indices;
	}

	/// <inheritdoc/>
	public override GpuTexture SheetMetadata => SheetCache ?? sheetMetadata;

	/// <summary>
	/// The sheet cache sprite shaders read sheet textures' frames from (native's layout, which the engine fills), or null for
	/// none: <see cref="SheetMetadata"/> is a placeholder then.
	/// </summary>
	public GpuTexture SheetCache { get; set; }

	/// <summary>A compiled material's texture for a shader variable (<c>g_tSkyTexture</c>), or null.</summary>
	public GpuTexture MaterialTexture( string material, string variable ) => MaterialTexture( LoadMaterial( material ), variable );

	/// <summary>
	/// <see cref="MaterialTexture(string, string)"/> without pinning the material: what's drawn outside the worlds (a water
	/// body's reflection reading the sky's cubemap) borrows it, and it goes with the worlds that hold it (their sky's). One not
	/// loaded yet is loaded unheld (<see cref="UnheldMaterial"/>), so the first world to hold it and let go frees it.
	/// </summary>
	public GpuTexture LoadedMaterialTexture( string material, string variable )
	{
		GpuMaterial loaded;
		lock ( sharedMaterials ) sharedMaterials.TryGetValue( material, out loaded );
		loaded ??= UnheldMaterial( material );
		return MaterialTexture( loaded, variable ) ?? FileTexture( material, loaded, variable );
	}

	internal void AskMaterialTexture( string material, string variable, int size )
	{
		GpuMaterial loaded;
		lock ( sharedMaterials ) sharedMaterials.TryGetValue( material, out loaded );
		loaded ??= UnheldMaterial( material );
		var texture = MaterialTexture( loaded, variable, whole: false ) ?? FileTexture( material, loaded, variable, whole: false );
		AskTexture( texture, size );
	}

	/// <summary>
	/// A texture a material drawn as a surface names (<see cref="ConvertedMaterial.File"/>), whether its surface reads it or
	/// not (a water material's caustics, which only the CPU reads): held with the material, as the textures its draws read
	/// are. A whole-image lookup additionally pins its stream. Null when the material names none for the variable.
	/// </summary>
	GpuTexture FileTexture( string path, GpuMaterial material, string variable, bool whole = true )
	{
		lock ( sharedMaterials )
		{
			if ( material is not ConvertedMaterial { File: { } file } || !file.Textures.TryGetValue( variable, out var texturePath ) || string.IsNullOrEmpty( texturePath ) ) return null;
			var life = LifeOf( path );
			life.Read ??= new List<string>();
			var held = life.Read.Contains( texturePath, StringComparer.OrdinalIgnoreCase );
			var texture = held ? HeldTexture( texturePath ) : LoadOnce( texturePath, streamed: !whole && StreamTextures, hold: true );
			if ( !held ) life.Read.Add( texturePath );
			if ( whole && texture is BackendTexture { Stream: { } stream } ) stream.Pinned = true;
			return texture;
		}
	}

	/// <summary>
	/// A material loaded as <see cref="ModelMaterial"/> loads one (its textures held by it), but neither held nor pinned: it
	/// stays until something holds it (<see cref="ModelMaterial"/>) and lets it go (<see cref="ReleaseModelMaterial"/>).
	/// </summary>
	GpuMaterial UnheldMaterial( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return LoadMaterial( path );
		lock ( sharedMaterials )
		{
			var material = ModelMaterial( path );
			LifeOf( path ).Holders--;
			return material;
		}
	}

	/// <summary>A material's texture for a shader variable, or null (<see cref="MaterialTexture(string, string)"/>).</summary>
	public GpuTexture MaterialTexture( GpuMaterial material, string variable ) => MaterialTexture( material, variable, whole: true );

	static GpuTexture MaterialTexture( GpuMaterial material, string variable, bool whole )
	{
		if ( material is not BackendMaterial m || !m.Textures.TryGetValue( variable, out var texture ) ) return null;

		// Used outside the material's draws, which are what ask for its mips
		if ( whole && texture?.Stream is { } stream ) stream.Pinned = true;
		return texture;
	}

	// LoadTwoSidedMaterial's, by path, under sharedMaterials' lock
	readonly Dictionary<string, GpuMaterial> twoSidedMaterials = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// A second <see cref="LoadMaterial(string)"/> of <paramref name="path"/> with <c>F_RENDER_BACKFACES</c> set in code,
	/// which draws its variants' two-sided twins: the same compiled shaders, culling nothing. Reloaded with the first.
	/// </summary>
	internal override GpuMaterial LoadTwoSidedMaterial( string path )
	{
		lock ( sharedMaterials )
		{
			if ( twoSidedMaterials.TryGetValue( path, out var material ) ) return material;
			var life = LifeOf( path );

			// Its textures held by it, as its reloads' are, so a reload that replaces them lets them go
			var holds = new List<string>();
			var outer = collectingTextures;
			collectingTextures = holds;
			try
			{
				material = LoadFileMaterial( path );
				SetFeaturesOnMaterial( material, new Dictionary<string, int> { [BackendMaterial.RenderBackfaces] = 1 } );
			}
			catch
			{
				ReleaseTextures( holds );
				ReleaseMaterial( material );
				throw;
			}
			finally
			{
				collectingTextures = outer;
			}

			if ( material is not null ) (life.Holds ??= new())[material] = holds;
			life.Pinned = true;
			return twoSidedMaterials[path] = material;
		}
	}

	/// <summary>
	/// A compiled material (<c>.vmat_c</c>) with its shader and textures; one that isn't there, or whose shader isn't,
	/// draws nothing. No path (a model's draw without a material) is the empty one.
	/// </summary>
	public override GpuMaterial LoadMaterial( string path )
	{
		path ??= "";
		lock ( sharedMaterials )
		{
			// Asked for by something other than a model's draws: kept for good, and the textures it reads held by it (not
			// pinned), so a reload that replaces them lets them go
			var life = LifeOf( path );
			life.Pinned = true;
			if ( sharedMaterials.TryGetValue( path, out var material ) ) return material;
			var outer = collectingTextures;
			collectingTextures = life.Textures ??= new List<string>();
			try
			{
				return sharedMaterials[path] = LoadFileMaterial( path );
			}
			finally
			{
				collectingTextures = outer;
			}
		}
	}

	//
	// Material and texture lifetimes: a model's draws hold their materials (ModelMaterial), and a material made for them holds
	// the textures it read by path; once a freed model's materials are held by nothing they go, and textures nothing holds
	// with them. What's asked for any other way (LoadMaterial, LoadTexture, a material made elsewhere) is pinned and stays.
	//

	sealed class ContentLife
	{
		public int Holders;
		public bool Pinned;

		// A material's: the textures it and its .shader material read, as made or last reloaded from the file
		public List<string> Textures;

		// A material's: what its two-sided copy and their .shader materials read since they were reloaded, each its own
		public Dictionary<GpuMaterial, List<string>> Holds;

		// A material's: the textures it names that were read outside its draws (FileTexture), once each
		public List<string> Read;

		public IEnumerable<string> AllTextures()
		{
			foreach ( var texture in Textures ?? [] ) yield return texture;
			if ( Holds is not null )
			{
				foreach ( var held in Holds.Values )
				{
					foreach ( var texture in held ) yield return texture;
				}
			}

			foreach ( var texture in Read ?? [] ) yield return texture;
		}
	}

	readonly Dictionary<string, ContentLife> materialLives = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<string, ContentLife> textureLives = new( StringComparer.OrdinalIgnoreCase );

	// The textures a material being made for a model reads by path (MaterialTextureFile), on the thread making it
	[ThreadStatic] static List<string> collectingTextures;

	// Under sharedMaterials' lock
	ContentLife LifeOf( string path )
	{
		if ( !materialLives.TryGetValue( path, out var life ) ) materialLives[path] = life = new ContentLife();
		return life;
	}

	/// <summary>Materials and textures freed after nothing held them, for soaks and tests.</summary>
	public int MaterialsFreed { get; private set; }

	/// <inheritdoc cref="TexturesFreed"/>
	public int TexturesFreed { get; private set; }

	// Under loadedTextures' lock: asked for by something other than a model's material, so it stays
	void PinTexture( string path )
	{
		if ( !textureLives.TryGetValue( path, out var life ) ) textureLives[path] = life = new ContentLife();
		life.Pinned = true;
	}

	/// <summary>A model's draw's material (<see cref="LoadMaterial(string)"/>), held by the model until <see cref="ReleaseModelMaterial"/>.</summary>
	public GpuMaterial ModelMaterial( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return LoadMaterial( path );
		lock ( sharedMaterials )
		{
			var life = LifeOf( path );
			if ( sharedMaterials.TryGetValue( path, out var material ) )
			{
				life.Holders++;
				return material;
			}

			// The textures it reads by path are held by it
			var outer = collectingTextures;
			var holds = new List<string>();
			collectingTextures = holds;
			try
			{
				material = LoadFileMaterial( path );
			}
			catch
			{
				ReleaseTextures( holds );
				throw;
			}
			finally
			{
				collectingTextures = outer;
			}

			life.Textures = holds;
			life.Holders++;
			return sharedMaterials[path] = material;
		}
	}

	/// <summary>A material a holder already holds (<see cref="ModelMaterial"/>), found again without counting it twice.</summary>
	public GpuMaterial HeldMaterial( string path )
	{
		lock ( sharedMaterials )
		{
			if ( sharedMaterials.TryGetValue( path, out var material ) ) return material;
		}

		return ModelMaterial( path );
	}

	/// <summary>A texture by path (as <see cref="LoadTexture"/> loads it), held by the caller until <see cref="ReleaseTexture"/> rather than pinned.</summary>
	public GpuTexture HoldTexture( string path ) => LoadOnce( path, streamed: false, hold: true );

	/// <summary>How many hold the texture at <paramref name="path"/>, and whether it's pinned, for tests.</summary>
	internal (int Holders, bool Pinned) TextureLife( string path )
	{
		lock ( loadedTextures ) return textureLives.TryGetValue( path, out var life ) ? (life.Holders, life.Pinned) : default;
	}

	/// <summary>The texture holds the material at <paramref name="path"/> keeps, every copy and reload of it together, for tests.</summary>
	internal int MaterialHolds( string path )
	{
		lock ( sharedMaterials ) return materialLives.TryGetValue( path, out var life ) ? life.AllTextures().Count() : 0;
	}

	/// <summary>A material file in hand read ahead for <paramref name="path"/> (as a model's load reads one), which its next load takes, for tests.</summary>
	internal void ReadAhead( string path, MaterialFile file )
		=> readMaterials[path] = (file, true, Content.Version, materialReadRevisions.GetValueOrDefault( path ), Stopwatch.GetTimestamp());

	/// <summary>A texture a holder already holds (<see cref="HoldTexture"/>), found again without counting it twice.</summary>
	public GpuTexture HeldTexture( string path )
	{
		lock ( loadedTextures )
		{
			if ( loadedTextures.TryGetValue( path, out var texture ) ) return texture;
		}

		return HoldTexture( path );
	}

	/// <summary>
	/// A hold on <paramref name="texture"/>, a texture this device loaded by path (a material's), as <see cref="HoldTexture"/>
	/// takes one: its path, which <see cref="ReleaseTexture"/> lets go of; null for one no path loaded (the device's own, kept
	/// for good). <paramref name="freed"/> when it's already being freed, so no hold can keep it.
	/// </summary>
	internal string HoldLoadedTexture( GpuTexture texture, out bool freed )
	{
		lock ( loadedTextures )
		{
			freed = !texture.IsValid || texture is BackendTexture { Freeing: true };
			if ( freed ) return null;
			if ( texture is not BackendTexture { ContentPath: { } path } || !ReferenceEquals( loadedTextures.GetValueOrDefault( path ), texture )
				|| !textureLives.TryGetValue( path, out var life ) ) return null;
			life.Holders++;
			return path;
		}
	}

	/// <summary>A holder of the texture at <paramref name="path"/> (<see cref="HoldTexture"/>) lets it go: held by nothing and unpinned, it's freed.</summary>
	public void ReleaseTexture( string path ) => ReleaseTextures( [path] );

	internal void ReleaseTextures( IEnumerable<string> paths )
	{
		List<GpuTexture> freed = null;
		lock ( loadedTextures )
		{
			foreach ( var texture in paths )
			{
				if ( !textureLives.TryGetValue( texture, out var life ) || life.Holders == 0 ) continue;
				if ( --life.Holders > 0 || life.Pinned ) continue;
				textureLives.Remove( texture );
				negativeTextures.Remove( texture );
				if ( loadedTextures.Remove( texture, out var loaded ) )
				{
					if ( loaded is BackendTexture going ) going.Freeing = true;
					(freed ??= new()).Add( loaded );
				}
			}
		}

		foreach ( var texture in freed ?? [] )
		{
			texture?.Dispose();
			TexturesFreed++;
		}
	}

	/// <summary>A freed model no longer draws with the material at <paramref name="path"/>: unheld and unpinned, it goes, and its textures nothing else holds.</summary>
	public void ReleaseModelMaterial( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return;
		ContentLife textures;
		IStreamDependent released;
		lock ( sharedMaterials )
		{
			if ( !materialLives.TryGetValue( path, out var life ) || life.Holders == 0 ) return;
			if ( --life.Holders > 0 || life.Pinned ) return;
			materialLives.Remove( path );
			released = sharedMaterials.GetValueOrDefault( path ) as IStreamDependent;
			// GPU-driven records and surface fallbacks are released at the next frame's start
#pragma warning disable CA2000
			if ( sharedMaterials.Remove( path, out var gone ) && gone is not null ) lock ( freedMaterials ) freedMaterials.Add( gone );
#pragma warning restore CA2000
			textures = life;
			MaterialsFreed++;
		}

		ReleaseTextures( textures.AllTextures() );

		// Anything still drawing with it binds its textures again, as defaults where they've gone, rather than their
		// destroyed images through the binding sets kept for it
		released?.TexturesChanged();
	}

	/// <summary>
	/// A material made for one owner (<see cref="CreateMaterial(string, string)"/>, <see cref="CreateRawMaterial"/>, a
	/// <see cref="LoadMaterial(string, IReadOnlyDictionary{string, float[]}, IReadOnlyDictionary{string, GpuTexture}, string, string)"/>
	/// of its own) whose owner is gone: at the next frame's start its GPU-driven records are forgotten and its material
	/// objects and their sets dropped, as a shared material's are once released, so it and the textures it holds can go.
	/// Any thread, a finalizer's included. Never a shared material, which others may still hold.
	/// </summary>
	public void ReleaseMaterial( GpuMaterial material )
	{
		// Once the device is disposed there's nothing left to free: its material objects went with it
		if ( material is not null ) Volatile.Read( ref releasedMaterials )?.Enqueue( material );
	}

	/// <summary>
	/// A compiled material as its <c>.shader</c> draws it, with its shader, values and textures: <see cref="LoadMaterial(string)"/>'s,
	/// or where a surface stands in for its shader in the scene, the surface's fallback. What the engine's drawing
	/// (<see cref="ShaderDrawer.Material"/>) takes, as it draws the <c>.shader</c>. Null when it can't be read.
	/// </summary>
	internal BackendMaterial ShaderMaterial( string path )
	{
		var loaded = LoadMaterial( path );
		var material = (loaded as SurfaceMaterial)?.Fallback ?? loaded as BackendMaterial;
		return material?.Shader is null ? null : material;
	}

	// Conversion and the classic fallback draw the same file. Resolve it once, even when the path doesn't exist.
	GpuMaterial LoadFileMaterial( string path )
	{
		var (file, found) = ReadMaterialFile( path );
#pragma warning disable CA2000 // Returned to the shared material cache, which owns it
		if ( file is not null && Surfaces.HasConversions && Converted( path, file, classicFallback: true ) is { } converted ) return converted;
#pragma warning restore CA2000
		return Material( path, file, found );
	}

	/// <summary>
	/// <paramref name="file"/> as the surface standing in for its shader, with its <c>.shader</c> material for draws the
	/// surface can't make if <paramref name="classicFallback"/> is set; null when it has no surface or it doesn't compile.
	/// </summary>
	ConvertedMaterial Converted( string path, MaterialFile file, bool classicFallback = false, Func<string, string, GpuTexture> loadTexture = null )
	{
		var tier = Surfaces;
		if ( tier.ConversionFor( file.Shader ) is not { } surface || tier.Layout( surface ) is not { } compiled ) return null;
		// A material with features the surface doesn't do stays on its .shader; once the shader is a surface alone (no
		// .shader_c) there's nothing else to draw it with, so the surface takes it without them
		var shader = Shaders.Load( file.Shader );
		if ( (shader is not null && !ConvertedMaterial.Accepts( compiled, file, shader )) || tier.ConvertMaterial?.Invoke( path ) == false ) return null;
		tier.CountConverted( path );
		var converted = loadTexture is null ? ConvertedMaterial.Create( compiled, WithFeatureRules( file ), path, MaterialTextureFile ) : ConvertedMaterial.Create( compiled, WithFeatureRules( file ), path, loadTexture );

		if ( shader is not null && classicFallback )
			converted.SetFallback( Track( new BackendMaterial( path, shader, file, Textures( file ) ), new AskedFor( path, file ) ) );
		else if ( shader is not null || file.IntAttributes is { Count: > 0 } )
			converted.SetAttributes( new BackendMaterial( path, shader, file, null ) );
		return converted;
	}

	/// <summary>
	/// <paramref name="file"/> with its feature values (<c>F_*</c>) through its shader's feature rules, as native applies them
	/// and the <c>.shader</c> material reads them (<see cref="BackendMaterial.FeatureValues"/>): a surface standing in for the shader
	/// takes the same features. The file itself when the rules change nothing, or when the shader is a surface alone (no
	/// <c>.shader_c</c>): the surface then applies the rules its own module declares (<see cref="ConvertedMaterial.RulesFor"/>).
	/// </summary>
	MaterialFile WithFeatureRules( MaterialFile file )
	{
		if ( Shaders.Load( file.Shader ) is not { Features.StaticRules.Length: > 0 } shader ) return file;
		var features = BackendMaterial.FeatureValues( shader, file );
		Dictionary<string, int> ints = null;
		foreach ( var (name, value) in file.Ints )
		{
			var index = shader.FeatureIndex( name );
			if ( index < 0 || features[index] == value ) continue;
			ints ??= new Dictionary<string, int>( file.Ints, StringComparer.OrdinalIgnoreCase );
			ints[name] = features[index];
		}

		return ints is null ? file : new MaterialFile { Name = file.Name, Shader = file.Shader, Ints = ints, Floats = file.Floats, Vectors = file.Vectors, Textures = file.Textures, IntAttributes = file.IntAttributes, ShaderVersion = file.ShaderVersion };
	}

	/// <summary>
	/// A material from a material file in hand rather than in the content (one made in memory), as <see cref="LoadMaterial(string)"/>
	/// loads one: as the surface standing in for its shader when it has one. Not shared.
	/// </summary>
	internal GpuMaterial LoadMaterial( string name, MaterialFile file )
	{
#pragma warning disable CA2000 // Returned: the caller owns it
		if ( Surfaces.HasConversions && Converted( name, file, classicFallback: true ) is { } converted ) return converted;
#pragma warning restore CA2000
		var drawn = WithShader( name, file, out var shader );
		return Track( new BackendMaterial( name, shader, drawn, Textures( drawn ) ), new AskedFor( name, file ) );
	}

	/// <summary>
	/// A material that's a shader with its defaults: the surface standing in for it, with its defaults, when the shader
	/// is a surface alone (no compiled <c>.shader_c</c>: <c>shaders/terrain_preview.shader</c>).
	/// </summary>
	public override GpuMaterial MaterialFromShader( string shaderPath )
	{
		lock ( sharedMaterials )
		{
			if ( sharedMaterials.TryGetValue( shaderPath, out var material ) ) return material;
			var shader = Shaders.Load( shaderPath );
#pragma warning disable CA2000 // Kept: the shared materials own it
			if ( shader is null && Surfaces.HasConversions && Converted( shaderPath, EmptyMaterial( shaderPath ) ) is { } converted ) return sharedMaterials[shaderPath] = converted;
			return sharedMaterials[shaderPath] = Track( new BackendMaterial( shaderPath, shader, null, null ) );
#pragma warning restore CA2000
		}
	}

	/// <summary>
	/// The shader whose surface (the standard surface) draws a package material made with an older engine's shader
	/// (<see cref="ShaderFile.Outdated"/>) while the module made from its embedded source compiles (<see cref="CompilingStandInFor"/>).
	/// </summary>
	public const string CompilingStandInShader = "shaders/complex.shader";

	/// <summary>Whether compiling package materials draw the standard surface meanwhile (on); off with <c>-no-compiling-stand-in</c>, for comparisons.</summary>
	public bool CompilingStandIns { get; set; } = !HasSwitch( "-no-compiling-stand-in" );

	/// <summary>Draws the stand-in made in place of a compiling package material, for reports and tests.</summary>
	public long CompilingStandInDraws => Interlocked.Read( ref compilingStandInDraws );

	long compilingStandInDraws;

	internal void CountCompilingStandIn() => Interlocked.Increment( ref compilingStandInDraws );

	// What a material's stand-in was made from: its layout's version, and while its pixel state was still compiling (no
	// stand-in yet), the stages compiled by then, so it's looked at again once more have. Modules that don't count their
	// compiled stages (Compiled -1) have it looked at again on every ask while it's undecided
	internal sealed record CompilingStandIn( int LayoutVersion, bool Decided, long Compiled, SurfaceMaterial Material )
	{
		public bool Current( int layoutVersion, long compiled ) => LayoutVersion == layoutVersion && (Decided || (compiled >= 0 && Compiled == compiled));
	}

	readonly ConditionalWeakTable<BackendMaterial, CompilingStandIn> compilingStandIns = new();

	/// <summary>
	/// What draws <paramref name="material"/> while its shader's module compiles: its own material file on the standard
	/// surface (<see cref="CompilingStandInShader"/>), the same textures, values and features by name, as the material would be had it
	/// been made with the standard shader. Only for a package shader's module that's a model surface in the engine's standard
	/// layout (<see cref="IShaderModules.CoveredByStandardSurface"/>) with an opaque pixel stage; null otherwise (it draws nothing meanwhile, as
	/// before), and for materials made in code (no file). Made once per material layout, on the first draw that needs it; while
	/// the pixel state can't be told yet, asked again as stages finish compiling.
	/// </summary>
	internal SurfaceMaterial CompilingStandInFor( BackendMaterial material )
	{
		if ( !CompilingStandIns ) return null;
		var version = material.LayoutVersion;
		var compiled = Shaders.Modules is PassModules passes ? passes.StagesCompiled : -1L;
		if ( compilingStandIns.TryGetValue( material, out var known ) && known.Current( version, compiled ) ) return known.Material;
		lock ( compilingStandIns )
		{
			if ( compilingStandIns.TryGetValue( material, out known ) && known.Current( version, compiled ) ) return known.Material;
			SurfaceMaterial made = null;
			var decided = true;
			if ( material.File is { } file && material.Shader is { Outdated: not null, Modes.Count: > 0 } shader && Shaders.Modules is { } modules && modules.CoveredByStandardSurface( shader ) && Surfaces.HasConversions )
			{
				var state = Shaders.PixelState( shader, shader.Modes[0].Name, material.Features );
				if ( state is null ) decided = false;
				else if ( !state.Translucent ) made = StandInSurface( material, file );
			}

			compilingStandIns.AddOrUpdate( material, new CompilingStandIn( version, decided, compiled, made ) );
			return made;
		}
	}

	/// <summary>
	/// <paramref name="material"/>'s file drawn as the standard surface (<see cref="CompilingStandInFor"/>), each texture the
	/// one the material binds for the shader variable the file names it for: what the material draws with, set in code or
	/// not, rather than the file's path read again.
	/// </summary>
	internal SurfaceMaterial StandInSurface( BackendMaterial material, MaterialFile file )
	{
		var standard = new MaterialFile { Name = file.Name, Shader = CompilingStandInShader, Ints = file.Ints, Floats = file.Floats, Vectors = file.Vectors, Textures = file.Textures, IntAttributes = file.IntAttributes, ShaderVersion = file.ShaderVersion };
		var textures = material.Textures;
		return Converted( $"{material.Name} (stand-in)", standard, loadTexture: ( variable, _ ) => variable is not null && textures.TryGetValue( variable, out var bound ) && bound is { IsValid: true } ? bound : null );
	}

	/// <summary>A material file of a shader that sets nothing: the shader's (the surface's) defaults.</summary>
	static MaterialFile EmptyMaterial( string shader ) => new()
	{
		Name = shader,
		Shader = shader,
		Ints = new Dictionary<string, int>(),
		Floats = new Dictionary<string, float>(),
		Vectors = new Dictionary<string, float[]>(),
		Textures = new Dictionary<string, string>(),
		IntAttributes = new Dictionary<string, int>(),
	};

	/// <inheritdoc/>
	public override GpuMaterial CreateMaterial( string name, string shaderPath )
	{
		// A shader that's a surface alone (standard, and complex standing for it) has no compiled file: the surface with its defaults
		var shader = Shaders.Load( shaderPath );
#pragma warning disable CA2000 // Returned: the caller owns it
		if ( shader is null && Surfaces.HasConversions && Converted( name, EmptyMaterial( shaderPath ) ) is { } converted ) return converted;
#pragma warning restore CA2000
		return Track( new BackendMaterial( name, shader, null, null ) );
	}

	/// <summary>A material of <paramref name="shader"/>'s defaults, values set on it later: one made in code from a shader.</summary>
	public GpuMaterial CreateMaterial( string name, ShaderFile shader ) => Track( new BackendMaterial( name, shader, null, null ) );

	/// <summary>
	/// A material made in code from a shader as native makes one (<c>CMaterialSystem2::CreateRawMaterial</c>, what
	/// <c>Material.Create</c> calls): every texture its shader reads from the material is the variable's default texture, or
	/// the error texture (<see cref="ErrorTexture"/>) where it names none, until code sets one. Values and features are set
	/// on it later (<see cref="SetOnMaterial"/>, <see cref="SetFeaturesOnMaterial"/>).
	/// </summary>
	public GpuMaterial CreateRawMaterial( string name, string shaderPath )
	{
		var shader = Shaders.Load( shaderPath );

		// A shader that's a surface alone (standard, complex for it; skin, glass): the surface with its defaults, every texture
		// the error texture until code sets one, as its .shader's material had (no texture of theirs names a default)
#pragma warning disable CA2000 // Returned: the caller owns it
		if ( shader is null && Surfaces.HasConversions && Converted( name, EmptyMaterial( shaderPath ) ) is { } converted )
		{
			converted.FillUnsetTextures( ErrorTexture );
			return converted;
		}
#pragma warning restore CA2000

		return Track( new BackendMaterial( name, shader, null, RawMaterialTextures( shader ) ) );
	}

	Dictionary<string, BackendTexture> RawMaterialTextures( ShaderFile shader )
	{
		var textures = new Dictionary<string, BackendTexture>( StringComparer.OrdinalIgnoreCase );
		if ( shader is null ) return textures;

		// Every program's but the features', as native fills a raw material's parameters
		for ( var type = ShaderProgramType.Vertex; (int)type < shader.Programs.Length; type++ )
		{
			foreach ( var variable in shader[type]?.Variables ?? [] )
			{
				if ( variable is not { Source: VariableSource.Material, Register: RegisterType.Texture, Type: VariableType.Texture2D } || textures.ContainsKey( variable.Name ) ) continue;
				var texture = string.IsNullOrEmpty( variable.DefaultTexture ) ? null : LoadTexture( variable.DefaultTexture ) as BackendTexture;
				textures[variable.Name] = texture ?? ErrorTexture;
			}
		}

		return textures;
	}

	/// <summary>
	/// What native binds for a texture nothing set (<c>CTextureManagerBase</c>'s error texture): 32 by 32, magenta and black
	/// squares of 4 texels. Made on first use.
	/// </summary>
	internal BackendTexture ErrorTexture
	{
		get
		{
			if ( errorTexture is { } made ) return made;
			lock ( sharedMaterials )
			{
				if ( errorTexture is not null ) return errorTexture;
				var pixels = new byte[32 * 32 * 4];
				for ( int y = 0; y < 32; y++ )
				{
					for ( int x = 0; x < 32; x++ )
					{
						var at = (y * 32 + x) * 4;
						var magenta = (byte)(((x ^ y) & 4) != 0 ? 255 : 0);
						pixels[at] = pixels[at + 2] = magenta;
						pixels[at + 3] = 255;
					}
				}

				return errorTexture = (BackendTexture)CreateTexture( new TextureDesc { Width = 32, Height = 32, Depth = 1, Format = TextureFormat.RGBA8888, Samples = 1, Mips = 1, Data = pixels }, "Error" );
			}
		}
	}

	BackendTexture errorTexture;

	/// <summary>
	/// A lit material of one colour, for meshes made with <see cref="BackendMesh.Create"/>:
	/// <c>materials/default/white.vmat</c> (standard, white, flat normal) tinted with <paramref name="albedo"/>, or the
	/// standard surface with that tint where it isn't built.
	/// </summary>
	public GpuMaterial CreateMaterial( string name, Color albedo )
	{
		var values = new Dictionary<string, float[]>( StringComparer.OrdinalIgnoreCase ) { ["g_vColorTint"] = [albedo.r, albedo.g, albedo.b, 0] };
		if ( Content.Find( "materials/default/white.vmat" ) is not null ) return LoadMaterial( "materials/default/white.vmat", values, name );
#pragma warning disable CA2000 // Returned: the caller owns it
		if ( Surfaces.HasConversions && Converted( name, WithValues( EmptyMaterial( "shaders/standard.shader" ), values ) ) is { } converted ) return converted;
#pragma warning restore CA2000
		return Track( new BackendMaterial( name, Shaders.Load( "shaders/standard.shader" ), null, null, values ) );
	}

	/// <summary>
	/// A compiled material with <paramref name="values"/> (shader variables by name) over its own. One that isn't built, or
	/// whose shader isn't, draws as the error material. It takes the route its file takes (<see cref="LoadMaterial(string)"/>):
	/// the surface standing in for its shader where there is one, its <c>.shader</c> material for draws the surface can't make,
	/// so a value set in code never moves a material between the two.
	/// </summary>
	public GpuMaterial LoadMaterial( string path, IReadOnlyDictionary<string, float[]> values, string name = null ) => LoadCopy( path, values, name, null );

	/// <summary>
	/// <see cref="LoadMaterial(string, IReadOnlyDictionary{string, float[]}, string)"/>, with the shader it names replaced by
	/// <paramref name="shader"/> when one's given (code set the material's shader, <c>Material.Shader</c>): the file's
	/// values and textures on that shader, as native keeps a material's parameters when its shader changes.
	/// </summary>
	GpuMaterial LoadCopy( string path, IReadOnlyDictionary<string, float[]> values, string name, string shader )
	{
		var own = values is null ? null : new Dictionary<string, float[]>( values, StringComparer.OrdinalIgnoreCase );
		var (file, found) = ReadMaterialFile( path );
		if ( file is not null && !string.IsNullOrEmpty( shader ) ) file = WithShaderName( file, shader );
#pragma warning disable CA2000 // Returned: the caller owns it
		if ( file is not null && Surfaces.HasConversions && Converted( name ?? path, WithValues( file, own ), classicFallback: true ) is { } converted ) return converted;
#pragma warning restore CA2000
		return Material( path, file, found, own, name );
	}

	/// <summary><paramref name="file"/> naming <paramref name="shader"/> instead of its own shader.</summary>
	static MaterialFile WithShaderName( MaterialFile file, string shader ) =>
		new() { Name = file.Name, Shader = shader, Ints = file.Ints, Floats = file.Floats, Vectors = file.Vectors, Textures = file.Textures, IntAttributes = file.IntAttributes, ShaderVersion = file.ShaderVersion };

	/// <summary>
	/// <paramref name="file"/> with <paramref name="values"/> (shader variables by name) over its own, each where the file's
	/// own value of it is read from (<see cref="MaterialFile.Value"/>: ints, then floats, then vectors), so it hides the file's.
	/// </summary>
	internal static MaterialFile WithValues( MaterialFile file, Dictionary<string, float[]> values )
	{
		if ( values is not { Count: > 0 } ) return file;
		Dictionary<string, int> ints = null;
		var floats = new Dictionary<string, float>( file.Floats, StringComparer.OrdinalIgnoreCase );
		var vectors = new Dictionary<string, float[]>( file.Vectors, StringComparer.OrdinalIgnoreCase );
		foreach ( var (variable, value) in values )
		{
			// An int the file sets is read before anything else of the name: the value takes its place as a float or vector
			if ( file.Ints.ContainsKey( variable ) )
			{
				ints ??= new Dictionary<string, int>( file.Ints, StringComparer.OrdinalIgnoreCase );
				ints.Remove( variable );
			}

			if ( floats.ContainsKey( variable ) && value.Length > 0 ) floats[variable] = value[0];
			else vectors[variable] = value;
		}

		return new MaterialFile { Name = file.Name, Shader = file.Shader, Ints = ints ?? file.Ints, Floats = floats, Vectors = vectors, Textures = file.Textures, IntAttributes = file.IntAttributes, ShaderVersion = file.ShaderVersion };
	}

	/// <summary>
	/// A compiled material with <paramref name="values"/> and <paramref name="textures"/> (shader variables by name, such as
	/// <c>g_tColor</c>) over its own: a material a game copied and changed in code. Textures that aren't this device's are
	/// left as the file has them. <paramref name="shader"/>, when given, replaces the shader the file names
	/// (<see cref="LoadCopy"/>).
	/// </summary>
	public GpuMaterial LoadMaterial( string path, IReadOnlyDictionary<string, float[]> values, IReadOnlyDictionary<string, GpuTexture> textures, string name = null, string shader = null )
	{
		var material = LoadCopy( path, values, name, shader );
		SetOnMaterial( material, null, textures );
		return material;
	}

	/// <summary>
	/// Set <paramref name="values"/> and <paramref name="textures"/> on a material made by
	/// <see cref="LoadMaterial(string, IReadOnlyDictionary{string, float[]}, IReadOnlyDictionary{string, GpuTexture}, string, string)"/>,
	/// as code changed them: what draws with it draws with them from its next draw.
	/// </summary>
	public void SetOnMaterial( GpuMaterial material, IReadOnlyDictionary<string, float[]> values, IReadOnlyDictionary<string, GpuTexture> textures )
	{
		if ( material is BackendMaterial own ) SetOn( own, values, textures );
		else if ( material is ConvertedMaterial surface )
		{
			foreach ( var (variable, value) in values ?? new Dictionary<string, float[]>() ) surface.Set( variable, value );
			foreach ( var (variable, texture) in textures ?? new Dictionary<string, GpuTexture>() )
			{
				if ( texture is BackendTexture backing && backing.Device == this ) surface.Set( variable, backing );
			}

			// What draws where the surface can't (a copy of a material whose .shader is there too) takes them alike
			if ( surface.Fallback is { } fallback ) SetOn( fallback, values, textures );
		}
	}

	/// <summary>
	/// Set one value on a material as <see cref="SetOnMaterial"/> does, without the dictionaries: code that sets a value
	/// every frame. Allocates only when a material made from a <c>.shader</c> takes a value it didn't hold.
	/// </summary>
	public void SetValueOnMaterial( GpuMaterial material, string variable, ReadOnlySpan<float> value )
	{
		if ( material is BackendMaterial own ) own.Set( variable, value );
		else if ( material is ConvertedMaterial surface )
		{
			surface.Set( variable, value );
			surface.Fallback?.Set( variable, value );
		}
	}

	/// <summary>
	/// Set an int code set on a material (<c>Material.Set( string, int )</c>), exactly into a surface's int field; a material
	/// made from a <c>.shader</c> takes the float of it, as its variables are floats.
	/// </summary>
	public void SetIntOnMaterial( GpuMaterial material, string variable, int value )
	{
		if ( material is BackendMaterial own ) own.Set( variable, [value, 0, 0, 0] );
		else if ( material is ConvertedMaterial surface )
		{
			surface.Set( variable, value );
			surface.Fallback?.Set( variable, [value, 0, 0, 0] );
		}
	}

	/// <summary>
	/// A texture code set on a material is gone (<c>Material.Set( name, null )</c>): a surface puts its own back in place,
	/// so the draws holding it draw that. False where it can't (a material made from a <c>.shader</c>): make it again.
	/// </summary>
	public bool ResetTextureOnMaterial( GpuMaterial material, string variable )
	{
		if ( material is not ConvertedMaterial surface ) return false;
		surface.ResetTexture( variable );
		return true;
	}

	/// <summary>Set one texture on a material as <see cref="SetOnMaterial"/> does.</summary>
	public void SetTextureOnMaterial( GpuMaterial material, string variable, GpuTexture texture )
	{
		if ( texture is not BackendTexture backing || backing.Device != this ) return;
		if ( material is BackendMaterial own ) own.SetTexture( variable, backing );
		else if ( material is ConvertedMaterial surface )
		{
			surface.Set( variable, texture );
			surface.Fallback?.SetTexture( variable, backing );
		}
	}

	/// <summary>
	/// Set feature values (<c>F_*</c>) in code on a material made by <see cref="CreateMaterial(string, string)"/> or
	/// <see cref="LoadMaterial(string, IReadOnlyDictionary{string, float[]}, IReadOnlyDictionary{string, GpuTexture}, string, string)"/>,
	/// over its file's, as <c>Material.SetFeature</c> does: every feature code set, so one no longer set goes back to the
	/// file's. What draws with it draws the variants of those features from its next draw. Call between frames.
	/// </summary>
	public void SetFeaturesOnMaterial( GpuMaterial material, IReadOnlyDictionary<string, int> features )
	{
		if ( material is BackendMaterial own ) own.SetFeatures( features );
		else if ( material is ConvertedMaterial surface )
		{
			surface.SetFeatures( features );
			surface.Fallback?.SetFeatures( features );
		}
	}

	void SetOn( BackendMaterial material, IReadOnlyDictionary<string, float[]> values, IReadOnlyDictionary<string, GpuTexture> textures )
	{
		foreach ( var (variable, value) in values ?? new Dictionary<string, float[]>() ) material.Set( variable, value );
		foreach ( var (variable, texture) in textures ?? new Dictionary<string, GpuTexture>() )
		{
			if ( texture is BackendTexture own && own.Device == this ) material.SetTexture( variable, own );
		}
	}

	/// <summary>A material file, or null when it can't be read (KV3 with binary blobs isn't yet), so it draws nothing.</summary>
	static MaterialFile ReadMaterial( byte[] data )
	{
		try
		{
			return MaterialFile.Read( data );
		}
		catch ( System.IO.InvalidDataException )
		{
			return null;
		}
	}

	(MaterialFile File, bool Found) ReadMaterialFile( string path )
	{
		if ( readMaterials.TryRemove( path, out var read ) && read.Version == Content.Version && read.Revision == materialReadRevisions.GetValueOrDefault( path ) ) return (read.File, read.Found);
		return Content.TryRead( path ) is { } data ? (ReadMaterial( data ), true) : default;
	}

	BackendMaterial Material( string path, Dictionary<string, float[]> values, string name = null )
	{
		var (file, found) = ReadMaterialFile( path );
		return Material( path, file, found, values, name );
	}

	BackendMaterial Material( string path, MaterialFile file, bool found, Dictionary<string, float[]> values = null, string name = null )
	{
		string why = null;
		if ( !found )
		{
			file = MissingMaterial( path );
			why = file is not null ? "isn't built, so it draws as the error material" : "isn't built, so it draws nothing";
			if ( file is not null ) FellBack( path, why );
		}
		else if ( file is null )
		{
			FellBack( path, why = "can't be read here, so it draws nothing" );
		}

		if ( file is null ) return Track( new BackendMaterial( name ?? path, null, null, null, values ) { FellBack = why } );
		var drawn = WithShader( path, file, out var shader, ref why );
		return Track( new BackendMaterial( name ?? path, shader, drawn, Textures( drawn ), values ) { FellBack = why }, new AskedFor( path, file ) );
	}

	/// <summary>
	/// Materials that don't draw as their file says, by path, with why: not built (the error material), a shader that won't
	/// load (the error shader), or a file that can't be read (nothing). Written as they load, for draw censuses.
	/// </summary>
	internal System.Collections.Concurrent.ConcurrentDictionary<string, string> MaterialFallbacks { get; } = new( StringComparer.OrdinalIgnoreCase );

	void FellBack( string path, string why )
	{
		if ( !string.IsNullOrEmpty( path ) ) MaterialFallbacks[path] = why;
	}

	/// <summary>
	/// <paramref name="file"/> with its shader, or the error material's file and shader when its shader won't load (no
	/// compiled file, as S&amp;Business's bucket water names a shader its package doesn't ship, or one that can't be read here),
	/// as native's material system draws such a material with the error shader. One that names no shader, the error
	/// material itself, or one of a core shader that's a surface alone (standard, skin: here only with surfaces switched off,
	/// for comparisons) stays as it is.
	/// </summary>
	MaterialFile WithShader( string path, MaterialFile file, out ShaderFile shader )
	{
		string why = null;
		return WithShader( path, file, out shader, ref why );
	}

	/// <summary>
	/// <see cref="WithShader(string, MaterialFile, out ShaderFile)"/>, setting <paramref name="why"/> to why it doesn't draw as
	/// its file says when its shader won't load.
	/// </summary>
	MaterialFile WithShader( string path, MaterialFile file, out ShaderFile shader, ref string why )
	{
		shader = Shaders.Load( file.Shader );
		if ( shader is not null || string.IsNullOrEmpty( file.Shader ) || SurfaceShaders.IsCoreSurface( file.Shader ) ) return file;
		if ( MissingMaterial( path ) is not { } error || Shaders.Load( error.Shader ) is not { } errorShader )
		{
			why ??= $"its shader {file.Shader} won't load, so it draws nothing";
			return file;
		}
		FellBack( path, why = $"its shader {file.Shader} won't load, so it draws the error shader" );
		shader = errorShader;
		return error;
	}

	/// <summary>What native draws with a material that isn't there.</summary>
	public const string ErrorMaterial = "materials/error.vmat";

	/// <summary>
	/// A material named but not there draws as the error material, as native's resource system binds it; one that's there
	/// but can't be read, or no name, still draws nothing.
	/// </summary>
	MaterialFile MissingMaterial( string path )
	{
		if ( string.IsNullOrEmpty( path ) || path.TrimEnd( '_', 'c' ).Equals( ErrorMaterial, StringComparison.OrdinalIgnoreCase ) ) return null;
		return Content.TryRead( ErrorMaterial ) is { } data ? ReadMaterial( data ) : null;
	}

	/// <summary>
	/// Compiled models: a <c>.vmdl_c</c> from the content as a mesh Borealis draws, with its LODs and materials, or null
	/// when it isn't built. See <see cref="BackendModel.Load"/>.
	/// </summary>
	public RenderMesh LoadModel( string path, ulong? meshGroups = null, int materialGroup = 0 ) => BackendModel.Load( this, path, meshGroups, materialGroup );

	/// <summary>The vertex layouts pipelines have been made for, for tests.</summary>
	internal VertexLayout[] PipelineLayouts
	{
		get
		{
			lock ( pipelines ) return [.. pipelines.Keys.Select( k => k.Layout ).Distinct()];
		}
	}

	/// <summary>One instance of each distinct vertex layout, which pipelines are keyed by.</summary>
	internal VertexLayout Layout( VertexLayout layout )
	{
		lock ( layouts )
		{
			if ( layouts.TryGetValue( layout, out var existing ) ) return existing;
			layouts[layout] = layout;
			return layout;
		}
	}

	/// <summary>Whether <paramref name="format"/> is one an ids target is made in (<see cref="VisibilityView.IdsFormat"/>).</summary>
	internal static bool IsIdsFormat( Format format ) => format is Format.R32Uint or Format.RG32Uint;

	/// <summary>
	/// An ids pipeline's target 0, the scratch beside the ids: written nowhere (its contents are never stored). Its alpha still
	/// drives alpha to coverage, which takes the shader's output whatever is written.
	/// </summary>
	internal static BlendState IdsScratchBlend => BlendState.NoWrites;

	// Leave the VR checkerboard and dynamic-object bits alone (vr_common_ps_code.fxc).
	const byte OverlayStencilBit = 0x04;

	/// <summary>The prepasses' stencil override, as in <c>ISceneLayer::SetOverlayStencil</c>.</summary>
	internal static void ApplyOverlayStencil( ref GraphicsPipelineInfo info, OverlayStencil stencil )
	{
		if ( stencil == OverlayStencil.None || !info.DepthFormat.HasStencil() ) return;
		var write = stencil == OverlayStencil.Write;
		info.StencilTest = true;
		info.StencilReadMask = OverlayStencilBit;
		info.StencilWriteMask = write ? OverlayStencilBit : (byte)0;
		info.StencilFront = info.StencilBack = new StencilFace( StencilOp.Keep, write ? StencilOp.Replace : StencilOp.Keep, StencilOp.Keep,
			write ? CompareFunction.Always : CompareFunction.NotEqual );
	}

	/// <summary>The dynamic stencil reference for the pass override, or the shader's own outside it.</summary>
	internal static void SetStencilReference( CommandList list, Format depth, OverlayStencil stencil, ShaderPipelineState state = null )
	{
		if ( !depth.HasStencil() ) return;
		if ( stencil != OverlayStencil.None ) list.SetStencilReference( OverlayStencilBit );
		else if ( state is { StencilTest: true } ) list.SetStencilReference( (byte)state.StencilReference );
	}

	/// <summary>
	/// A pipeline for a variant drawing vertices laid out as <paramref name="layout"/> into targets of these formats,
	/// made once. Mesh vertices are stream 0, instance ids stream 1 (<c>TEXCOORD13</c>), and inputs the mesh lacks, or
	/// has as integers where the shader wants floats (or the other way round), read the default stream 2, as native's
	/// input layouts do for streams a mesh doesn't have. A vertex-cache layout reads vertex ids from streams 2 and 3 and
	/// the default stream from 4. With <paramref name="normals"/>, the opaque pass's normals target follows colour, unwritten
	/// (<see cref="AddNormalsTarget"/>). In a tools pass (<paramref name="tools"/>) a colour pipeline draws with the engine's
	/// pixel stage (<see cref="ToolsViewStage"/>). A draw that must happen (<paramref name="waits"/>: a copy the frame's output
	/// is made from) has its pipeline made now, apart from the one other draws skip until workers have made.
	/// </summary>
	internal PipelineHandle Pipeline( ShaderVariant variant, VertexLayout layout, Format color, Format depth, int samples, bool depthOnly, BindingLayoutHandle[] sets = null, bool materialPerDraw = false, bool ids = false, ShaderVariant stateFrom = null, bool normals = false, ToolsPass tools = ToolsPass.None, OverlayStencil stencil = OverlayStencil.None, bool waits = false )
	{
		normals &= color != Format.Unknown && !ids;
		tools = ids || color == Format.Unknown ? ToolsPass.None : ToolsViewStage.ReadyPass( Shaders, tools );
		if ( !depth.HasStencil() ) stencil = OverlayStencil.None;

		// An ids pipeline's colour is the ids target's format it was asked for (the frame's IdsFormat), so pipelines for either
		// format live side by side and one made on a worker after the format changed is still the one asked for
		if ( ids && !IsIdsFormat( color ) ) color = Format.R32Uint;
		var key = new PipelineKey( variant, layout, color, depth, samples, depthOnly, sets, materialPerDraw, stateFrom, normals, tools, stencil, waits, ids );
		return PipelineFor( key, static ( device, key ) => device.MakeGraphicsPipeline( key ) );
	}

	PipelineHandle MakeGraphicsPipeline( PipelineKey key )
	{
		var (variant, layout, color, depth, samples, depthOnly, sets, materialPerDraw, stateFrom, normals, tools, stencil, waits, ids) = key;
		using ( Zones.PipelineCreate.Start() )
		{
			// A vertex-cache draw reads its vertex ids from streams 2 and 3, as floats
			var vertexCache = layout.VertexCache;
			var attributes = ShaderDefaults.MapVertices( variant.VertexInputs, input =>
			{
				if ( input.Semantic == VertexSemantic.TexCoord && input.SemanticIndex == 13 ) return new VertexAttribute( 0, 1, VertexFormat.UInt, 0 );
				if ( vertexCache && input.Semantic == VertexSemantic.TexCoord && input.SemanticIndex is 14 or 15 ) return new VertexAttribute( 0, input.SemanticIndex == 14 ? 2 : 3, VertexFormat.Float, 0 );
				if ( layout.Find( input.Semantic, input.SemanticIndex ) is not { } field ) return null;
				if ( field.Format.IsInteger() != (input.Kind != SpirvScalar.Float) ) return null;
				return new VertexAttribute( 0, 0, field.Format, field.Offset );
			}, defaultBuffer: vertexCache ? 4 : 2 );

			VertexBufferLayout[] streams = vertexCache
				? [new( layout.Stride ), new( 4, VertexStepRate.Instance ), new( 4 ), new( 4 ), new( 0 )]
				: [new( layout.Stride ), new( 4, VertexStepRate.Instance ), new( 0 )];
			// The visibility-driven forward pass's id prepass: target 0 takes the authored output (its alpha drives alpha to
			// coverage) and goes nowhere, target 1 the ids (a GPU-driven pixel shader's id output)
			Format[] colors = ids ? [Format.R8Unorm, color] : color == Format.Unknown ? [] : [color];
			var name = $"{variant}{(depthOnly ? " depth" : ids ? " ids" : "")}";
			var depthBias = depthOnly || color == Format.Unknown || ids;

			// A module with task and mesh stages draws with them, and no vertex input
			var info = variant.Mesh is not null && Gpu.Capabilities.MeshShaders ? variant.MeshPipelineInfo( colors, depth, samples, depthBias, name ).Value : variant.PipelineInfo( streams, attributes, colors, depth, samples, depthBias, name );
			if ( ids ) info.Blend = [IdsScratchBlend, BlendState.Opaque];
			if ( normals ) AddNormalsTarget( ref info, !depthOnly && WritesNormals( variant ) );
			if ( sets is not null ) info.Sets = sets;

			// borealis_gpu_driven_ids drawing another variant's depth: that variant's culling, depth and stencil
			if ( stateFrom?.State is { } state )
			{
				info.CullMode = state.Cull;
				info.DepthClamp = !state.DepthClip;
				info.DepthTest = depth != Format.Unknown && state.DepthTest;
				info.DepthWrite = depth != Format.Unknown && state.DepthWrite;
				info.DepthCompare = state.DepthCompare;
				info.StencilTest = depth.HasStencil() && state.StencilTest;
				info.StencilFront = state.StencilFront;
				info.StencilBack = state.StencilBack;
				info.StencilReadMask = state.StencilReadMask;
				info.StencilWriteMask = state.StencilWriteMask;
			}

			ApplyOverlayStencil( ref info, stencil );

			// A GPU-driven pixel shader reading its bucket's one material (borealis_gpu_driven.h's specialization constant)
			if ( materialPerDraw && info.FragmentShader.IsValid ) info.FragmentConstants = [.. info.FragmentConstants ?? [], new SpecializationConstant( variant.Pixel?.MaterialPerDrawId ?? ShaderStage.GpuDrivenMaterialPerDrawId, 1 )];

			if ( tools != ToolsPass.None ) ToolsViewStage.Apply( Shaders, ref info, tools, ToolsViews.ShaderColor( variant.Shader?.Name ) );

			// Stripped pixel shaders: depth passes of opaque materials don't need them (alpha-tested ones keep theirs)
			if ( depthOnly && color == Format.Unknown )
			{
				info.FragmentShader = default;
				info.FragmentEntry = null;
				info.FragmentConstants = null;
			}

			FitOutputs( ref info, variant.Pixel );

			// A draw never waits for it, skipped until workers have made it, unless it must draw
			info.SkipUntilReady = !waits;
			if ( DumpPixelShaders is { } dump && info.FragmentShader.IsValid ) DumpPixelShader( dump, variant, info.FragmentConstants, materialPerDraw );
			return Gpu.CreateGraphicsPipeline( info );
		}
	}

	/// <summary>
	/// Leave out of a pipeline's pixel stage the outputs its colour targets don't take: at a location with no target, or one of
	/// the other numeric type (integer or float). A variant's GPU-driven form writes its visibility id, a uint, at target 1
	/// for the ids prepass, where target 1 is the ids; elsewhere target 1 is the opaque pass's normals (RGB10A2) or there's
	/// none. Location 0 stays: its alpha is what alpha to coverage reads, with a target there or not.
	/// </summary>
	void FitOutputs( ref GraphicsPipelineInfo info, ShaderStage pixel )
	{
		if ( !info.FragmentShader.IsValid || pixel is null || info.FragmentShader != pixel.Module || pixel.Reflection?.Outputs is not { Count: > 0 } outputs ) return;

		var colors = info.ColorFormats ?? [];
		var unused = 0u;
		foreach ( var output in outputs )
		{
			if ( output.Location is < 1 or >= 32 ) continue;
			var fits = output.Location < colors.Length && colors[output.Location] != Format.Unknown && colors[output.Location].IsInteger() == (output.Kind != SpirvScalar.Float);
			if ( !fits ) unused |= 1u << output.Location;
		}

		if ( unused != 0 ) info.FragmentShader = Shaders.ModuleWithoutOutputs( pixel, unused );
	}

	/// <summary>
	/// <c>BOREALIS_DUMP_PIXEL_SHADERS=folder</c>: write every pixel shader a pipeline is made with, specialization constants
	/// applied, as <c>shader_mode_static_dynamic_kind.spv</c> (kind: classic, gpudriven, or gpudriven-perdraw), so register
	/// counts of the classic and GPU-driven forms of one combo can be compared offline (amdllpc).
	/// </summary>
	static readonly string DumpPixelShaders = Environment.GetEnvironmentVariable( "BOREALIS_DUMP_PIXEL_SHADERS" );

	static void DumpPixelShader( string folder, ShaderVariant variant, SpecializationConstant[] constants, bool materialPerDraw )
	{
		var stage = variant.Pixel;
		var kind = !stage.GpuDriven ? "classic" : materialPerDraw ? "gpudriven-perdraw" : "gpudriven";
		var name = $"{System.IO.Path.GetFileName( variant.Shader.Name ).Split( '.' )[0]}_{variant.Mode?.Name}_s{stage.Static.Id}_d{stage.Dynamic.Id}_{kind}.spv";
		var path = System.IO.Path.Combine( folder, name );
		if ( System.IO.File.Exists( path ) ) return;

		if ( Specialized( stage.Bytecode.Shared.Spirv, constants ) is not { } spirv ) return;
		System.IO.Directory.CreateDirectory( folder );
		System.IO.File.WriteAllBytes( path, spirv );
	}

	/// <summary>A copy of <paramref name="source"/> with <paramref name="constants"/> as its specialization constants' defaults; null when it doesn't parse.</summary>
	internal static byte[] Specialized( byte[] source, SpecializationConstant[] constants )
	{
		var spirv = (byte[])source.Clone();
		var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( spirv.AsSpan() );
		var specIds = new Dictionary<uint, uint>();
		for ( int pass = 0; pass < 2; pass++ )
		{
			for ( int i = 5; i < words.Length; )
			{
				var count = (int)(words[i] >> 16);
				var opcode = (int)(words[i] & 0xffff);
				if ( count == 0 ) return null;
				if ( pass == 0 && opcode == 71 && count >= 4 && words[i + 2] == 1 ) specIds[words[i + 1]] = words[i + 3];
				else if ( pass == 1 && opcode is 48 or 49 or 50 && specIds.TryGetValue( words[i + 2], out var id ) )
				{
					foreach ( var c in constants ?? [] )
					{
						if ( c.Id != id ) continue;
						if ( opcode == 50 ) words[i + 3] = c.Value;
						else words[i] = (words[i] & 0xffff0000) | (uint)(c.Value != 0 ? 48 : 49);
					}
				}

				i += count;
			}
		}

		return spirv;
	}

	/// <summary>
	/// <c>BOREALIS_DUMP_SURFACE_SHADERS=folder</c>: write the pixel shader of every specialised surface pipeline, its
	/// constants applied, as <c>surface_pass_key.spv</c> with the feature values beside it (<c>.txt</c>), for register counts.
	/// </summary>
	internal static readonly string DumpSurfaceShaders = Environment.GetEnvironmentVariable( "BOREALIS_DUMP_SURFACE_SHADERS" );

	internal readonly record struct PipelineKey( ShaderVariant Variant, VertexLayout Layout, Format Color, Format Depth, int Samples, bool DepthOnly, BindingLayoutHandle[] Sets = null, bool MaterialPerDraw = false, ShaderVariant StateFrom = null, bool Normals = false, ToolsPass Tools = ToolsPass.None, OverlayStencil Stencil = OverlayStencil.None, bool Waits = false, bool Ids = false );

	/// <summary>
	/// <c>kForwardNormalsOutput</c> in sbox/forward_normals.slangh: a pixel stage that has it writes the opaque pass's normals
	/// and roughness at target 1 while it's set.
	/// </summary>
	internal const uint NormalsOutputId = ShaderStage.ReservedSpecializationFirstId + 2;

	/// <summary>
	/// Add the opaque pass's normals target (<see cref="NormalsFormat"/>) after a pipeline's colour targets: written with
	/// <paramref name="writes"/> (an opaque forward pass whose pixel stage has <see cref="NormalsOutputId"/>, which this sets),
	/// left as it is otherwise. Each colour target keeps its blend.
	/// </summary>
	internal static void AddNormalsTarget( ref GraphicsPipelineInfo info, bool writes )
	{
		var colors = info.ColorFormats ?? [];
		var blend = new BlendState[colors.Length + 1];
		for ( int i = 0; i < colors.Length; i++ ) blend[i] = info.Blend is { Length: > 0 } b ? b[Math.Min( i, b.Length - 1 )] : BlendState.Opaque;
		blend[^1] = writes ? BlendState.Opaque : BlendState.NoWrites;
		info.ColorFormats = [.. colors, NormalsFormat];
		info.Blend = blend;
		if ( writes ) info.FragmentConstants = [.. (info.FragmentConstants ?? []).Where( c => c.Id != NormalsOutputId ), new SpecializationConstant( NormalsOutputId, 1 )];
	}

	/// <summary>
	/// Whether a variant's pixel stage writes the opaque pass's normals: a Slang pass module's that writes
	/// sbox/forward_normals.slangh's <c>ForwardOutput</c> (water, and a lit module's wrapped MainPs), whose SPIR-V has
	/// <see cref="NormalsOutputId"/>. Compiled programs have none.
	/// </summary>
	static bool WritesNormals( ShaderVariant variant ) => variant.Pixel?.Reflection?.SpecializationIds?.Contains( NormalsOutputId ) == true;


	/// <summary>A compute pipeline for a compute shader's variant (with <paramref name="sets"/> for its layout's), made once.</summary>
	internal PipelineHandle ComputePipeline( ShaderVariant variant, BindingLayoutHandle[] sets = null )
	{
		var key = new PipelineKey( variant, null, Format.Unknown, Format.Unknown, 0, false, sets );
		return PipelineFor( key, static ( device, key ) => device.Gpu.CreateComputePipeline( new ComputePipelineInfo
		{
			Shader = key.Variant.Compute.Module,
			Entry = key.Variant.Compute.Bytecode.EntryPoint( ShaderProgramType.Compute ),
			Constants = key.Variant.Compute.Constants,
			Sets = key.Sets ?? key.Variant.Sets,
			Name = key.Variant.ToString(),
		} ) );
	}

	PipelineHandle PipelineFor( PipelineKey key, Func<BackendDevice, PipelineKey, PipelineHandle> make )
	{
		if ( !pipelines.TryGetValue( key, out var candidate ) )
			candidate = pipelines.GetOrAdd( key, new Lazy<PipelineHandle>( () => make( this, key ) ) );
		try { return candidate.Value; }
		catch
		{
			pipelines.TryRemove( new KeyValuePair<PipelineKey, Lazy<PipelineHandle>>( key, candidate ) );
			throw;
		}
	}

	// A frame no longer records with variants from replaced shader generations. The device retires native handles
	// after anything submitted that uses them; no unrelated shader's entries need to be thrown away.
	void FreeObsoletePipelines( bool sourceChanged )
	{
		if ( retiredPipelines.IsEmpty && !sourceChanged ) return;
		var variants = new HashSet<ShaderVariant>();
		var shaders = new HashSet<ShaderFile>();
		while ( retiredPipelines.TryDequeue( out var retired ) )
		{
			if ( retired.Shader is not null ) shaders.Add( retired.Shader );
			if ( retired.Variant is not null ) variants.Add( retired.Variant );
		}

		bool Obsolete( ShaderVariant variant ) => variant is not null && (!Shaders.HasCurrentSource( variant ) || variants.Contains( variant ) || shaders.Contains( variant.Shader ));
		foreach ( var entry in pipelines )
		{
			if ( (Obsolete( entry.Key.Variant ) || Obsolete( entry.Key.StateFrom )) && pipelines.TryRemove( entry ) && entry.Value.IsValueCreated )
				Gpu.Destroy( entry.Value.Value );
		}

		lock ( figurePipelines )
		{
			foreach ( var (key, pipeline) in figurePipelines )
			{
				if ( !Obsolete( key.StateFrom ) ) continue;
				figurePipelines.Remove( key );
				Gpu.Destroy( pipeline );
			}
		}
	}

	internal override GpuContext CreateContext( GpuContext frame = null ) => new BackendContext( this, (BackendContext)frame );

	internal override bool DrawsAggregatesGpuDriven => GpuDriven && MaterialObjects && Gpu.Capabilities.DrawIndirectFirstInstance && GpuDrivenTables is not null;

	CullStats cullStats;
	readonly object cullStatsGate = new();

	/// <summary>The counters the GPU culls add what they let through to, once a render system has a slot; null before.</summary>
	internal CullStats CullStats => Volatile.Read( ref cullStats );

	internal override int AcquireCullStats()
	{
		if ( !CullsAggregatesGpuDriven ) return 0;
		lock ( cullStatsGate ) return (cullStats ??= new CullStats( Gpu )).Acquire();
	}

	internal override void ReleaseCullStats( int slot ) => CullStats?.Release( slot );

	internal override long ReceiverMaskCulledTriangles => CullStats?.MaskCulledTriangles ?? -1;

	internal override GpuCullSample CullCounts( int slot ) => CullStats is { } stats && slot > 0 ? stats.Counts( slot ) : default;

	internal override bool CullsAggregatesGpuDriven => DrawsAggregatesGpuDriven && GpuDrivenCulling && Gpu.Capabilities.ComputeWaveOps;

	internal override bool DrawsMeshesGpuDriven => GpuDrivenMeshes && DrawsAggregatesGpuDriven;

	/// <summary>Its materials read their shaders' stencil state (<see cref="BackendMaterial.NeedsStencil"/>).</summary>
	internal override bool KnowsStencilUse => true;

	/// <summary>
	/// Surfaces' opaque forward passes write their normal and roughness into the pass's second target when it has one
	/// (<see cref="NormalsFormat"/>); every other pipeline drawn there leaves it as it is.
	/// </summary>
	internal override bool WritesForwardNormals => true;

	/// <inheritdoc/>
	internal override bool ResolvesIdsNormals => IdsNormals && ResolvesIds;

	/// <inheritdoc/>
	internal override bool ResolvesIds => GpuDriven && GpuDrivenVisibility && IdsNormalsShader is not null;

	/// <summary>The opaque pass's normals target (<see cref="ScreenSpaceReflectionsLayer.NormalsFormat"/>).</summary>
	internal const Format NormalsFormat = Format.RGB10A2Unorm;

	/// <summary>
	/// Draw a map's static overlays GPU-driven (on by default; <c>-no-gpudriven-overlays</c> turns it off): those of one
	/// render order as one call, so draws of a pipeline go together whatever their material, which reorders overlays within
	/// a render order where they overlap.
	/// </summary>
	public bool GpuDrivenOverlays { get; set; } = !HasSwitch( "-no-gpudriven-overlays" );

	internal override bool DrawsOverlaysGpuDriven => GpuDrivenOverlays && DrawsAggregatesGpuDriven;

	/// <summary>
	/// Static meshes' opaque draws join the aggregates' GPU-driven call (docs/reference/borealis-gpu-driven.md). On by default:
	/// on Construct it saves GPU time but costs CPU time, mostly on worker threads, where the one GPU-driven run records what
	/// workers drew between them; <c>-no-gpudriven-meshes</c> turns it off.
	/// </summary>
	public bool GpuDrivenMeshes { get; set; } = !HasSwitch( "-no-gpudriven-meshes" );

	/// <summary>
	/// Skinned meshes' opaque draws join the static meshes' GPU-driven call (docs/reference/borealis-gpu-driven.md, "Skinned
	/// meshes"): those from the vertex cache through a geometry record that pulls their vertex ids, the rest skinned in the
	/// vertex shader from their bones. On by default with <see cref="GpuDrivenMeshes"/>; <c>-no-gpudriven-skinned</c> turns
	/// it off.
	/// </summary>
	public bool GpuDrivenSkinned { get; set; } = !HasSwitch( "-no-gpudriven-skinned" );

	internal override bool DrawsSkinnedGpuDriven => GpuDrivenSkinned && DrawsMeshesGpuDriven;

	int skinnedWithoutSlot, skinnedSlots;

	/// <summary>
	/// Raw buffer slots skinned vertex buffers leave to what has no other way to be read (the GPU-driven pages, the views'
	/// buffers): past that they draw classic.
	/// </summary>
	internal const int RawBufferReserve = 128;

	/// <summary>Slots of the raw buffer array skinned models' vertex buffers hold, for the warning when it's full.</summary>
	internal void NoteSkinnedSlots( int count ) => Interlocked.Add( ref skinnedSlots, count );

	/// <summary>
	/// Skinned vertex buffers that got no slot in the raw buffer array (it was full), whose draws draw classic: for tests and
	/// soaks.
	/// </summary>
	public int SkinnedBuffersWithoutSlot => Volatile.Read( ref skinnedWithoutSlot );

	/// <summary>
	/// A skinned vertex buffer of <paramref name="model"/> got no slot in the raw buffer array, so its draws draw classic;
	/// said once. Returns -1, the slot it has.
	/// </summary>
	internal int NoteSkinnedWithoutSlot( string model )
	{
		if ( Interlocked.Increment( ref skinnedWithoutSlot ) == 1 ) Warn?.Invoke( $"Borealis.Gpu: the raw buffer array is nearly full ({Volatile.Read( ref skinnedSlots )} of {Gpu.RawBufferSlots} slots held by skinned vertices); skinned meshes from {model} on draw classic" );
		return -1;
	}

	/// <summary>
	/// Fading objects' draws (the faded list, dithered opaque under <c>D_OPAQUE_FADE</c>) draw GPU-driven too, a call of mesh-draw
	/// batches per list range with no ids or visibility lists, as the opaque list's static and skinned draws are taken. On by
	/// default with <see cref="GpuDrivenMeshes"/>; <c>-no-gpudriven-faded</c> turns it off.
	/// </summary>
	public bool GpuDrivenFaded { get; set; } = !HasSwitch( "-no-gpudriven-faded" );

	internal override bool DrawsFadedGpuDriven => GpuDrivenFaded && DrawsMeshesGpuDriven;

	/// <summary>
	/// The translucent list's draws draw GPU-driven too, as the faded list's, but in colour layers in their sorted order: a
	/// stretch of the list the path can take is one call that keeps its batches' order across pipelines
	/// (<see cref="GpuContext.GpuDrivenInOrder"/>), so only neighbours in the sort share a multi-draw. On by default with
	/// <see cref="GpuDrivenMeshes"/>; <c>-no-gpudriven-translucent</c> turns it off.
	/// </summary>
	public bool GpuDrivenTranslucent { get; set; } = !HasSwitch( "-no-gpudriven-translucent" );

	internal override bool DrawsTranslucentGpuDriven => GpuDrivenTranslucent && DrawsMeshesGpuDriven;

	/// <summary>
	/// Cull GPU-driven aggregates' fragments on the GPU (<c>borealis_gpu_driven_cull_cs</c>), by the same frustum and size
	/// tests the CPU makes, from records written once: the CPU writes 16 bytes per aggregate a frame instead of an instance
	/// record and command per visible fragment. On by default; off writes them on the CPU, to compare.
	/// </summary>
	public bool GpuDrivenCulling { get; set; } = true;

	/// <summary>
	/// With <see cref="GpuDrivenCulling"/>, the culling writes only the kept fragments' commands, packed at the start of
	/// each multi-draw, which draws as many as it kept (<c>DrawIndexedIndirectCount</c>). On by default where the device
	/// takes a draw count from a buffer; off leaves a command per fragment with no instance where culled, to compare.
	/// </summary>
	public bool GpuDrivenCompaction { get; set; } = true;

	/// <summary>The culling compute shader, or null when it isn't built.</summary>
	internal ShaderFile GpuDrivenCullShader
	{
		get
		{
			if ( !gpuDrivenCullShaderLoaded )
			{
				gpuDrivenCullShader = Shaders.Load( "shaders/borealis_gpu_driven_cull_cs.shader" );
				gpuDrivenCullShaderLoaded = true;
			}

			return gpuDrivenCullShader;
		}
	}

	ShaderFile gpuDrivenCullShader;
	bool gpuDrivenCullShaderLoaded;

	/// <summary>
	/// The visibility-driven forward pass (docs/reference/borealis-gpu-driven.md): with <see cref="GpuDrivenCulling"/> and
	/// compaction, a view's GPU-driven depth prepass also writes ids, a pass marks the triangles that own a sample, and its
	/// forward pass draws only those. On by default (it only acts where <see cref="GpuDriven"/> does); off with
	/// <c>-no-gpudriven-visibility</c>, for comparisons.
	/// </summary>
	public bool GpuDrivenVisibility { get; set; } = !HasSwitch( "-no-gpudriven-visibility" );

	/// <summary>
	/// A prepass call drawn from the resident cull that the view's own batches follow as a call of their own leaves its ids
	/// unmarked: the next call draws its ids on over them and one mark marks both, instead of a mark of the whole ids target
	/// each. On by default; off with <c>-no-merged-marks</c>, for comparisons.
	/// </summary>
	internal bool MergedMarks { get; set; } = !HasSwitch( "-no-merged-marks" );

	/// <summary>The frame's stamp for <see cref="GpuDrivenVisibility"/>: fragments the prepass drew ids for this frame carry it.</summary>
	internal uint GpuDrivenFrame { get; private set; } = 1;

	/// <summary>The id prepass material for depth buckets without a pixel shader, the mark and compaction shaders, or null when they aren't built.</summary>
	internal (BackendMaterial Ids, ShaderFile Mark, ShaderFile Compact) GpuDrivenVisibilityShaders
	{
		get
		{
			// Loaded once; read without a lock by every GPU-driven call after
			if ( Volatile.Read( ref visibilityShadersLoaded ) ) return (visibilityIds, visibilityMark, visibilityCompact);
			lock ( visibilityViews )
			{
				if ( !visibilityShadersLoaded )
				{
					if ( Shaders.Load( "shaders/borealis_gpu_driven_ids.shader" ) is not null ) visibilityIds = MaterialFromShader( "shaders/borealis_gpu_driven_ids.shader" ) as BackendMaterial;
					visibilityMark = Shaders.Load( "shaders/borealis_gpu_driven_mark_cs.shader" );
					visibilityCompact = Shaders.Load( "shaders/borealis_gpu_driven_compact_cs.shader" );
					Volatile.Write( ref visibilityShadersLoaded, true );
				}

				return (visibilityIds, visibilityMark, visibilityCompact);
			}
		}
	}

	BackendMaterial visibilityIds;
	ShaderFile visibilityMark, visibilityCompact;
	bool visibilityShadersLoaded;

	/// <summary>
	/// <c>borealis_meshlet_cull_cs</c>, which culls a prepass's meshlets, when its pass module draws (its <c>.shader</c> only
	/// declares the constants): null with <see cref="SlangPasses"/> off or the module missing, and prepasses draw whole.
	/// </summary>
	internal ShaderFile MeshletCullShader
	{
		get
		{
			if ( !SlangPasses ) return null;
			if ( Volatile.Read( ref meshletShaderLoaded ) ) return meshletShader;
			lock ( visibilityViews )
			{
				if ( !meshletShaderLoaded )
				{
					var shader = Shaders.Load( "shaders/borealis_meshlet_cull_cs.shader" );
					meshletShader = shader is not null && Passes.ModuleOf( shader ) is not null ? shader : null;
					Volatile.Write( ref meshletShaderLoaded, true );
				}

				return meshletShader;
			}
		}
	}

	ShaderFile meshletShader;
	bool meshletShaderLoaded;

	/// <summary>
	/// <c>borealis_hiz_cs</c>, which builds a prepass's Hi-Z and culls its second phase, when its pass module draws: null with
	/// <see cref="SlangPasses"/> off or the module missing, and prepasses draw in one phase.
	/// </summary>
	internal ShaderFile HiZShader
	{
		get
		{
			if ( !SlangPasses ) return null;
			if ( Volatile.Read( ref hizShaderLoaded ) ) return hizShader;
			lock ( visibilityViews )
			{
				if ( !hizShaderLoaded )
				{
					var shader = Shaders.Load( "shaders/borealis_hiz_cs.shader" );
					hizShader = shader is not null && Passes.ModuleOf( shader ) is not null ? shader : null;
					Volatile.Write( ref hizShaderLoaded, true );
				}

				return hizShader;
			}
		}
	}

	ShaderFile hizShader;
	bool hizShaderLoaded;

	/// <summary>
	/// <c>borealis_ids_normals_cs</c>, which finds each pixel's triangle from the ids (<see cref="IdsNormals"/>), when its
	/// pass module draws: null with <see cref="SlangPasses"/> off or the module missing, and ambient occlusion rebuilds its
	/// normals from depth.
	/// </summary>
	/// <summary>Whether <see cref="IdsNormalsShader"/> was looked for yet (it loads its module), for the tests.</summary>
	internal bool IdsNormalsShaderLooked => Volatile.Read( ref idsNormalsShaderLoaded );

	internal ShaderFile IdsNormalsShader
	{
		get
		{
			if ( !SlangPasses ) return null;
			if ( Volatile.Read( ref idsNormalsShaderLoaded ) ) return idsNormalsShader;
			lock ( visibilityViews )
			{
				if ( !idsNormalsShaderLoaded )
				{
					var shader = Shaders.Load( "shaders/borealis_ids_normals_cs.shader" );
					idsNormalsShader = shader is not null && Passes.ModuleOf( shader ) is not null ? shader : null;
					Volatile.Write( ref idsNormalsShaderLoaded, true );
				}

				return idsNormalsShader;
			}
		}
	}

	ShaderFile idsNormalsShader;
	bool idsNormalsShaderLoaded;

	/// <summary>
	/// Whether prepass meshlets are culled and drawn with task and mesh shaders (<c>borealis_meshlet_ids</c>) where the
	/// device has them, in place of the compute pass, its index copies and indexed draws. Off by default: it costs more GPU
	/// time than the compute pass on the Steam Deck and on the PC (docs/reference/borealis-gpu-driven.md, "Meshlets");
	/// <c>-mesh-shaders</c> turns it on. Set it before drawing.
	/// </summary>
	public bool MeshletTasks { get; set; } = HasSwitch( "-mesh-shaders" );

	/// <summary>
	/// <c>borealis_meshlet_ids</c>, which culls and draws a prepass's meshlets with task and mesh shaders, when
	/// <see cref="MeshletTasks"/> is on, the device has mesh shaders, its pass module draws with both stages and meshlets are
	/// no bigger than its mesh stage takes (64 vertices, 128 triangles); null otherwise, and the compute pass culls them.
	/// </summary>
	internal BackendMaterial MeshletIds
	{
		get
		{
			if ( !MeshletTasks || !Gpu.Capabilities.MeshShaders || MeshletCullShader is null || MeshletStore is not { } store ) return null;
			if ( store.Config.MaxVertices > 64 || store.Config.MaxTriangles > 128 ) return null;
			if ( Volatile.Read( ref meshletIdsLoaded ) ) return meshletIds;
			lock ( visibilityViews )
			{
				if ( !meshletIdsLoaded )
				{
					const string path = "shaders/borealis_meshlet_ids.shader";
					if ( Shaders.Load( path ) is { } shader && Passes.ModuleOf( shader ) is not null && MaterialFromShader( path ) is BackendMaterial material
						&& Shaders.Variant( shader, "Default", [] ) is { Mesh: not null, Task: not null } )
						meshletIds = material;
					Volatile.Write( ref meshletIdsLoaded, true );
				}

				return meshletIds;
			}
		}
	}

	BackendMaterial meshletIds;
	bool meshletIdsLoaded;

	/// <summary>
	/// Where built meshlets are kept between runs: <c>game/.source2/borealismeshlets</c> beside the engine's other caches;
	/// none with <c>-no-meshlet-cache</c> or no engine content.
	/// </summary>
	string MeshletCacheFolder() => CacheFolder( "-no-meshlet-cache", "borealismeshlets" );

	/// <summary>A cache folder in <c>game/.source2</c> beside the engine's other caches; none with <paramref name="off"/> or no engine content.</summary>
	string CacheFolder( string off, string name )
	{
		if ( HasSwitch( off ) ) return null;
		var core = Content.Roots.FirstOrDefault( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		return core is null ? null : Path.Combine( Path.GetDirectoryName( core ), ".source2", name );
	}

	/// <summary>What meshlets have been built, for reports.</summary>
	public string MeshletReport
	{
		get
		{
			if ( meshletStore is not { } s ) return Meshlets ? "meshlets: none (meshopt not found or no GPU-driven geometry)" : "meshlets: off";
			var (live, reserved) = s.DataMemory;
			return $"meshlets {s.Config}: {s.Published:N0} ranges published of {s.Requested:N0} asked for ({s.Refused:N0} overlapping refused, {s.Pending:N0} pending), {s.Meshlets:N0} meshlets over {s.Triangles:N0} triangles ({s.Triangles16:N0} with 16-bit indices), built in {s.BuildTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:0} ms of worker time ({s.CacheHits:N0} from the cache), {s.CookedHits:N0} cooked into their models and taken in {s.CookedTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:0} ms, {s.CookedMisses:N0} in them built anyway; pass module {(MeshletCullShader is null ? "missing" : "drawing")}; task and mesh shaders {(MeshletIds is null ? "off" : "on")}; local/corner data {live:N0} live / {reserved:N0} reserved bytes";
		}
	}

	/// <summary>
	/// Debug only (<c>borealislab -capture-visibility</c>): GPU-driven forward passes also replay their multi-draws into this
	/// figure's targets. Set it before the first frame, so the view's ids and mask can be copied out too.
	/// </summary>
	public VisibilityFigure Figure { get; set; }

	/// <summary>
	/// The figure's ids target and mask (the last GPU-driven forward pass's view's, for <see cref="Figure"/>), the bits
	/// aggregates use from 0 and those the frame's mesh draws use from <see cref="FigureFrameBitBase"/>.
	/// </summary>
	public (TextureHandle Ids, BufferHandle Mask, long AggregateBits, long MeshBits) FigureVisibility { get; internal set; }

	/// <summary>Where the frame's mesh draws' vertex bits start in the figure's mask.</summary>
	public long FigureFrameBitBase { get; internal set; }

	internal BackendMaterial FigureMaterial => figureMaterial ??= Shaders.Load( "shaders/borealis_gpu_driven_figure.shader" ) is not null ? MaterialFromShader( "shaders/borealis_gpu_driven_figure.shader" ) as BackendMaterial : null;
	BackendMaterial figureMaterial;

	readonly Dictionary<(ShaderVariant StateFrom, int Mode, Format Depth), PipelineHandle> figurePipelines = new();

	/// <summary>
	/// The figure's pipeline for <paramref name="mode"/> (0 count, 1 flat triangles, 2 dark edges, 3 faint edges), culling
	/// as <paramref name="stateFrom"/> does: counts and faint edges add up with no depth test, flat triangles and dark edges
	/// test the view's depth without writing it.
	/// </summary>
	internal PipelineHandle FigurePipeline( ShaderVariant variant, ShaderVariant stateFrom, int mode, Format depth, BindingLayoutHandle[] sets )
	{
		lock ( figurePipelines )
		{
			if ( figurePipelines.TryGetValue( (stateFrom, mode, depth), out var made ) ) return made;

			Format[] colors = [mode == 0 ? Format.R16Float : Format.RGBA8Unorm];
			var info = variant.PipelineInfo( [], [], colors, depth, 1, depthBias: false, $"{variant} figure {mode}" );
			info.Sets = sets;
			info.CullMode = stateFrom.State.Cull;
			info.Wireframe = mode >= 2;
			info.DepthTest = mode is 1 or 2;
			info.DepthWrite = false;
			info.DepthCompare = CompareFunction.GreaterEqual;
			info.StencilTest = false;
			info.Blend = [mode is 0 or 3 ? BlendState.Additive : BlendState.Opaque];
			return figurePipelines[(stateFrom, mode, depth)] = Gpu.CreateGraphicsPipeline( info );
		}
	}

	/// <summary>A view's visibility resources: its ids target, triangle mask, fragment stamps and compacted indices.</summary>
	internal sealed class VisibilityView
	{
		/// <summary>The order its state was made in among the device's views, from 1 (diagnostics: <see cref="VisibilityMemory"/>).</summary>
		public int Order;

		/// <summary>Where it goes once its view has gone (its finalizer): the device frees its resources at the next frame.</summary>
		public System.Collections.Concurrent.ConcurrentQueue<VisibilityView> Retire;

		~VisibilityView() => Retire?.Enqueue( this );

		/// <summary>Every buffer it made.</summary>
		public int Buffers( Span<BufferHandle> into )
		{
			ReadOnlySpan<BufferHandle> all = [Mask, Stamps, Compacted, PrepassCompacted, PrepassCompacted16, MeshletStamps, MeshletJobs, HiZVisible[0], HiZVisible[1], HiZ, IdsCalls, CompactLarge, Dirty, Demand];
			all.CopyTo( into );
			return all.Length;
		}

		/// <summary>How many <see cref="Buffers"/> gives.</summary>
		public const int BufferCount = 14;

		/// <summary>
		/// The ids target and the id prepass's scratch target, at <see cref="Width"/> by <see cref="Height"/>: made after
		/// a prepass first asks for them and freed when none has for a while (<see cref="BackendDevice.IdsTargetsFor"/>).
		/// Readable without the lock once <see cref="IdsReady"/> says so.
		/// </summary>
		public TextureHandle Ids, Scratch;
		public volatile bool IdsReady;

		/// <summary>Whether a prepass call asked for <see cref="Ids"/> while they weren't there.</summary>
		public bool IdsWanted;
		public uint IdsRequestFrame;

		/// <summary>Ids targets made on a worker, put in place before the view's next frame.</summary>
		public TextureHandle PendingIds, PendingScratch;

		/// <summary>The frames (<see cref="GpuDrivenFrame"/>) a prepass last drew ids into the view and a forward pass last compacted from them.</summary>
		public uint IdsFrame, ListsFrame;

		/// <summary>The size of the view's depth target, which its ids and compacted buffer are made for.</summary>
		public int Width, Height, Samples;
		public BufferHandle Mask, Stamps;

		/// <summary>The vertex bits <see cref="Mask"/> holds: the tables' <see cref="GpuDrivenTables.MaskBits"/> when it was made.</summary>
		public long MaskBits;

		/// <summary>
		/// The mask words the frame's marks set from 0 (<c>borealis_gpu_driven_mark_cs</c>), which the next frame's clear
		/// zeroes instead of every owner's bits: 16 bytes of header (the clear's dispatch arguments and the count), then room
		/// for <see cref="DirtyCapacity"/> words. Made with the view, again when its depth target grows past it.
		/// </summary>
		public BufferHandle Dirty;
		public int DirtyCapacity;

		/// <summary>The frame whose clear readied <see cref="Dirty"/> for its marks; whether every mark since kept its words there.</summary>
		public uint DirtyFrame;
		public volatile bool DirtyKept;

		/// <summary>
		/// Forward's compacted indices (the triangles that own a sample), made with the view: written and drawn within a frame on
		/// the graphics queue, after the barrier that clears the view's buffers (<c>BeginGpuDrivenView</c>) waited for the frames
		/// before, so one is enough. Its cursor is its first words (<see cref="CompactedCursorIndices"/>).
		/// </summary>
		public BufferHandle Compacted;

		/// <summary>
		/// The prepass's kept meshlets' indices (<see cref="Meshlets"/>), made when a prepass first culls meshlets: written
		/// and drawn within a frame, after barriers on the frames before, so one is enough. Its cursor is its first word.
		/// </summary>
		public BufferHandle PrepassCompacted;

		/// <summary>
		/// Forward's compaction's list of large fragments (<see cref="CompactLargeFor"/>), made the first time the view's forward
		/// pass compacts, sized to its compacted indices: parts and fragments it has room for.
		/// </summary>
		public BufferHandle CompactLarge;
		public int CompactParts, CompactLargeFragments;

		/// <summary>The same for ranges with 16-bit indices, two to a word.</summary>
		public BufferHandle PrepassCompacted16;

		/// <summary>
		/// Per visibility fragment a 16-byte stamp (frame, where its kept triangles start in <see cref="PrepassCompacted"/>,
		/// how many): where forward's compaction scans only those. Made with <see cref="PrepassCompacted"/>; cleared once, by
		/// the first prepass after.
		/// </summary>
		public BufferHandle MeshletStamps;

		/// <summary><see cref="MeshletStamps"/> as an attribute's value, which <c>borealis_meshlet_ids</c>'s material object binds.</summary>
		public GpuBuffer MeshletStampsAttribute;

		/// <summary>Whether <see cref="MeshletStamps"/> has room for task shaders' kept triangles after the stamps (<see cref="MeshletKeptAt"/>).</summary>
		public bool MeshletKept;

		/// <summary>The meshlet pass's copy jobs: their count (also the copy dispatch's group count), 1, 1, then a job per kept meshlet.</summary>
		public BufferHandle MeshletJobs;
		public volatile bool MeshletStampsCleared;
		public bool StampsCleared;

		/// <summary>The frame (<see cref="GpuDrivenFrame"/>) its mask was last cleared in, before any call drew ids into it.</summary>
		public uint ClearedFrame;

		/// <summary>
		/// The frame (<see cref="GpuDrivenFrame"/>) a GPU-driven call of the view last asked for it (<see cref="VisibilityFor"/>).
		/// A view still cleared each frame with no such call (a map unloaded under its camera) goes idle by it.
		/// </summary>
		public uint UsedFrame;

		/// <summary>Whether its buffers and targets are made, which <see cref="VisibilityFor"/> sets last, under its lock.</summary>
		public volatile bool Ready;

		/// <summary>
		/// Indices each of <see cref="Compacted"/> holds, cursor included: room for a triangle per sample of the view's depth
		/// target (only triangles a sample shows are compacted), at most <see cref="VisibilityCompactedIndices"/>.
		/// </summary>
		public int CompactedCapacity;

		/// <summary>
		/// Indices <see cref="PrepassCompacted"/> holds and kept triangles <see cref="MeshletStamps"/> has room for: less for
		/// small views (cube capture faces); a fragment that doesn't fit draws whole.
		/// </summary>
		public int PrepassCapacity;
		public uint KeptCapacity;

		/// <summary>Kept meshlets <see cref="MeshletJobs"/> holds (<see cref="MeshletJobsFor"/>); past it, fragments draw whole.</summary>
		public int JobCapacity;

		/// <summary>
		/// What the view's frames asked of its buffers, as each frame's clear found their cursors (the frame before's count),
		/// copied there before the clear: for each of the last <see cref="DemandFrames"/> GPU-driven frames four words (the
		/// prepass compacted buffers' cursors, 32-bit and 16-bit, forward's compacted cursor, the mask's dirty words), the
		/// frame each slot holds (0 once read), the device frame it was copied in and which of them it copied. Copied only from
		/// cursors that hold a frame's count (not from buffers just made). Read at a frame's start, once the GPU has finished
		/// that device frame, to grow the buffers (<see cref="GrowByDemand"/>). Made with the view.
		/// </summary>
		public BufferHandle Demand;
		public readonly uint[] DemandFrame = new uint[DemandFrames];
		public readonly ulong[] DemandDeviceFrame = new ulong[DemandFrames];
		public readonly byte[] DemandKinds = new byte[DemandFrames];
		public bool PrepassCursorsSet, CompactedCursorSet, DirtyHeaderSet;

		// High-water extents of the last frame's marks, even when the dirty list isn't tracked.
		public int MarkOwnerWords, MarkMeshWords, MarkMeshFirst;
		public bool MaskCleared;

		/// <summary>
		/// The most <see cref="Compacted"/> and <see cref="Dirty"/> hold, for its depth target (<see cref="CompactedIndicesFor"/>,
		/// <see cref="DirtyWordsFor"/>): they start smaller and grow by what the view asks of them, up to these.
		/// </summary>
		public int CompactedMost, DirtyMost;

		/// <summary>
		/// The first frame of the current run of frames whose readback (<see cref="Demand"/>) shows it asked for nothing: no
		/// prepass or compacted triangles, no mask words (0 when the last asked for something). Past <see cref="EmptyVisibilityFrames"/>
		/// its resources go and it draws plainly (<see cref="PlainSince"/>).
		/// </summary>
		public uint EmptySince;

		/// <summary>The frame it let its resources go for asking nothing (<see cref="EmptySince"/>), or 0: until <see cref="PlainRetryFrames"/> on, no call makes them again.</summary>
		public uint PlainSince;

		/// <summary>Whether its prepass buffers were made for a small view (<see cref="SmallViewSamples"/>), which they grow no larger than.</summary>
		public bool PrepassSmall;

		/// <summary>
		/// Two-phase Hi-Z occlusion (<see cref="HiZOcclusion"/>): a bit per visibility fragment, set by forward's compaction
		/// where a fragment has a triangle that owns a sample, in <see cref="HiZVisible"/>[<see cref="HiZCurrent"/>]; the
		/// prepass reads the other, last frame's. Made by <see cref="HiZBuffersFor"/>.
		/// </summary>
		public readonly BufferHandle[] HiZVisible = new BufferHandle[2];
		public int HiZCurrent;

		/// <summary>Whether forward wrote this frame's bits (the next frame reads them), and whether the bits read this frame are a frame's.</summary>
		public bool HiZWrote, HiZReadValid;

		/// <summary>The last GPU-driven frame a prepass call of the view could have been culled in two phases (all but the view's decision).</summary>
		public uint HiZEligibleFrame;

		/// <summary>
		/// This frame's decision (<see cref="DecideHiZ"/>, made in <see cref="HiZDecidedFrame"/>): whether its prepass calls go
		/// two-phase, and whether forward writes the visible bits (its lists) for the next frame's; no view's bits are written
		/// that the next frame doesn't read.
		/// </summary>
		public bool HiZTwoPhase, HiZWriteBits;
		public uint HiZDecidedFrame;

		/// <summary>
		/// Whether two-phase pays in this view, from its own counts (<see cref="HiZMeasured"/>): on, it goes two-phase every
		/// frame; off, one test frame in <see cref="BackendDevice.HiZTestFrames"/> (the next at <see cref="HiZNextTest"/>).
		/// </summary>
		public bool HiZPays;
		public uint HiZNextTest;

		// The occluded indices of the frame being read (AddHiZCount), and the last frame read
		uint hizSumFrame, hizMeasuredFrame;
		long hizSum;

		/// <summary>A two-phase call's occluded indices in <paramref name="frame"/>, once the GPU finished it (<see cref="BackendDevice.TakeHiZCounts"/>).</summary>
		public void AddHiZCount( uint frame, uint occludedIndices )
		{
			if ( hizSumFrame != frame ) (hizSumFrame, hizSum) = (frame, 0);
			hizSum += occludedIndices;
		}

		/// <summary>
		/// Once every counted call of a two-phase <paramref name="frame"/> is in (<see cref="AddHiZCount"/>): two-phase pays
		/// while such a frame occludes <paramref name="pay"/> indices. Off again, the next test is
		/// <see cref="BackendDevice.HiZTestFrames"/> after <paramref name="now"/>.
		/// </summary>
		public void HiZMeasured( uint frame, uint now, long pay )
		{
			if ( hizSumFrame != frame || hizMeasuredFrame == frame ) return;
			hizMeasuredFrame = frame;
			var paid = HiZPays;
			HiZPays = hizSum >= pay;
			if ( paid && !HiZPays ) HiZNextTest = now + BackendDevice.HiZTestFrames;
		}

		/// <summary>
		/// At the frame's start (after <see cref="HiZReadValid"/>): this frame's <see cref="HiZTwoPhase"/> (while it pays, or on
		/// a test frame) and <see cref="HiZWriteBits"/> (the frame before one that may go two-phase). Two-phase needs last
		/// frame's bits.
		/// </summary>
		public void DecideHiZ( BackendDevice device, uint frame )
		{
			HiZDecidedFrame = frame;
			if ( device.HiZAlways )
			{
				(HiZTwoPhase, HiZWriteBits) = (HiZReadValid, true);
				return;
			}

			// A test when one is due (a frame later where last frame's bits aren't there); forward writes the bits the frame before
			var test = !HiZPays && frame >= HiZNextTest;
			if ( test && HiZReadValid ) HiZNextTest = frame + BackendDevice.HiZTestFrames;
			else if ( test ) HiZNextTest = frame + 1;
			HiZTwoPhase = HiZReadValid && (HiZPays || test);
			HiZWriteBits = HiZPays || HiZNextTest <= frame + 1;
		}

		/// <summary>
		/// The Hi-Z: the farthest depth (reverse-Z: least) of each 4x4 pixels' samples at level 0, then each level half the last
		/// (rounded up) of the farthest of 2x2, down to 2 texels a side, one after another as floats; then the build's count of
		/// its groups done (at byte <see cref="HiZCounter"/>), cleared at the start of a frame that may build it.
		/// </summary>
		public BufferHandle HiZ;
		public int HiZWidth, HiZHeight, HiZLevels, HiZCounter;

		/// <summary>
		/// The frame, command list and depth target (and its <see cref="BackendTexture.DepthClears"/> then) that last built
		/// <see cref="HiZ"/>, recorded once its dispatch was: later calls of the view in the list into the same depth, not cleared
		/// since, use it (<c>BackendContext.HiZBuiltFor</c>).
		/// </summary>
		public uint HiZBuiltFrame;
		public object HiZBuiltBy;
		public BackendTexture HiZBuiltDepth;
		public int HiZBuiltClears;

		/// <summary>
		/// With <see cref="ResolvingIds"/>: the calls that drew ids into <see cref="Ids"/> this frame, <see cref="IdsCallBytes"/>
		/// each (the frame chunk's bindless slot, the region's first instance record and how many, and where its fragment
		/// words are as <c>g_nBorealisVertexBases</c> names them), so an id's instance record finds its vertex base; up to
		/// <see cref="MaxIdsCalls"/>, cleared with the mask, the rest zeros. <see cref="IdsCallCount"/> counts this frame's.
		/// </summary>
		public BufferHandle IdsCalls;
		public int IdsCallCount;

		/// <summary>The last frames its frame read object motion, and needed its ids' second word (<see cref="DecideIds"/>), or 0.</summary>
		public uint MotionFrame, WideFrame;

		/// <summary>What its frame said it reads of its ids (<see cref="ReadIds"/>), and which frame said it.</summary>
		public IdsReads Reads;
		public uint ReadsFrame;

		/// <summary>
		/// This frame's decision (<see cref="DecideIds"/>): whether its frame reads object motion from its ids, whether they're
		/// resolved (normals, object motion), with the table of the calls that drew them, whether they're kept whole (the whole
		/// prepass's), and whether its ids target has the second word (<see cref="IdsFormat"/>).
		/// </summary>
		public bool Motion, Resolves, Whole, Wide;

		/// <summary>
		/// The ids target's format this frame: the vertex bit + 1, and while <see cref="Wide"/> the instance record. Its ids
		/// targets are made again when it changes (<see cref="PrepareIdsTargets"/>), and ids pipelines are keyed by it.
		/// </summary>
		public Format IdsFormat => Wide ? Format.RG32Uint : Format.R32Uint;

		/// <summary>
		/// While the view resolves object motion (<see cref="Motion"/> and <see cref="IdsHoldFrames"/>): each pixel's sample 0 depth as the ids call
		/// that wrote its id left it, written in that call's visibility mark, R32_SFLOAT
		/// at <see cref="Width"/> by <see cref="Height"/>, one sample. A later depth draw without ids (a custom object, a depth
		/// bucket that writes none) that wins the pixel changes its depth, so the resolve gives no object motion of the id's
		/// object there. Made and freed before the view's frame (<see cref="PrepareOwnerDepth"/>).
		/// </summary>
		public TextureHandle OwnerDepth;
		public int OwnerWidth, OwnerHeight;

		/// <summary>
		/// The frame (<see cref="GpuDrivenFrame"/>) whose calls write <see cref="OwnerDepth"/>, or 0: set as the view's frame
		/// begins, which clears it on the GPU first, so a call that can't write it leaves its pixels at 0 (no owner) and the
		/// resolve gives them no object motion. The resolve gives object motion only for this frame's.
		/// </summary>
		public uint OwnerFrame;

		/// <summary>How many textures <see cref="Textures"/> gives at most.</summary>
		public const int TextureCount = 5;

		/// <summary>Every texture it made.</summary>
		public int Textures( Span<TextureHandle> into )
		{
			(into[0], into[1], into[2], into[3], into[4]) = (Ids, Scratch, PendingIds, PendingScratch, OwnerDepth);
			return TextureCount;
		}

		/// <summary>
		/// Indices at the start of each compacted buffer that hold its cursor instead: every call compacting into the view
		/// this frame takes its triangles' range from it on the GPU, so calls recorded on different workers reserve nothing.
		/// </summary>
		public const uint CompactedCursorIndices = 4;

		/// <summary>Calls a view's ids table holds (<see cref="IdsCalls"/>): a call past them leaves its pixels to depth.</summary>
		public const int MaxIdsCalls = 16;

		/// <summary>Bytes of a call in <see cref="IdsCalls"/>.</summary>
		public const int IdsCallBytes = 16;
	}

	/// <summary>A view's visibility resources if it has any yet.</summary>
	internal VisibilityView ExistingVisibility( object view )
	{
		lock ( visibilityViews ) return visibilityViews.TryGetValue( view, out var state ) && state.Mask.IsValid ? state : null;
	}

	/// <summary>Indices each compacted index buffer holds; a fragment that doesn't fit draws whole.</summary>
	internal const int VisibilityCompactedIndices = 4 << 20;

	/// <summary>Kept meshlets a prepass call's copy jobs hold (Construct Overview keeps ~62k); past it, fragments draw whole.</summary>
	internal const int MeshletJobCapacity = 1 << 18;

	/// <summary>
	/// Kept meshlets a view's copy jobs hold: a quarter of its samples (a kept meshlet reaches a sample), from 4096 up to
	/// <see cref="MeshletJobCapacity"/>, so a small view doesn't hold the main view's 4 MiB; a view without a size, the most.
	/// </summary>
	internal static int MeshletJobsFor( int width, int height, int samples )
	{
		if ( width <= 0 || height <= 0 ) return MeshletJobCapacity;
		var quarter = (long)width * height * Math.Max( samples, 1 ) / 4;
		return (int)Math.Clamp( System.Numerics.BitOperations.RoundUpToPowerOf2( (ulong)Math.Max( quarter, 1 ) ), 1 << 12, MeshletJobCapacity );
	}

	/// <summary>A view's meshlet copy jobs: a 16-byte header (requested count, dispatch arguments), then 16 bytes a job.</summary>
	BufferHandle MeshletJobsBuffer( int capacity ) => Gpu.CreateBuffer( new BufferInfo { Size = 16 + capacity * 16L, Usage = BufferUsage.Storage | BufferUsage.Indirect | BufferUsage.CopyDestination, Name = "Borealis meshlet copy jobs" } );

	/// <summary>
	/// Kept meshlets a call's copy jobs may take, at most <see cref="MeshletJobCapacity"/>; tests lower it to overflow it.
	/// The test pass counts every job asked for in the jobs buffer's first word and only the jobs that fit in the copy
	/// dispatch's groups (<see cref="MeshletCopyWidth"/> a row), so neither grows past the device's dispatch limits.
	/// </summary>
	internal int MeshletJobLimit
	{
		get => meshletJobLimit;
		set => meshletJobLimit = Math.Clamp( value, 1, (int)Math.Min( MeshletJobCapacity, (long)MeshletCopyWidth * Gpu.Capabilities.MaxComputeGroups.Y ) );
	}
	int meshletJobLimit = MeshletJobCapacity;

	/// <summary>
	/// The copy dispatch's groups a row: within the device's X limit (Vulkan guarantees 65,535), its rows
	/// <see cref="MeshletJobLimit"/> over this at most. Tests narrow it to run the copy over several rows.
	/// </summary>
	internal int MeshletCopyWidth
	{
		get => meshletCopyWidth;
		set => meshletCopyWidth = Math.Clamp( value, 1, (int)Math.Min( 1u << 15, Gpu.Capabilities.MaxComputeGroups.X ) );
	}
	int meshletCopyWidth = 1 << 15;

	/// <summary>
	/// The GPU-driven cull's groups a row (a group a batch): a call of more batches culls in several rows, so none passes the
	/// device's X limit. Tests narrow it.
	/// </summary>
	internal int CullRowGroups
	{
		get => cullRowGroups;
		set => cullRowGroups = Math.Clamp( value, 1, (int)Math.Min( 1u << 15, Gpu.Capabilities.MaxComputeGroups.X ) );
	}
	int cullRowGroups = 1 << 15;

	/// <summary>
	/// The most fragments a GPU-culled call lists for forward's compaction or the meshlet pass, which run a group per listed
	/// fragment from the count the culling wrote: the device's X limit. A call of more fragments draws them unlisted (whole,
	/// uncompacted). Tests lower it.
	/// </summary>
	internal int ListedFragmentLimit { get; set; }

	/// <summary>Indices a view's prepass compacted buffer holds: Construct Overview keeps ~10M at 64x124.</summary>
	internal const int PrepassCompactedIndices = 12 << 20;

	/// <summary>
	/// Where a view's kept triangles start in its meshlet stamps (after a stamp per visibility fragment): a cursor, then
	/// <see cref="MeshletKeptCapacity"/> words, the number of each triangle task and mesh shaders kept among its draw's, for
	/// forward's compaction.
	/// </summary>
	internal const uint MeshletKeptAt = GpuDrivenTables.MaxVisibilityFragments * 16;

	/// <summary>Kept triangles a view's prepass writes in a frame; a fragment without room is scanned whole.</summary>
	internal const uint MeshletKeptCapacity = 6 << 20;

	/// <summary>
	/// Indices a view's prepass compacted buffers start with: they double while its prepass asks for more than three quarters
	/// of them (<see cref="GrowByDemand"/>), up to <see cref="PrepassCompactedIndices"/>. Construct's spawn view asks
	/// for ~0.5M, against the 12M its two buffers held (72 MiB a view).
	/// </summary>
	internal const int InitialPrepassIndices = 1 << 20;

	/// <summary>
	/// Indices a view's forward compacted buffer starts with, and words its mask's dirty list does, at most what its depth
	/// target needs (a triangle and a word a sample): they double by what the view asks (<see cref="GrowByDemand"/>).
	/// Construct's spawn view asks for ~154k indices and ~10k words, against the 4M and 3.7M its 4x target made room for
	/// (30 MiB a view).
	/// </summary>
	internal const int InitialCompactedIndices = 1 << 19, InitialDirtyWords = 1 << 16;

	/// <summary>Frames of cursors a view keeps for the CPU (<see cref="VisibilityView.Demand"/>): the oldest is done on the GPU.</summary>
	internal const int DemandFrames = 4;

	/// <summary>Bytes a frame's slot of <see cref="VisibilityView.Demand"/> takes: four words.</summary>
	internal const int DemandBytes = 16;

	/// <summary>Which of a slot's words a frame copied (<see cref="VisibilityView.DemandKinds"/>).</summary>
	internal const byte DemandPrepass = 1, DemandCompacted = 2, DemandDirty = 4;

	/// <summary>Views' visibility buffers grown by what they asked for (<see cref="GrowByDemand"/>), for tests and reports.</summary>
	public int PrepassBuffersGrown { get; private set; }

	/// <summary>
	/// GPU-driven frames a view's frames may ask nothing of its visibility (<see cref="VisibilityView.EmptySince"/>) before
	/// its resources go: a 3D skybox whose prepass draws none of its GPU-driven fragments (rp_downtown's, at Ultra) held ~59 MiB
	/// (its 4x ids target, stamps, mask) that culled nothing. Its calls then draw plainly, as a view's first frame does.
	/// </summary>
	internal const uint EmptyVisibilityFrames = 600;

	/// <summary>GPU-driven frames a view that let its resources go for asking nothing draws plainly before a prepass makes them again, to look once more.</summary>
	internal uint PlainRetryFrames { get; set; } = 3600;

	/// <summary>Views whose resources went for asking nothing (<see cref="EmptyVisibilityFrames"/>), for tests and reports.</summary>
	public int VisibilityViewsEmptied { get; private set; }

	/// <summary>Views' forward compacted buffers grown (<see cref="GrowByDemand"/>), for tests and reports.</summary>
	public int CompactedBuffersGrown { get; private set; }

	/// <summary>Views' dirty lists grown (<see cref="GrowByDemand"/>), for tests and reports.</summary>
	public int DirtyListsGrown { get; private set; }

	/// <summary>
	/// Size views' prepass and forward compacted buffers and dirty lists by what they ask for; off makes them at their
	/// largest from the start, for comparisons and the tests that fill them.
	/// </summary>
	internal bool SizeByDemand { get; set; } = true;

	/// <summary>Samples (pixels times samples) under which a view is small (a cube capture face) and gets smaller prepass buffers.</summary>
	internal const long SmallViewSamples = 1 << 20;

	/// <summary>Prepass indices and kept triangles a small view has room for.</summary>
	internal const int SmallPrepassIndices = 2 << 20;
	internal const uint SmallKeptCapacity = 1 << 20;

	/// <summary>
	/// What shadow views' meshlet passes draw from (<see cref="ShadowMeshlets"/>): kept meshlets' indices, 32-bit and 16-bit,
	/// the copy jobs and a stamps buffer no shadow call writes (its fragments have no visibility). Shared by every shadow call:
	/// each sets the cursors back before its meshlet pass, after the calls before it drew, so a call has all the room.
	/// </summary>
	internal sealed class ShadowMeshletBuffers
	{
		public BufferHandle Compacted, Compacted16, Jobs, Stamps;
		public int Capacity;
	}

	/// <summary>Indices a shadow call's kept meshlets have room for, in each index size; a fragment past it draws whole.</summary>
	internal const int ShadowMeshletIndices = 4 << 20;

	ShadowMeshletBuffers shadowMeshletBuffers;

	/// <summary>The shadow views' meshlet buffers (<see cref="ShadowMeshletBuffers"/>), made the first time.</summary>
	internal ShadowMeshletBuffers ShadowMeshletBuffersNow()
	{
		if ( Volatile.Read( ref shadowMeshletBuffers ) is { } known ) return known;
		using var zone = Zones.VisibilityMake.Start();

		// Made without the lock, as a view's prepass buffers are, and kept unless another thread made them meanwhile
		var made = new ShadowMeshletBuffers { Capacity = ShadowMeshletIndices };
		try
		{
			made.Compacted = Gpu.CreateBuffer( new BufferInfo { Size = ShadowMeshletIndices * 4L, Usage = BufferUsage.Index | BufferUsage.Storage | BufferUsage.CopyDestination, Name = "Borealis shadow meshlet triangles" } );
			made.Compacted16 = Gpu.CreateBuffer( new BufferInfo { Size = ShadowMeshletIndices * 2L, Usage = BufferUsage.Index | BufferUsage.Storage | BufferUsage.CopyDestination, Name = "Borealis shadow meshlet triangles 16" } );
			made.Jobs = Gpu.CreateBuffer( new BufferInfo { Size = 16 + MeshletJobCapacity * 16L, Usage = BufferUsage.Storage | BufferUsage.Indirect | BufferUsage.CopyDestination, Name = "Borealis shadow meshlet copy jobs" } );
			made.Stamps = Gpu.CreateBuffer( new BufferInfo { Size = 16, Usage = BufferUsage.Storage | BufferUsage.CopyDestination, Name = "Borealis shadow meshlet stamps" } );
		}
		catch
		{
			DestroyIncompleteVisibility( [made.Compacted, made.Compacted16, made.Jobs, made.Stamps] );
			throw;
		}

		lock ( visibilityViews )
		{
			if ( shadowMeshletBuffers is { } other )
			{
				DestroyIncompleteVisibility( [made.Compacted, made.Compacted16, made.Jobs, made.Stamps] );
				return other;
			}

			Volatile.Write( ref shadowMeshletBuffers, made );
			return made;
		}
	}

	void DestroyIncompleteVisibility( ReadOnlySpan<BufferHandle> buffers )
	{
		foreach ( var buffer in buffers )
		{
			if ( buffer.IsValid ) Gpu.Destroy( buffer );
		}
	}

	/// <summary>Indices a view's compacted buffers need for its depth target (<see cref="VisibilityView.CompactedCapacity"/>).</summary>
	internal static int CompactedIndicesFor( in TextureInfo depth )
	{
		if ( depth.Width == 0 ) return VisibilityCompactedIndices;
		var samples = (long)depth.Width * depth.Height * Math.Max( depth.Samples, 1 );
		return (int)Math.Clamp( 3 * samples + VisibilityView.CompactedCursorIndices, 1 << 16, VisibilityCompactedIndices );
	}

	/// <summary>GPU-driven frames a view's visibility resources stay made without being used; then they're freed.</summary>
	internal const uint IdleVisibilityFrames = 600;

	/// <summary>Hi-Z level 0's size for a depth target this size: a texel per 4x4 pixels.</summary>
	internal static (int Width, int Height, int Levels, int Texels) HiZLayout( int width, int height )
	{
		var (w, h) = ((width + 3) / 4, (height + 3) / 4);
		var (levels, texels) = (1, w * h);
		for ( var (x, y) = (w, h); (x > 2 || y > 2) && levels < 16; levels++ )
		{
			(x, y) = ((x + 1) / 2, (y + 1) / 2);
			texels += x * y;
		}

		return (w, h, levels, texels);
	}

	/// <summary>
	/// A view's Hi-Z buffers (<see cref="VisibilityView.HiZVisible"/>, <see cref="VisibilityView.HiZ"/>), made the first time
	/// and the Hi-Z again when the view's size changed. On the frame's context, before its calls (<c>BeginGpuDrivenView</c>),
	/// which clears them. Whether they're new.
	/// </summary>
	internal bool HiZBuffersFor( VisibilityView state )
	{
		var layout = HiZLayout( state.Width, state.Height );
		if ( state.HiZVisible[0].IsValid && state.HiZ.IsValid && state.HiZWidth == layout.Width && state.HiZHeight == layout.Height ) return false;
		lock ( visibilityViews )
		{
			var made = false;
			for ( int i = 0; i < state.HiZVisible.Length; i++ )
			{
				if ( state.HiZVisible[i].IsValid ) continue;
				state.HiZVisible[i] = Gpu.CreateBuffer( new BufferInfo { Size = GpuDrivenTables.MaxVisibilityFragments / 8, Usage = BufferUsage.Storage | BufferUsage.CopyDestination, Name = "Borealis Hi-Z visible fragments" } );
				visibilityBuffers.Add( state.HiZVisible[i] );
				made = true;
			}

			if ( state.HiZ.IsValid && visibilityBuffers.Remove( state.HiZ ) ) Gpu.Destroy( state.HiZ );
			state.HiZ = Gpu.CreateBuffer( new BufferInfo { Size = (Math.Max( layout.Texels, 1 ) + 1) * 4L, Usage = BufferUsage.Storage | BufferUsage.CopyDestination, Name = "Borealis Hi-Z" } );
			visibilityBuffers.Add( state.HiZ );
			(state.HiZWidth, state.HiZHeight, state.HiZLevels, state.HiZCounter) = (layout.Width, layout.Height, layout.Levels, Math.Max( layout.Texels, 1 ) * 4);
			return made;
		}
	}

	/// <summary>
	/// A view's compaction list of large fragments (<see cref="VisibilityView.CompactLarge"/>, <c>borealis_gpu_driven_compact_cs</c>),
	/// made the first time its forward pass compacts: a part per 512 of its compacted indices (64 to 8192, so a 64x32 view's is
	/// 41 KiB and a 1920x1080 4x view's 1.1 MiB, with the parts' owned bits) and a fragment per four parts. Its arguments are written by each compaction.
	/// </summary>
	internal BufferHandle CompactLargeFor( VisibilityView state )
	{
		if ( state.CompactLarge.IsValid ) return state.CompactLarge;
		var parts = Math.Clamp( Math.Max( state.CompactedMost, state.CompactedCapacity ) / 512, 64, 8192 );
		var fragments = parts / 4;
		var buffer = Gpu.CreateBuffer( new BufferInfo { Size = BackendContext.CompactLargeBytes( parts, fragments ), Usage = BufferUsage.Storage | BufferUsage.Indirect | BufferUsage.CopyDestination, Name = "Borealis compaction's large fragments" } );
		lock ( visibilityViews )
		{
			if ( state.CompactLarge.IsValid )
			{
				Gpu.Destroy( buffer );
				return state.CompactLarge;
			}

			visibilityBuffers.Add( buffer );
			(state.CompactParts, state.CompactLargeFragments) = (parts, fragments);
			state.CompactLarge = buffer;
			return buffer;
		}
	}

	/// <summary>
	/// A view's prepass compacted buffer (<see cref="VisibilityView.PrepassCompacted"/>), with its meshlet stamps, made the
	/// first time.
	/// </summary>
	internal BufferHandle PrepassCompactedFor( VisibilityView state )
	{
		if ( state.PrepassCompacted.IsValid ) return state.PrepassCompacted;
		using var zone = Zones.VisibilityMake.Start();

		// Made without the lock (the driver's allocations take milliseconds, and other views' calls take the lock), then
		// kept unless another thread made them meanwhile. Room for task shaders' kept triangles only where they draw; less
		// for small views
		var small = state.Width > 0 && (long)state.Width * state.Height * Math.Max( state.Samples, 1 ) < SmallViewSamples;
		var prepassCapacity = PrepassStart( small );
		var keptCapacity = small ? SmallKeptCapacity : MeshletKeptCapacity;
		var meshletKept = MeshletIds is not null;
		var stampBytes = meshletKept ? MeshletKeptAt + 4 + keptCapacity * 4L : MeshletKeptAt;
		BufferHandle stamps = default, jobs = default, compacted16 = default, buffer = default;
		var jobCapacity = MeshletJobsFor( state.Width, state.Height, state.Samples );
		try
		{
			stamps = Gpu.CreateBuffer( new BufferInfo { Size = stampBytes, Usage = BufferUsage.Storage | BufferUsage.CopyDestination, Name = "Borealis meshlet stamps" } );
			jobs = MeshletJobsBuffer( jobCapacity );
			compacted16 = Gpu.CreateBuffer( new BufferInfo { Size = prepassCapacity * 2L, Usage = BufferUsage.Index | BufferUsage.Storage | BufferUsage.CopyDestination, Name = "Borealis prepass meshlet triangles 16" } );
			buffer = Gpu.CreateBuffer( new BufferInfo { Size = prepassCapacity * 4L, Usage = BufferUsage.Index | BufferUsage.Storage | BufferUsage.CopyDestination, Name = "Borealis prepass meshlet triangles" } );
		}
		catch
		{
			DestroyIncompleteVisibility( [stamps, jobs, compacted16, buffer] );
			throw;
		}

		lock ( visibilityViews )
		{
			if ( state.PrepassCompacted.IsValid )
			{
				DestroyIncompleteVisibility( [stamps, jobs, compacted16, buffer] );
				return state.PrepassCompacted;
			}

			(state.PrepassCapacity, state.KeptCapacity, state.MeshletKept, state.JobCapacity) = (prepassCapacity, keptCapacity, meshletKept, jobCapacity);
			(state.MeshletStamps, state.MeshletJobs, state.PrepassCompacted16) = (stamps, jobs, compacted16);
			visibilityBuffers.Add( jobs );
			visibilityBuffers.Add( compacted16 );
			visibilityBuffers.Add( stamps );
			(state.PrepassCursorsSet, state.PrepassSmall) = (false, small);

			// Freed with the view's other buffers (visibilityBuffers), not through the wrapper
#pragma warning disable CA2000
			state.MeshletStampsAttribute = new GpuBuffer( this, new BackendBuffer( this, stamps, stampBytes, "Borealis meshlet stamps" ), (int)(stampBytes / 4), 4 );
#pragma warning restore CA2000
			visibilityBuffers.Add( buffer );
			var cleared = ClearMadeAfterClear( state, compacted: false, prepass: buffer );
			state.PrepassCompacted = buffer;
			if ( cleared ) state.PrepassCursorsSet = true;

			// Said cleared only once every buffer is in place: recording threads read them without the lock once it's set
			if ( cleared ) state.MeshletStampsCleared = true;
			return buffer;
		}
	}

	/// <summary>
	/// Clear a view's visibility buffers made after this frame cleared the view's (<c>BackendContext.BeginGpuDrivenView</c>)
	/// as that clear would have: this frame's calls go on to use them, and their cursors and stamps would hold whatever the
	/// memory last held (a target that grew, a child view drawn at another size inside a cube capture, a prepass's meshlet
	/// buffers made at its first use). In a list of its own, submitted now, ahead of the lists recording with them. Whether
	/// it did; the caller marks the meshlet stamps cleared once the view holds every buffer.
	/// </summary>
	bool ClearMadeAfterClear( VisibilityView state, bool compacted, BufferHandle prepass )
	{
		if ( state.ClearedFrame != GpuDrivenFrame ) return false;

		var list = Gpu.BeginCommandList( QueueType.Graphics, "Borealis visibility made mid-frame" );
		if ( compacted )
		{
			list.FillBuffer( state.Compacted, VisibilityView.CompactedCursorIndices, 0, 4 );
		}

		if ( prepass.IsValid )
		{
			list.FillBuffer( prepass, VisibilityView.CompactedCursorIndices, 0, 4 );
			list.FillBuffer( state.PrepassCompacted16, VisibilityView.CompactedCursorIndices, 0, 4 );
			list.FillBuffer( state.MeshletStamps, 0 );
		}

		list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite );
		Gpu.Submit( list );
		VisibilityClearedMidFrame++;
		return true;
	}

	/// <summary>Views' visibility buffers made after their frame's clear and cleared when made, for the tests.</summary>
	public int VisibilityClearedMidFrame { get; private set; }

	readonly ConditionalWeakTable<object, VisibilityView> visibilityViews = new();

	// Every view's state, weakly (a state goes with its view): what the idle sweep walks, as the table's enumerator allocates.
	// Under the visibility lock
	readonly List<WeakReference<VisibilityView>> visibilityStates = new();
	ConditionalWeakTable<object, VisibilityView>.CreateValueCallback newVisibilityView;

	// A view's state, made under the visibility lock
	VisibilityView NewVisibilityView( object view )
	{
		var state = new VisibilityView { Retire = retiredVisibility, Order = ++visibilityOrder };
		visibilityStates.Add( new WeakReference<VisibilityView>( state ) );
		return state;
	}
	readonly List<BufferHandle> visibilityBuffers = new();
	readonly List<TextureHandle> visibilityTextures = new();

	// Views that have gone (a camera's renders after its scene unloaded): their visibility resources, freed at the next frame
	readonly System.Collections.Concurrent.ConcurrentQueue<VisibilityView> retiredVisibility = new();

	/// <summary>Views' visibility resources freed after their views went, for soaks and tests.</summary>
	public int VisibilityViewsFreed { get; private set; }

	/// <summary>Views' visibility resources freed after the views went unused, for soaks and tests.</summary>
	public int VisibilityViewsIdled { get; private set; }

	/// <summary>
	/// Free the visibility resources of views unused for <see cref="IdleVisibilityFrames"/> (a capture's faces between
	/// captures, a camera that stopped drawing, a camera whose map was unloaded): they're made again if the view draws again.
	/// </summary>
	void FreeIdleVisibility()
	{
		lock ( visibilityViews )
		{
			for ( int i = visibilityStates.Count - 1; i >= 0; i-- )
			{
				// Its view has gone: the state is retired (its finalizer) or will be
				if ( !visibilityStates[i].TryGetTarget( out var state ) )
				{
					visibilityStates[i] = visibilityStates[^1];
					visibilityStates.RemoveAt( visibilityStates.Count - 1 );
					continue;
				}

				if ( !state.Ready ) continue;
				// Unused by any call, though its frames may still clear it (the depth prepass does each frame)
				if ( GpuDrivenFrame - state.ClearedFrame >= IdleVisibilityFrames || GpuDrivenFrame - state.UsedFrame >= IdleVisibilityFrames )
				{
					FreeVisibility( state );
					VisibilityViewsIdled++;
				}
				else if ( state.IdsReady && GpuDrivenFrame - state.IdsRequestFrame >= IdleVisibilityFrames )
				{
					FreeIdsTargets( state );
					VisibilityIdsIdled++;
				}
			}
		}
	}

	// A view's visibility resources, destroyed once the GPU is done with them; the state is made again when next asked for.
	// Under the visibility lock
	void FreeVisibility( VisibilityView state )
	{
		state.IdsReady = false;
		Span<BufferHandle> buffers = stackalloc BufferHandle[VisibilityView.BufferCount];
		foreach ( var buffer in buffers[..state.Buffers( buffers )] )
		{
			if ( buffer.IsValid && visibilityBuffers.Remove( buffer ) ) Gpu.Destroy( buffer );
		}

		Span<TextureHandle> textures = stackalloc TextureHandle[VisibilityView.TextureCount];
		foreach ( var texture in textures[..state.Textures( textures )] )
		{
			if ( texture.IsValid && visibilityTextures.Remove( texture ) ) Gpu.Destroy( texture );
		}

		state.Ready = false;
		state.Mask = state.Stamps = state.PrepassCompacted = state.PrepassCompacted16 = state.MeshletStamps = state.MeshletJobs = state.HiZ = state.Dirty = state.Demand = default;
		state.PrepassCursorsSet = state.CompactedCursorSet = state.DirtyHeaderSet = false;
		state.CompactedMost = state.DirtyMost = 0;
		(state.DirtyCapacity, state.DirtyFrame, state.DirtyKept) = (0, 0, false);
		state.HiZVisible.AsSpan().Clear();
		state.HiZWidth = state.HiZHeight = state.HiZLevels = state.HiZCounter = 0;
		state.HiZWrote = state.HiZReadValid = false;
		(state.HiZPays, state.HiZNextTest, state.HiZEligibleFrame) = (false, 0, 0);
		(state.HiZBuiltFrame, state.HiZBuiltBy, state.HiZBuiltDepth) = (0, null, null);
		state.Compacted = state.CompactLarge = default;
		(state.CompactParts, state.CompactLargeFragments) = (0, 0);
		state.Ids = state.Scratch = state.PendingIds = state.PendingScratch = state.OwnerDepth = default;
		(state.OwnerWidth, state.OwnerHeight, state.OwnerFrame) = (0, 0, 0);
		state.IdsWanted = false;
		state.IdsCalls = default;
		state.IdsCallCount = 0;
		state.MeshletStampsAttribute = null;
		state.Width = state.Height = state.Samples = 0;
		state.CompactedCapacity = state.PrepassCapacity = state.JobCapacity = 0;
		state.KeptCapacity = 0;
		state.StampsCleared = state.MeshletStampsCleared = false;
		state.ClearedFrame = state.UsedFrame = 0;
		state.EmptySince = 0;
	}

	void FreeRetiredVisibility()
	{
		if ( retiredVisibility.IsEmpty ) return;
		lock ( visibilityViews )
		{
			while ( retiredVisibility.TryDequeue( out var gone ) )
			{
				FreeVisibility( gone );
				VisibilityViewsFreed++;
			}
		}
	}

	/// <summary>
	/// Whether a view's visibility resources are made on a worker the first time it asks, while loading asynchronously
	/// (<see cref="AsyncModels"/>; on): its calls draw without visibility until they're ready, as on its first frame, instead
	/// of a recording thread making them while the frame waits (a map's new views took ~90 ms of the frames after its load).
	/// Off makes them where asked. For comparisons.
	/// </summary>
	internal static bool MakeVisibilityAhead { get; set; } = true;

	// Views whose resources are being made on a worker
	readonly HashSet<object> visibilityMaking = new( ReferenceEqualityComparer.Instance );

	// Items queued on workers that make this device's resources (views' visibility and ids targets, content reads and a
	// map's lightmaps, which make images ahead): Dispose waits for every one, and once it has begun they make nothing; one
	// still running after the wait holds the device until it ends (WorkerLifetime). One that made a resource after the
	// device went crashed the process
	readonly WorkerLifetime workItems;

	/// <summary>The work items' shutdown lifetime, for tests.</summary>
	internal WorkerLifetime WorkItems => workItems;

	/// <summary>For tests: called on the worker as each item <see cref="Dispose"/> waits for starts, with what it makes.</summary>
	internal Action<string> WorkItemStarting { get; set; }

	// Counted when queued, so Dispose waits for those not started yet too
	void QueueWorkItem() => workItems.Queue();

	// At the start of a queued item: whether it may go on making resources (the device isn't going), with a lease on the
	// device until EndWorkItem
	bool StartWorkItem( string what )
	{
		WorkItemStarting?.Invoke( what );
		return workItems.Start( queued: true );
	}

	void EndWorkItem( bool started ) => workItems.End( started );

	/// <summary>
	/// A view's visibility resources, made the first time and remade when its depth target changes size; null while they're
	/// made on a worker the first time (<see cref="MakeVisibilityAhead"/>). Without <paramref name="make"/> (a call that isn't
	/// a depth prepass) only one a prepass made: a view no prepass clears can't use them.
	/// </summary>
	internal VisibilityView VisibilityFor( object view, TextureInfo depth, bool make = true )
	{
		// Made already, for a depth target of this size: found without a lock, as every GPU-driven call of the view asks. One
		// made before its ids were resolved (object motion asked for since) takes the lock once more for its calls' table
		if ( visibilityViews.TryGetValue( view, out var made ) && made.Ready && (depth.Width == 0 || made.Width == depth.Width && made.Height == depth.Height && made.Samples == depth.Samples) )
		{
			made.UsedFrame = GpuDrivenFrame;
			return made;
		}

		if ( !make && made is not { Ready: true } ) return null;

		// Let go for asking nothing: drawn plainly for a while, then made again to look once more
		if ( made is { Ready: false, PlainSince: > 0 } plain )
		{
			if ( GpuDrivenFrame - plain.PlainSince < PlainRetryFrames ) return null;
			plain.PlainSince = 0;
		}

		if ( MakeVisibilityAhead && AsyncModels && depth.Width != 0 && (made is null || !made.Ready) )
		{
			lock ( visibilityViews )
			{
				if ( !visibilityMaking.Add( view ) ) return null;
			}

			QueueWorkItem();
			System.Threading.ThreadPool.UnsafeQueueUserWorkItem( static state => state.Device.MakeVisibility( state.View, state.Depth ), (Device: this, View: view, Depth: depth), preferLocal: false );
			return null;
		}

		using var zone = Zones.VisibilityMake.Start();
		lock ( visibilityViews )
		{
			var state = visibilityViews.GetValue( view, newVisibilityView ??= NewVisibilityView );
			if ( !state.Mask.IsValid )
			{
				var (mask, bits) = VisibilityMask();
				try { state.Stamps = VisibilityStamps(); }
				catch
				{
					Gpu.Destroy( mask );
					throw;
				}
				(state.Mask, state.MaskBits, state.MaskCleared) = (mask, bits, false);
				visibilityBuffers.Add( state.Mask );
				visibilityBuffers.Add( state.Stamps );
			}

			if ( !state.Demand.IsValid )
			{
				state.Demand = VisibilityDemand();
				visibilityBuffers.Add( state.Demand );
			}

			// Room for every sample's triangle at most: made with the view (as much as it asked for before, or a start), and
			// made again when its target grows past it
			var compacted = CompactedIndicesFor( depth );
			if ( !state.Compacted.IsValid || compacted > state.CompactedMost )
			{
				var capacity = DemandStart( compacted, state.CompactedCapacity, InitialCompactedIndices );
				var next = VisibilityCompacted( capacity );
				if ( state.Compacted.IsValid && visibilityBuffers.Remove( state.Compacted ) ) Gpu.Destroy( state.Compacted );
				state.Compacted = next;
				visibilityBuffers.Add( state.Compacted );
				(state.CompactedCapacity, state.CompactedMost) = (capacity, compacted);
				state.CompactedCursorSet = ClearMadeAfterClear( state, compacted: true, prepass: default );
			}

			// The same for the mask's dirty words; a new list holds none of the mask's set words, so the next clear is whole
			var dirty = DirtyWordsFor( depth );
			if ( !state.Dirty.IsValid || dirty > state.DirtyMost )
			{
				var words = DemandStart( dirty, state.DirtyCapacity, InitialDirtyWords );
				var next = VisibilityDirty( words );
				if ( state.Dirty.IsValid && visibilityBuffers.Remove( state.Dirty ) ) Gpu.Destroy( state.Dirty );
				state.Dirty = next;
				visibilityBuffers.Add( state.Dirty );
				(state.DirtyCapacity, state.DirtyMost) = (words, dirty);
				(state.DirtyFrame, state.DirtyKept, state.DirtyHeaderSet) = (0, false, false);
			}

			// Its ids targets are made at its new size when a prepass next draws ids (IdsTargetsFor), and its meshlet copy jobs
			// made again for its new samples (each meshlet dispatch resets their header)
			if ( depth.Width != 0 && (state.Width != depth.Width || state.Height != depth.Height || state.Samples != depth.Samples) )
			{
				FreeIdsTargets( state );
				var jobCapacity = MeshletJobsFor( depth.Width, depth.Height, depth.Samples );
				if ( state.MeshletJobs.IsValid && jobCapacity != state.JobCapacity )
				{
					var next = MeshletJobsBuffer( jobCapacity );
					if ( visibilityBuffers.Remove( state.MeshletJobs ) ) Gpu.Destroy( state.MeshletJobs );
					state.MeshletJobs = next;
					visibilityBuffers.Add( state.MeshletJobs );
					state.JobCapacity = jobCapacity;
				}

				(state.Width, state.Height, state.Samples) = (depth.Width, depth.Height, depth.Samples);
			}

			state.UsedFrame = GpuDrivenFrame;
			state.Ready = true;
			return state;
		}
	}

	/// <summary>
	/// On a worker, a view's visibility resources made the first time (<see cref="MakeVisibilityAhead"/>), then handed to its
	/// state under the lock, ready for its next frame.
	/// </summary>
	void MakeVisibility( object view, TextureInfo depth )
	{
		var admitted = false;
		var published = false;
		BufferHandle mask = default, stamps = default, buffer = default, dirty = default, demand = default;
		try
		{
			if ( !(admitted = StartWorkItem( "visibility" )) ) return;
			using var zone = Zones.VisibilityMake.Start();
			var compacted = CompactedIndicesFor( depth );
			var dirtyWords = DirtyWordsFor( depth );
			var (capacity, words) = (DemandStart( compacted, 0, InitialCompactedIndices ), DemandStart( dirtyWords, 0, InitialDirtyWords ));
			long maskBits;
			(mask, maskBits) = VisibilityMask();
			stamps = VisibilityStamps();
			buffer = VisibilityCompacted( capacity );
			dirty = VisibilityDirty( words );
			demand = VisibilityDemand();

			VisibilityView state;
			lock ( visibilityViews )
			{
				state = visibilityViews.GetValue( view, newVisibilityView ??= NewVisibilityView );
				if ( state.Ready || state.Mask.IsValid ) return; // Made meanwhile where it was asked

				(state.Mask, state.MaskBits, state.Stamps) = (mask, maskBits, stamps);
				state.MaskCleared = false;
				visibilityBuffers.Add( mask );
				// Made before this frame's room grew: as big as it now, before the frame records with it
				// (where that fails, the next frame's start tries again)
				if ( maskBits < (gpuDrivenTables?.MaskBits ?? maskBits) && !GrowMask( state ) ) Volatile.Write( ref masksGrownTo, 0 );
				visibilityBuffers.Add( stamps );
				state.Compacted = buffer;
				visibilityBuffers.Add( buffer );
				(state.CompactedCapacity, state.CompactedMost, state.CompactedCursorSet) = (capacity, compacted, false);
				(state.Dirty, state.DirtyCapacity, state.DirtyMost, state.DirtyHeaderSet) = (dirty, words, dirtyWords, false);
				visibilityBuffers.Add( dirty );
				state.Demand = demand;
				visibilityBuffers.Add( demand );
				Array.Clear( state.DemandFrame );
				(state.Width, state.Height, state.Samples) = (depth.Width, depth.Height, depth.Samples);
				state.UsedFrame = GpuDrivenFrame;
				published = true;
				state.Ready = true;
			}

			// Its meshlet prepass's buffers too, which its first prepass call with meshlets would make
			if ( meshletStore is not null ) PrepassCompactedFor( state );
		}
		catch ( GpuException )
		{
			// Out of memory: asked again where it's drawn, which reports it
		}
		finally
		{
			if ( !published ) DestroyIncompleteVisibility( [mask, stamps, buffer, dirty, demand] );
			lock ( visibilityViews ) visibilityMaking.Remove( view );
			EndWorkItem( admitted );
		}
	}

	// The triangle mask, as big as the tables' room this frame (GrowVisibilityMasks): copied out only for the debug figure
	(BufferHandle Mask, long Bits) VisibilityMask()
	{
		var bits = gpuDrivenTables?.MaskBits ?? GpuDrivenTables.MaxVisibilityBits;
		return (Gpu.CreateBuffer( new BufferInfo { Size = bits / 8, Usage = BufferUsage.Storage | BufferUsage.CopyDestination | (Figure is not null ? BufferUsage.CopySource : 0), Name = "Borealis visibility mask" } ), bits);
	}

	// The mask bits views' masks were last grown to (GrowVisibilityMasks)
	long masksGrownTo;

	/// <summary>Views' masks made again bigger as owners' room grew, for reports and the tests.</summary>
	public int VisibilityMasksGrown { get; private set; }

	/// <summary>
	/// Diagnostics: a view's visibility buffers (<see cref="VisibilityMemory"/>): which view (its camera's name where it has
	/// one, the order its state was made in, and its target's size), all its buffers' bytes, and of those its meshlet stamps', copy jobs' and compacted indices'
	/// (forward's and the prepass's).
	/// </summary>
	internal readonly record struct VisibilityMemoryRow( string Name, int Order, int Width, int Height, int Samples, long Bytes, long Stamps, long Jobs, long Compacted, int JobCapacity, long JobsAsked );

	/// <summary>
	/// Diagnostics: every view that holds visibility buffers now, largest first; a view whose buffers were let go while idle
	/// (<see cref="VisibilityViewsIdled"/>) holds none and isn't listed. With <paramref name="readJobs"/> (the device idle, as
	/// after a frame and <c>WaitIdle</c>), each view's copy jobs its last meshlet pass asked for, read back from their header's
	/// first word (more than <see cref="VisibilityView.JobCapacity"/>: fragments past it drew whole); else -1.
	/// </summary>
	internal List<VisibilityMemoryRow> VisibilityMemory( bool readJobs = false )
	{
		var rows = new List<VisibilityMemoryRow>();
		var jobs = new List<BufferHandle>();
		Span<BufferHandle> buffers = stackalloc BufferHandle[VisibilityView.BufferCount];
		lock ( visibilityViews )
		{
			foreach ( var (view, state) in visibilityViews )
			{
				var count = state.Buffers( buffers );
				var bytes = 0L;
				foreach ( var buffer in buffers[..count] ) bytes += SizeOrZero( buffer );
				if ( bytes == 0 ) continue;
				var compacted = SizeOrZero( state.Compacted ) + SizeOrZero( state.PrepassCompacted ) + SizeOrZero( state.PrepassCompacted16 );
				rows.Add( new VisibilityMemoryRow( (view as ViewPass)?.View?.Name, state.Order, state.Width, state.Height, state.Samples, bytes, SizeOrZero( state.MeshletStamps ), SizeOrZero( state.MeshletJobs ), compacted, state.JobCapacity, -1 ) );
				jobs.Add( state.MeshletJobs );
			}
		}

		if ( readJobs && jobs.Exists( j => j.IsValid ) )
		{
			var readback = Gpu.CreateBuffer( new BufferInfo { Size = jobs.Count * 4, Usage = BufferUsage.CopyDestination, Memory = MemoryLocation.Readback, Name = "Borealis meshlet jobs asked readback" } );
			var list = Gpu.BeginCommandList( QueueType.Graphics, "Meshlet jobs asked" );
			for ( int i = 0; i < jobs.Count; i++ )
			{
				if ( jobs[i].IsValid ) list.CopyBuffer( jobs[i], 0, readback, i * 4, 4 );
			}

			Gpu.Submit( list );
			Gpu.WaitIdle();
			var asked = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( Gpu.Map( readback )[..(jobs.Count * 4)] );
			for ( int i = 0; i < rows.Count; i++ )
			{
				if ( jobs[i].IsValid ) rows[i] = rows[i] with { JobsAsked = asked[i] };
			}

			Gpu.Destroy( readback );
		}

		rows.Sort( static ( a, b ) => b.Bytes != a.Bytes ? b.Bytes.CompareTo( a.Bytes ) : a.Order.CompareTo( b.Order ) );
		return rows;

		long SizeOrZero( BufferHandle buffer ) => buffer.IsValid ? Gpu.SizeOf( buffer ) : 0;
	}

	// The order views' visibility states are made in, for VisibilityMemory's rows
	int visibilityOrder;

	/// <summary>
	/// At a frame's start, before it records: when the tables' owners' room grew (<see cref="GpuDrivenTables.MaskBits"/>), every
	/// view's mask smaller than it is made again at its size; the old one goes once the GPU is done with it. The next clear is
	/// whole (the dirty list names the old mask's words). Views whose growth failed are tried again next frame; nothing to do
	/// on other frames.
	/// </summary>
	void GrowVisibilityMasks()
	{
		if ( gpuDrivenTables is not { } tables ) return;
		var bits = tables.MaskBits;
		if ( bits <= masksGrownTo ) return;

		var grown = true;
		lock ( visibilityViews )
		{
			foreach ( var weak in visibilityStates )
			{
				if ( !weak.TryGetTarget( out var state ) || !state.Mask.IsValid || state.MaskBits >= bits ) continue;
				grown &= GrowMask( state );
			}
		}

		if ( grown ) masksGrownTo = bits;
	}

	// Under the visibility lock: a view's mask made again at the tables' size, its old one freed once the GPU is done with it.
	// False when it couldn't be made: an undersized view draws whole until growth succeeds, and its clears stay in range.
	bool GrowMask( VisibilityView state )
	{
		try
		{
			var (mask, bits) = VisibilityMask();
			if ( visibilityBuffers.Remove( state.Mask ) ) Gpu.Destroy( state.Mask );
			(state.Mask, state.MaskBits) = (mask, bits);
			state.MaskCleared = false;
			visibilityBuffers.Add( mask );
			(state.DirtyFrame, state.DirtyKept) = (0, false);
			VisibilityMasksGrown++;
			return true;
		}
		catch ( GpuException )
		{
			return false;
		}
	}

	/// <summary>
	/// A clear of <paramref name="size"/> bytes at <paramref name="offset"/> of a view's mask, cut to the mask's
	/// <paramref name="maskBits"/> in whole words: no bytes where it starts past the end.
	/// </summary>
	internal static (long Offset, long Size) MaskRange( long maskBits, long offset, long size )
	{
		var room = (maskBits / 8 - offset) & ~3L;
		return (offset, Math.Max( 0, Math.Min( size, room ) ));
	}

	/// <summary>Indices a view's prepass compacted buffers are made with, and the most they grow to.</summary>
	int PrepassStart( bool small ) => SizeByDemand ? Math.Min( InitialPrepassIndices, PrepassMost( small ) ) : PrepassMost( small );

	/// <summary>
	/// What a buffer sized by demand is made with: <paramref name="most"/> without <see cref="SizeByDemand"/>, else what it
	/// held before (a view's target that grew) or <paramref name="start"/>, no more than <paramref name="most"/>.
	/// </summary>
	int DemandStart( int most, int before, int start ) => SizeByDemand ? Math.Min( most, Math.Max( before, start ) ) : most;

	/// <summary>A capacity doubled until <paramref name="asked"/> is at most three quarters of it, up to <paramref name="most"/>.</summary>
	static int Grown( long capacity, long asked, long most )
	{
		while ( capacity * 3 < asked * 4 && capacity < most ) capacity *= 2;
		return (int)Math.Min( capacity, most );
	}

	// Asked for more than three quarters of a capacity that can grow
	static bool Outgrown( long asked, long capacity, long most ) => asked * 4 > capacity * 3 && capacity < most;

	BufferHandle VisibilityDemand() => Gpu.CreateBuffer( new BufferInfo { Size = DemandFrames * (long)DemandBytes, Usage = BufferUsage.CopyDestination, Memory = MemoryLocation.Readback, Name = "Borealis visibility demand readback" } );

	static int PrepassMost( bool small ) => small ? SmallPrepassIndices : PrepassCompactedIndices;

	/// <summary>
	/// At a frame's start: what each view asked of its buffers in each frame the GPU has finished since (<see cref="VisibilityView.Demand"/>,
	/// <see cref="Device.IsFrameComplete"/>; oldest first, a slot used again before its frame finished isn't read), and those it asked for more than three quarters of made again, doubled until it asks for at most that, up to their
	/// most: its prepass compacted buffers, forward's compacted buffer and its mask's dirty list. Meanwhile fragments
	/// without room drew whole and a dirty list past its end had the next clear zero the whole mask, as they always did
	/// past the end. The old buffers go once the GPU is done with them.
	/// </summary>
	void GrowByDemand()
	{
		if ( !SizeByDemand ) return;
		lock ( visibilityViews )
		{
			for ( var frame = GpuDrivenFrame - Math.Min( GpuDrivenFrame, DemandFrames ); frame < GpuDrivenFrame; frame++ )
			{
				foreach ( var weak in visibilityStates )
				{
					if ( weak.TryGetTarget( out var state ) ) DemandOf( state, frame );
				}
			}
		}
	}

	// Under the visibility lock: what a view asked of its buffers in a frame, if it was copied and the GPU has finished it
	void DemandOf( VisibilityView state, uint frame )
	{
		var at = (int)(frame % DemandFrames);
		if ( frame == 0 || !state.Demand.IsValid || state.DemandFrame[at] != frame || !DeviceFrameDone( state.DemandDeviceFrame[at] ) ) return;
		state.DemandFrame[at] = 0;
		var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( Gpu.Map( state.Demand ).Slice( at * DemandBytes, DemandBytes ) );
		var kinds = state.DemandKinds[at];

		var asked = (long)Math.Max( words[0], words[1] ) - VisibilityView.CompactedCursorIndices;
		var most = PrepassMost( state.PrepassSmall );
		if ( (kinds & DemandPrepass) != 0 && state.PrepassCompacted.IsValid && Outgrown( asked, state.PrepassCapacity, most ) )
			RemakePrepass( state, Grown( state.PrepassCapacity, asked, most ) );

		asked = (long)words[2] - VisibilityView.CompactedCursorIndices;
		if ( (kinds & DemandCompacted) != 0 && state.Compacted.IsValid && Outgrown( asked, state.CompactedCapacity, state.CompactedMost ) )
			RemakeCompacted( state, Grown( state.CompactedCapacity, asked, state.CompactedMost ) );

		asked = words[3];
		if ( (kinds & DemandDirty) != 0 && state.Dirty.IsValid && Outgrown( asked, state.DirtyCapacity, state.DirtyMost ) )
			RemakeDirty( state, Grown( state.DirtyCapacity, asked, state.DirtyMost ) );

		// Asked nothing: no mask words its marks set, no triangles compacted or kept by its prepass
		const byte counted = DemandCompacted | DemandDirty;
		var nothing = (kinds & counted) == counted && words[3] == 0 && words[2] <= VisibilityView.CompactedCursorIndices
			&& ((kinds & DemandPrepass) == 0 || Math.Max( words[0], words[1] ) <= VisibilityView.CompactedCursorIndices);
		if ( !nothing ) state.EmptySince = 0;
		else if ( state.EmptySince == 0 ) state.EmptySince = frame;
		else if ( frame - state.EmptySince >= EmptyVisibilityFrames )
		{
			FreeVisibility( state );
			state.PlainSince = GpuDrivenFrame;
			VisibilityViewsEmptied++;
		}
	}

	// Under the visibility lock: a view's forward compacted buffer made again with room for capacity indices
	void RemakeCompacted( VisibilityView state, int capacity )
	{
		BufferHandle buffer;
		try
		{
			buffer = VisibilityCompacted( capacity );
		}
		catch ( GpuException )
		{
			return;
		}

		if ( visibilityBuffers.Remove( state.Compacted ) ) Gpu.Destroy( state.Compacted );
		visibilityBuffers.Add( buffer );
		(state.Compacted, state.CompactedCapacity, state.CompactedCursorSet) = (buffer, capacity, false);
		CompactedBuffersGrown++;
	}

	// Under the visibility lock: a view's dirty list made again with room for words; it holds none of the mask's set words, so the next clear is whole
	void RemakeDirty( VisibilityView state, int words )
	{
		BufferHandle buffer;
		try
		{
			buffer = VisibilityDirty( words );
		}
		catch ( GpuException )
		{
			return;
		}

		if ( visibilityBuffers.Remove( state.Dirty ) ) Gpu.Destroy( state.Dirty );
		visibilityBuffers.Add( buffer );
		(state.Dirty, state.DirtyCapacity, state.DirtyFrame, state.DirtyKept, state.DirtyHeaderSet) = (buffer, words, 0, false, false);
		DirtyListsGrown++;
	}

	// Under the visibility lock: a view's prepass compacted buffers made again with room for capacity indices
	void RemakePrepass( VisibilityView state, int capacity )
	{
		BufferHandle compacted = default, compacted16 = default;
		try
		{
			compacted16 = Gpu.CreateBuffer( new BufferInfo { Size = capacity * 2L, Usage = BufferUsage.Index | BufferUsage.Storage | BufferUsage.CopyDestination, Name = "Borealis prepass meshlet triangles 16" } );
			compacted = Gpu.CreateBuffer( new BufferInfo { Size = capacity * 4L, Usage = BufferUsage.Index | BufferUsage.Storage | BufferUsage.CopyDestination, Name = "Borealis prepass meshlet triangles" } );
		}
		catch ( GpuException )
		{
			// Out of memory: the view keeps its buffers, and fragments past them draw whole
			if ( compacted16.IsValid ) Gpu.Destroy( compacted16 );
			return;
		}

		if ( visibilityBuffers.Remove( state.PrepassCompacted ) ) Gpu.Destroy( state.PrepassCompacted );
		if ( visibilityBuffers.Remove( state.PrepassCompacted16 ) ) Gpu.Destroy( state.PrepassCompacted16 );
		visibilityBuffers.Add( compacted );
		visibilityBuffers.Add( compacted16 );

		// Before this frame's calls: its clear (BeginGpuDrivenView) sets their cursors, and its copy of them waits a frame
		(state.PrepassCompacted, state.PrepassCompacted16, state.PrepassCapacity, state.PrepassCursorsSet) = (compacted, compacted16, capacity, false);
		PrepassBuffersGrown++;
	}

	BufferHandle VisibilityStamps() => Gpu.CreateBuffer( new BufferInfo { Size = BackendContext.PrepassStampOffset + 4L, Usage = BufferUsage.Storage | BufferUsage.CopyDestination, Name = "Borealis visibility stamps" } );

	BufferHandle VisibilityIdsCalls() => Gpu.CreateBuffer( new BufferInfo { Size = VisibilityView.MaxIdsCalls * VisibilityView.IdsCallBytes, Usage = BufferUsage.Storage | BufferUsage.CopyDestination, Name = "Borealis visibility ids calls" } );

	// With the compaction's list of large fragments past the indices (BackendContext.CompactLargeBytes), its parts' dispatch arguments first
	BufferHandle VisibilityCompacted( int indices ) => Gpu.CreateBuffer( new BufferInfo { Size = indices * 4L, Usage = BufferUsage.Index | BufferUsage.Storage | BufferUsage.CopyDestination, Name = "Borealis visibility triangles" } );

	// The mask's dirty words (VisibilityView.Dirty): the clear's dispatch arguments and count, then the words
	BufferHandle VisibilityDirty( int words ) => Gpu.CreateBuffer( new BufferInfo { Size = 16 + words * 4L, Usage = BufferUsage.Storage | BufferUsage.Indirect | BufferUsage.CopyDestination, Name = "Borealis visibility mask dirty words" } );

	/// <summary>
	/// Words a view's dirty list holds (<see cref="VisibilityView.Dirty"/>): one per sample of its depth target, which marks
	/// a bit each at most per call; past it the next clear zeroes the whole mask.
	/// </summary>
	internal static int DirtyWordsFor( in TextureInfo depth )
	{
		var samples = depth.Width == 0 ? 1L << 22 : (long)depth.Width * depth.Height * Math.Max( depth.Samples, 1 );
		return (int)Math.Clamp( samples, 1 << 16, 1 << 23 );
	}

	// Views whose ids targets are being made on a worker
	readonly HashSet<VisibilityView> idsMaking = new( ReferenceEqualityComparer.Instance );

	/// <summary>
	/// Whether a prepass call may draw ids into a view: its ids target and scratch target (<see cref="VisibilityView.Ids"/>)
	/// are there. Otherwise the call notes that ids are wanted, and they're made before the view's next frame
	/// (<see cref="PrepareIdsTargets"/>), so a view whose prepass never asks holds none.
	/// </summary>
	internal bool IdsTargetsFor( VisibilityView state )
	{
		state.IdsRequestFrame = GpuDrivenFrame;
		if ( state.IdsReady ) return true;

		state.IdsWanted = true;
		return false;
	}

	/// <summary>
	/// Before a frame's calls of the view (<c>BackendContext.BeginGpuDrivenView</c>, ahead of its clear): the ids targets a
	/// call asked for, made at the view's size, so every call of the frame decides the same. While loading asynchronously
	/// (<see cref="MakeVisibilityAhead"/>) they're made on a worker and put in place at the first frame after, the prepass
	/// drawing without ids until then, as on the view's first frame. Freed once no prepass has drawn ids for
	/// <see cref="IdleVisibilityFrames"/>.
	/// </summary>
	internal void PrepareIdsTargets( VisibilityView state )
	{
		// Made for the other ids format (a tools view of the ids started or stopped): made again in this frame's format
		if ( state.IdsReady && state.Ids.IsValid && Gpu.InfoOf( state.Ids ).Format != state.IdsFormat )
		{
			lock ( visibilityViews )
			{
				FreeIdsTargets( state );
				state.IdsWanted = true;
			}
		}

		if ( state.IdsReady || !state.IdsWanted && !state.PendingIds.IsValid || !state.Ready || state.Width == 0 ) return;
		lock ( visibilityViews )
		{
			if ( state.PendingIds.IsValid )
			{
				var (ids, scratch) = (state.PendingIds, state.PendingScratch);
				state.PendingIds = state.PendingScratch = default;
				if ( Gpu.InfoOf( ids ) is var info && (info.Width, info.Height, info.Samples) == (state.Width, state.Height, state.Samples) && info.Format == state.IdsFormat )
				{
					(state.Ids, state.Scratch) = (ids, scratch);
					(state.IdsWanted, state.IdsReady) = (false, true);
					return;
				}

				// Made for the size the view had
				foreach ( var texture in (TextureHandle[])[ids, scratch] )
				{
					if ( visibilityTextures.Remove( texture ) ) Gpu.Destroy( texture );
				}
			}

			if ( MakeVisibilityAhead && AsyncModels )
			{
				if ( idsMaking.Add( state ) )
				{
					QueueWorkItem();
					System.Threading.ThreadPool.UnsafeQueueUserWorkItem( static s => s.Device.MakeIdsTargets( s.State, ahead: true ), (Device: this, State: state), preferLocal: false );
				}

				return;
			}
		}

		MakeIdsTargets( state, ahead: false );
	}

	// A view's ids targets, made without the lock and kept unless the view changed meanwhile: in place now, or made ahead on
	// a worker for the next frame to put in place
	void MakeIdsTargets( VisibilityView state, bool ahead )
	{
		var admitted = false;
		try
		{
			if ( ahead && !(admitted = StartWorkItem( "ids" )) ) return;
			using var zone = Zones.VisibilityMake.Start();
			int width, height, samples;
			Format format;
			lock ( visibilityViews )
			{
				if ( state.IdsReady || state.PendingIds.IsValid || !state.Ready ) return;
				(width, height, samples, format) = (state.Width, state.Height, state.Samples, state.IdsFormat);
			}

			var (scratch, ids) = VisibilityTargets( width, height, samples, format );
			lock ( visibilityViews )
			{
				if ( state.IdsReady || state.PendingIds.IsValid || !state.Ready || (state.Width, state.Height, state.Samples) != (width, height, samples) )
				{
					Gpu.Destroy( scratch );
					Gpu.Destroy( ids );
					return;
				}

				visibilityTextures.Add( scratch );
				visibilityTextures.Add( ids );
				if ( ahead ) (state.PendingIds, state.PendingScratch) = (ids, scratch);
				else
				{
					(state.Ids, state.Scratch) = (ids, scratch);
					(state.IdsWanted, state.IdsReady) = (false, true);
				}
			}
		}
		catch ( GpuException ) when ( ahead )
		{
			// Out of memory: asked again the next frame, made where it's asked from then on, which reports it
		}
		finally
		{
			if ( ahead )
			{
				lock ( visibilityViews ) idsMaking.Remove( state );
				EndWorkItem( admitted );
			}
		}
	}

	// A view's ids targets, destroyed once the GPU is done with them. Under the visibility lock
	void FreeIdsTargets( VisibilityView state )
	{
		state.IdsReady = false;
		Span<TextureHandle> textures = stackalloc TextureHandle[VisibilityView.TextureCount];
		foreach ( var texture in textures[..state.Textures( textures )] )
		{
			if ( texture.IsValid && visibilityTextures.Remove( texture ) ) Gpu.Destroy( texture );
		}

		state.Ids = state.Scratch = state.PendingIds = state.PendingScratch = state.OwnerDepth = default;
		(state.OwnerWidth, state.OwnerHeight, state.OwnerFrame) = (0, 0, 0);
	}

	/// <summary>
	/// Before a frame's calls of the view, with its ids targets (<see cref="PrepareIdsTargets"/>): its
	/// <see cref="VisibilityView.OwnerDepth"/> made at the view's size while it resolves object motion, and freed once it
	/// doesn't. Whether this frame's calls write it (<see cref="VisibilityView.OwnerFrame"/>).
	/// </summary>
	internal void PrepareOwnerDepth( VisibilityView state )
	{
		// The view's call table, which its resolve finds each id's call in, made once the view first resolves its ids
		if ( state.Resolves && !state.IdsCalls.IsValid && state.Ready )
		{
			lock ( visibilityViews )
			{
				if ( !state.IdsCalls.IsValid )
				{
					state.IdsCalls = VisibilityIdsCalls();
					visibilityBuffers.Add( state.IdsCalls );
				}
			}
		}

		var wanted = state.MotionFrame != 0 && GpuDrivenFrame - state.MotionFrame <= IdsHoldFrames && state.Ready && state.IdsReady && state.Width > 0 && state.Height > 0;
		if ( wanted != state.OwnerDepth.IsValid || wanted && (state.OwnerWidth, state.OwnerHeight) != (state.Width, state.Height) )
		{
			lock ( visibilityViews )
			{
				if ( state.OwnerDepth.IsValid && visibilityTextures.Remove( state.OwnerDepth ) ) Gpu.Destroy( state.OwnerDepth );
				(state.OwnerDepth, state.OwnerWidth, state.OwnerHeight) = (default, 0, 0);
				if ( wanted )
				{
					state.OwnerDepth = Gpu.CreateTexture( new TextureInfo { Width = state.Width, Height = state.Height, Depth = 1, Layers = 1, Mips = 1, Samples = 1, Dimension = TextureDimension.Texture2D, Format = Format.R32Float, Usage = TextureUsage.Storage | TextureUsage.CopyDestination, Name = "Borealis visibility owner depth" } );
					visibilityTextures.Add( state.OwnerDepth );
					(state.OwnerWidth, state.OwnerHeight) = (state.Width, state.Height);
				}
			}
		}

		state.OwnerFrame = state.Motion && state.OwnerDepth.IsValid ? GpuDrivenFrame : 0;
	}

	/// <summary>
	/// For <c>GraphMeasure</c>: each view's visibility set, its size, whether its ids targets are there and how many frames ago
	/// it was last cleared, drew ids and compacted, a line each.
	/// </summary>
	internal string VisibilityViewsReport()
	{
		var text = new System.Text.StringBuilder( "width\theight\tsamples\tready\tids\tcleared_ago\tids_ago\tlists_ago\tcompacted_bytes\tids_format\twhole\tids_bytes\n" );
		lock ( visibilityViews )
		{
			foreach ( var (_, s) in visibilityViews )
			{
				uint Ago( uint frame ) => frame == 0 ? uint.MaxValue : GpuDrivenFrame - frame;
				// The ids, scratch and owner depth targets' texels
				var format = s.Ids.IsValid ? Gpu.InfoOf( s.Ids ).Format : Format.Unknown;
				var texels = (long)s.Width * s.Height;
				var idsBytes = s.Ids.IsValid ? texels * s.Samples * ((format == Format.RG32Uint ? 8 : 4) + 1) : 0;
				if ( s.OwnerDepth.IsValid ) idsBytes += texels * 4;
				text.Append( System.Globalization.CultureInfo.InvariantCulture, $"{s.Width}\t{s.Height}\t{s.Samples}\t{s.Ready}\t{s.IdsReady}\t{Ago( s.ClearedFrame )}\t{Ago( s.IdsFrame )}\t{Ago( s.ListsFrame )}\t{(s.Compacted.IsValid ? Gpu.SizeOf( s.Compacted ) : 0)}\t{format}\t{s.Whole}\t{idsBytes}\n" );
			}
		}

		return text.ToString();
	}

	/// <summary>Views' ids targets freed after their prepasses stopped drawing ids, for soaks and tests.</summary>
	public int VisibilityIdsIdled { get; private set; }

	// Target 0 of the id prepass (the authored output, which only its alpha to coverage is wanted from) and the ids
	(TextureHandle Scratch, TextureHandle Ids) VisibilityTargets( int width, int height, int samples, Format format )
	{
		var scratch = Gpu.CreateTexture( new TextureInfo { Width = width, Height = height, Depth = 1, Layers = 1, Mips = 1, Samples = samples, Dimension = TextureDimension.Texture2D, Format = Format.R8Unorm, Usage = TextureUsage.ColorTarget, Name = "Borealis visibility scratch" } );
		try
		{
			var ids = Gpu.CreateTexture( new TextureInfo
			{
				Width = width,
				Height = height,
				Depth = 1,
				Layers = 1,
				Mips = 1,
				Samples = samples,
				Dimension = TextureDimension.Texture2D,
				Format = format,
				Usage = TextureUsage.ColorTarget | TextureUsage.Sampled | TextureUsage.CopyDestination | (Figure is not null ? TextureUsage.CopySource : 0),
				Name = "Borealis visibility ids",
			} );
			return (scratch, ids);
		}
		catch
		{
			Gpu.Destroy( scratch );
			throw;
		}
	}

	/// <summary>
	/// Whether frames may put their compute layers (the depth chain, contact shadows, ambient occlusion) on the device's async
	/// compute queue beside graphics work (on by default): <see cref="SupportsAsyncCompute"/> where the device has one.
	/// </summary>
	public bool AsyncCompute { get; set; } = true;

	/// <summary>
	/// A compute-only queue family on the device, and <see cref="AsyncCompute"/> on. Its contexts record on that queue; the
	/// semaphores between the two queues are timeline points (<see cref="Signalled"/>, <see cref="PointOf"/>).
	/// </summary>
	public override bool SupportsAsyncCompute => AsyncCompute && Gpu.Capabilities.AsyncCompute;

	internal override int FrameSlots => Math.Max( 3, Gpu.FramesInFlight );

	internal override bool SupportsShadowCubeFaceCopies => true;

	/// <inheritdoc/>
	public override bool SupportsDrawIndirectCount => Gpu.Capabilities.DrawIndirectCount && !Gpu.Capabilities.CountedDrawsUnrolled;

	//
	// The vertex cache: skinned vertices compute skinning writes for the frame (CachedAnimatedVertex_t, 24 bytes each), which
	// vertex shaders read through the bindless table's vertex cache binding. One region per frame in flight, so a frame
	// writes while the one before is still read.
	//

	/// <summary>Bytes a cached vertex takes (<c>CachedAnimatedVertex_t</c>).</summary>
	internal const int VertexCacheStride = 24;

	readonly Lock vertexCacheLock = new();
	BufferHandle vertexCacheBuffer;
	int vertexCacheCapacity;
	ulong vertexCacheFrame = ulong.MaxValue;

	// This frame's vertices so far (its high-water mark at its end), how many went in the next slot's region, and whether
	// any did (the next frame waits for this one then)
	int vertexCacheTotal, vertexCacheOverflow;

	bool vertexCacheOverflowed;

	/// <summary>Vertex cache growths so far, and allocations past a frame's own region, for tests.</summary>
	internal int VertexCacheGrowths, VertexCacheOverflows;

	/// <summary>Times the vertex cache was made smaller again, for tests.</summary>
	internal int VertexCacheShrinks;

	/// <summary>
	/// Frames and seconds frames have to need under a quarter of the vertex cache before it's made smaller to fit them: grown
	/// for a map's skinned crowd, it kept that size at the menu after (12 MiB against 3).
	/// </summary>
	internal ulong VertexCacheShrinkFrames { get; set; } = 600;

	/// <inheritdoc cref="VertexCacheShrinkFrames"/>
	internal double VertexCacheShrinkSeconds { get; set; } = 10;

	// Since when (frame, Stopwatch ticks) frames have needed under a quarter of the cache; 0 ticks while they haven't
	ulong vertexCacheLowFrame;
	long vertexCacheLowTicks;

	/// <summary>The vertex cache, or an invalid handle before anything was skinned.</summary>
	internal BufferHandle VertexCacheBuffer => vertexCacheBuffer;

	/// <summary>
	/// Room for <paramref name="vertices"/> skinned vertices in this frame's region of the vertex cache; the first one's
	/// index, or -1 when the frame has none left. The cache only grows as a frame starts (its first allocation), to the last
	/// frame's high-water mark, once the frames before are done: switched mid-frame, work this frame recorded earlier would
	/// read a buffer its skinning didn't write (it binds the cache by handle, draws read it through the bindless table). A
	/// frame needing more than its region takes the next slot's, once the frames before are done, and the next frame waits
	/// for this one; past that it gets none, and the next frame grows to fit what it asked for.
	/// </summary>
	public override int AllocateVertexCache( int vertices )
	{
		lock ( vertexCacheLock )
		{
			if ( Gpu.FrameNumber != vertexCacheFrame )
			{
				vertexCacheFrame = Gpu.FrameNumber;
				var needed = Math.Max( vertexCacheTotal, vertices );
				var shrink = ShrinkVertexCache( needed );
				if ( vertexCacheOverflowed || needed > vertexCacheCapacity || shrink ) Gpu.WaitForEarlierFrames();
				if ( needed > vertexCacheCapacity ) GrowVertexCache( needed + needed / 4 );
				else if ( shrink ) MakeVertexCache( CacheCapacityFor( needed + needed / 4 ) );
				vertexCacheOverflowed = false;
				vertexCache = vertexCacheOverflow = vertexCacheTotal = 0;
			}

			vertexCacheTotal += vertices;
			if ( vertexCache + vertices <= vertexCacheCapacity )
			{
				var first = Gpu.FrameSlot * vertexCacheCapacity + vertexCache;
				vertexCache += vertices;
				return first;
			}

			// Past this frame's region: the next slot's, free once the frames before are done (the next frame waits for this
			// one before writing it)
			if ( !vertexCacheOverflowed )
			{
				Gpu.WaitForEarlierFrames();
				vertexCacheOverflowed = true;
			}

			VertexCacheOverflows++;
			if ( vertexCacheOverflow + vertices <= vertexCacheCapacity && Gpu.FramesInFlight > 1 )
			{
				var first = (Gpu.FrameSlot + 1) % Gpu.FramesInFlight * vertexCacheCapacity + vertexCacheOverflow;
				vertexCacheOverflow += vertices;
				return first;
			}

			// More than two regions in one frame (a first frame of many skinned meshes): never grown now, the next frame
			// grows to the frame's total
			return -1;
		}
	}

	void GrowVertexCache( int needed )
	{
		var capacity = Math.Max( 1 << 16, vertexCacheCapacity );
		while ( capacity < needed ) capacity *= 2;
		MakeVertexCache( capacity );
		VertexCacheGrowths++;
	}

	/// <summary>The smallest capacity the cache takes that holds <paramref name="needed"/>: a power of two, 65536 at least.</summary>
	static int CacheCapacityFor( int needed ) => (int)Math.Max( 1u << 16, System.Numerics.BitOperations.RoundUpToPowerOf2( (uint)Math.Max( needed, 1 ) ) );

	/// <summary>
	/// At a frame's start: whether the frames have needed under a quarter of the cache for <see cref="VertexCacheShrinkFrames"/>
	/// frames and <see cref="VertexCacheShrinkSeconds"/>, so it's made smaller (once the frames before are done, as it grows).
	/// Under the lock.
	/// </summary>
	bool ShrinkVertexCache( int needed )
	{
		if ( !vertexCacheBuffer.IsValid || CacheCapacityFor( needed + needed / 4 ) >= vertexCacheCapacity || (long)needed * 4 > vertexCacheCapacity )
		{
			vertexCacheLowTicks = 0;
			return false;
		}

		if ( vertexCacheLowTicks == 0 )
		{
			vertexCacheLowFrame = Gpu.FrameNumber;
			vertexCacheLowTicks = System.Diagnostics.Stopwatch.GetTimestamp();
			return false;
		}

		if ( Gpu.FrameNumber - vertexCacheLowFrame < VertexCacheShrinkFrames || System.Diagnostics.Stopwatch.GetElapsedTime( vertexCacheLowTicks ).TotalSeconds < VertexCacheShrinkSeconds ) return false;
		vertexCacheLowTicks = 0;
		VertexCacheShrinks++;
		return true;
	}

	void MakeVertexCache( int capacity )
	{
		var buffer = Gpu.CreateBuffer( new BufferInfo { Size = (long)capacity * VertexCacheStride * Gpu.FramesInFlight, Usage = BufferUsage.Storage, Name = "Borealis vertex cache" } );

		Gpu.SetBindlessBuffer( ShaderAbi.BindlessVertexCache, buffer );
		if ( vertexCacheBuffer.IsValid ) Gpu.Destroy( vertexCacheBuffer );
		vertexCacheBuffer = buffer;
		vertexCacheCapacity = capacity;
	}

	/// <summary>Vertices <see cref="VertexIds"/> numbers (native's <c>VERTEX_ID_BUFFER_MAX_VERTICES</c>).</summary>
	internal const int MaxVertexIds = 131072;

	BufferHandle vertexIds;

	internal bool VertexIdsCreated => vertexIds.IsValid;

	/// <summary>
	/// 0, 1, 2 ... as floats, one per vertex (native's <c>SCENESYSTEMVB_INSTANCE_VERTEX_ID</c>): bound at an offset, it gives
	/// a vertex-cache draw's vertices their place in the cache.
	/// </summary>
	internal BufferHandle VertexIds
	{
		get
		{
			lock ( vertexCacheLock )
			{
				if ( vertexIds.IsValid ) return vertexIds;
				var ids = new float[MaxVertexIds];
				for ( int i = 0; i < ids.Length; i++ ) ids[i] = i;
				var buffer = Gpu.CreateBuffer( new BufferInfo { Size = ids.Length * sizeof( float ), Usage = BufferUsage.Vertex, Name = "Borealis vertex ids" } );
				Gpu.WriteBuffer( buffer, System.Runtime.InteropServices.MemoryMarshal.AsBytes( ids.AsSpan() ) );
				return vertexIds = buffer;
			}
		}
	}

	/// <summary>The frame's composite morph atlas, which <see cref="BackendMorphs"/> queue meshes in.</summary>
	internal MorphAtlas Morphs => morphs ??= new MorphAtlas( this );

	/// <summary>For <c>GraphMeasure</c>: the morph atlas's height (0 while there's none) and the frames since anything morphed, a line.</summary>
	internal string MorphReport() => morphs is { } m ? $"morph atlas\t{m.MadeHeight}\tidle\t{m.IdleFor}\tresized\t{m.Resized}\tlongest_ms\t{m.LongestResize:0.000}\tfreed\t{m.Freed}\n" : "morph atlas\tnone\n";

	MorphAtlas morphs;

	/// <inheritdoc/>
	public override Vector4 MorphSubrect( int handle ) => Morphs.Subrect( handle );

	/// <inheritdoc/>
	public override float RenderTime => (float)clock.Elapsed.TotalSeconds;

	/// <inheritdoc/>
	public override IntPtr CreateConstantBuffer( int size )
	{
		var handle = (IntPtr)Interlocked.Increment( ref nextHandle );
		var buffer = Gpu.CreateBuffer( new BufferInfo { Size = size, Usage = BufferUsage.Uniform, Name = "Borealis constants" } );
		lock ( constantBuffers ) constantBuffers[handle] = buffer;
		return handle;
	}

	/// <inheritdoc/>
	public override void DestroyConstantBuffer( IntPtr buffer )
	{
		lock ( constantBuffers )
		{
			if ( constantBuffers.Remove( buffer, out var handle ) ) Gpu.Destroy( handle );
		}
	}

	//
	// Semaphores: Borealis's binary semaphores become points on Borealis.Gpu's queue timelines
	//

	internal GpuSemaphore NewSemaphore() => new( (IntPtr)Interlocked.Increment( ref nextHandle ) );

	internal void Signalled( GpuSemaphore semaphore, SyncPoint point )
	{
		lock ( semaphores ) semaphores[semaphore.Handle] = point;
	}

	internal SyncPoint PointOf( GpuSemaphore semaphore )
	{
		lock ( semaphores )
		{
			if ( !semaphores.Remove( semaphore.Handle, out var point ) ) throw new InvalidOperationException( $"Waiting on semaphore {semaphore.Handle} before its signaller was submitted" );
			return point;
		}
	}

	//
	// Draw callbacks' sample counts (GpuContext.BeginCount): taken and read on the main thread, where their runs record
	//

	const int CountQueries = 16;
	OcclusionQueries counts;
	readonly (DrawCallbacks For, int Frame)[] counting = new (DrawCallbacks, int)[CountQueries];
	int countFrame;

	internal OcclusionQueries Counts => counts ??= Gpu.CreateOcclusionQueries( CountQueries );

	/// <summary>
	/// A query to count a stretch of <paramref name="counted"/>'s draws into, or -1: an earlier frame's counts are still
	/// out, or no query is free.
	/// </summary>
	internal int TakeCount( DrawCallbacks counted )
	{
		if ( counted.CountPending > 0 && counted.CountFrame != countFrame ) return -1;

		// The frame's total starts at its first stretch, counted or not
		if ( counted.CountFrame != countFrame ) (counted.CountFrame, counted.CountSum) = (countFrame, 0);

		var query = 0;
		while ( query < CountQueries && counting[query].For is not null ) query++;
		if ( query == CountQueries )
		{
			// A stretch that can't be counted mustn't leave the frame's total saying it was hidden
			counted.CountSum++;
			return -1;
		}

		counted.CountPending++;
		counting[query] = (counted, countFrame);
		return query;
	}

	void ReceiveCounts()
	{
		countFrame++;
		for ( int query = 0; query < CountQueries; query++ )
		{
			var (counted, frame) = counting[query];

			// Two frames on, as auto exposure's counts wait (AutoExposure.ReceiveQueries): one reset in a list the GPU hasn't
			// run yet still reads as its last count
			if ( counted is null || countFrame <= frame + 2 ) continue;

			if ( !counts.TryRead( query, out var samples ) )
			{
				// A list that was never submitted never finishes its queries: counted as seen
				if ( countFrame < frame + 600 ) continue;
				samples = 1;
			}

			counting[query] = default;
			counted.CountSum += samples;
			if ( --counted.CountPending == 0 ) counted.Counted( counted.CountSum );
		}
	}

	//
	// Readbacks: copies to the CPU, delivered once their submission has finished
	//

	internal void AddReadback( SyncPoint point, BufferHandle buffer, int bytes, GpuReadback callback )
	{
		lock ( readbacks ) readbacks.Add( (point, buffer, bytes, callback) );
	}

	/// <summary>
	/// Deliver finished readbacks. Call once a frame; <see cref="BeginFrame"/> does.
	/// </summary>
	public void Poll()
	{
		List<(SyncPoint Point, BufferHandle Buffer, int Bytes, GpuReadback Callback)> due = null;
		lock ( readbacks )
		{
			for ( int i = 0; i < readbacks.Count; i++ )
			{
				if ( !Gpu.IsComplete( readbacks[i].Point ) ) continue;
				(due ??= new()).Add( readbacks[i] );
				readbacks.RemoveAt( i-- );
			}
		}

		if ( due is null ) return;
		List<Exception> errors = null;
		foreach ( var (_, buffer, bytes, callback) in due )
		{
			try { callback( Gpu.Map( buffer )[..bytes] ); }
			catch ( Exception e ) { (errors ??= new()).Add( e ); }
			finally { Gpu.Destroy( buffer ); }
		}
		if ( errors is not null ) throw new AggregateException( "GPU readback callbacks failed.", errors );
	}

	/// <summary>
	/// Start the next frame: <see cref="Device.BeginFrame"/>, then deliver finished readbacks.
	/// </summary>
	public void BeginFrame()
	{
		BeginDeviceFrame();
		BeginFrameServices();
	}

	/// <summary>
	/// The device's half of <see cref="BeginFrame"/>: wait for the frame slot and recycle it (<see cref="Device.BeginFrame"/>),
	/// then take the GPU culls' counts and copy their counters for a later frame (<see cref="CullStats"/>). It touches nothing
	/// of this backend's but the device and the cull counts, so it may run on a thread of its own while the thread that
	/// drives frames goes on (the game's frame thread), as long as <see cref="BeginFrameServices"/> follows on that thread
	/// before it records.
	/// </summary>
	public void BeginDeviceFrame()
	{
		// Before the device recycles lists: the last frame's still say where they were submitted
		GraphMeasureReport.BeginFrame( Gpu, this );

		using ( Zones.DeviceFrame.Start() )
		{
			Gpu.BeginFrame();

			// After the frame drawn last, whose culls it copies the counters of; it goes with the next submission, so the thread
			// that drives frames doesn't submit (or wait for the queue behind a present) for it
			using ( NoSyncContext.Enter() )
				CullStats?.BeginFrame();
		}
	}

	long retiredPassRevision;
	long retiredFileRevision;

	bool RefreshShaderGenerations()
	{
		var passRevision = Passes.RetirementRevision;
		var fileRevision = Shaders.FileRetirementRevision;
		var passChanged = passRevision != retiredPassRevision;
		var changed = passChanged || fileRevision != retiredFileRevision;
		var reused = materialCache?.TakeRetiredVariantUse() == true;
		if ( !changed && !reused ) return false;
		retiredPassRevision = passRevision;
		retiredFileRevision = fileRevision;
		if ( passChanged )
			foreach ( var (material, _) in tracked ) material.RefreshShaderRevision( Shaders );
		materialCache?.RetireStaleVariants( Shaders );
		return changed;
	}

	/// <summary>
	/// The frame services' half of <see cref="BeginFrame"/>, after <see cref="BeginDeviceFrame"/>, on the thread that drives
	/// frames: free what the frame before last held, deliver finished readbacks (their callbacks), stream textures.
	/// </summary>
	public void BeginFrameServices()
	{
		using ( Zones.FrameServices.Start() )
		{
			FrameStartDeviceWork();
			FreeObsoletePipelines( RefreshShaderGenerations() );
			if ( (Gpu.FrameNumber & 7) == 0 ) Shaders.CollectRetiredShaderModules();
			Poll();
			ReceiveCounts();
		}

		RefreshCachedTextures();

		// Streamed textures' new images, written now, ahead of the frame's work
		if ( streamer is { } textures )
		{
			using var zone = Zones.TextureStreaming.Start();
			using var noContext = NoSyncContext.Enter();
			// The writes go with the frame's next submission (the render thread's), ahead of anything that samples them: a submission
			// here took the main thread milliseconds in the driver
			Uploads.SetShare( UploadUse.Textures, textures.UploadBytes );
			using ( Gpu.DeferUploads() )
				textures.Update();
		}
	}

	/// <summary>
	/// The frame services' own work, which submits and takes locks the render thread and the recording workers take too. It
	/// runs without the caller's synchronization context (<see cref="NoSyncContext"/>): the game's main thread's context
	/// would have each wait for one of those locks allocate. Readbacks' callbacks (<see cref="Poll"/>) keep it.
	/// </summary>
	void FrameStartDeviceWork()
	{
		using ( NoSyncContext.Enter() )
		{
			FreeRetiredVisibility();
			if ( GpuDrivenFrame % 60 == 0 ) FreeIdleVisibility();
			FreeUnheldModels();
			morphs?.BeginFrame();
			surfaces?.Records.BeginFrame();
			if ( surfaces is { } tier )
			{
				RefreshConvertedMaterials( tier );
				tier.BeginFrame();
			}
			gpuDrivenTables?.BeginFrame();
			GrowVisibilityMasks();
			if ( meshletStore is { } meshlets ) meshlets.Loading = Loading;
			if ( lodStore is { } lods ) lods.Loading = Loading;

			// The frame's uploads start, each kind with its share: meshlets and LODs now, textures as the frame services stream
			// them, models through the frame (their share set as the first is made)
			Uploads.BeginFrame();
			Uploads.SetShare( UploadUse.Meshlets, meshletStore?.UploadBudget ?? 0 );
			Uploads.SetShare( UploadUse.Lods, lodStore?.UploadBudget ?? 0 );
			meshletStore?.BeginFrame( Uploads );
			lodStore?.BeginFrame( Uploads );
			GpuDrivenFrame++;
			TakeHiZCounts();
			GrowByDemand();
			LodFadeNow = ((uint)(long)((LodFadeClock ?? clock.Elapsed.TotalSeconds) * 256) & 0x3fffu) | (GpuDrivenFrame & 0x3ffu) << 14;
			MakeLodFades();
			loadFrame++;
			if ( (loadFrame & 63) == 0 ) FreeIdleReadAhead();
			var motion = Volatile.Read( ref objectMotionFrame );
			ObjectMotionIds = motion != 0 && GpuDrivenFrame - motion <= 2 && ResolvesIds;

			// Resident culls forget last frame's assignments and stale calls here too, not only when a view culls: with nothing
			// rendering (the menu) they kept a closed game's views, and those views' visibility resources
			ResidentCulls.BeginFrame( GpuDrivenFrame, Gpu );
			TimeFrame();
		}
	}

	/// <summary>
	/// The Borealis.Gpu texture behind a Borealis texture made here, and the layout its last recorded use left it in.
	/// </summary>
	public static (TextureHandle Texture, ImageLayout Layout) Unwrap( GpuTexture texture ) => texture is BackendTexture t ? (t.Handle, t.Layout) : default;

	/// <summary>
	/// Note that recording outside Borealis moved a texture to <paramref name="layout"/>.
	/// </summary>
	public static void SetLayout( GpuTexture texture, ImageLayout layout )
	{
		if ( texture is BackendTexture t ) t.Layout = layout;
	}

	int disposing;

	/// <summary>
	/// Free this backend's resources and parsed content without taking ownership of the underlying GPU device.
	/// </summary>
	public void Dispose()
	{
		if ( Interlocked.Exchange( ref disposing, 1 ) != 0 ) return;

		// What workers are making on this device (views' visibility and ids targets, reads' images) is finished first. One
		// still running after the wait holds the device until it ends: what such an item may use (the views' visibility
		// resources, read images, the meshlet store a view's prepass buffers follow) is left to the device's teardown, which
		// frees every resource still alive once the last worker lets go, rather than destroyed under it
		var settled = workItems.Close();

		// Builds read on workers make their images there, and a worker makes the load's variants: both finished first;
		// as do model, texture and lightmap reads, LOD and meshlet builds, finished before the device can go
		StopLoadPipelines();
		streamer?.Finish();
		if ( settled )
		{
			while ( Volatile.Read( ref readsPending ) > 0 ) System.Threading.Thread.Sleep( 1 );
			lock ( mapLightmaps ) lightmapReads.Clear();
		}

		Gpu.WaitIdle();
		foreach ( var (_, candidate) in modelBuilds ) candidate.Builder.Dispose();
		modelBuilds.Clear();
		if ( settled )
		{
			ReleaseTextureRefreshes();
			foreach ( var (_, ahead) in readTextures ) ReleaseAhead( ahead );
			readTextures.Clear();
			readAheadBytes = 0;
			readMaterials.Clear();
			materialReadRevisions.Clear();
			FreeStagingPool();
		}

		try { Poll(); }
		catch ( AggregateException e ) { Console.Error.WriteLine( e ); }
		Interlocked.Exchange( ref releasedMaterials, null );
		// Surface compilation uses the material cache's shared descriptor layouts.
		surfaces?.Dispose();
		materialCache?.Dispose();
		ResidentCulls.Dispose( Gpu );
		if ( settled ) meshletStore?.Dispose();
		else meshletStore?.Workers.Close();
		lodStore?.Dispose();
		if ( settled ) DisposeOwnedResources();
		cullStats?.Dispose();
		if ( hizReadback.IsValid ) Gpu.Destroy( hizReadback );
		if ( lodFade.IsValid ) Gpu.Destroy( lodFade );
		gpuDrivenTables?.Dispose();
		if ( settled )
		{
			lock ( visibilityViews )
			{
				foreach ( var buffer in visibilityBuffers ) Gpu.Destroy( buffer );
				foreach ( var texture in visibilityTextures ) Gpu.Destroy( texture );
				if ( shadowMeshletBuffers is { } shadow )
				{
					foreach ( var buffer in (BufferHandle[])[shadow.Compacted, shadow.Compacted16, shadow.Jobs, shadow.Stamps] ) Gpu.Destroy( buffer );
					shadowMeshletBuffers = null;
				}

				visibilityBuffers.Clear();
				visibilityTextures.Clear();
			}
		}

		foreach ( var pipeline in pipelines.Values )
		{
			if ( pipeline.IsValueCreated ) Gpu.Destroy( pipeline.Value );
		}
		pipelines.Clear();
		foreach ( var pipeline in figurePipelines.Values ) Gpu.Destroy( pipeline );
		figurePipelines.Clear();

		DisposeReadShaders();
		Defaults.Dispose();
	}

	void DisposeOwnedResources()
	{
		lock ( modelLives )
		{
			foreach ( var life in modelLives.Values ) life.Model?.Free();
			modelLives.Clear();
			streamedModels.Clear();
			unheldModels.Clear();
			freeing.Clear();
		}
		modelReads.Clear();
		modelMaterialPaths.Clear();
		unmadeReads.Clear();
		madePaths.Clear();

		lock ( sharedMaterials )
		{
			sharedMaterials.Clear();
			twoSidedMaterials.Clear();
			materialLives.Clear();
			tracked.Clear();
		}
		lock ( mapLightmaps )
		{
			mapLightmaps.Clear();
			mapLightmapBuilds.Clear();
			mapLightmapHolders.Clear();
		}
		lock ( loadedTextures )
		{
			foreach ( var loaded in loadedTextures.Values ) loaded.Dispose();
			loadedTextures.Clear();
			textureLives.Clear();
		}

		black.Dispose();
		sheetMetadata.Dispose();
		errorTexture?.Dispose();
		errorTexture = null;
		morphs?.Release();
		morphs = null;
		ReleaseBuiltInMesh( ref skyBox );
		ReleaseBuiltInMesh( ref fullscreenQuad );
		counts?.Dispose();
		counts = null;
		Array.Clear( counting );
		lock ( constantBuffers )
		{
			foreach ( var buffer in constantBuffers.Values ) Gpu.Destroy( buffer );
			constantBuffers.Clear();
		}
		lock ( semaphores ) semaphores.Clear();
		lock ( vertexCacheLock )
		{
			if ( vertexCacheBuffer.IsValid )
			{
				Gpu.ResetBindlessBuffer( ShaderAbi.BindlessVertexCache, vertexCacheBuffer );
				Gpu.Destroy( vertexCacheBuffer );
				vertexCacheBuffer = default;
			}
			if ( vertexIds.IsValid ) Gpu.Destroy( vertexIds );
			vertexIds = default;
		}
	}

	void ReleaseBuiltInMesh( ref RenderMesh mesh )
	{
		if ( mesh?.Geometry is BackendMesh geometry )
		{
			Gpu.Destroy( geometry.Vertices );
			Gpu.Destroy( geometry.Indices );
		}
		mesh = null;
	}
}

/// <summary>
/// A <see cref="RenderHost"/> rendering through a <see cref="BackendDevice"/>, with async compute where the device has it
/// (<see cref="BackendDevice.SupportsAsyncCompute"/>).
/// </summary>
public class BackendRenderHost( BackendDevice device ) : RenderHost
{
	/// <inheritdoc/>
	public override GpuDevice Device => device;

	/// <inheritdoc/>
	public override bool AsyncCompute => device.SupportsAsyncCompute;

	/// <summary>
	/// The debug views drawn into the frame (none by default): the labs' <c>-debug-views</c>.
	/// </summary>
	public DebugViews Views { get; set; }

	/// <inheritdoc/>
	public override DebugViews DebugViews => Views;

	/// <summary>
	/// GPU occlusion culling (off by default): the culler's compute pass, and culled draws from its arguments and surviving
	/// instance ids.
	/// </summary>
	public bool Occlusion { get; set; }

	/// <inheritdoc/>
	public override bool OcclusionCulling => Occlusion;
}
