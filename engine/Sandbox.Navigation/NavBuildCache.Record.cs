using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nav.Build;

namespace Nav;

public sealed partial class NavBuildCache
{
	internal sealed partial class Entry
	{
		const int MaxFieldBytes = 8 << 20;

		internal void Write( ArrayBufferWriter<byte> output )
		{
			void Put<T>( T value ) where T : unmanaged
			{
				int size = Unsafe.SizeOf<T>();
				MemoryMarshal.Write( output.GetSpan( size ), in value );
				output.Advance( size );
			}

			void Array<T>( T[] items ) where T : unmanaged
			{
				Put( items.Length );
				output.Write( MemoryMarshal.AsBytes( items.AsSpan() ) );
			}

			void Links( FoundLink[] links )
			{
				Put( links.Length );
				foreach ( ref readonly var link in links.AsSpan() )
				{
					Put( link.Start );
					Put( link.End );
					Put( (byte)((int)link.Kind | (link.Bidirectional ? 2 : 0) | (link.Back ? 4 : 0)) );
				}
			}

			var solid = packedSolid;
			Put( Key );
			Put( used );
			Put( rejected );
			Put( areaHash );
			Put( (byte)((polys != null ? 1 : 0) | (field != null ? 2 : 0) | (solid != null ? 4 : 0) | (found != null ? 8 : 0)) );
			if ( field != null )
			{
				Put( field.SpanCount );
				if ( field.Packed != null )
				{
					Put( field.Checksum );
					Array( field.Packed );
				}
				else
				{
					Put( 0UL );
					Put( field.ByteSize );
					field.WriteTo( output.GetSpan( field.ByteSize ) );
					output.Advance( field.ByteSize );
				}
			}
			if ( solid != null )
			{
				Put( solid.Frame.MinZ );
				Put( solid.Count );
				Put( solid.Checksum );
				Array( solid.Data );
			}
			if ( found != null )
			{
				Put( found.MinZ );
				Links( found.Own );
				Links( found.Seam );
				Links( found.Incoming );
				Array( found.IncomingFrom );
				Array( found.Open );
			}
			if ( polys == null ) return;
			long lastX = 0, lastY = 0;
			MeshAgentType.WriteTile( output, settings, x, y, polys, verts!, 0, ref lastX, ref lastY );
		}

		internal static bool Read( NavBuildCache cache, NavBuilder builder, TileJob job, in BuildConfig config, Key key, ReadOnlySpan<byte> data, out Tile? tile )
		{
			tile = null;
			var mesh = job.Owner!;
			var input = new Reader( data );
			int used = input.Get<int>(), rejected = input.Get<int>();
			ulong areaHash = input.Get<ulong>();
			int flags = input.Get<byte>();
			if ( used < 0 || rejected < 0 || (long)used + rejected > job.Indices.Length / 3 || flags > 15 ) return false;
			if ( ((flags & 2) != 0) != (job.KeepField && areaHash != 0) ) return false;
			if ( (flags & 4) != 0 && !job.KeepSolid || (flags & 8) != 0 && !job.FindLinks ) return false;

			int size = config.FieldSize;
			CachedField? field = null;
			if ( (flags & 2) != 0 )
			{
				int count = input.Get<int>();
				if ( count <= 0 || count > MaxFieldBytes / 6 ) return false;
				field = new CachedField { Size = size, SpanCount = count, Checksum = input.Get<ulong>() };
				var bytes = input.Bytes();
				if ( bytes.Length == field.ByteSize )
				{
					if ( !field.Parse( bytes ) || field.Size != size || field.SpanCount != count ) return false;
				}
				else field.Packed = bytes.ToArray();
				var plain = builder.Unpack( field, mesh.Codec, size );
				if ( plain == null || !ValidField( plain ) ) return false;
				field.OriginZ = plain.OriginZ;
			}

			PackedSolid? solid = null;
			HeldField? held = null;
			if ( (flags & 4) != 0 )
			{
				var frame = config.Frame( job.X, job.Y ) with { MinZ = input.Get<float>() };
				int count = input.Get<int>();
				if ( !float.IsFinite( frame.MinZ ) || (uint)count > MaxFieldBytes / 4 ) return false;
				solid = new PackedSolid( frame, size, count, input.Get<ulong>(), input.Bytes().ToArray() );
				held = solid.Unpack( builder, mesh );
				if ( held == null || !ValidSolid( held, count ) ) return false;
			}

			LinkSet? found = null;
			if ( (flags & 8) != 0 )
			{
				found = new LinkSet
				{
					MinZ = input.Get<float>(), Own = input.Links(), Seam = input.Links(), Incoming = input.Links(),
					IncomingFrom = input.Array<(int, int)>(), Open = input.Array<EdgePoint>()
				};
				if ( !float.IsFinite( found.MinZ ) || found.Incoming.Length != found.IncomingFrom.Length ) return false;
				foreach ( var point in found.Open ) if ( point.X > size * 4 || point.Y > size * 4 ) return false;
				foreach ( var (x, y) in found.IncomingFrom )
				{
					if ( Math.Abs( (long)x - job.X ) > 1 || Math.Abs( (long)y - job.Y ) > 1 || (x, y) == (job.X, job.Y) ) return false;
				}
			}

			if ( (flags & 1) != 0 )
			{
				var reader = new MeshAgentType.BakeReader( input.Left, 0 );
				var tiles = MeshAgentType.ReadTiles( ref reader, mesh.Settings, 1, out var hashes );
				if ( tiles is not { Length: 1 } || reader.Left != 0 || hashes.Length != 0 || tiles[0].X != job.X || tiles[0].Y != job.Y ) return false;
				tile = tiles[0];
			}
			else if ( !input.Left.IsEmpty ) return false;

			job.TrianglesUsed = used;
			job.TrianglesRejected = rejected;
			job.AreaHash = areaHash;
			job.Field = field;
			job.Solid = held;
			job.Found = found;
			job.ToCache = cache.MakeEntry( key, job, tile, solid );
			return true;
		}

