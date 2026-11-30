using System.Runtime.InteropServices;

namespace Borealis.Features;

/// <summary>
/// <see cref="InstancedMeshObject"/>s a view's resident list doesn't draw (a device without resident meshes, a view with CPU
/// occlusion culling or a debug view, an object whose slot run isn't made yet): each placement is culled against the view
/// and takes the LOD its size picks, then every LOD's placements draw as one instanced run in the opaque list, as a mesh's
/// instances do. Nothing about a placement is lost to the path: the same frustum and size culls, the same LOD rule.
/// </summary>
internal sealed partial class MeshRenderFeature
{
	/// <summary>What the feature keeps of each instanced object a frame, by world index.</summary>
	struct InstanceState
	{
		public InstancedMeshObject Object;

		/// <summary>The frame (<see cref="TransformBuffer.Generation"/>) its entries were found for, and their first slot.</summary>
		public int Generation, First;

		/// <summary>The root view's LOD for a placement, valid only when its stamp equals the transform generation.</summary>
		public byte[] Lods;
		public int[] LodStamps;
	}

	InstanceState[] instanceStates = [];

	// Single-view survivors, in placement order; group only these ids by LOD after culling.
	int[] drawnPlacements = [];
	byte[] drawnLods = [];
	uint[] instanceIds = [];
	int[] lodCounts = [], lodStarts = [];
	float[] lodScale = [], lodFallback = [];
	readonly Dictionary<(int Object, int Placement), int> framePlacementSlots = new();
	int placementSlotsGeneration = -1;

	/// <summary>Placements the CPU path culled since the feature was made - for tests.</summary>
	internal int InstancesCulled { get; private set; }

