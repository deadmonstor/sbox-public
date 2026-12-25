using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Nav.Build;

namespace Nav;

/// <summary>
/// A bounded cache of committed builds from triangles. Share across meshes that use
/// the same codec. Tiles, mesh references and connections between tiles are never kept here.
/// </summary>
public sealed partial class NavBuildCache
{
	const int MaxEntries = 4096;
	static readonly Guid buildId = typeof( NavBuildCache ).Module.ModuleVersionId;
	readonly long maxBytes;
	readonly NavCodec codec;
	readonly Dictionary<Key, LinkedListNode<Entry>> entries = new();
	readonly LinkedList<Entry> recent = new();
	long bytes;

	/// <summary>
	/// Limit the retained build data to maxBytes. A codec also allows builds that supply solid
	/// spans for generated links to be kept, without retaining their working arrays.
	/// </summary>
	public NavBuildCache( long maxBytes, in NavCodec codec )
	{
		ArgumentOutOfRangeException.ThrowIfNegative( maxBytes );
		this.maxBytes = maxBytes;
		this.codec = codec;
	}

	internal bool Accepts( in NavCodec other ) => codec.Compress == other.Compress && codec.Decompress == other.Decompress;

	internal readonly record struct Key( ulong A, ulong B, ulong C, ulong D );

	// The geometry is already filtered and transformed. Neighbour probes over the apron belong to
	// this build; seam tasks carried by the same job belong to this mesh alone and run separately.
	static Key Identify( TileJob job )
	{
		using var hash = IncrementalHash.CreateHash( HashAlgorithmName.SHA256 );
		void Add<T>( T value ) where T : unmanaged => hash.AppendData( MemoryMarshal.AsBytes( new ReadOnlySpan<T>( in value ) ) );

		var mesh = job.Owner!;
		Add( buildId );
		Add( job.AgentType );
		Add( mesh.Settings );
		var links = mesh.LinkSettings;
		Add( links.MaxDrop );
		Add( links.MaxJumpDistance );
		Add( links.MaxJumpUp );
		Add( links.Spacing );
		Add( links.DropType );
		Add( links.JumpType );
		Add( links.Insert );
		Add( job.X );
		Add( job.Y );
		Add( job.MinZ );
		Add( job.MaxZ );
		Add( job.KeepField );
		Add( job.FindLinks );
		Add( job.KeepSolid );
		Add( job.Apron );
		Add( job.Around.Length );
		foreach ( var (points, frame, x, y) in job.Around )
		{
			Add( x );
			Add( y );
			Add( frame );
			Add( points.Length );
			hash.AppendData( MemoryMarshal.AsBytes( points.AsSpan() ) );
		}
		Add( job.Volumes.Length );
		foreach ( ref readonly var volume in job.Volumes.AsSpan() )
		{
			Add( volume.Shape );
			Add( volume.Area );
			Add( volume.LocalToWorld );
			Add( volume.A );
			Add( volume.B );
			Add( volume.Radius );
			Add( volume.Margin );
		}
		Add( job.Vertices.Length );
		hash.AppendData( MemoryMarshal.AsBytes( job.Vertices.Span ) );
		hash.AppendData( MemoryMarshal.AsBytes( job.Indices.Span ) );
		Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
		hash.GetHashAndReset( digest );
		return MemoryMarshal.Read<Key>( digest );
	}

	internal bool TryRestore( NavBuilder builder, TileJob job, in BuildConfig config, out Key key, out Tile? tile )
	{
		tile = null;
		key = Identify( job );
		Entry? entry = null;
		lock ( entries )
		{
			if ( entries.TryGetValue( key, out var node ) )
			{
				recent.Remove( node );
				recent.AddLast( node );
				entry = node.Value;
			}
		}
		if ( entry != null ) return entry.Restore( builder, job, out tile );
		return disk != null && disk.TryRead( this, builder, job, config, key, out tile );
	}

	internal Entry? Capture( NavBuilder builder, Key key, TileJob job, Tile? tile )
	{
		PackedSolid? solid = null;
		if ( job.Solid != null )
		{
			if ( codec.IsNone || job.Solid.Size == 0 ) return null;
			solid = PackedSolid.Pack( builder, codec, job.Solid );
			if ( solid == null ) return null;
		}

		var entry = MakeEntry( key, job, tile, solid );
		if ( entry != null && disk != null ) entry.Pending = true;
		return entry;
	}

