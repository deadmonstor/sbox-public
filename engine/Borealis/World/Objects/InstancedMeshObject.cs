namespace Borealis;

/// <summary>
/// One model drawn at many placements as one object: every placement is culled and gets its LOD on its own. A device with
/// resident meshes (<see cref="GpuDevice.DrawsMeshesResident"/>) has its GPU do that and multi-draw them; any view or device
/// that doesn't draw it resident takes the mesh feature's own path, which culls the placements on the CPU and draws each LOD's
/// as one instanced run (MeshRenderFeature.Instances.cs). Nothing per object but a tint and the layer flags, so it can always
/// be resident; a model with a skeleton or a draw that blends isn't drawn.
/// </summary>
public sealed class InstancedMeshObject : RenderObject
{
	RenderMesh mesh;
	Transform[] instances = [];
	Color[] tints = [];
	BBox[] localClusters = [];

	/// <summary>
	/// What to draw. Null draws nothing.
	/// </summary>
	public RenderMesh Mesh
	{
		get => mesh;
		set
		{
			if ( ReferenceEquals( mesh, value ) ) return;
			mesh = value;
			ShadowChanged();
			Replaced();
			UpdateAnimation();
			DrawChanged();
		}
	}

	internal override RenderMesh.LodAnimation MaterialAnimation => mesh is null ? default : mesh.Animation;

	/// <summary>
	/// Placements in this object's space (its <see cref="RenderObject.Transform"/> applies on top).
	/// </summary>
	public int Count => instances.Length;

	/// <summary>
	/// Colour multiplier of every placement. Alpha is ignored.
	/// </summary>
	public Color Tint
	{
		get;
		set
		{
			if ( field.Equals( value ) ) return;
			field = value;
			Changed( WorldNote.Entry );
		}
	} = Color.White;

