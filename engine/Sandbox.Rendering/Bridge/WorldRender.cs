using Sandbox.Rendering;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sandbox.Rendering.Bridge;

/// <summary>
/// A <see cref="SceneWorld"/> as Borealis draws it, its <see cref="SceneWorld.Render"/>: the render world
/// its objects write their render objects into, the model meshes, materials and textures they draw with, and its lighting.
/// What can't be written as it changes (made on another thread or during a render, objects made since) waits for the next
/// frame (<see cref="PrepareFrame"/>). Object attributes are read when a view draws the object, as their values change in place.
/// </summary>
internal sealed partial class WorldRender : ISceneWorldRender, IAttributeSource, IDisposable
{
	readonly SceneWorld source;

	/// <summary>
	/// The world's render world: one per scene world. A camera drawing it as an extra world draws it in its main world's
	/// (<see cref="RenderWorld.Include"/>).
	/// </summary>
	public RenderWorld World { get; } = new();

	/// <summary>
	/// Unsupported object counts by type, for comparison reports.
	/// </summary>
	public Dictionary<string, int> Unsupported { get; } = new();

	/// <summary>
	/// What a scene object of this world draws as (<see cref="SceneObject.RenderObject"/>, its own), or null if it isn't drawn.
	/// </summary>
	internal RenderObject Find( SceneObject sceneObject ) => sceneObject?.RenderObject is { } obj && obj.World == World ? obj : null;

	// The world's objects added that draw as nothing (suns, skies, probe volumes, those not supported), and how many objects
	// were added in all
	readonly HashSet<SceneObject> undrawn = new();
	int added;

	/// <summary>
	/// Whether an object has been added: it has a render object in this world, or draws as nothing.
	/// </summary>
	bool Added( SceneObject sceneObject, out RenderObject obj )
	{
		obj = Find( sceneObject );
		return obj is not null || undrawn.Contains( sceneObject );
	}

	// In the order they were added: the last enabled one is the sun
	readonly List<SceneDirectionalLight> suns = new();

	// Objects with attributes, read when a view draws them (Refresh).
	readonly Dictionary<MeshObject, RenderAttributes> attributed = new();

	// What waits for the next frame's preparation (PrepareFrame), from any thread: objects made since (written whole once their
	// constructors are done), those gone on another thread or during a render, and changes that couldn't be written as they
	// were made (on another thread, or during a render of the world)
	readonly object gate = new();
	List<SceneObject> made = new(), making = new();
	List<SceneObject> gone = new(), going = new();
	Dictionary<SceneObject, SceneObjectChange> later = new(), writing = new();

	/// <summary>Objects made and changes waiting for the next frame: a scene that just loaded has thousands.</summary>
	public int PendingChanges
	{
		get
		{
			lock ( gate ) return made.Count + later.Count;
		}
	}

	bool sunDirty = true;

	const SceneObjectChange Everything = (SceneObjectChange)~0;

	/// <summary>
	/// Draw a world: be its renderer (<see cref="SceneWorld.Render"/>), and make everything already in it.
	/// </summary>
	public WorldRender( SceneWorld source )
	{
		this.source = source;

		lock ( source.InternalSceneObjects )
		{
			source.Render = this;
			lock ( gate ) made.AddRange( source.InternalSceneObjects );
		}

		RenderSync.Register( this );
		MirrorContent.MaterialReplaced += OnMaterialReplaced;
	}

	/// <summary>
	/// An object was made in the world: its render object is made, and written whole, when the next frame is prepared, once
	/// its constructor is done.
	/// </summary>
	public void Made( SceneObject sceneObject )
	{
		lock ( gate )
		{
			MarkFirstObjectWrite();
			made.Add( sceneObject );
		}
	}

	/// <summary>
	/// A change that couldn't be written as it was made (on another thread, or during a render of the world): written when the
	/// next frame is prepared.
	/// </summary>
	public void Later( SceneObject sceneObject, SceneObjectChange change )
	{
		lock ( gate )
		{
			MarkFirstObjectWrite();
			later[sceneObject] = later.GetValueOrDefault( sceneObject ) | change;
		}
	}

	void MarkFirstObjectWrite()
	{
		if ( made.Count + gone.Count + later.Count == 0 ) RenderSync.MarkPending( this );
	}

	/// <summary>
	/// An object was deleted (<see cref="SceneObject.Delete"/>): it goes from the world now, on the main thread outside a render
	/// of it. A light stays to the end of the frame, as native lights with a deleted light until its frame ends.
	/// </summary>
	public void Deleted( SceneObject sceneObject )
	{
		var frame = Application.FrameCount;
		lock ( gate ) deletedFrames[sceneObject] = frame;
		Gone( sceneObject, frame );
	}

	/// <summary>
	/// An object's native side was destroyed: it goes from the world, if it hasn't already.
	/// </summary>
	public void Destroyed( SceneObject sceneObject ) => Gone( sceneObject, Application.FrameCount );

	void Gone( SceneObject sceneObject, ulong frame )
	{
		if ( !ThreadSafe.IsMainThread || World.InRender || RenderSync.DeferWrites )
		{
			lock ( gate )
			{
				MarkFirstObjectWrite();
				gone.Add( sceneObject );
			}
			return;
		}

		Take( sceneObject, frame );
	}

	// The frame each object was deleted in, until it's removed, and those kept for the rest of it
	readonly Dictionary<SceneObject, ulong> deletedFrames = new();
	readonly List<SceneObject> lingering = new();

	/// <summary>
	/// Stop drawing the world. It isn't drawn in another's any more, nor another in it, and lets go of what it held.
	/// </summary>
	public void Dispose()
	{
		RenderSync.Unregister( this );
		MirrorContent.MaterialReplaced -= OnMaterialReplaced;
		var remaining = new HashSet<SceneObject>();
		lock ( source.InternalSceneObjects )
		{
			if ( source.Render == this ) source.Render = null;
			remaining.UnionWith( source.InternalSceneObjects );
		}

		World.ExcludeEverywhere();
		DisposeMaps();

		// Deleted objects are no longer in InternalSceneObjects, but deferred removals still own their mirror links.
		lock ( gate )
		{
			remaining.UnionWith( gone );
			remaining.UnionWith( going );
			remaining.UnionWith( lingering );
			gone.Clear();
			going.Clear();
			made.Clear();
			making.Clear();
			later.Clear();
			writing.Clear();
			lingering.Clear();
		}
		foreach ( var obj in remaining ) Remove( obj );

		foreach ( var (probe, texture) in uncaptured ) MirrorContent.StopWaitingForCube( texture, probe );
		uncaptured.Clear();

		if ( MirrorContent.Gpu is { } held )
		{
			lock ( heldMaterials )
			{
				foreach ( var (path, _) in heldMaterials ) held.ReleaseModelMaterial( path );
				heldMaterials.Clear();
			}

			lock ( heldTextures )
			{
				held.ReleaseTextures( heldTextures.Keys );
				heldTextures.Clear();
				objectTexturePaths.Clear();
			}
		}
		// The models this world held go a while after no world does (BackendDevice.ReleaseModel)
		if ( MirrorContent.Gpu is { } device )
		{
			foreach ( var (_, cached) in models )
			{
				if ( cached.Source is not null && !cached.Dropped ) device.ReleaseModel( cached.Source );
			}

			models.Clear();
		}
	}

	/// <summary>
	/// Whether the world's frame has been prepared at least once: a child view prepares only a world nothing's drawn yet.
	/// </summary>
	public bool HasPrepared { get; private set; }

	/// <summary>Whether a frame on screen has drawn this world: until then a game's scene is loaded ahead (<see cref="SceneBridge.BeginFrame"/>).</summary>
	internal bool Shown { get; set; }

	/// <summary>Unseen renders of this world before it was shown (<see cref="SceneBridge.BeginFrame"/>).</summary>
	internal int UnseenRenders { get; set; }

	/// <summary>
	/// Whether an unseen render past their cap is still owed: one went past it while shaders compiled, and the next after
	/// they're done makes the pipelines they draw with.
	/// </summary>
	internal bool UnseenOwed { get; set; }

	/// <summary>The frame the game's load was first seen finished while this world wasn't shown yet, or 0.</summary>
	internal ulong LoadedFrame { get; set; }

	/// <summary>
	/// Prepare the shared world and its lighting. Camera filters and fog are resolved separately on each view.
	/// </summary>
	public void Prepare()
	{
		if ( lastPrepared != Application.FrameCount )
		{
			lastPrepared = Application.FrameCount;
			preparedFrames++;
		}

		PrepareFrame();

		// A handed-over view consumes the snapshots prepared by the writer thread, even if another world synced later.
		if ( RenderSync.OnRenderThread ) return;
		using ( Borealis.Zones.WorldLighting.Start() ) UpdateLighting();
	}

