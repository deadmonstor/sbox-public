using System.Runtime.InteropServices;

namespace Borealis.Features;

/// <summary>
/// Texture sizes for aggregates the GPU culls (<see cref="GpuDevice.CullsAggregatesGpuDriven"/>), whose fragments the CPU
/// doesn't test one by one: every <see cref="SizeEveryFrames"/> frames a worker sizes the main view's visible aggregates
/// as the CPU's own cull does (each the largest <see cref="TextureSizes.ForFragment"/> of its fragments in the frustum and
/// over the size cull) and the streaming device takes the answer once it's done (<see cref="ITextureSizeSource"/>). The
/// main thread only copies the view and the visible aggregates when it starts one, and never waits for it. Resident static
/// meshes the main view sees are sized there too, each at the LOD the CPU would pick for it.
/// </summary>
internal sealed partial class AggregateRenderFeature
{
	/// <summary>Frames between the worker's sizings.</summary>
	internal const int SizeEveryFrames = 8;

	AggregateSizes sizes;
	int sizedGeneration = -1;

	// Main-view frames since the last sizing started. Counted here, not taken from the frame's generation: generations come
	// from one counter every render system's transforms share (each camera's, a 3D skybox's), so with two systems a frame
	// this one's could all be odd and a multiple of SizeEveryFrames never come, leaving resident draws asking for nothing
	int framesUnsized = int.MaxValue;

	/// <summary>Worker sizing state, for tests.</summary>
	internal AggregateSizes Sizes => sizes;

	/// <summary>
	/// The size a GPU-culled aggregate's batch asks for: none of its own while the worker sizes it (the worker's answer
	/// stands), every mip otherwise. In the main view, now and then, start the worker on what it sees.
	/// </summary>
	int GpuCulledSize( ViewPass pass, RenderWorld world, List<int> visible, ResidentList resident )
	{
		var device = RenderHost.Current?.Device;
		if ( WorkerSize( device ) != 0 ) return TextureSizes.All;

		// The frame's first main view, every few frames; while the last sizing is still running, the next frame tries again. A
		// capture's views ask for nothing (TextureSizes), so they aren't sized
		if ( !pass.IsShadow && !pass.Root.Capture && ReferenceEquals( pass.View, pass.Root ) && sizedGeneration != argGeneration )
		{
			sizedGeneration = argGeneration;
			if ( sizes.TakeFailure() is { } failure )
				device.Warn( $"Borealis aggregate texture sizing failed: {failure}" );
			if ( framesUnsized < int.MaxValue ) framesUnsized++;
			if ( framesUnsized >= SizeEveryFrames && !sizes.Running )
			{
				framesUnsized = 0;
				var meshes = resident is not null && (resident.MeshGroups.Count > 0 || resident.Overlays.Count > 0) && Meshes is not null ? pass.Visible( Meshes ) : null;
				sizes.Start( world, pass, visible, meshes, resident?.Holds, pass.ResidentHolds is not null ? resident : null );
			}
		}

		return 0;
	}

	/// <summary>The size a batch the worker sizes asks for itself: none while the worker sizes it, every mip when it doesn't.</summary>
	int WorkerSize( GpuDevice device )
	{
		if ( device is not { StreamsTextures: true } ) return TextureSizes.All;
		if ( sizes is null )
		{
			sizes = new AggregateSizes();
			device.AddTextureSizes( sizes );
		}

		return 0;
	}
}

/// <summary>
/// See <see cref="AggregateRenderFeature"/>'s sizes. One sizing at a time; its answer is taken once. The device takes from it
/// until its feature is disposed (<see cref="GpuDevice.RemoveTextureSizes"/>).
/// </summary>
internal sealed class AggregateSizes : ITextureSizeSource, System.Threading.IThreadPoolWorkItem
{
	readonly object gate = new();
	AggregateObject[] aggregates = [];
	Vector3[] centers = [], extents = [];
	int count;
	readonly record struct MeshInput( RenderMesh Model, GpuMaterial Override, int LodOverride, float Scale, Vector3 Center, Vector3 Extent );
	MeshInput[] meshes = [];
	int meshCount;
	RenderMesh[] instancedModels = [];
	(Vector3[] Centers, Vector3[] Extents, float[] Scales, Vector3[] ClusterCenters, Vector3[] ClusterExtents)[] instancedPlacements = [];
	int instancedCount;
	float[] lodScale = [], lodFallback = [];

