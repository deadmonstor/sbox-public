using Sandbox.Internal;
using Sandbox.Network;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Sandbox;

/// <summary>Indices address blocks in canonical manifest order, never client-supplied paths or offsets.</summary>
[Expose]
internal record struct RequestAssetBlocks( string Source, long Version, int[] Indices );

internal sealed class NetworkAssetBlocks
{
	internal const int MaxBatch = 512;
	internal const int BatchBytes = 1024 * 1024;
	internal const int MaxBlocks = 256 * 1024;
	internal const int MinLength = 2048;
	internal const int MaxLength = 32768;
	internal const int EntrySize = sizeof( int ) + 32;

	// Path is null for a missing block. Offset then holds its index on the host.
	internal readonly record struct Location( string Path, long Offset, int Length );

	readonly List<Location> locations = new();
	internal byte[] Bytes { get; private set; }

	// Cut on the contents of a sliding window so an insertion doesn't shift every following block.
	static int BlockLength( ReadOnlySpan<byte> data )
	{
		var limit = Math.Min( data.Length, MaxLength );
		for ( int i = MinLength; i < limit && i <= data.Length - sizeof( ulong ); i++ )
		{
			var window = BinaryPrimitives.ReadUInt64LittleEndian( data[i..] );
			if ( (unchecked( window * 0x9E3779B185EBCA87UL ) >> 51) == 7 ) return i;
		}
		return limit;
	}

	internal static bool CanIndex( NetworkAssetManifest manifest )
	{
		long remaining = 2L << 30;
		foreach ( var file in manifest.Files.Values )
		{
			remaining -= file.Size;
			if ( remaining < 0 ) return false;
		}
		return true;
	}

	internal static NetworkAssetBlocks Build( NetworkAssetManifest manifest, RedirectFileSystem files, CancellationToken token )
	{
		if ( !CanIndex( manifest ) ) return null;
		var result = new NetworkAssetBlocks();
		var output = new ArrayBufferWriter<byte>();
		if ( !Scan( manifest, files, token, ( location, hash ) =>
		{
			result.locations.Add( location );
			var entry = output.GetSpan( EntrySize );
			BinaryPrimitives.WriteInt32LittleEndian( entry, location.Length );
			MemoryMarshal.Write( entry[sizeof( int )..], in hash );
			output.Advance( EntrySize );
		} ) ) return null;
		result.Bytes = output.WrittenSpan.ToArray();
		return result;
	}

	internal static Dictionary<Sha256Digest, Location> Lookup( NetworkAssetManifest manifest, RedirectFileSystem files, CancellationToken token )
	{
		var lookup = new Dictionary<Sha256Digest, Location>();
		return Scan( manifest, files, token, ( location, hash ) => lookup.TryAdd( hash, location ) ) ? lookup : null;
	}

	static bool Scan( NetworkAssetManifest manifest, RedirectFileSystem files, CancellationToken token, Action<Location, Sha256Digest> add )
	{
		int blocks = 0;
		var buffer = ArrayPool<byte>.Shared.Rent( MaxLength * 4 );
		try
		{
			foreach ( var (name, info) in manifest.Files.OrderBy( x => x.Key, StringComparer.Ordinal ) )
			{
				token.ThrowIfCancellationRequested();
				if ( info.Size == 0 ) continue;
				var path = files.GetTarget( "/" + name );
				if ( path is null ) return false;
				using var stream = File.OpenRead( path );
				if ( stream.Length != info.Size ) return false;
				int start = 0, end = 0;
				long offset = 0;
				while ( offset < info.Size )
				{
					token.ThrowIfCancellationRequested();
					if ( ++blocks > MaxBlocks ) return false;
					if ( end - start < MaxLength + sizeof( ulong ) && stream.Position < info.Size )
					{
						buffer.AsSpan( start, end - start ).CopyTo( buffer );
						end -= start;
						start = 0;
						var count = (int)Math.Min( buffer.Length - end, info.Size - stream.Position );
						stream.ReadExactly( buffer.AsSpan( end, count ) );
						end += count;
					}

					var length = BlockLength( buffer.AsSpan( start, end - start ) );
					add( new( path, offset, length ), Sha256Digest.Of( buffer.AsSpan( start, length ) ) );
					start += length;
					offset += length;
				}
			}
			return true;
		}
		finally
		{
			ArrayPool<byte>.Shared.Return( buffer );
		}
	}

	internal int ResponseSize( int[] indices )
	{
		if ( indices.Length == 0 ) return Bytes.Length;
		int previous = -1, size = 0;
		foreach ( var index in indices )
		{
			if ( index <= previous || index >= locations.Count ) return 0;
			size += locations[index].Length;
			if ( size > BatchBytes ) return 0;
			previous = index;
		}
		return size;
	}

	internal byte[] Read( int[] indices, int size )
	{
		var result = new byte[size];
		using var reader = new Reader();
		int offset = 0;
		foreach ( var index in indices )
		{
			var block = locations[index];
			reader.Copy( block, result.AsSpan( offset, block.Length ) );
			offset += block.Length;
		}
		return result;
	}

	internal sealed class Reader : IDisposable
	{
		FileStream stream;

		internal void Copy( Location block, Span<byte> destination )
		{
			if ( stream?.Name != block.Path )
			{
				stream?.Dispose();
				stream = File.OpenRead( block.Path );
			}
			if ( stream.Position != block.Offset ) stream.Position = block.Offset;
			stream.ReadExactly( destination );
		}

		public void Dispose() => stream?.Dispose();
	}
}