	/// <summary>
	/// Get the world's objects ready to render: make what was made since the last frame, take out what went on another thread
	/// or during a render, write what waited, models and textures that finished loading or reloaded, and maps.
	/// A world drawn in another's is lit by that one's.
	/// </summary>
	public void PrepareFrame()
	{
		// Written at this frame's sync point, with nothing waiting since: a view of it finds it ready. On the render thread it
		// was written there whatever waits now, which is the main thread's next frame's
		if ( ThreadSafe.IsRenderThread ) return;
		if ( syncedFrame == Application.FrameCount && !Waiting ) return;

		using var zone = Borealis.Zones.WorldPrepare.Start();
		HasPrepared = true;

		// A reload writes the objects drawing what it changed again, and so does a model finishing loading
		using ( Borealis.Zones.WorldLoaded.Start() )
		{
			CheckReloads();
			CheckChangedMaterials();
			CheckLoaded();
		}

		lock ( gate )
		{
			(made, making) = (making, made);
			(gone, going) = (going, gone);
			(later, writing) = (writing, later);
		}

		// Deleted in an earlier frame: native has stopped drawing them
		var frame = Application.FrameCount;
		for ( int i = lingering.Count - 1; i >= 0; i-- )
		{
			if ( DeletedThisFrame( lingering[i], frame ) ) continue;
			Remove( lingering[i] );
			lingering.RemoveAt( i );
		}

		// What writing objects uploads to the device (models, textures, new capture cubes' clears) goes in one list with the
		// frame's next submission, not a submission each
		using ( Borealis.Zones.WorldWrite.Start() )
		using ( MirrorContent.Gpu is { } gpu ? gpu.Gpu.DeferUploads() : default )
		{
			foreach ( var sceneObject in going ) Take( sceneObject, frame );
			going.Clear();

			// An object not made yet is written whole below
			foreach ( var (sceneObject, change) in writing ) Rewrite( sceneObject, change );
			writing.Clear();

			// One deleted before it was made never is
			foreach ( var sceneObject in making )
			{
				if ( sceneObject.IsValid() && !Added( sceneObject, out _ ) ) ApplyTo( sceneObject, Add( sceneObject ), Everything );
			}

			making.Clear();

			UpdateMaps();
		}

		SweepCaches( frame );
	}

	// The frame the sync point last wrote the world in (Sync)
	ulong syncedFrame;

	// Whether anything waits for the world's next frame: objects made, gone or changed, or a new set of compiled maps.
	bool Waiting
	{
		get
		{
			if ( lingering.Count > 0 || mapsSeen != source.MapsVersion ) return true;
			lock ( gate ) return made.Count + gone.Count + later.Count + changedMaterials.Count > 0;
		}
	}

	GradientFogSetup syncedGradientFog;
	public bool LightingFieldsChanged
	{
		get
		{
			if ( source.WrittenByItsViews || !ReferenceEquals( source.Render, this ) ) return false;
			if ( source.AmbientLightColor != World.Lighting.AmbientColor ) return true;
			ref var fog = ref source.GradientFog;
			ref var previous = ref syncedGradientFog;
			return fog.Enabled != previous.Enabled || (fog.Enabled &&
				(fog.StartDistance != previous.StartDistance || fog.EndDistance != previous.EndDistance ||
				fog.StartHeight != previous.StartHeight || fog.EndHeight != previous.EndHeight || fog.MaximumOpacity != previous.MaximumOpacity ||
				fog.Color != previous.Color || fog.DistanceFalloffExponent != previous.DistanceFalloffExponent ||
				fog.VerticalFalloffExponent != previous.VerticalFalloffExponent));
		}
	}

	/// <summary>
	/// At the sync point (<see cref="RenderSync.Run"/>): write what waits for the world's next frame, if anything does, so every
	/// view of the frame - a child view's or a skybox's world too - draws it written. A world no view has drawn yet is left to
	/// its first (a loading scene's is prepared ahead with loading budgets, <see cref="SceneBridge.BeginFrame"/>).
	/// </summary>
	public void Sync()
	{
		// A native tool's world is written by the views drawing it (SceneWorld.WrittenByItsViews)
		if ( source.WrittenByItsViews || !ReferenceEquals( source.Render, this ) ) return;

		// With a render thread the frame's views don't prepare their worlds (they'd read the game's objects on it), so every
		// world drawn is prepared here: its changes, and models and textures that finished loading
		var prepare = RenderSync.Overlapping ? HasPrepared || Waiting : HasPrepared && Waiting;
		if ( prepare )
		{
			PrepareFrame();
			syncedFrame = Application.FrameCount;
		}

		// The frame handed over draws on the render thread while the game changes the scene: its lighting is copied here,
		// with the objects, a world with nothing to prepare yet's too (the render thread would read the game's fog volumes
		// as they change). Serially, each view's prepare writes it as it draws
		if ( RenderSync.Overlapping )
		{
			using ( Borealis.Zones.WorldLighting.Start() ) UpdateLighting();
		}
	}

	/// <summary>
	/// Whether an object was deleted in this frame, which native still draws it in.
	/// </summary>
	bool DeletedThisFrame( SceneObject sceneObject, ulong frame )
	{
		lock ( gate ) return deletedFrames.TryGetValue( sceneObject, out var deleted ) && deleted == frame;
	}

	/// <summary>
	/// Take an object out of the world. A light deleted this frame stays to its end: native lights with it until the frame
	/// ends, so the frames rendered meanwhile keep it too - even when something native finished rendering views and destroyed
	/// it already (a bitmap render does). A deleted mesh native stops drawing at once.
	/// </summary>
	void Take( SceneObject sceneObject, ulong frame )
	{
		if ( sceneObject is SceneLight && DeletedThisFrame( sceneObject, frame ) )
		{
			if ( !lingering.Contains( sceneObject ) ) lingering.Add( sceneObject );
			return;
		}

		Remove( sceneObject );
	}

	/// <summary>Write a change again from here (a texture or model it waited for is read, or it waited), if it's drawn.</summary>
	void Rewrite( SceneObject sceneObject, SceneObjectChange change )
	{
		if ( sceneObject.IsValid() && Added( sceneObject, out var obj ) ) ApplyTo( sceneObject, obj, change );
	}

	/// <summary>A change to an object already made (<paramref name="obj"/> null for one that isn't drawn as an object).</summary>
	void ApplyTo( SceneObject sceneObject, RenderObject obj, SceneObjectChange change )
	{
		skiesChanged |= sceneObject is SceneSkyBox;
		// One that writes its own
		if ( sceneObject.OwnsRenderObject )
		{
			if ( obj is not null ) sceneObject.WriteRender( obj, change, this );
			return;
		}

		if ( sceneObject.LightsWorld ) WriteLighting( sceneObject, change );
	}

	/// <summary>
	/// A sun's change marks the world's sun state to work out again before the next view lights with it; a probe volume's is
	/// written into its volume.
	/// </summary>
	public void WriteLighting( SceneObject sceneObject, SceneObjectChange change )
	{
		if ( sceneObject is SceneDirectionalLight ) sunDirty = true;
		else if ( sceneObject is SceneLightProbe probe && lightProbes.TryGetValue( probe, out var volume ) ) ApplyLightProbe( probe, volume, change );
	}

	readonly Dictionary<SceneLightProbe, Borealis.LightProbeVolume> lightProbes = new();

	// Pending realtime cubes, keyed here so a replaced texture or deleted probe can cancel its subscription.
	readonly Dictionary<SceneCubemap, Texture> uncaptured = new();

	void StopWaitingForCube( SceneCubemap probe )
	{
		if ( uncaptured.Remove( probe, out var texture ) ) MirrorContent.StopWaitingForCube( texture, probe );
	}

	// File holds are shared across object slots; view-only users renew an idle grace period.
	struct HeldTexture
	{
		public int Owners;
		public ulong UsedFrame;
	}
	readonly Dictionary<string, HeldTexture> heldTextures = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<SceneObject, string[]> objectTexturePaths = new();

	void SetTextureSlot( SceneObject owner, int slot, string path )
	{
		if ( owner is null ) return;
		objectTexturePaths.TryGetValue( owner, out var slots );
		var previous = slots is not null && slot < slots.Length ? slots[slot] : null;
		if ( StringComparer.OrdinalIgnoreCase.Equals( previous, path ) ) return;
		if ( previous is not null ) ReleaseTextureSlot( previous );
		if ( path is not null )
		{
			if ( slots is null || slot >= slots.Length )
			{
				Array.Resize( ref slots, slot + 1 );
				objectTexturePaths[owner] = slots;
			}
			System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrNullRef( heldTextures, path ).Owners++;
		}
		slots[slot] = path;
	}

	void ReleaseTextureSlot( string path )
	{
		ref var entry = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrNullRef( heldTextures, path );
		entry.Owners--;
		entry.UsedFrame = Application.FrameCount;
	}