	/// <summary>
	/// Add a run per LOD of every visible instanced object this view's resident list doesn't draw to <paramref name="runs"/>
	/// (the opaque list), writing instance ids after the list's own.
	/// </summary>
	void EmitInstances( RenderWorld world, ViewPass pass, TransformBuffer transforms, List<int> indices, List<Run> runs, Vector3 camera, float tanHalfFov, float screenWidth, in TextureSizes textures )
	{
		var objects = world.Objects;
		var shadow = pass.IsShadow;
		var frustum = pass.View.Frustum;
		var size = pass.KeepsSmallCasters ? default : SizeCull.ForPass( pass );
		var sphere = pass.LightSphere;
		var texels = LodTexels( pass );
		var splits = pass.SplitsLods;
		if ( instanceStates.Length < objects.Length ) Array.Resize( ref instanceStates, Math.Max( objects.Length, instanceStates.Length * 2 ) );

		foreach ( var index in CollectionsMarshal.AsSpan( indices ) )
		{
			var obj = (InstancedMeshObject)objects[index];
			if ( obj.Mesh is not { IsSkinned: false } model || obj.Count == 0 || obj.LayerMatch != LayerMatch.None || (!shadow && !obj.GameLayers) ) continue;

			var placement = obj.Placed;
			var count = placement.Centers.Length;
			if ( !ReferenceEquals( instanceStates[index].Object, obj ) ) instanceStates[index] = new InstanceState { Object = obj, Generation = -1 };
			ref var state = ref instanceStates[index];
			var lodCount = model.LodCount;

			// Share only root camera LODs. A local shadow or texel-sized view selects its own.
			byte[] lods = null;
			int[] lodStamps = null;
			if ( texels <= 0 && sphere is null && lodCount > 1 )
			{
				if ( state.Lods is null || state.Lods.Length < count )
				{
					state.Lods = new byte[count];
					state.LodStamps = new int[count];
					Array.Fill( state.LodStamps, -1 );
				}
				lods = state.Lods;
				lodStamps = state.LodStamps;
			}

			if ( lodCounts.Length < lodCount )
			{
				lodCounts = new int[lodCount];
				lodStarts = new int[lodCount];
				lodScale = new float[lodCount];
				lodFallback = new float[lodCount];
			}

			Array.Clear( lodCounts, 0, lodCount );
			Array.Fill( lodScale, -1.0f, 0, lodCount );
			Array.Clear( lodFallback, 0, lodCount );
			var centers = placement.Centers;
			var extents = placement.Extents;
			var scales = placement.Scales;
			var clusterCenters = placement.ClusterCenters;
			var clusterExtents = placement.ClusterExtents;
			var drawn = 0;
			for ( int c = 0; c < clusterCenters.Length; c++ )
			{
				var start = c * InstancedMeshObject.ClusterSize;
				var end = Math.Min( start + InstancedMeshObject.ClusterSize, count );

				// A cluster outside the view has every placement outside; one inside has every placement inside
				var containment = frustum.Classify( clusterCenters[c], clusterExtents[c] );
				if ( containment == Culling.Containment.Outside ) continue;

				var inside = containment == Culling.Containment.Inside;
				for ( int i = start; i < end; i++ )
				{
					var center = centers[i];
					var extent = extents[i];
					if ( (!inside && !frustum.Intersects( center, extent )) || size.Culls( center, extent ) || (sphere is { } s && center.Distance( s.Center ) - extent.Length > s.Radius) ) continue;

					var lod = 0;
					if ( lodCount > 1 )
					{
						if ( texels > 0 ) lod = model.LodForScreenSize( texels, scales[i] );
						else if ( lods is null ) lod = LodOf( model, center, scales[i], camera, tanHalfFov, screenWidth );
						else if ( lodStamps[i] == transforms.Generation ) lod = lods[i];
						else
						{
							lod = LodOf( model, center, scales[i], camera, tanHalfFov, screenWidth );
							lods[i] = (byte)lod;
							lodStamps[i] = transforms.Generation;
						}
					}

					// The cache and what's drawn over it each take their LODs of an object that animates some (ViewPass.SplitsLods)
					if ( splits && !pass.DrawsLod( obj, lod ) ) continue;

					if ( drawn == drawnPlacements.Length )
					{
						Array.Resize( ref drawnPlacements, Math.Max( 64, drawn * 2 ) );
						Array.Resize( ref drawnLods, drawnPlacements.Length );
					}
					drawnPlacements[drawn] = i;
					drawnLods[drawn] = (byte)lod;
					lodCounts[lod]++;
					textures.AccumulateObject( center, extent, ref lodScale[lod], ref lodFallback[lod], scales[i] );
					drawn++;
				}
			}

			InstancesCulled += count - drawn;
			if ( drawn == 0 ) continue;
			var first = FirstSlot( obj, index, world, transforms );
			if ( first < 0 && placementSlotsGeneration != transforms.Generation )
			{
				placementSlotsGeneration = transforms.Generation;
				framePlacementSlots.Clear();
			}

			// Ids grouped by LOD: each LOD's slice starts where the one before ends
			if ( instanceIds.Length < drawn ) instanceIds = new uint[Math.Max( drawn, instanceIds.Length * 2 )];
			var at = 0;
			for ( int lod = 0; lod < lodCount; lod++ )
			{
				lodStarts[lod] = at;
				at += lodCounts[lod];
			}

			var per = obj.EntriesPerInstance;
			for ( int i = 0; i < drawn; i++ )
			{
				var placementIndex = drawnPlacements[i];
				var slot = first + placementIndex * per;
				if ( first < 0 )
				{
					ref var saved = ref CollectionsMarshal.GetValueRefOrAddDefault( framePlacementSlots, (index, placementIndex), out var exists );
					if ( !exists ) saved = obj.WritePlacement( transforms, placement, placementIndex );
					slot = saved;
				}
				instanceIds[lodStarts[drawnLods[i]]++] = (uint)slot;
			}

			at = 0;
			for ( int lod = 0; lod < lodCount; lod++ )
			{
				var length = lodCounts[lod];
				if ( length == 0 ) continue;

				var bin = BinFor( new BinKey( model, lod, null, false, DrawFilter.Opaque, null, null, null, false, false, false, null, false ) );
				bin.Used = mainPrepares;
				var ids = instanceIds.AsSpan( at, length );
				int start;
				if ( bin.Tinted )
				{
					// A block of ids per draw, each draw's own tint entry
					start = transforms.InstanceCount;
					var offset = model.TintOffsetForLod( lod );
					var lodDraws = model.DrawsForLod( lod ).Length;
					for ( int d = 0; d < lodDraws; d++ )
					{
						foreach ( var id in ids ) transforms.AddInstance( (int)id + offset + d );
					}
				}
				else
				{
					start = transforms.AddInstances( ids );
				}

				runs.Add( new Run( bin, start, length, -1, lodScale[lod], lodFallback[lod] ) );
				at += length;
			}
		}
	}

	/// <summary>
	/// An instanced object's kept run this frame, or -1 when each view appends only the placements it draws.
	/// </summary>
	int FirstSlot( InstancedMeshObject obj, int index, RenderWorld world, TransformBuffer transforms )
	{
		ref var state = ref instanceStates[index];
		if ( ReferenceEquals( state.Object, obj ) && state.Generation == transforms.Generation ) return state.First;

		var first = transforms.KeptRunFor( index, obj, obj.RunLength, world.EntryVersions[index], out var write );
		if ( first >= 0 )
		{
			if ( write ) obj.WriteEntries( transforms, first, true );
		}

		state.Generation = transforms.Generation;
		state.First = first;
		return first;
	}

	/// <summary>
	/// The LOD of a placement with this scale at <paramref name="center"/>, as <see cref="ChooseLod"/> picks a mesh's.
	/// </summary>
	internal static int LodOf( RenderMesh model, Vector3 center, float scale, Vector3 camera, float tanHalfFov, float screenWidth )
	{
		var distance = center.Distance( camera );
		var screenSize = distance < 0.5f ? 1.0f : Math.Clamp( 0.5f / (distance * tanHalfFov), 0, 1 );
		return model.LodForScreenSize( screenSize * screenWidth, scale );
	}
}