	/// <summary>
	/// Drawn into shadow maps.
	/// </summary>
	public bool CastShadows
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			ShadowChanged();
		}
	} = true;

	/// <summary>
	/// Can be occlusion culled (inverse of <c>SCENEOBJECTFLAG_NO_OCCLUSION_CULLING</c>): off, the GPU-driven Hi-Z test never
	/// takes its placements (<see cref="Gpu.GpuContext.ResidentMeshes.NoOcclusion"/>). A change is a draw change.
	/// </summary>
	public bool OcclusionCulling
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			DrawChanged();
		}
	} = true;

	/// <summary>
	/// Replace every placement, copying them. <paramref name="tints"/> is a colour per placement (alpha ignored), or empty for none.
	/// </summary>
	public void SetInstances( ReadOnlySpan<Transform> transforms, ReadOnlySpan<Color> tints )
	{
		if ( !tints.IsEmpty && tints.Length != transforms.Length ) throw new ArgumentException( "A tint per transform, or none", nameof( tints ) );
		var oldCount = instances.Length;
		var (first, last) = ChangedPlacements( transforms );
		var moved = oldCount != transforms.Length || first < last;
		var tinted = !this.tints.AsSpan().SequenceEqual( tints );
		if ( !moved && !tinted ) return;
		if ( moved ) instances = transforms.ToArray();
		if ( tinted ) this.tints = tints.ToArray();
		InstancesChanged( oldCount, first, last, moved );
	}

	/// <summary>
	/// <see cref="SetInstances"/> taking the arrays, which the caller never changes after.
	/// </summary>
	internal void Adopt( Transform[] transforms, Color[] tints )
	{
		var oldCount = instances.Length;
		var (first, last) = ChangedPlacements( transforms );
		var moved = oldCount != transforms.Length || first < last;
		var tinted = !this.tints.AsSpan().SequenceEqual( tints );
		if ( !moved && !tinted ) return;
		if ( moved ) instances = transforms;
		this.tints = tints;
		InstancesChanged( oldCount, first, last, moved );
	}

	(int First, int End) ChangedPlacements( ReadOnlySpan<Transform> transforms )
	{
		var first = 0;
		var last = transforms.Length;
		if ( instances.Length == last )
		{
			while ( first < last && instances[first].Equals( transforms[first] ) ) first++;
			while ( first < last && instances[last - 1].Equals( transforms[last - 1] ) ) last--;
		}
		return (first, last);
	}

	void InstancesChanged( int oldCount, int first, int last, bool moved )
	{
		if ( moved )
		{
			Replaced( first, last );
			ShadowChanged();
		}
		else
		{
			Changed( WorldNote.Entry );
		}

		// Whether it has anything to draw decides whether it's a resident member at all
		if ( (oldCount == 0) != (instances.Length == 0) ) DrawChanged();
	}

	/// <summary>
	/// Moved each time the placements or the mesh change: what a kept run of transform entries and a resident owner are made for.
	/// </summary>
	internal int Version { get; private set; }

	/// <summary>
	/// Count a change to the placements, update their bounds and invalidate their kept transform entries.
	/// </summary>
	void Replaced( int first = 0, int last = int.MaxValue )
	{
		Version++;
		dirtyFirst = Math.Min( dirtyFirst, first );
		dirtyEnd = Math.Max( dirtyEnd, last );
		var bounds = default( BBox );
		if ( mesh is not null && instances.Length > 0 )
		{
			var count = (instances.Length - 1) / ClusterSize + 1;
			if ( localClusters.Length < count )
				Array.Resize( ref localClusters, Math.Max( count, localClusters.Length * 2 ) );
			var local = mesh.Bounds;
			var end = (Math.Min( last, instances.Length ) - 1) / ClusterSize + 1;
			for ( int c = first / ClusterSize; c < end; c++ )
			{
				var start = c * ClusterSize;
				var stop = Math.Min( start + ClusterSize, instances.Length );
				var cluster = LocalPlacementBounds( instances[start], local );
				for ( int i = start + 1; i < stop; i++ )
					cluster = cluster.AddBBox( LocalPlacementBounds( instances[i], local ) );
				localClusters[c] = cluster;
			}

			bounds = localClusters[0];
			for ( int c = 1; c < count; c++ ) bounds = bounds.AddBBox( localClusters[c] );
		}

		if ( LocalBounds.Mins.Equals( bounds.Mins ) && LocalBounds.Maxs.Equals( bounds.Maxs ) ) SyncGeometry();
		else LocalBounds = bounds;
		Changed( WorldNote.Entry );
	}

	static BBox LocalPlacementBounds( in Transform transform, in BBox bounds )
	{
		RenderWorld.TransformBounds( RenderWorld.ToMatrix( transform ), bounds, out var center, out var extents );
		return new BBox( center - extents, center + extents );
	}

	/// <summary>
	/// Reusable world placements. Only the world owner rebuilds them, outside recording; resident uploads hold
	/// their own immutable snapshot.
	/// </summary>
	internal sealed class Placement
	{
		Vector3[] centers = [], extents = [];
		float[] scales = [];
		Matrix3x4[] matrices = [];
		Vector3[] clusterCenters = [], clusterExtents = [];
		int count, clusters;
		(Vector3[] Centers, Vector3[] Extents, float[] Scales, Vector3[] ClusterCenters, Vector3[] ClusterExtents) resident;

		public ReadOnlySpan<Vector3> Centers => centers.AsSpan( 0, count );
		public ReadOnlySpan<Vector3> Extents => extents.AsSpan( 0, count );
		public ReadOnlySpan<float> Scales => scales.AsSpan( 0, count );
		public ReadOnlySpan<Vector3> ClusterCenters => clusterCenters.AsSpan( 0, clusters );
		public ReadOnlySpan<Vector3> ClusterExtents => clusterExtents.AsSpan( 0, clusters );
		public int Version = -1, TransformVersion = -1, Revision;
		public Vector3 Center, Extent;

		internal ref readonly Matrix3x4 MatrixAt( int index ) => ref matrices[index];

		internal (Vector3[] Centers, Vector3[] Extents, float[] Scales, Vector3[] ClusterCenters, Vector3[] ClusterExtents) ResidentBounds( bool includeClusters = false )
		{
			lock ( this )
			{
				resident.Centers ??= Centers.ToArray();
				resident.Extents ??= Extents.ToArray();
				resident.Scales ??= Scales.ToArray();
				if ( includeClusters )
				{
					resident.ClusterCenters ??= ClusterCenters.ToArray();
					resident.ClusterExtents ??= ClusterExtents.ToArray();
				}
				return resident;
			}
		}

		internal void Rebuild( InstancedMeshObject obj, int nextCount, int first, int end )
		{
			if ( count != nextCount )
			{
				resident = default;
				count = nextCount;
				clusters = (count + ClusterSize - 1) / ClusterSize;
				first = 0;
				end = count;
			}

			if ( centers.Length < count )
			{
				var capacity = Math.Max( count, centers.Length * 2 );
				centers = new Vector3[capacity];
				extents = new Vector3[capacity];
				scales = new float[capacity];
				matrices = new Matrix3x4[capacity];
			}

			if ( clusterCenters.Length < clusters )
			{
				var capacity = Math.Max( clusters, clusterCenters.Length * 2 );
				clusterCenters = new Vector3[capacity];
				clusterExtents = new Vector3[capacity];
			}

			for ( int i = first; i < end; i++ )
			{
				var world = obj.Transform.ToWorld( obj.instances[i] );
				var matrix = RenderWorld.ToMatrix( world );
				matrices[i] = Matrix3x4.From( matrix );
				RenderWorld.TransformBounds( matrix, obj.mesh.Bounds, out var center, out var extent );
				var scale = world.Scale.Abs();
				var largestScale = MathF.Max( scale.x, MathF.Max( scale.y, scale.z ) );
				if ( resident.Centers is { } heldCenters && !heldCenters[i].Equals( center ) ) resident.Centers = null;
				if ( resident.Extents is { } heldExtents && !heldExtents[i].Equals( extent ) ) resident.Extents = null;
				if ( resident.Scales is { } heldScales && !heldScales[i].Equals( largestScale ) ) resident.Scales = null;
				centers[i] = center;
				extents[i] = extent;
				scales[i] = largestScale;
			}

			for ( int c = first / ClusterSize; c < (end + ClusterSize - 1) / ClusterSize; c++ )
			{
				var start = c * ClusterSize;
				var last = Math.Min( start + ClusterSize, count );
				var min = centers[start] - extents[start];
				var max = centers[start] + extents[start];
				for ( int i = start + 1; i < last; i++ )
				{
					min = Vector3.Min( min, centers[i] - extents[i] );
					max = Vector3.Max( max, centers[i] + extents[i] );
				}
				var clusterCenter = (min + max) * 0.5f;
				var clusterExtent = (max - min) * 0.5f;
				if ( resident.ClusterCenters is { } heldCenters && !heldCenters[c].Equals( clusterCenter ) ) resident.ClusterCenters = null;
				if ( resident.ClusterExtents is { } heldExtents && !heldExtents[c].Equals( clusterExtent ) ) resident.ClusterExtents = null;
				clusterCenters[c] = clusterCenter;
				clusterExtents[c] = clusterExtent;
			}

			Center = Extent = default;
			if ( clusters > 0 )
			{
				var min = clusterCenters[0] - clusterExtents[0];
				var max = clusterCenters[0] + clusterExtents[0];
				for ( int c = 1; c < clusters; c++ )
				{
					min = Vector3.Min( min, clusterCenters[c] - clusterExtents[c] );
					max = Vector3.Max( max, clusterCenters[c] + clusterExtents[c] );
				}
				Center = (min + max) * 0.5f;
				Extent = (max - min) * 0.5f;
			}

			Version = obj.Version;
			TransformVersion = obj.TransformVersion;
			Revision++;
		}

	}

	// Known changed inputs since the reusable cache was built. A parent-transform or mesh change invalidates all.
	int dirtyFirst = int.MaxValue, dirtyEnd;

	/// <summary>Placements per <see cref="Placement.ClusterCenters"/> entry.</summary>
	internal const int ClusterSize = 32;

	Placement placed;

	internal Placement Placed
	{
		get
		{
			var cache = placed ??= new Placement();
			if ( cache.Version == Version && cache.TransformVersion == TransformVersion ) return cache;
			var count = mesh is null ? 0 : instances.Length;
			var first = cache.TransformVersion == TransformVersion ? Math.Min( dirtyFirst, count ) : 0;
			var end = cache.TransformVersion == TransformVersion ? Math.Min( dirtyEnd, count ) : count;
			cache.Rebuild( this, count, first, end );
			dirtyFirst = int.MaxValue;
			dirtyEnd = 0;
			return cache;
		}
	}

	/// <inheritdoc/>
	internal override void WorldBounds( in Matrix matrix, out Vector3 center, out Vector3 extents )
	{
		if ( mesh is null || instances.Length == 0 )
		{
			base.WorldBounds( matrix, out center, out extents );
			return;
		}

		var placement = Placed;
		center = placement.Center;
		extents = placement.Extent;
	}

	/// <summary>
	/// Entries per placement in its kept run: one, or one per draw of every LOD for a model with draw tints, each its own tint.
	/// </summary>
	internal int EntriesPerInstance
	{
		get
		{
			if ( mesh is not { HasDrawTints: true } ) return 1;
			var count = 0;
			for ( int lod = 0; lod < mesh.LodCount; lod++ ) count += mesh.DrawsForLod( lod ).Length;
			return count;
		}
	}

	/// <summary>
	/// Entries of the whole kept run (<see cref="Gpu.TransformBuffer.KeptRunFor"/>).
	/// </summary>
	internal int RunLength => mesh is null ? 0 : instances.Length * EntriesPerInstance;

	/// <summary>
	/// Write every entry of the run into <paramref name="transforms"/>: kept ones from slot <paramref name="first"/>, or frame
	/// entries (<paramref name="kept"/> off), which the buffer gives one after another, the first at <paramref name="first"/>.
	/// </summary>
	internal void WriteEntries( Gpu.TransformBuffer transforms, int first, bool kept )
	{
		var tint = Tint;
		var placement = Placed;
		var tinted = mesh.HasDrawTints;
		for ( int i = 0; i < instances.Length; i++ ) first = WritePlacementEntries( transforms, placement, i, first, tint, tinted, kept );
	}

	/// <summary>Append the frame entries of one visible placement when no persistent run is available.</summary>
	internal int WritePlacement( Gpu.TransformBuffer transforms, Placement placement, int index )
	{
		var first = transforms.FrameBase + transforms.Count;
		WritePlacementEntries( transforms, placement, index, first, Tint, mesh.HasDrawTints, false );
		return first;
	}

	int WritePlacementEntries( Gpu.TransformBuffer transforms, Placement placement, int index, int slot, Color tint, bool tinted, bool kept )
	{
		ref readonly var matrix = ref placement.MatrixAt( index );
		var own = tints.Length == 0 ? new Color( tint.r, tint.g, tint.b ) : new Color( tint.r * tints[index].r, tint.g * tints[index].g, tint.b * tints[index].b );
		if ( !tinted )
		{
			Put( slot, matrix, own );
			return slot + 1;
		}

		// A tint per draw, as a mesh with draw tints has (TransformBuffer.TintedSlotsFor).
		for ( int lod = 0; lod < mesh.LodCount; lod++ )
		{
			foreach ( ref readonly var draw in mesh.DrawsForLod( lod ) )
			{
				var drawTint = draw.Tint ?? Vector3.One;
				Put( slot++, matrix, new Color( own.r * drawTint.x, own.g * drawTint.y, own.b * drawTint.z ) );
			}
		}
		return slot;

		void Put( int at, in Matrix3x4 matrix, Color color )
		{
			if ( kept ) transforms.WriteKept( at, matrix, color );
			else transforms.Add( matrix, color );
		}
	}
}