	void ReleaseObjectTextures( SceneObject owner )
	{
		lock ( heldTextures )
		{
			if ( !objectTexturePaths.Remove( owner, out var slots ) ) return;
			foreach ( var path in slots )
				if ( path is not null ) ReleaseTextureSlot( path );
		}
	}

	/// <summary>
	/// A file material the world holds on the device (BackendDevice.ModelMaterial): its sky's and fog's, asked
	/// for each frame, and its objects' draws', held by the variants made with it (<see cref="CachedVariant.Materials"/>). Let go
	/// once no variant holds it and nothing has asked for it for <see cref="IdleFrames"/> of the world's frames
	/// (<see cref="SweepMaterials"/>): an unloaded map's 64 MiB sky stayed while its scene's world lived.
	/// </summary>
	sealed class HeldMaterial
	{
		public int Variants;
		public ulong AskedFrame;
	}

	readonly Dictionary<string, HeldMaterial> heldMaterials = new( StringComparer.OrdinalIgnoreCase );

	// Frames this world was prepared in: what held materials' idleness counts, so a world drawn now and then (a capture's)
	// keeps them between its frames
	ulong preparedFrames, lastPrepared, nextMaterialSweep;

	// The held materials' paths a variant being made resolved (VariantFor), on the thread making it
	[ThreadStatic] static List<string> resolvingMaterials;

	// Under the held materials' lock: the device's material for a path the world holds, held the first time. What's asked
	// for each frame (the sky's, fog's) is read on a worker the first time, while loading asynchronously, and is null until
	// it's read; an object's draws (a variant's, resolved once) wait for theirs
	GpuMaterial HoldMaterial( Borealis.Backend.BackendDevice gpu, string path )
	{
		if ( heldMaterials.TryGetValue( path, out var entry ) )
		{
			resolvingMaterials?.Add( path );
			entry.AskedFrame = preparedFrames;
			return gpu.HeldMaterial( path );
		}

		GpuMaterial material;
		if ( resolvingMaterials is null && gpu.AsyncModels )
		{
			material = gpu.ModelMaterialAsync( path, out var pending );
			if ( pending ) return null;
		}
		else
		{
			material = gpu.ModelMaterial( path );
		}

		resolvingMaterials?.Add( path );
		heldMaterials[path] = new HeldMaterial { AskedFrame = preparedFrames };
		return material;
	}

	/// <summary>A variant's materials are held by it (<see cref="CachedVariant.Materials"/>) or no longer are.</summary>
	void CountMaterials( string[] paths, int by )
	{
		if ( paths is null ) return;
		lock ( heldMaterials )
		{
			foreach ( var path in paths )
			{
				if ( !heldMaterials.TryGetValue( path, out var entry ) ) continue;
				entry.Variants += by;
				entry.AskedFrame = preparedFrames;
			}
		}
	}

	/// <summary>
	/// Let go of the held materials no variant holds that nothing asked for in <see cref="IdleFrames"/> of the world's
	/// frames: the device frees one nothing else holds, and its textures. Every <see cref="SweepFrames"/>.
	/// </summary>
	void SweepMaterials()
	{
		if ( preparedFrames < nextMaterialSweep || MirrorContent.Gpu is not { } gpu ) return;
		nextMaterialSweep = preparedFrames + SweepFrames;
		lock ( heldMaterials )
		{
			foreach ( var (path, entry) in heldMaterials )
			{
				if ( entry.Variants > 0 || preparedFrames - entry.AskedFrame < IdleFrames ) continue;
				heldMaterials.Remove( path );
				gpu.ReleaseModelMaterial( path );
			}
		}
		lock ( heldTextures )
		{
			foreach ( var (path, entry) in heldTextures )
			{
				if ( entry.Owners > 0 || Application.FrameCount - entry.UsedFrame < IdleFrames ) continue;
				heldTextures.Remove( path );
				gpu.ReleaseTexture( path );
			}
		}
	}

	/// <summary><see cref="WorldMaterial"/>, made once, for what takes a material lookup (objects' draws).</summary>
	public Func<Material, GpuMaterial> MaterialResolver => materialResolver ??= WorldMaterial;
	Func<Material, GpuMaterial> materialResolver;

	/// <summary><see cref="WorldTexture"/>, made once, for conversions that take a texture lookup (fog's sky textures).</summary>
	public Func<Texture, GpuTexture> TextureResolver => textureResolver ??= WorldTexture;
	Func<Texture, GpuTexture> textureResolver;

	/// <summary>
	/// A material this world draws with (its sky's, its objects' draws'), as <see cref="MirrorContent.Material"/> has it, but a
	/// file's held by the world rather than kept for good: it goes once the world stops using it (<see cref="SweepMaterials"/>)
	/// or with the world, unless something else holds it.
	/// </summary>
	public GpuMaterial WorldMaterial( Material material )
	{
		if ( MirrorContent.Gpu is not { } gpu || material?.FilePath is not { Length: > 0 } path || material.ChangedInCode ) return MirrorContent.Material( material );
		MirrorContent.ObserveMaterial( material );
		lock ( heldMaterials ) return HoldMaterial( gpu, path );
	}

	GpuTexture ISceneWorldRender.Texture( Texture texture, SceneObject owner, int slot ) => TextureFor( texture, owner, slot, SceneObjectChange.Settings, allowAsync: false );

	void ISceneWorldRender.WriteMesh( SceneObject sceneObject, MeshObject mesh, SceneObjectChange change ) => ApplyMesh( sceneObject, mesh, change );

	void ISceneWorldRender.WriteInstances( SceneObject sceneObject, InstancedMeshObject instances, SceneObjectChange change ) => ApplyInstances( sceneObject, instances, change );

	AggregateObject ISceneWorldRender.MakeAggregate( SceneObject sceneObject, out bool waiting ) => AggregateFor( sceneObject, out waiting );

	void ISceneWorldRender.WriteAggregate( SceneObject sceneObject, AggregateObject aggregate, SceneObjectChange change ) => ApplyAggregate( sceneObject, aggregate, change );

	bool ISceneWorldRender.OnDevice => MirrorContent.Gpu is not null;

	/// <summary>A texture this world draws with (its fog's sky), as <see cref="MirrorContent.Texture"/> has it, but a file's held by the world.</summary>
	public GpuTexture WorldTexture( Texture texture )
	{
		// A material's texture (a sky's cubemap for fog and sky lighting): the material's, held by the world
		if ( MirrorContent.Gpu is { } device && texture is not null && string.IsNullOrEmpty( texture.ResourcePath ) && Sandbox.Texture.MaterialOrigins.TryGetValue( texture, out var origin ) && origin is Sandbox.Texture.MaterialOrigin o )
		{
			GpuMaterial material;
			lock ( heldMaterials ) material = HoldMaterial( device, o.Material );
			return material is null ? null : device.MaterialTexture( material, o.Parameter );
		}

		if ( MirrorContent.Gpu is not { } gpu || texture is null || texture.IsRenderTarget || texture.MadeAtRunTime || MirrorContent.IsCaptureCube( texture ) || texture.ResourcePath is not { Length: > 0 } path ) return MirrorContent.Texture( texture );
		return FileTextureFor( gpu, path, null, 0, default, allowAsync: false );
	}

	// Lightmap constants contain bindless indices: reuse them only while the four images are still the same.
	sealed record BakedLightmap( ShaderParameters Parameters, GpuTexture Indices, GpuTexture Strengths, GpuTexture Irradiance, GpuTexture Direction );
	readonly ConditionalWeakTable<LightmapTextures, BakedLightmap> bakedLightmaps = new();

	/// <summary>
	/// The lightmap attributes of the bake <paramref name="sceneObject"/> is lit from (<see cref="SceneObject.SetLightmap"/>),
	/// made once a bake (<c>BakedLightingConstantBuffer_t</c> over its textures' indices, <see cref="Borealis.Backend.BackendDevice.BakedLightmapParameters"/>),
	/// or null: for none, or while a saved bake's textures load (the object is written again once they have).
	/// </summary>
	ShaderParameters BakedLightmapFor( SceneObject sceneObject )
	{
		if ( sceneObject.Lightmap is not { } lightmap || MirrorContent.Gpu is not { } gpu )
		{
			ReleaseObjectTextures( sceneObject );
			return null;
		}

		const SceneObjectChange Waits = SceneObjectChange.Settings;
		var indices = TextureFor( lightmap.Indices, sceneObject, 0, Waits );
		var strengths = TextureFor( lightmap.Strengths, sceneObject, 1, Waits );
		var irradiance = TextureFor( lightmap.Irradiance, sceneObject, 2, Waits );
		var direction = TextureFor( lightmap.Direction, sceneObject, 3, Waits );
		if ( indices is null || strengths is null || irradiance is null || direction is null || TexturesWaiting( sceneObject ) ) return null;
		if ( bakedLightmaps.TryGetValue( lightmap, out var made ) && made.Indices == indices && made.Strengths == strengths && made.Irradiance == irradiance && made.Direction == direction ) return made.Parameters;

		// Lightmap coordinates are in luxels
		var parameters = gpu.BakedLightmapParameters( [indices, strengths, irradiance, direction], new System.Numerics.Vector2( 1.0f / Math.Max( 1, lightmap.Irradiance.Width ), 1.0f / Math.Max( 1, lightmap.Irradiance.Height ) ) );
		bakedLightmaps.AddOrUpdate( lightmap, new( parameters, indices, strengths, irradiance, direction ) );
		return parameters;
	}

