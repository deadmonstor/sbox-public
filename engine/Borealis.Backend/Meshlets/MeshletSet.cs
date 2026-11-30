using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Backend.Meshlets;

/// <summary>How meshes are cut into meshlets: at most this many vertices and triangles each.</summary>
internal readonly record struct MeshletConfig( int MaxVertices = 64, int MaxTriangles = 124 )
{
	/// <summary>meshoptimizer's defaults, which <c>-meshlets 64x124</c> names.</summary>
	public static MeshletConfig Default => new( 64, 124 );

	/// <summary>
	/// A config from <c>VxT</c> (<c>64x124</c>, <c>32x32</c>); the default for anything else. meshoptimizer takes triangle
	/// counts that are multiples of 4; a meshlet record holds at most 255.
	/// </summary>
	public static MeshletConfig Parse( string text )
	{
		var parts = text?.Split( 'x' );
		return parts is [var v, var t] && int.TryParse( v, out var vertices ) && int.TryParse( t, out var triangles ) && vertices is >= 3 and <= 256 && triangles is >= 4 and <= 252 && triangles % 4 == 0
			? new MeshletConfig( vertices, triangles )
			: Default;
	}

	public override string ToString() => $"{MaxVertices}x{MaxTriangles}";
}

/// <summary>
/// The meshlets of one index range: what Borealis builds at load (<see cref="MeshletBuilder"/>) or the resource compiler
/// cooked into the model (<see cref="FromCooked"/>). <see cref="IndexSpan"/> are the range's own index values in meshlet
/// order, each triangle's corners in their order (its first vertex is what the visibility ids name); each meshlet's
/// triangles are a run of them.
/// </summary>
internal sealed class MeshletSet
{
	/// <summary>Bytes of a <see cref="MeshletRecord"/>.</summary>
	public const int RecordBytes = MeshletRecord.Size;

	/// <summary>
	/// The array the indices are in: exactly them, or for one read from the cache a <see cref="ScratchPool{T}"/> array that
	/// may be longer, given back by <see cref="DropIndices"/>. Null once dropped.
	/// </summary>
	public uint[] Indices => indices;

	uint[] indices;

	/// <summary>How many indices: <see cref="Indices"/>' length unless it's pooled.</summary>
	public int IndexCount { get; private init; }

	/// <summary>The indices, until <see cref="DropIndices"/>.</summary>
	public ReadOnlySpan<uint> IndexSpan => Indices.AsSpan( 0, IndexCount );

	bool pooled;

	// Where a pooled set's indices go back, and the pools its own scratch comes from
	ScratchPools scratch = ScratchPools.Shared;

	/// <summary>A set of exactly these indices.</summary>
	public MeshletSet( uint[] indices, MeshletRecord[] meshlets )
	{
		this.indices = indices;
		IndexCount = indices.Length;
		Meshlets = meshlets;
	}

	/// <summary>
	/// A set of the first <paramref name="count"/> of an array from <paramref name="scratch"/> (by default
	/// <see cref="ScratchPools.Shared"/>), which it takes and gives back there.
	/// </summary>
	public static MeshletSet Pooled( uint[] indices, int count, MeshletRecord[] meshlets, ScratchPools scratch = null ) => new( indices, meshlets ) { IndexCount = count, pooled = true, scratch = scratch ?? ScratchPools.Shared };

	/// <summary>
	/// Let the indices go once they're staged (only <see cref="IndexCount"/> and the records are read after): a pooled
	/// array goes back for the next range's read, once however often (and from whichever threads) it's called: given back
	/// twice, two builders would later share it.
	/// </summary>
	public void DropIndices()
	{
		if ( Interlocked.Exchange( ref indices, null ) is { } dropped && pooled ) scratch.Return( dropped );
	}
	public MeshletRecord[] Meshlets { get; }

	/// <summary>Whether the range's indices are already in this order where they're drawn from (cooked): nothing to rewrite.</summary>
	public bool InPlace { get; init; }