	// From these on, aggregates and meshes of a resident list the collect left out: the worker culls them as it would have
	int firstHeld, firstHeldMesh;
	float tanHalfFov, screenWidth, lodTexels;
	ViewFrustum frustum;
	SizeCull sizeCull;
	TextureSizes textureSizes;
	Vector3 camera;

	// Whether a sizing runs on the pool now: this queued as its own work item, so starting one allocates no task
	volatile bool running;
	Exception failure;

	/// <summary>Report a fault once, without invoking the host from the worker.</summary>
	internal Exception TakeFailure() => System.Threading.Interlocked.Exchange( ref failure, null );

	/// <summary>Whether a sizing runs on a worker now: <see cref="Start"/> does nothing until it's done.</summary>
	public bool Running => running;

	void System.Threading.IThreadPoolWorkItem.Execute()
	{
		try
		{
			Size();
		}
		catch ( Exception error )
		{
			Array.Clear( aggregates, 0, count );
			Array.Clear( meshes, 0, meshCount );
			Array.Clear( instancedModels, 0, instancedCount );
			Array.Clear( instancedPlacements, 0, instancedCount );
			working.Clear();
			System.Threading.Interlocked.Exchange( ref failure, error );
		}
		finally
		{
			running = false;
		}
	}

	// The worker reduces to one maximum per material before publishing. The consumer detaches its answer before callbacks.
	Dictionary<GpuMaterial, int> working = new( ReferenceEqualityComparer.Instance ), answer = new( ReferenceEqualityComparer.Instance );
	Dictionary<GpuMaterial, int> spareAnswer = new( ReferenceEqualityComparer.Instance );
	bool fresh;

	/// <summary>Sizings completed successfully.</summary>
	public int Count { get; private set; }

	/// <summary>Sizings started so far.</summary>
	public int Started { get; private set; }

	/// <summary>
	/// Copy the view and its visible aggregates and size them on a worker; nothing while the last sizing runs. The main
	/// thread's part. With <paramref name="held"/>, the view's resident list whose aggregates and meshes the collect left
	/// out: all of them, which the worker culls itself.
	/// </summary>
	public void Start( RenderWorld world, ViewPass pass, List<int> visible, List<int> meshesVisible = null, bool[] holds = null, AggregateRenderFeature.ResidentList held = null )
	{
		if ( running ) return;
		Started++;

		var objects = world.Objects;
		var objectCenters = world.BoundsCenter;
		var objectExtents = world.BoundsExtents;
		var wanted = visible.Count + (held?.Batches.Count ?? 0);
		if ( aggregates.Length < wanted )
		{
			aggregates = new AggregateObject[wanted];
			centers = new Vector3[wanted];
			extents = new Vector3[wanted];
		}

		count = 0;
		foreach ( var index in visible )
		{
			if ( objects[index] is not AggregateObject { Visible: true, GameLayers: true } aggregate ) continue;
			aggregates[count] = aggregate;
			centers[count] = objectCenters[index];
			extents[count] = objectExtents[index];
			count++;
		}

		firstHeld = count;
		if ( held is not null )
		{
			foreach ( var batch in held.Batches )
			{
				var index = batch.Aggregate.IndexIn( world );
				if ( index < 0 || index >= objects.Length ) continue;
				aggregates[count] = batch.Aggregate;
				centers[count] = objectCenters[index];
				extents[count] = objectExtents[index];
				count++;
			}
		}

		// The resident meshes it sees, which no view prepares
		meshCount = 0;
		if ( meshesVisible is not null && holds is not null )
		{
			if ( meshes.Length < meshesVisible.Count )
			{
				meshes = new MeshInput[meshesVisible.Count];
			}

			foreach ( var index in meshesVisible )
			{
				if ( index >= holds.Length || !holds[index] || objects[index] is not MeshObject mesh ) continue;
				AddMesh( mesh, objectCenters[index], objectExtents[index] );
			}
		}

		instancedCount = 0;
		if ( meshesVisible is not null && holds is not null )
		{
			foreach ( var index in meshesVisible )
			{
				if ( index < holds.Length && holds[index] && objects[index] is InstancedMeshObject instance ) AddInstanced( instance );
			}
		}

		firstHeldMesh = meshCount;
		if ( held is not null )
		{
			var heldMeshes = 0;
			foreach ( var group in held.MeshGroups ) heldMeshes += group.Members.Length;
			foreach ( var order in held.Overlays )
			{
				foreach ( var group in order.Groups ) heldMeshes += group.Members.Length;
			}

			if ( meshes.Length < meshCount + heldMeshes ) Array.Resize( ref meshes, meshCount + heldMeshes );

			foreach ( var group in held.MeshGroups ) AddHeld( world, group, objects, objectCenters, objectExtents );
			foreach ( var order in held.Overlays )
			{
				foreach ( var group in order.Groups ) AddHeld( world, group, objects, objectCenters, objectExtents );
			}
		}

		var lodView = MeshRenderFeature.LodView( pass );
		tanHalfFov = MathF.Tan( lodView.FieldOfView.DegreeToRadian() * 0.5f );
		screenWidth = MeshRenderFeature.LodWidth( pass, lodView );
		lodTexels = MeshRenderFeature.LodTexels( pass );
		frustum = pass.View.Frustum;
		sizeCull = new SizeCull( pass.Root );
		textureSizes = new TextureSizes( pass.View, pass.Root );
		camera = pass.View.Position;
		running = true;
		System.Threading.ThreadPool.UnsafeQueueUserWorkItem( this, preferLocal: false );
	}