	/// <summary>
	/// A probe volume's placement and selection data; create attributes once (<c>CLightBinner2::GetLightProbeVolumeData</c>).
	/// </summary>
	void ApplyLightProbe( SceneLightProbe probe, Borealis.LightProbeVolume volume, SceneObjectChange change )
	{
		if ( (change & SceneObjectChange.Transform) != 0 )
			volume.Transform = probe.Transform;

		if ( (change & SceneObjectChange.Visibility) != 0 )
			volume.Enabled = probe.RenderingEnabled;

		if ( volume.Attributes is not null ) return;

		volume.BoxMins = probe.BoxMins;
		volume.BoxMaxs = probe.BoxMaxs;
		volume.RenderPriority = probe.RenderPriority;
		volume.LightGroups = probe.LightGroups;
		volume.Handshake = probe.Handshake;
		if ( MirrorContent.Gpu is not { } gpu ) return;

		// Its constants made here, over its textures read by path, once they've loaded
		var texture = TextureFor( probe.ProbeTexture, probe, 0, SceneObjectChange.Settings );
		var indices = TextureFor( probe.IndicesTexture, probe, 1, SceneObjectChange.Settings );
		var scalars = TextureFor( probe.ScalarsTexture, probe, 2, SceneObjectChange.Settings );
		if ( !TexturesWaiting( probe ) ) volume.Attributes = gpu.LightProbeVolumeParameters( texture, indices, scalars, probe.Transform, volume.BoxMins, volume.BoxMaxs, probe.AtlasZScale, probe.AtlasZOffset );
	}


	/// <summary>
	/// Create a supported render object, or null. Suns update world lighting separately.
	/// </summary>
	RenderObject Add( SceneObject sceneObject )
	{
		// Probe volumes belong to the world's lighting list, not its draw list. A world that includes this one draws them
		// through stand-ins with its number (RenderWorld.DrawnLightProbeVolumes), so they light only views drawing it
		if ( sceneObject is SceneLightProbe probe )
		{
			var volume = new Borealis.LightProbeVolume();
			lightProbes[probe] = volume;
			World.LightProbeVolumes.Add( volume );
			undrawn.Add( sceneObject );
			added++;
			return null;
		}

		// Suns and skies light the world; a kind that owns no render object isn't drawn.
		var obj = sceneObject.OwnsRenderObject ? sceneObject.MakeRenderObject( this ) : null;

		added++;
		sceneObject.RenderObject = obj;
		if ( obj is not null ) World.Add( obj );
		else
		{
			undrawn.Add( sceneObject );
			if ( sceneObject is SceneDirectionalLight sun )
			{
				if ( !suns.Contains( sun ) ) suns.Add( sun );
			}
			else if ( sceneObject is not SceneSkyBox && !sceneObject.OwnsRenderObject ) Count( sceneObject, 1 );
		}

		return obj;
	}

	void Remove( SceneObject sceneObject )
	{
		lock ( gate ) deletedFrames.Remove( sceneObject );
		if ( !Added( sceneObject, out var obj ) ) return;
		ReleaseObjectTextures( sceneObject );
		added--;
		undrawn.Remove( sceneObject );
		if ( obj is not null ) sceneObject.RenderObject = null;

		if ( obj is MeshObject mesh )
		{
			Release( mesh.Mesh );
			attributed.Remove( mesh );
			mesh.AttributesFrom = null;
			sharing.Remove( mesh );
			mesh.LightmapAttributes = null;
		}
		else if ( obj is AggregateObject aggregate )
		{
			Release( aggregate.Mesh );
			aggregate.LightmapAttributes = null;
		}
		else if ( obj is InstancedMeshObject instanced )
		{
			Release( instanced.Mesh );
		}

		if ( sceneObject is SceneCubemap cubemap ) StopWaitingForCube( cubemap );
		if ( sceneObject is SceneLightProbe probe && lightProbes.Remove( probe, out var volume ) )
		{
			World.LightProbeVolumes.Remove( volume );
		}
		else if ( obj is not null ) World.Remove( obj );
		else if ( sceneObject is SceneDirectionalLight sun ) sunDirty |= suns.Remove( sun );
		else if ( sceneObject is SceneSkyBox ) skiesChanged = true;
		else if ( !sceneObject.OwnsRenderObject ) Count( sceneObject, -1 );
	}

	void Count( SceneObject sceneObject, int by )
	{
		var name = sceneObject.GetType().Name;
		var count = Unsupported.GetValueOrDefault( name ) + by;
		if ( count > 0 ) Unsupported[name] = count;
		else Unsupported.Remove( name );
	}

	void ApplyMesh( SceneObject sceneObject, MeshObject mesh, SceneObjectChange change )
	{
		// Native draw states include body groups and all material overrides, including whole-object overrides.
		// Tint/flag changes do not require draw readback.
		var meshChanged = false;
		const SceneObjectChange Draws = SceneObjectChange.Model | SceneObjectChange.Material | SceneObjectChange.Visibility;
		if ( (change & Draws) != 0 )
		{
			var drawnModel = sceneObject.Model ?? sceneObject.BufferObjectModel;
			var drawn = sceneObject.RenderingEnabled ? VariantFor( sceneObject, ModelFor( drawnModel ) ) : null;
			var waiting = drawn is null && drawnModel is not null && sceneObject.RenderingEnabled;
			if ( waiting ) WaitFor( drawnModel, sceneObject );

			// While the replacement loads a rigid mesh (e.g. a rebuilt voxel chunk) can stay visible. A skinned mesh would
			// read the replacement's bones, flex weights and deformations instead of its own.
			if ( drawn != mesh.Mesh && !(waiting && mesh.Mesh is { IsSkinned: false } && loading.Contains( drawnModel )) )
			{
				Release( mesh.Mesh );
				Hold( drawn );
				mesh.Mesh = drawn;
				meshChanged = true;
			}
		}

		// Lit from a bake: its lightmap attributes, shared with everything lit from the same bake
		if ( (change & (Draws | SceneObjectChange.Settings)) != 0 )
			mesh.LightmapAttributes = BakedLightmapFor( sceneObject );

		if ( (change & SceneObjectChange.Tint) != 0 )
			mesh.Tint = sceneObject.ColorTint;

		// Fixed LOD from the renderer or map.
		if ( (change & (Draws | SceneObjectChange.Settings)) != 0 )
			mesh.LodOverride = sceneObject.LodOverride;

		if ( (change & SceneObjectChange.Flags) != 0 )
		{
			// Static state controls shadow caching and world-tag filtering.
			var flags = sceneObject.Flags;
			mesh.ShadowTwoSided = flags.CastShadowsTwoSided;
			mesh.IsStatic = flags.IsStatic;
			mesh.IsWorld = mesh.IsStatic || flags.HasFlag( SceneObjectFlags.IsHammerGeometry );

			// Its renderer's own command lists (Renderer.ExecuteBefore, ExecuteAfter)
			if ( flags.WantsExecuteBefore || flags.WantsExecuteAfter )
			{
				var callbacks = mesh.Callbacks as BridgeDrawCallbacks ?? new BridgeDrawCallbacks( sceneObject );
				callbacks.Take( flags.WantsExecuteBefore, flags.WantsExecuteAfter );
				mesh.Callbacks = callbacks;
			}
			else
			{
				mesh.Callbacks = null;
			}
		}

		if ( (change & (SceneObjectChange.Flags | Draws)) != 0 )
			mesh.CastShadows = sceneObject.CastsShadows;

		// Material changes recompute native blend flags.
		if ( (change & (SceneObjectChange.Flags | Draws)) != 0 )
			ApplyMeshLayers( sceneObject, mesh );

		var moved = (change & SceneObjectChange.Transform) != 0;
		var transform = moved ? sceneObject.Transform : mesh.Transform;
		var localBounds = mesh.LocalBounds;

		// Track mutable attributes, read when a view draws the object (Refresh)
		if ( (change & SceneObjectChange.Attributes) != 0 )
		{
			if ( sceneObject.CreatedAttributes is { } attributes ) attributed[mesh] = attributes;
			else attributed.Remove( mesh );
			mesh.AttributesFrom = attributed.ContainsKey( mesh ) ? this : null;
			sharing.Remove( mesh );
			mesh.Attributes = null;
		}

		// Restore posed local bounds after mesh changes reset them to bind-pose bounds. Bounds alone: posed on another thread,
		// which wrote the bones already (SceneModel.BonesChanged)
		const SceneObjectChange Pose = SceneObjectChange.Bones | SceneObjectChange.Transform | SceneObjectChange.Model;
		if ( ((change & (Pose | SceneObjectChange.Bounds)) != 0 || meshChanged) && sceneObject is SceneModel model && mesh.Mesh is { IsSkinned: true } )
		{
			// The matrices native skins with, straight into the object's own: a bone each, as many as its mesh's bind pose has
			if ( (change & Pose) != 0 || meshChanged ) model.GetBoneWorldMatrices( mesh.PoseBoneMatrices( mesh.Mesh.BindPose.Length ) );

			// The pose written now, or by the animation workers since the last frame, is the one drawn from here
			mesh.TakePose();

			// Native evaluates morph flex rules each frame, from the model's: only a new model or mesh changes whether it morphs
			if ( meshChanged || (change & SceneObjectChange.Model) != 0 )
			{
				mesh.MorphSource = model.Model is not { MorphCount: > 0 } ? null
					: MirrorContent.Gpu is not { } gpu ? null
					: mesh.MorphSource is GpuSceneModelMorphs gpuMorphs && gpuMorphs.Source == model ? gpuMorphs : new GpuSceneModelMorphs( model, gpu );
			}

			// The weights the frame morphs with, taken with its pose
			if ( (mesh.MorphSource as GpuSceneModelMorphs)?.Take() == true ) mesh.ShapeChanged();

			// Native bounds include deformation padding.
			var volumes = MemoryMarshal.Cast<SceneDeformationVolumeData, DeformationVolume>( model.DeformationVolumes );
			if ( !volumes.SequenceEqual( mesh.DeformationVolumes ) ) mesh.DeformationVolumes = volumes.ToArray();
			var anchors = model.DeformationAnchors;
			if ( !anchors.SequenceEqual( mesh.DeformationAnchors ) ) mesh.DeformationAnchors = anchors.ToArray();

			localBounds = model.HasPoseBounds ? model.AnimatedLocalBounds : ToLocal( model.Bounds, transform );
		}

		if ( sceneObject.HasExplicitBounds && (moved || meshChanged || (change & SceneObjectChange.Bounds) != 0) )
			localBounds = ToLocal( sceneObject.WorldBounds, transform );

		if ( moved || meshChanged || !localBounds.Equals( mesh.LocalBounds ) || (change & SceneObjectChange.Bounds) != 0 )
			mesh.SetGeometry( transform, localBounds, !sceneObject.HasExplicitBounds && !meshChanged && mesh.Mesh is { IsSkinned: false } ? sceneObject.RigidCullingBounds : null );
	}