		// These indices are trusted by later volume rebuilds and seam jobs.
		static bool ValidField( CachedField field )
		{
			int size = field.Size, span = 0;
			var counts = field.Counts;
			for ( int column = 0; column < size * size; column++ )
			{
				int end = span + counts[column];
				if ( end > field.SpanCount ) return false;
				for ( ; span < end; span++ )
				{
					uint con = field.Cons[span];
					if ( con >> 24 > NavFilter.MaxArea ) return false;
					for ( int d = 0; d < 4; d++ )
					{
						int to = CompactField.Connection( con, d );
						if ( to == BuildConfig.NotConnected ) continue;
						int neighbor = column + (d switch { 0 => -1, 1 => size, 2 => 1, _ => -size });
						if ( (uint)neighbor >= size * size || to >= counts[neighbor] ) return false;
						if ( d == 0 && column % size == 0 || d == 2 && column % size == size - 1 ) return false;
					}
				}
			}
			return span == field.SpanCount;
		}

		static bool ValidSolid( HeldField held, int count )
		{
			int next = 0;
			for ( int row = 0; row < held.Size; row++ )
			{
				if ( held.Rows[row] != next ) return false;
				int previous = 0;
				foreach ( int end in held.Ends.AsSpan( row * held.Size, held.Size ) )
				{
					if ( end < previous ) return false;
					previous = end;
				}
				next += previous;
			}
			return next == count;
		}

		ref struct Reader( ReadOnlySpan<byte> data )
		{
			internal ReadOnlySpan<byte> Left = data;

			internal T Get<T>() where T : unmanaged
			{
				if ( !MemoryMarshal.TryRead<T>( Left, out var value ) ) throw new InvalidDataException();
				Left = Left[Unsafe.SizeOf<T>()..];
				return value;
			}

			ReadOnlySpan<byte> Take( int stride )
			{
				int count = Get<int>();
				if ( (uint)count > Left.Length / stride ) throw new InvalidDataException();
				var bytes = Left[..(count * stride)];
				Left = Left[bytes.Length..];
				return bytes;
			}

			internal ReadOnlySpan<byte> Bytes() => Take( 1 );
			internal T[] Array<T>() where T : unmanaged => MemoryMarshal.Cast<byte, T>( Take( Unsafe.SizeOf<T>() ) ).ToArray();

			internal FoundLink[] Links()
			{
				const int stride = 25;
				var data = Take( stride );
				var links = new FoundLink[data.Length / stride];
				foreach ( ref var link in links.AsSpan() )
				{
					link.Start = MemoryMarshal.Read<Vector3>( data );
					link.End = MemoryMarshal.Read<Vector3>( data[12..] );
					int flags = data[24];
					if ( !Geo.IsFinite( link.Start ) || !Geo.IsFinite( link.End ) || flags is not (0 or 1 or 3 or 4) ) throw new InvalidDataException();
					link.Kind = (LinkKind)(flags & 1);
					link.Bidirectional = (flags & 2) != 0;
					link.Back = (flags & 4) != 0;
					data = data[stride..];
				}
				return links;
			}
		}
	}
}