	void AddHeld( RenderWorld world, AggregateRenderFeature.MeshGroup group, ReadOnlySpan<RenderObject> objects, ReadOnlySpan<Vector3> objectCenters, ReadOnlySpan<Vector3> objectExtents )
	{
		foreach ( var member in group.Members )
		{
			var index = member.IndexIn( world );
			if ( index < 0 || index >= objects.Length ) continue;
			if ( member is InstancedMeshObject instance )
			{
				AddInstanced( instance );
				continue;
			}

			AddMesh( (MeshObject)member, objectCenters[index], objectExtents[index] );
		}
	}

	void AddMesh( MeshObject mesh, Vector3 center, Vector3 extent )
	{
		if ( mesh.Mesh is not { } model ) return;
		meshes[meshCount++] = new( model, mesh.MaterialOverride, mesh.LodOverride, TextureSizes.LargestScale( mesh.Transform ), center, extent );
	}

	void AddInstanced( InstancedMeshObject instance )
	{
		if ( instance.Mesh is not { } model ) return;
		if ( instancedCount == instancedModels.Length )
		{
			Array.Resize( ref instancedModels, Math.Max( 8, instancedCount * 2 ) );
			Array.Resize( ref instancedPlacements, instancedModels.Length );
		}

		// The placements' arrays are never changed once made, so the worker reads this snapshot
		instancedModels[instancedCount] = model;
		instancedPlacements[instancedCount++] = instance.Placed.ResidentBounds( includeClusters: true );
	}