	/// <summary>An aggregate's model and fragments, or null; <paramref name="waiting"/> while its model is still loading.</summary>
	AggregateObject AggregateFor( SceneObject sceneObject, out bool waiting )
	{
		waiting = false;
		if ( sceneObject is not SceneAggregateObject source ) return null;

		var model = source.AggregateModel;
		if ( ModelFor( model )?.Mesh is not { } mesh )
		{
			waiting = model is not null && loading.Contains( model );
			if ( model is not null ) WaitFor( model, sceneObject );
			return null;
		}

		Hold( mesh );

		return new AggregateObject( mesh, FragmentDraws( source, model, mesh ) );
	}

	/// <summary>
	/// An aggregate's fragments as Borealis draws them: fragment i draws its model's mesh's draw call i, in world space, with
	/// the draw's tint and uv density, its index the base instance. The draw calls (with their base vertices) come from the
	/// file the mesh was made from, a model made at run time's too (a game's ground chunks, built with <c>Model.Builder</c>),
	/// or from the model's file; from the mesh's draws for neither.
	/// </summary>
	static AggregateObject.FragmentDraw[] FragmentDraws( SceneAggregateObject source, Model model, RenderMesh mesh )
	{
		var file = (mesh.Geometry as Borealis.Backend.BackendModel)?.File
			?? (model.ResourcePath is { Length: > 0 } path && MirrorContent.Gpu is { } gpu && gpu.ReadModel( path ) is { IsCompletedSuccessfully: true } read ? read.Result : null);
		var calls = file is { Meshes.Count: > 0 } ? file.Meshes[0].DrawCalls : null;

		var fragments = source.Fragments;
		var draws = new AggregateObject.FragmentDraw[fragments.Length];
		for ( int i = 0; i < fragments.Length; i++ )
		{
			ref readonly var fragment = ref fragments[i];
			ref var draw = ref draws[i];
			draw.Transform = Matrix3x4.From( fragment.Transform );
			draw.BoundsMin = fragment.BoundsMin;
			draw.BoundsMax = fragment.BoundsMax;
			draw.Flags = (FragmentFlags)((int)fragment.Flags & 7);
			draw.Args.InstanceCount = 1;
			draw.Args.FirstInstance = (uint)i;

			if ( calls is not null && i < calls.Count )
			{
				var call = calls[i];
				draw.DrawTint = new Vector3( call.Tint.X, call.Tint.Y, call.Tint.Z );
				draw.UvDensity = call.UvDensity;
				draw.Args.IndexCount = (uint)call.IndexCount;
				draw.Args.FirstIndex = (uint)call.StartIndex;
				draw.Args.BaseVertex = call.BaseVertex;
				continue;
			}

			foreach ( var meshDraw in mesh.Draws )
			{
				if ( meshDraw.Mesh != 0 || meshDraw.DrawCall != i ) continue;
				draw.DrawTint = meshDraw.Tint ?? Vector3.One;
				draw.UvDensity = meshDraw.UvDensity;
				draw.Args.IndexCount = (uint)meshDraw.IndexCount;
				draw.Args.FirstIndex = (uint)meshDraw.StartIndex;
				break;
			}
		}

		return draws;
	}

	/// <summary>
	/// An instanced model's mesh, tint, flags and placement: what a model's mesh object takes, but for what needs one object's
	/// own (attributes, callbacks, pose). Its instances are written by the object itself.
	/// </summary>
	void ApplyInstances( SceneObject sceneObject, InstancedMeshObject instances, SceneObjectChange change )
	{
		const SceneObjectChange Draws = SceneObjectChange.Model | SceneObjectChange.Material | SceneObjectChange.Visibility;
		if ( (change & Draws) != 0 )
		{
			var drawnModel = sceneObject.Model;
			var drawn = sceneObject.RenderingEnabled ? VariantFor( sceneObject, ModelFor( drawnModel ) ) : null;
			var waiting = drawn is null && drawnModel is not null && sceneObject.RenderingEnabled;
			if ( waiting ) WaitFor( drawnModel, sceneObject );

			// A new model still being made keeps the mesh it replaces drawn until it's ready, as a mesh object does
			if ( drawn != instances.Mesh && !(waiting && instances.Mesh is not null && loading.Contains( drawnModel )) )
			{
				Release( instances.Mesh );
				Hold( drawn );
				instances.Mesh = drawn;
			}
		}

		if ( (change & SceneObjectChange.Tint) != 0 )
			instances.Tint = sceneObject.ColorTint;

		if ( (change & SceneObjectChange.Flags) != 0 )
		{
			var flags = sceneObject.Flags;
			SceneObject.WriteLayerFlags( instances, flags );
			instances.IsStatic = flags.IsStatic;
			instances.IsWorld = instances.IsStatic || flags.HasFlag( SceneObjectFlags.IsHammerGeometry );
			instances.LayerMatch = SceneObject.LayerMatchFor( sceneObject.LayerMatchToken );
			instances.Overlay |= instances.LayerMatch == LayerMatch.ViewModel;
			instances.OcclusionCulling = !flags.HasFlag( SceneObjectFlags.NoOcclusionCulling );
		}

		if ( (change & (SceneObjectChange.Flags | Draws)) != 0 )
			instances.CastShadows = sceneObject.CastsShadows;

		if ( (change & SceneObjectChange.Transform) != 0 )
			instances.Transform = sceneObject.Transform;
	}