	Entry? MakeEntry( Key key, TileJob job, Tile? tile, PackedSolid? solid )
	{
		long size = 512 + (tile?.Bytes ?? 0) + (job.Field?.Bytes ?? 0) + (solid?.Data.Length ?? 0);
		if ( job.Found is { } links )
		{
			static long Bytes<T>( T[] array ) where T : unmanaged => Tile.ArrayBytes( array.Length, Unsafe.SizeOf<T>() );
			size += Bytes( links.Own ) + Bytes( links.Open ) + Bytes( links.Seam ) + Bytes( links.Incoming ) + Bytes( links.IncomingFrom );
		}
		return size <= maxBytes ? new Entry( this, key, size, job, tile, solid ) : null;
	}

	void Publish( Entry entry )
	{
		lock ( entries )
		{
			if ( entries.Remove( entry.Key, out var previous ) )
			{
				recent.Remove( previous );
				bytes -= previous.Value.Bytes;
			}
			while ( bytes > maxBytes - entry.Bytes || entries.Count >= MaxEntries )
			{
				var oldest = recent.First!.Value;
				recent.RemoveFirst();
				entries.Remove( oldest.Key );
				bytes -= oldest.Bytes;
			}
			entries.Add( entry.Key, recent.AddLast( entry ) );
			bytes += entry.Bytes;
		}
	}

	// Only the immutable arrays are shared. Each commit gets its own slot, serial, island caches and links.
	internal sealed partial class Entry( NavBuildCache cache, Key key, long bytes, TileJob job, Tile? tile, PackedSolid? solid )
	{
		internal bool Pending;
		readonly NavSettings settings = job.Owner!.Settings;
		readonly int x = job.X, y = job.Y;
		internal readonly Key Key = key;
		internal readonly long Bytes = bytes;
		readonly Poly[]? polys = tile?.Polys;
		readonly Vector3[]? verts = tile?.Verts;
		readonly BvNode[]? tree = tile?.Tree;
		readonly PortalEdge[]? portals = tile?.Portals;
		readonly LinkSet? found = job.Found;
		readonly PackedSolid? packedSolid = solid;
		readonly CachedField? field = job.Field;
		readonly ulong areaHash = job.AreaHash;
		readonly int used = job.TrianglesUsed, rejected = job.TrianglesRejected;

		internal void Publish() => cache.Publish( this );

		internal bool Restore( NavBuilder builder, TileJob target, out Tile? result )
		{
			result = null;
			var mesh = target.Owner!;
			if ( packedSolid != null )
			{
				target.Solid = packedSolid.Unpack( builder, mesh );
				if ( target.Solid == null ) return false;
			}
			if ( polys != null ) result = new Tile( target.X, target.Y, polys, verts!, tree!, portals!, mesh.Settings );
			target.Found = found;
			target.Field = field;
			target.AreaHash = areaHash;
			target.TrianglesUsed = used;
			target.TrianglesRejected = rejected;
			return true;
		}
	}

	// The mesh recycles HeldField arrays as neighbouring tiles settle. Compress only the live spans
	// before commit and restore into a spare from the receiving mesh, never into shared storage.
	internal sealed record PackedSolid( FieldFrame Frame, int Size, int Count, ulong Checksum, byte[] Data )
	{
		static int ByteSize( int size, int count ) => size * sizeof( int ) + size * size * sizeof( ushort ) + count * sizeof( uint );

		internal static PackedSolid? Pack( NavBuilder builder, in NavCodec codec, HeldField field )
		{
			int count = field.Rows[^1] + field.Ends[^1];
			var bytes = builder.Scratch( ByteSize( field.Size, count ) );
			var rows = MemoryMarshal.AsBytes( field.Rows.AsSpan() );
			var ends = MemoryMarshal.AsBytes( field.Ends.AsSpan() );
			rows.CopyTo( bytes );
			ends.CopyTo( bytes[rows.Length..] );
			MemoryMarshal.AsBytes( field.Spans.AsSpan( 0, count ) ).CopyTo( bytes[(rows.Length + ends.Length)..] );
			var data = builder.Compress( codec, bytes, out _ );
			return data == null ? null : new PackedSolid( field.Frame, field.Size, count, Fnv.Checksum( bytes ), data );
		}

		internal HeldField? Unpack( NavBuilder builder, MeshAgentType mesh )
		{
			var bytes = builder.Scratch( ByteSize( Size, Count ) );
			if ( !NavBuilder.Decompress( mesh.Codec, Data, bytes, Checksum ) ) return null;
			var field = HeldField.Reserve( Size, Count, Frame, mesh.TakeSpare() );
			var rows = MemoryMarshal.AsBytes( field.Rows.AsSpan() );
			var ends = MemoryMarshal.AsBytes( field.Ends.AsSpan() );
			bytes[..rows.Length].CopyTo( rows );
			bytes.Slice( rows.Length, ends.Length ).CopyTo( ends );
			bytes[(rows.Length + ends.Length)..].CopyTo( MemoryMarshal.AsBytes( field.Spans.AsSpan() ) );
			return field;
		}
	}
}
