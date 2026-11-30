using V3 = System.Numerics.Vector3;

namespace Borealis.Backend.Meshlets;

/// <summary>
/// Cuts an index range into meshlets with meshoptimizer (<c>meshopt_buildMeshlets</c>, spatial, no cone weight: normal
/// cones cull almost nothing of s&amp;box's world geometry), and bounds each with the box of its vertices.
/// </summary>
internal static unsafe class MeshletBuilder
{
	/// <summary>
	/// The meshlets of <paramref name="indices"/> (index values as stored, vertex <c>baseVertex + index</c> at
	/// <paramref name="position"/>), or null when the range is empty or the library isn't there. <paramref name="pooled"/>
	/// puts the set's indices in a <see cref="ScratchPool{T}"/> array (<see cref="MeshletSet.Pooled"/>), for a store that
	/// drops them once they're staged. Scratch comes from <paramref name="scratch"/>, by default <see cref="ScratchPools.Shared"/>.
	/// </summary>
	public static MeshletSet Build( ReadOnlySpan<uint> indices, Func<int, V3> position, int baseVertex, MeshletConfig config, bool pooled = false, ScratchPools scratch = null )
	{
		if ( indices.IsEmpty || !MeshOptimizer.Available ) return null;
		scratch ??= ScratchPools.Shared;
		using var remap = VertexRemap.Make( indices, scratch );
		var positions = scratch.Rent<V3>( remap.Count );
		try
		{
			for ( int v = 0; v < remap.Count; v++ ) positions[v] = position( baseVertex + (int)remap.Source( (uint)v ) );
			return Build( indices, positions.AsSpan( 0, remap.Count ), remap, config, pooled, scratch );
		}
		finally
		{
			scratch.Return( positions );
		}
	}

	internal static MeshletSet Build( ReadOnlySpan<uint> indices, ReadOnlySpan<V3> positions, in VertexRemap remap, MeshletConfig config, bool pooled, ScratchPools scratch )
	{
		// meshoptimizer is built without its asserts: what it would assert is checked here
		if ( config.MaxVertices is < 3 or > 256 || config.MaxTriangles is < 4 or > 252 || config.MaxTriangles % 4 != 0 )
			throw new ArgumentOutOfRangeException( nameof( config ), config, "3-256 vertices and 4-252 triangles, a multiple of 4: meshoptimizer's limits and a meshlet record's" );
		if ( indices.Length % 3 != 0 ) throw new ArgumentException( "Not whole triangles", nameof( indices ) );
		var count = indices.Length;
		if ( count == 0 || !MeshOptimizer.Available ) return null;
		var vertexCount = remap.Count;
		var bound = (int)MeshOptimizer.BuildMeshletsBound( (nuint)count, (nuint)config.MaxVertices, (nuint)config.MaxTriangles );
		var triangleBytes = checked(count + 3 * Math.Min( bound, count / 3 ));
		var local = scratch.Rent<uint>( count );
		var meshlets = scratch.Rent<MeshOptimizer.Meshlet>( bound );
		var meshletVertices = scratch.Rent<uint>( count );
		var meshletTriangles = scratch.Rent<byte>( triangleBytes );
		try
		{
			for ( int k = 0; k < count; k++ ) local[k] = (uint)remap.Local( indices[k] );

			int built;
			fixed ( MeshOptimizer.Meshlet* m = meshlets )
			fixed ( uint* mv = meshletVertices )
			fixed ( byte* mt = meshletTriangles )
			fixed ( uint* ix = local )
			fixed ( V3* p = positions )
				built = (int)MeshOptimizer.BuildMeshlets( m, mv, mt, ix, (nuint)count, (float*)p, (nuint)vertexCount, 12, (nuint)config.MaxVertices, (nuint)config.MaxTriangles, 0 );

			// Each meshlet's triangles, corners in their order, and the box of its vertices
			var ordered = pooled ? scratch.Rent<uint>( count ) : new uint[count];
			var records = new MeshletRecord[built];
			var next = 0;
			for ( int i = 0; i < built; i++ )
			{
				ref readonly var meshlet = ref meshlets[i];
				var lo = new V3( float.MaxValue );
				var hi = new V3( float.MinValue );
				for ( int k = 0; k < meshlet.VertexCount; k++ )
				{
					var p = positions[(int)meshletVertices[meshlet.VertexOffset + k]];
					lo = V3.Min( lo, p );
					hi = V3.Max( hi, p );
				}

				for ( int k = 0; k < meshlet.TriangleCount * 3; k++ ) ordered[next * 3 + k] = remap.Source( meshletVertices[meshlet.VertexOffset + meshletTriangles[meshlet.TriangleOffset + k]] );
				records[i] = new MeshletRecord { Center = (lo + hi) * 0.5f, Extents = (hi - lo) * 0.5f, FirstTriangle = (uint)next, TriangleCount = meshlet.TriangleCount };
				next += (int)meshlet.TriangleCount;
			}

			// Every triangle in exactly one meshlet, or the range keeps its order and draws whole
			if ( next * 3 == count && count == indices.Length ) return pooled ? MeshletSet.Pooled( ordered, count, records, scratch ) : new MeshletSet( ordered, records );
			if ( pooled ) scratch.Return( ordered );
			return null;
		}
		finally
		{
			scratch.Return( local );
			scratch.Return( meshlets );
			scratch.Return( meshletVertices );
			scratch.Return( meshletTriangles );
		}
	}

	/// <summary>
	/// The cut <see cref="Borealis.Source2.Models.MeshletCooker"/> cooks compiled meshes with: what the builder makes of a
	/// range, as the resource compiler makes it (<c>compilemeshlets.cpp</c>).
	/// </summary>
	public static Borealis.Source2.Models.MeshletCut Cut( MeshletConfig config ) => ( indices, position, baseVertex ) =>
		Build( indices, position, baseVertex, config ) is { } set ? (set.Indices, System.Runtime.InteropServices.MemoryMarshal.AsBytes( set.Meshlets.AsSpan() ).ToArray()) : null;
}
