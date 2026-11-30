using System.Numerics;

namespace Borealis.Backend.Meshlets;

/// <summary>The distinct original indices of a range, ordered so meshoptimizer's local index order remains stable.</summary>
internal readonly struct VertexRemap( ScratchPools scratch, uint first, int count, uint[] source ) : IDisposable
{
	public int Count => count;
	public uint Source( uint local ) => source is null ? first + local : source[local];
	public int Local( uint index ) => source is null ? (int)(index - first) : Array.BinarySearch( source, 0, count, index );

	public void Dispose()
	{
		if ( source is not null ) scratch.Return( source );
	}

	public static VertexRemap Make( ReadOnlySpan<uint> indices, ScratchPools scratch )
	{
		if ( indices.IsEmpty ) return default;
		uint first = uint.MaxValue, last = 0;
		foreach ( var index in indices )
		{
			first = Math.Min( first, index );
			last = Math.Max( last, index );
		}

		var span = (long)last - first + 1;
		if ( span <= indices.Length )
		{
			var words = (int)((span + 31) / 32);
			var rented = words > 64 ? scratch.Rent<uint>( words ) : null;
			Span<uint> bits = rented is null ? stackalloc uint[words] : rented.AsSpan( 0, words );
			bits.Clear();
			try
			{
				foreach ( var index in indices )
				{
					var offset = index - first;
					bits[(int)(offset >> 5)] |= 1u << (int)offset;
				}

				var count = 0;
				foreach ( var word in bits ) count += BitOperations.PopCount( word );
				if ( count == span ) return new( scratch, first, count, null );

				var source = scratch.Rent<uint>( count );
				var at = 0;
				for ( int i = 0; i < words; i++ )
				{
					for ( var word = bits[i]; word != 0; word &= word - 1 )
						source[at++] = first + (uint)(i * 32 + BitOperations.TrailingZeroCount( word ));
				}
				return new( scratch, first, count, source );
			}
			finally
			{
				if ( rented is not null ) scratch.Return( rented );
			}
		}

		// A sparse span never sizes scratch by its unreferenced vertices.
		var sorted = scratch.Rent<uint>( indices.Length );
		indices.CopyTo( sorted );
		sorted.AsSpan( 0, indices.Length ).Sort();
		var unique = 1;
		for ( int i = 1; i < indices.Length; i++ )
		{
			if ( sorted[i] != sorted[unique - 1] ) sorted[unique++] = sorted[i];
		}
		return new( scratch, first, unique, sorted );
	}
}