	/// <summary>
	/// An aggregate's flags and tint. Its fragments are fixed when it's made.
	/// </summary>
	void ApplyAggregate( SceneObject sceneObject, AggregateObject aggregate, SceneObjectChange change )
	{
		// Lit from a bake (AggregateRenderer.Lightmapped): every draw reads its lightmaps, or none does
		if ( (change & (SceneObjectChange.Model | SceneObjectChange.Settings)) != 0 )
		{
			var lightmap = BakedLightmapFor( sceneObject );
			aggregate.Lightmapped = lightmap is not null;
			aggregate.LightmapAttributes = lightmap;
		}

		if ( (change & SceneObjectChange.Visibility) != 0 )
			aggregate.Visible = sceneObject.RenderingEnabled;

		if ( (change & SceneObjectChange.Tint) != 0 )
			aggregate.Tint = sceneObject.ColorTint;

		if ( (change & SceneObjectChange.Flags) != 0 )
		{
			var flags = sceneObject.Flags;
			SceneObject.WriteLayerFlags( aggregate, flags );
			aggregate.CastShadows = sceneObject.CastsShadows;
			aggregate.IsStatic = flags.IsStatic;
			aggregate.IsWorld = aggregate.IsStatic || flags.HasFlag( SceneObjectFlags.IsHammerGeometry );
			aggregate.OcclusionCulling = !flags.HasFlag( SceneObjectFlags.NoOcclusionCulling );
		}
	}

	/// <summary>
	/// Native's blend/prepass flags and layer match (<c>CSceneObject::m_nLayerMatchID</c>).
	/// MeshRenderFeature owns classification.
	/// </summary>
	internal static void ApplyMeshLayers( SceneObject sceneObject, MeshObject mesh )
	{
		var flags = sceneObject.Flags;
		SceneObject.WriteLayerFlags( mesh, flags );
		mesh.DrawsOpaque = flags.HasFlag( SceneObjectFlags.IsOpaque );
		// A draw that blends is drawn with the translucent objects, as Source 2's device flags its object when the mesh loads
		// (ComputeSceneObjectTranslucencyFlags); without that device native keeps the flags the object was made with (Hammer's
		// meshes: opaque, their tools volumes and glass too)
		mesh.DrawsTranslucent = flags.HasFlag( SceneObjectFlags.IsTranslucent ) || mesh.Mesh is { } drawn && drawn.BlendForLod( 0 ) != MeshBlend.Opaque;
		mesh.DepthPrepass = !flags.HasFlag( SceneObjectFlags.NoZPrepass );
		mesh.OcclusionCulling = !flags.HasFlag( SceneObjectFlags.NoOcclusionCulling );
		mesh.WantsFrameBufferCopy = flags.HasFlag( SceneObjectFlags.WantsFrameBufferCopyTexture );
		mesh.Decal = flags.HasFlag( SceneObjectFlags.IsDecal );
		// The engine reads the attribute from a legacy shader's old compiled file (complex.shader_c), which lacks what the
		// shader the device draws it as declares: an unbaked draw of such a material asks for a probe too, unless code chose
		mesh.NeedsLightProbe = flags.HasFlag( SceneObjectFlags.NeedsLightProbe )
			|| !sceneObject.LightProbeSetInCode && sceneObject.Lightmap is null && mesh.Mesh is { NeedsUnflaggedLightProbe: true };
		mesh.LightGroup = (uint)sceneObject.LightGroup;

		mesh.LayerMatch = SceneObject.LayerMatchFor( sceneObject.LayerMatchToken );
		mesh.Overlay |= mesh.LayerMatch == LayerMatch.ViewModel;
		mesh.RenderOrder = mesh.LayerMatch is LayerMatch.StaticOverlay or LayerMatch.ToolOverlay or LayerMatch.ToolScreenOverlay ? sceneObject.RenderOrder : 0;
	}

	/// <summary>
	/// Describe unusual mesh flags, fading or deformation; empty for ordinary meshes.
	/// </summary>
	static string LayerDescription( MeshObject mesh )
	{
		var parts = new List<string>();
		if ( !mesh.GameLayers ) parts.Add( "not game" );
		if ( mesh.Overlay ) parts.Add( "overlay" );
		if ( mesh.Bloom ) parts.Add( "bloom" );
		if ( mesh.AfterUI ) parts.Add( "after UI" );
		if ( mesh.Decal ) parts.Add( "decal" );
		if ( mesh.LayerMatch != LayerMatch.None ) parts.Add( $"matched {mesh.LayerMatch}" );
		if ( mesh.Tint.a < 1 ) parts.Add( $"faded {mesh.Tint.a:0.##}" );
		if ( !mesh.DrawsOpaque && !mesh.DrawsTranslucent ) parts.Add( "neither opaque nor translucent" );
		if ( mesh.WantsFrameBufferCopy ) parts.Add( "reads frame buffer" );
		if ( mesh.IsDeformed ) parts.Add( $"{mesh.DeformationVolumes.Length} deformation volumes" );
		return parts.Count == 0 ? "" : $" ({string.Join( ", ", parts )})";
	}



	/// <summary>
	/// The cube a probe reflects. A realtime probe's cube is made when it's first captured (the envmap scheduler captures the
	/// probes that are seen), not for every probe a map has: it reflects black until then, as a cube cleared for it did.
	/// </summary>
	public GpuTexture ProbeCube( SceneCubemap cubemap )
	{
		var texture = cubemap.Texture;
		if ( uncaptured.TryGetValue( cubemap, out var previous ) && previous != texture )
			StopWaitingForCube( cubemap );

		if ( MirrorContent.IsCaptureCube( texture ) )
		{
			ReleaseObjectTextures( cubemap );
			var cube = MirrorContent.CaptureForProbe( texture, cubemap );
			if ( cube is null ) uncaptured[cubemap] = texture;
			else uncaptured.Remove( cubemap );
			return cube;
		}
		return TextureFor( texture, cubemap, 0, SceneObjectChange.Settings );
	}

	/// <summary>
	/// Omit empty attributes to preserve instancing (<c>CBaseSceneObjectDesc::BindMaterial</c>), and let objects whose
	/// attributes hold the same values share one set (<see cref="SharedAttributes"/>), so they instance and keep the material
	/// bound between them as objects with none do. Values change in place without notice, so they're read each render that
	/// draws the object, as native reads them as it draws: reading every object's each frame cost Mow the Lawn half a
	/// millisecond a frame, nearly all of it its 3,000 empty sets' memory.
	/// </summary>
	public void Refresh( MeshObject mesh )
	{
		var values = attributed.TryGetValue( mesh, out var attributes ) ? attributes.ManagedValues : null;
		if ( values is null || values.IsEmpty )
		{
			mesh.Attributes = null;
			sharing.Remove( mesh );
			return;
		}

		mesh.Attributes = MirrorContent.ObjectParameters( SharedAttributes( mesh, attributes, values ) );
	}

	// The attribute set each object draws with, someone's own whose values are the same as its own, and the sets lately shared
	readonly record struct SharedSet( RenderAttributes Attributes, (object Store, int Version) Own, (object Store, int Version) Shared );
	readonly Dictionary<MeshObject, SharedSet> sharing = new();
	readonly List<RenderAttributes> shareable = new();

	/// <summary>
	/// How many of the sets lately shared a changed object's attributes are compared with before it draws with its own. Bounds the
	/// cost of an object whose attributes change every frame.
	/// </summary>
	const int MaxShareable = 32;

	/// <summary>
	/// The attribute set an object draws with: the one it shared last render, while it still holds the same values as its own, or
	/// another of the same values, or its own. A dresser gives every renderer of a citizen <c>skin_tint</c> and <c>skin_age</c>,
	/// most often the defaults, so a crowd's bodies and clothing all have attributes, which made each draw alone and rebind its
	/// material. Values can change in place on either side, so every object compares its own with the set it shares each render.
	/// </summary>
	RenderAttributes SharedAttributes( MeshObject mesh, RenderAttributes own, ManagedRenderAttributes values )
	{
		if ( values.BorrowedValues ) return own;
		var identity = values.ValueIdentity;
		if ( sharing.TryGetValue( mesh, out var shared ) && shared.Attributes.ManagedValues is { BorrowedValues: false } sharedValues )
		{
			var version = sharedValues.ValueIdentity;
			if ( identity == shared.Own && version == shared.Shared ) return shared.Attributes;
			if ( values.Fingerprint() == sharedValues.Fingerprint() && values.SameValues( sharedValues ) )
			{
				sharing[mesh] = new( shared.Attributes, identity, version );
				return shared.Attributes;
			}
		}

		var hash = values.Fingerprint();

		for ( int i = 0; i < shareable.Count; i++ )
		{
			var candidate = shareable[i];
			if ( candidate.ManagedValues is not { IsEmpty: false } candidateValues )
			{
				shareable.RemoveAt( i-- );
				continue;
			}

			if ( candidateValues.BorrowedValues || hash != candidateValues.Fingerprint() || !values.SameValues( candidateValues ) ) continue;

			sharing[mesh] = new( candidate, identity, candidateValues.ValueIdentity );
			return candidate;
		}

		// Its own, for the next to share
		sharing[mesh] = new( own, identity, identity );
		shareable.Insert( 0, own );
		if ( shareable.Count > MaxShareable ) shareable.RemoveAt( shareable.Count - 1 );
		return own;
	}