	// On a worker: each aggregate's size as the CPU's cull works it out, the largest per material
	void Size()
	{
		working.Clear();
		for ( int a = 0; a < count; a++ )
		{
			var aggregate = aggregates[a];
			aggregates[a] = null;
			if ( a >= firstHeld && (!frustum.Intersects( centers[a], extents[a] ) || sizeCull.Culls( centers[a], extents[a] )) ) continue;
			var draws = aggregate.Mesh.DrawsForLod( 0 );
			if ( draws.Length == 0 || draws[0].Material is not { } material ) continue;

			var fragments = aggregate.Fragments;
			var fragmentCenters = aggregate.Centers;
			var fragmentExtents = aggregate.Extents;
			var fallback = textureSizes.ForObject( centers[a], extents[a] ).Fallback;
			var size = 0.0f;
			for ( int i = 0; i < fragments.Length; i++ )
			{
				if ( textureSizes.TrySizeFragment( frustum, sizeCull, fragments[i].UvDensity, fragmentCenters[i], fragmentExtents[i], camera, fallback, out var requested ) )
					size = MathF.Max( size, requested );
			}

			if ( size > 0 ) KeepSize( material, TextureSizes.Clamp( size ) );
		}

		// Resident meshes: each draw of the LOD the CPU would pick, sized as the mesh feature sizes a run's draws
		for ( int m = 0; m < meshCount; m++ )
		{
			var mesh = meshes[m];
			meshes[m] = default;
			if ( m >= firstHeldMesh && (!frustum.Intersects( mesh.Center, mesh.Extent ) || sizeCull.Culls( mesh.Center, mesh.Extent )) ) continue;
			var model = mesh.Model;
			var lod = mesh.LodOverride >= 0 ? Math.Min( mesh.LodOverride, model.LodCount - 1 )
				: LodFor( model, mesh.Center, mesh.Scale );
			var (scale, fallback) = textureSizes.ForObject( mesh.Center, mesh.Extent, mesh.Scale );
			foreach ( ref readonly var draw in model.DrawsForLod( lod ) )
			{
				var material = mesh.Override ?? draw.Material;
				var size = TextureSizes.ForDraw( draw.UvDensity, scale, fallback );
				if ( material is not null && size > 0 ) KeepSize( material, size );
			}
		}

		// Resident instanced objects: the LODs the CPU would pick for the placements in view, each draw sized by the nearest
		// placement that takes its LOD, as the mesh feature sizes a run's draws
		for ( int o = 0; o < instancedCount; o++ )
		{
			var model = instancedModels[o];
			var placement = instancedPlacements[o];
			instancedModels[o] = null;
			instancedPlacements[o] = default;
			var lods = model.LodCount;
			if ( lodScale.Length < lods )
			{
				lodScale = new float[lods];
				lodFallback = new float[lods];
			}

			Array.Fill( lodScale, -1.0f, 0, lods );
			Array.Clear( lodFallback, 0, lods );
			var seen = false;
			for ( int c = 0; c < placement.ClusterCenters.Length; c++ )
			{
				var containment = frustum.Classify( placement.ClusterCenters[c], placement.ClusterExtents[c] );
				if ( containment == Containment.Outside ) continue;
				var first = c * InstancedMeshObject.ClusterSize;
				var end = Math.Min( first + InstancedMeshObject.ClusterSize, placement.Centers.Length );
				for ( int i = first; i < end; i++ )
				{
					var center = placement.Centers[i];
					var extent = placement.Extents[i];
					if ( (containment != Containment.Inside && !frustum.Intersects( center, extent )) || sizeCull.Culls( center, extent ) ) continue;

					var scale = placement.Scales[i];
					var lod = LodFor( model, center, scale );
					textureSizes.AccumulateObject( center, extent, ref lodScale[lod], ref lodFallback[lod], scale );
					seen = true;
				}
			}

			if ( !seen ) continue;
			for ( int lod = 0; lod < lods; lod++ )
			{
				if ( lodScale[lod] == -1.0f && lodFallback[lod] == 0 ) continue;
				foreach ( ref readonly var draw in model.DrawsForLod( lod ) )
				{
					var size = TextureSizes.ForDraw( draw.UvDensity, lodScale[lod], lodFallback[lod] );
					if ( draw.Material is not null && size > 0 ) KeepSize( draw.Material, size );
				}
			}
		}

		lock ( gate )
		{
			(working, answer) = (answer, working);
			fresh = true;
			Count++;
		}
	}

	void KeepSize( GpuMaterial material, int size )
	{
		ref var maximum = ref CollectionsMarshal.GetValueRefOrAddDefault( working, material, out _ );
		if ( size > maximum ) maximum = size;
	}

	int LodFor( RenderMesh model, Vector3 center, float scale )
	{
		if ( model.LodCount <= 1 ) return 0;
		return lodTexels > 0 ? model.LodForScreenSize( lodTexels, scale ) : MeshRenderFeature.LodOf( model, center, scale, camera, tanHalfFov, screenWidth );
	}

	public void Take( Action<GpuMaterial, int> ask )
	{
		Dictionary<GpuMaterial, int> taken;
		lock ( gate )
		{
			if ( !fresh ) return;
			fresh = false;
			taken = answer;
			answer = spareAnswer ?? new( ReferenceEqualityComparer.Instance );
			spareAnswer = null;
		}

		try
		{
			foreach ( var (material, size) in taken ) ask( material, size );
		}
		finally
		{
			taken.Clear();
			lock ( gate ) spareAnswer ??= taken;
		}
	}

	/// <summary>Materials the answer not taken yet names, for tests.</summary>
	internal int Answered
	{
		get
		{
			lock ( gate ) return answer.Count;
		}
	}
}