	/// <summary>
	/// A cooked range's set: its indices as stored (already in meshlet order) and its records, or null when they aren't
	/// one run covering every triangle once, cut no larger than <paramref name="config"/>.
	/// </summary>
	public static MeshletSet FromCooked( uint[] indices, ReadOnlySpan<byte> records, MeshletConfig config )
	{
		if ( records.Length == 0 || records.Length % RecordBytes != 0 ) return null;
		var meshlets = MemoryMarshal.Cast<byte, MeshletRecord>( records ).ToArray();
		uint next = 0;
		foreach ( ref readonly var meshlet in meshlets.AsSpan() )
		{
			if ( meshlet.FirstTriangle != next || meshlet.TriangleCount == 0 || meshlet.TriangleCount > config.MaxTriangles ) return null;
			next += meshlet.TriangleCount;
		}

		return next * 3 == indices.Length ? new MeshletSet( indices, meshlets ) { InPlace = true } : null;
	}

	/// <summary>Triangles in the range.</summary>
	public int Triangles => IndexCount / 3;

	/// <summary>
	/// Each meshlet's own vertices and triangles, for a mesh shader: its distinct index values in the order its triangles
	/// first use them, and each triangle's corners as positions in that list.
	/// </summary>
	public MeshletLocal Local()
	{
		var indices = IndexSpan;
		using var remap = VertexRemap.Make( indices, scratch );
		// Per distinct index, the last meshlet that numbered it (plus one) and its number there.
		var seen = scratch.Rent<int>( remap.Count );
		var number = scratch.Rent<byte>( remap.Count );
		var vertices = scratch.Rent<uint>( indices.Length );
		try
		{
			seen.AsSpan( 0, remap.Count ).Clear();
			var vertexCount = 0;
			var triangles = new uint[Triangles];
			var first = new int[Meshlets.Length];
			var counts = new int[Meshlets.Length];
			for ( int m = 0; m < Meshlets.Length; m++ )
			{
				ref readonly var meshlet = ref Meshlets[m];
				first[m] = vertexCount;
				for ( var t = meshlet.FirstTriangle; t < meshlet.FirstTriangle + meshlet.TriangleCount; t++ )
				{
					uint packed = 0;
					for ( int c = 0; c < 3; c++ )
					{
						var index = indices[(int)(t * 3 + c)];
						var at = remap.Local( index );
						if ( seen[at] != m + 1 )
						{
							if ( vertexCount - first[m] > byte.MaxValue ) throw new InvalidOperationException( "A meshlet with more than 256 vertices" );
							seen[at] = m + 1;
							number[at] = (byte)(vertexCount - first[m]);
							vertices[vertexCount++] = index;
						}

						packed |= (uint)number[at] << (c * 8);
					}

					triangles[t] = packed;
				}

				counts[m] = vertexCount - first[m];
			}

			return new MeshletLocal { Vertices = vertices.AsSpan( 0, vertexCount ).ToArray(), Triangles = triangles, FirstVertex = first, VertexCount = counts };
		}
		finally
		{
			scratch.Return( seen );
			scratch.Return( number );
			scratch.Return( vertices );
		}
	}

	/// <summary>
	/// The lowest first corner (a triangle's first index, which a visibility id names it by) and how many values from it to
	/// the highest; (0, 0) without triangles.
	/// </summary>
	public (uint Low, uint Span) FirstCorners()
	{
		var triangles = Triangles;
		uint low = uint.MaxValue, high = 0;
		for ( int t = 0; t < triangles; t++ )
		{
			low = Math.Min( low, IndexSpan[t * 3] );
			high = Math.Max( high, IndexSpan[t * 3] );
		}

		return triangles == 0 ? (0, 0) : (low, high - low + 1);
	}