	/// <summary>
	/// Every other enabled directional light, in the order they were added: each lights the world as an extra sun.
	/// </summary>
	// The lights whose shadow reports the sun's and each extra sun's slots hold (SceneDirectionalLight.ShadowStatus)
	SceneDirectionalLight reportedSun;
	readonly SceneDirectionalLight[] reportedExtras = new SceneDirectionalLight[SceneLighting.MaxExtraSuns];

	void UpdateExtraSuns( SceneLighting lighting, SceneDirectionalLight sun )
	{
		var extras = lighting.ExtraSuns;
		extras.Clear();

		// A report belongs to the light whose role it was: a role taken by another light gets a fresh report, so a view of the
		// old owner still to publish writes into the old one
		if ( reportedSun != sun ) lighting.SunShadowReport = new();
		reportedSun = sun;

		// What each is, for the inspector (SceneDirectionalLight.ShadowStatus)
		foreach ( var light in suns )
		{
			if ( !light.IsValid() ) continue;
			light.Role = light == sun ? new( 0, lighting.SunShadowReport ) : new( light.RenderingEnabled ? int.MaxValue : -1, null );
		}

		foreach ( var light in suns )
		{
			if ( light == sun || !light.IsValid() || !light.RenderingEnabled ) continue;
			if ( extras.Count == SceneLighting.MaxExtraSuns ) break;
			if ( reportedExtras[extras.Count] != light ) lighting.ExtraSunShadowReports[extras.Count] = new();
			reportedExtras[extras.Count] = light;
			light.Role = new( extras.Count + 1, lighting.ExtraSunShadowReports[extras.Count] );

			LightPacking.Pack( light, out var packed, out var flags, out var bakeIndex );
			extras.Add( new ExtraSun
			{
				Direction = -light.WorldDirection,
				Color = light.LightColor,
				Shadows = light.ShadowsEnabled,
				ShadowHardness = light.ShadowHardness,
				ShadowBias = light.ShadowBias,
				ShadowsBaked = (flags & LightPacking.TypeFlagsBaked) != 0 && !light.IncludeStaticShadowCasters,
				BakeIndex = bakeIndex,
				Baked = bakeIndex >= 0 ? packed : null,
			} );
		}
	}

	/// <summary>
	/// Refresh dirty sun state and shared world lighting.
	/// The sun is the last enabled one added, as native's binner keeps the last directional light it meets in its light list
	/// (<c>CLightBinnerStandard::GatherVisibleLights</c>). Native lights with no other; here the rest light too, as extra suns.
	/// </summary>
	void UpdateLighting()
	{
		var lighting = World.Lighting;

		if ( sunDirty )
		{
			sunDirty = false;

			SceneDirectionalLight sun = null;
			for ( int i = suns.Count - 1; i >= 0; i-- )
			{
				var candidate = suns[i];
				if ( candidate.IsValid() && candidate.RenderingEnabled )
				{
					sun = candidate;
					break;
				}
			}

			if ( sun is not null )
			{
				lighting.SunColor = sun.LightColor;
				// Map suns can have identity transforms: their direction is the description's (SceneLight.SetWorldDirection)
				lighting.SunDirection = -sun.WorldDirection;
				lighting.SunShadows = sun.ShadowsEnabled;
				lighting.SunShadowCascades = sun.ShadowCascadeCount;
				lighting.SunShadowSplitRatio = sun.ShadowCascadeSplitRatio;
				lighting.SunShadowHardness = sun.ShadowHardness;
				lighting.SunShadowBias = sun.ShadowBias;

				// Lightmaps and probes reference the sun by bake index.
				LightPacking.Pack( sun, out var packed, out var flags, out var bakeIndex );
				lighting.SunBakeIndex = bakeIndex;
				lighting.SunBaked = bakeIndex >= 0 ? packed : null;

				var baked = (flags & LightPacking.TypeFlagsBaked) != 0;
				// A baked sun still renders cascades, without its static casters: native's binner only asks local lights for
				// mixed shadows (CLightBinnerStandard::AddLight), and volumetric fog is lit by the sun only through them
				lighting.SunShadowsBaked = baked && !sun.IncludeStaticShadowCasters;
				lighting.SunContactShadows = sun.ContactShadows;
				lighting.SunFogStrength = sun.FogStrength;
			}
			else
			{
				lighting.SunColor = Color.Black;
				lighting.SunBakeIndex = -1;
				lighting.SunBaked = null;
				lighting.SunShadowsBaked = false;
				lighting.SunContactShadows = false;
			}

			UpdateExtraSuns( lighting, sun );
		}

		if ( skiesChanged || skiesResourceVersion != Resource.Reloads )
		{
			SnapshotSkies();
			var sky = skies.Count > 0 ? skies[^1] : default( ViewSky? );
			lighting.SkyMaterial = sky?.Material;
			lighting.SkyTint = sky?.Tint ?? Color.White;
			lighting.SkyRotation = sky?.Rotation ?? Rotation.Identity;
			lighting.SkyFog = sky?.Fog ?? default;
		}
		SnapshotSkybox();
		lighting.AmbientColor = source.AmbientLightColor;
		syncedGradientFog = source.GradientFog;
		lighting.GradientFog = syncedGradientFog.ToBorealis();

		var frame = Application.FrameCount;
		if ( windFrame != frame )
		{
			SceneNative.ReadWorldWind( out windStrength, out windDirection );
			windFrame = frame;
		}
		lighting.WindStrengthFreq = windStrength;
		lighting.WindDirection = windDirection;

		UpdateFogVolumes();
		UpdateCullingBoxes();
	}

	static SkyFog SkyFogOf( SceneSkyBox sky ) => sky is null ? default : new SkyFog( (SkyFogType)sky.FogParams.FogType,
		sky.FogParams.FogMinStart, sky.FogParams.FogMinEnd, sky.FogParams.FogMaxStart, sky.FogParams.FogMaxEnd );

	readonly record struct ViewSky( GpuMaterial Material, Color Tint, Rotation Rotation, SkyFog Fog, uint[] Tags );
	readonly List<ViewSky> skies = new();
	bool skiesChanged = true;
	int skiesResourceVersion = -1;
	HashSet<string> skyMaterials = new( StringComparer.OrdinalIgnoreCase );
	HashSet<string> lastSkyMaterials = new( StringComparer.OrdinalIgnoreCase );
	static ulong windFrame = ulong.MaxValue;
	static Vector4 windStrength, windDirection;

	internal readonly record struct ViewSkybox( SceneWorld World, Vector3 Origin, float Scale, Rotation Rotation, FogSetup? Fog, FogSetup? FogWithoutSky );
	internal ViewSkybox? Skybox { get; private set; }
	static readonly TagSet NoFilter = new();

	void SnapshotSkies()
	{
		skiesChanged = false;
		skiesResourceVersion = Resource.Reloads;
		(skyMaterials, lastSkyMaterials) = (lastSkyMaterials, skyMaterials);
		int used = 0;
		lock ( source.Skies )
		{
			foreach ( var sky in source.Skies )
			{
				if ( !sky.IsValid() || !sky.RenderingEnabled ) continue;
				var tags = sky.TagTokens;
				var tokens = used < skies.Count && skies[used].Tags.Length == tags.Count ? skies[used].Tags : tags.Count == 0 ? [] : new uint[tags.Count];
				for ( int i = 0; i < tokens.Length; i++ ) tokens[i] = tags[i];
				var sourceMaterial = sky.Material;
				var material = WorldMaterial( sourceMaterial );
				skiesChanged |= sourceMaterial is not null && material is null;
				if ( material is not null && sourceMaterial is { ChangedInCode: false } && sourceMaterial.FilePath is { Length: > 0 } path )
					skyMaterials.Add( path );
				var prepared = new ViewSky( material, sky.SkyTint, sky.Transform.Rotation, SkyFogOf( sky ), tokens );
				if ( used < skies.Count ) skies[used] = prepared;
				else skies.Add( prepared );
				used++;
			}
		}
		if ( used < skies.Count ) skies.RemoveRange( used, skies.Count - used );
		lock ( heldMaterials )
		{
			foreach ( var path in skyMaterials )
				if ( !lastSkyMaterials.Contains( path ) && heldMaterials.TryGetValue( path, out var hold ) ) hold.Variants++;
			foreach ( var path in lastSkyMaterials )
				if ( !skyMaterials.Contains( path ) && heldMaterials.TryGetValue( path, out var hold ) )
				{
					hold.Variants--;
					hold.AskedFrame = preparedFrames;
				}
		}
		lastSkyMaterials.Clear();
	}

	void SnapshotSkybox()
	{
		Skybox = null;
		if ( source.GetRenderingSkybox() is not { } box ) return;
		var fog = box.FogOverride;
		var validFog = fog.IsValid();
		Skybox = new ViewSkybox( box.SkyboxWorld, box.Origin, box.Scale, box.Rotation,
			validFog ? fog.GetSettings( source, NoFilter, NoFilter ) : null,
			validFog ? fog.GetSettings( source, NoFilter, NoFilter, allowSceneSky: false ) : null );
	}

	ViewSky? SelectSky( ITagSet inclusion, ITagSet exclusion, ITagSet viewExclusion )
	{
		var include = inclusion?.GetTokens();
		var exclude = exclusion?.GetTokens();
		var viewExclude = viewExclusion?.GetTokens();
		for ( int i = skies.Count - 1; i >= 0; i-- )
		{
			var sky = skies[i];
			bool included = include is not { Count: > 0 }, excluded = false;
			foreach ( var tag in sky.Tags )
			{
				if ( exclude?.Contains( tag ) == true || viewExclude?.Contains( tag ) == true )
				{
					excluded = true;
					break;
				}
				included |= include?.Contains( tag ) == true;
			}
			if ( included && !excluded ) return sky;
		}
		return null;
	}

	internal void FillViewLighting( RenderView view, SceneCamera camera, in ViewSetup setup )
	{
		var sky = SelectSky( setup.RenderTags ?? camera.RenderTags, camera.ExcludeTags, setup.ExcludeTags );
		view.OverridesSky = true;
		view.SkyMaterial = sky?.Material;
		view.SkyTint = sky?.Tint ?? Color.White;
		view.SkyRotation = sky?.Rotation ?? Rotation.Identity;
		view.SkyFog = sky?.Fog ?? default;

		var from = camera.CubemapFog;
		var to = view.CubemapFog ??= new CubemapFogSettings();
		to.Enabled = from.Enabled;

		// Only while it's on: the camera keeps a fog component's texture once the component has gone (a map's, unloaded), and
		// asking for it each frame kept the map's 64 MiB sky held
		to.Texture = from.Enabled ? WorldTexture( from.Texture ) : null;
		to.StartDistance = from.StartDistance;
		to.EndDistance = from.EndDistance;
		to.FalloffExponent = from.FalloffExponent;
		to.LodBias = from.LodBias;
		to.HeightWidth = from.HeightWidth;
		to.HeightStart = from.HeightStart;
		to.HeightExponent = from.HeightExponent;
		to.Tint = from.Tint;
		to.Transform = from.Transform;

		// Camera fog settings (SceneCamera.GatherVolumetricFog).
		var fogFrom = camera.VolumetricFog;
		var fogTo = view.VolumetricFog ??= new VolumetricFogSettings();
		fogTo.Enabled = fogFrom.Enabled;
		fogTo.Anisotropy = fogFrom.Anisotropy;
		fogTo.Scattering = fogFrom.Scattering;
		fogTo.DrawDistance = fogFrom.DrawDistance;
		fogTo.FadeInStart = fogFrom.FadeInStart;
		fogTo.FadeInEnd = fogFrom.FadeInEnd;
		fogTo.IndirectStrength = fogFrom.IndirectStrength;
		fogTo.BakedIndirectTexture = WorldTexture( fogFrom.BakedIndirectTexture );
	}

	int fogVolumesVersion = -1;
	readonly List<FogVolume> fogVolumePool = new();

	/// <summary>
	/// Refresh changed fog volumes in native order, reusing pooled objects (<c>SceneWorld.FogVolumes</c>).
	/// </summary>
	void UpdateFogVolumes()
	{
		var version = source.FogVolumesVersion;
		if ( version == fogVolumesVersion ) return;

		var volumes = World.FogVolumes;
		volumes.Clear();
		foreach ( var from in source.FogVolumes )
		{
			if ( fogVolumePool.Count <= volumes.Count ) fogVolumePool.Add( new FogVolume() );
			var to = fogVolumePool[volumes.Count];
			to.Transform = from.Transform;
			to.Bounds = from.BoundingBox;
			to.Strength = from.FogStrength;
			to.Exponent = from.FalloffExponent;
			to.Color = from.Color;
			to.Spherical = false;
			volumes.Add( to );
		}

		fogVolumesVersion = version;
	}

	int cullingBoxesVersion = -1;

	/// <summary>
	/// Write the world's culling boxes again when they changed (<c>SceneWorld.CullingBoxes</c>).
	/// </summary>
	void UpdateCullingBoxes()
	{
		if ( source.CullingBoxesVersion == cullingBoxesVersion ) return;
		cullingBoxesVersion = source.CullingBoxesVersion;

		var boxes = World.CullingBoxes;
		boxes.Clear();
		foreach ( var box in source.CullingBoxes )
			boxes.Add( new Borealis.Culling.CullingBox( box._transform, box._size, box._mode == SceneCullingBox.CullMode.Inside ) );
	}

	/// <summary>
	/// Summarize the world's lighting and models for parity diagnostics.
	/// </summary>
	public string Describe()
	{
		var lighting = World.Lighting;
		var text = new System.Text.StringBuilder();
		var others = suns.Count( x => x.IsValid() && x.RenderingEnabled ) - 1;
		text.Append( $"sun {lighting.SunColor} towards {lighting.SunDirection} (shadows {lighting.SunShadows}, {lighting.SunShadowCascades} cascades{(others > 0 ? $", {others} more: " + string.Join( ", ", suns.Where( x => x.IsValid() && x.RenderingEnabled ).SkipLast( 1 ).Select( x => $"{x.LightColor} towards {-x.WorldDirection}" ) ) : "")}), ambient {lighting.AmbientColor}, gradient fog {lighting.GradientFog.Enabled}, cubemap fog {lighting.CubemapFog.Enabled}, volumetric fog {lighting.VolumetricFog.Enabled} with {World.FogVolumes.Count} volumes" );

		foreach ( var obj in World.Objects )
		{
			switch ( obj )
			{
				case LightObject light:
					text.Append( $"; {light.Kind} light at {light.Transform.Position} colour {light.Color} radius {light.Radius} attenuation {light.Attenuation} shadows {light.CastShadows}{(light.Baked ? $" baked{(light.MixedShadows ? " with mixed shadows" : "")}" : "")}{(light.BakeIndex >= 0 ? $" bake index {light.BakeIndex}" : "")}{(light.NativePacked is null ? "" : " (native packed)")}" );
					break;
				case EnvMapObject envMap:
					text.Append( $"; probe {(envMap.Cubemap is not { } cube ? "(none)" : $"{cube.Width}px {cube.Format}")} box {envMap.ProjectionBounds} priority {envMap.Priority} tint {envMap.Tint}" );
					break;
			}
		}

		var meshes = World.Objects.ToArray().OfType<MeshObject>().ToArray();
		text.Append( $"; {meshes.Count( x => x.LightmapAttributes is not null )} of {meshes.Length} meshes lightmapped, {meshes.Count( x => x.Mesh is { HasLightmappedDraws: true } )} with lightmapped draws; sun bake index {lighting.SunBakeIndex}{(lighting.SunBaked is { } baked ? $", packed towards {baked.Row0.x:0.###},{baked.Row1.x:0.###},{baked.Row2.x:0.###} color {baked.Color}" : "")}" );
		var probes = 0;
		foreach ( var sceneObject in source.SceneObjects )
		{
			if ( Find( sceneObject ) is EnvMapObject ) probes++;
		}
		text.Append( $"; {probes} envmap probes" );

		var volumes = World.LightProbeVolumes;
		text.Append( $"; {volumes.Count} light probe volumes ({volumes.Count( x => x.Attributes is not null )} with constants, light groups {string.Join( " ", volumes.SelectMany( x => x.LightGroups ).Distinct() )}), {meshes.Count( x => x.NeedsLightProbe )} meshes need one, {meshes.Count( x => x.NeedsLightProbe && Borealis.LightProbeVolume.Choose( volumes, World.BoundsCenter[x.Index], World.BoundsCenter[x.Index], World.BoundsExtents[x.Index], x.LightGroup ) >= 0 )} find one" );

		// Report unusual layer membership per model.
		foreach ( var group in meshes.GroupBy( x => (x.Mesh?.Geometry?.Name ?? "(hidden)", LayerDescription( x )) ) )
			text.Append( $"; {group.Count()}x {group.Key.Item1}{group.Key.Item2}" );

		foreach ( var custom in World.Objects.ToArray().OfType<BridgeCustomObject>() )
			text.Append( $"; {custom.Source.GetType().Name} {(custom.IsOpaque ? "opaque" : "translucent")}{(custom.CastShadows ? " casting shadows" : "")}{(custom.Visible ? "" : " hidden")} bounds {custom.LocalBounds}" );

		return text.ToString();
	}

	static BBox ToLocal( BBox world, Transform transform ) => SceneObject.ToLocal( world, transform );
}