	/// <summary>
	/// The range's triangles by first corner, which a visibility id names a triangle by (its provoking vertex): for each index
	/// value from the lowest first corner to the highest, where its triangles start, then one more for the end; then each
	/// triangle's number in meshlet order, grouped by first corner. Sparse tables prefix these same runs with a unique
	/// key count and sorted first-corner keys instead of indexing the whole span directly.
	/// </summary>
	public MeshletCorners Corners( int maxWords = int.MaxValue )
	{
		var triangles = Triangles;
		if ( triangles == 0 ) return null;
		var (low, spanValues) = FirstCorners();
		if ( spanValues == 0 ) return null;
		if ( spanValues > 2L * triangles + 1 || (long)spanValues + 1 + triangles > maxWords )
			return SparseCorners( low, spanValues, triangles, maxWords );
		var span = (int)spanValues;
		var words = new uint[span + 1 + triangles];

		// Counts, then where each value's run starts
		var indices = IndexSpan;
		for ( int t = 0; t < triangles; t++ ) words[indices[t * 3] - low]++;
		uint at = 0;
		for ( int v = 0; v <= span; v++ )
		{
			var count = v < span ? words[v] : 0;
			words[v] = at;
			at += count;
		}

		var next = scratch.Rent<uint>( span );
		try
		{
			words.AsSpan( 0, span ).CopyTo( next );
			for ( int t = 0; t < triangles; t++ ) words[span + 1 + next[indices[t * 3] - low]++] = (uint)t;
		}
		finally
		{
			scratch.Return( next );
		}
		return new MeshletCorners { Words = words, Low = low, Span = (uint)span };
	}

	MeshletCorners SparseCorners( uint low, uint span, int triangles, int maxWords )
	{
		if ( (long)triangles + 4 > maxWords ) return null;
		var sorted = scratch.Rent<ulong>( triangles );
		try
		{
			var indices = IndexSpan;
			var entries = sorted.AsSpan( 0, triangles );
			for ( int t = 0; t < triangles; t++ ) entries[t] = ((ulong)indices[t * 3] << 32) | (uint)t;
			entries.Sort();

			var count = 1;
			for ( int t = 1; t < triangles; t++ )
				if ( entries[t] >> 32 != entries[t - 1] >> 32 ) count++;
			var wordsNeeded = 2L * count + 2 + triangles;
			if ( wordsNeeded > maxWords ) return null;

			var words = new uint[(int)wordsNeeded];
			words[0] = (uint)count;
			var offsetsAt = 1 + count;
			var trianglesAt = offsetsAt + count + 1;
			var key = 0;
			words[1] = (uint)(entries[0] >> 32);
			for ( int t = 0; t < triangles; t++ )
			{
				var corner = (uint)(entries[t] >> 32);
				if ( corner != words[1 + key] )
				{
					key++;
					words[1 + key] = corner;
					words[offsetsAt + key] = (uint)t;
				}
				words[trianglesAt + t] = (uint)entries[t];
			}
			words[offsetsAt + count] = (uint)triangles;
			return new MeshletCorners { Words = words, Low = low, Span = span, Sparse = true };
		}
		finally
		{
			scratch.Return( sorted );
		}
	}
}

/// <summary>A range's triangles by first corner (<see cref="MeshletSet.Corners"/>): the lowest first corner, how many values from it, and the words.</summary>
internal sealed class MeshletCorners
{
	public uint[] Words { get; init; }
	public uint Low { get; init; }
	public uint Span { get; init; }
	public bool Sparse { get; init; }
}

/// <summary>
/// The meshlets of a range as a mesh shader reads them (<see cref="MeshletSet.Local"/>): each meshlet's distinct vertices
/// (index values, meshlet after meshlet) and, per triangle of the range in meshlet order, its corners' positions among its
/// meshlet's vertices, a byte each (first corner lowest).
/// </summary>
internal sealed class MeshletLocal
{
	public uint[] Vertices { get; init; }
	public uint[] Triangles { get; init; }
	public int[] FirstVertex { get; init; }
	public int[] VertexCount { get; init; }
}
