using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Nav.Build;

namespace Nav;

public sealed partial class NavBuildCache
{
	readonly Storage? disk;

	/// <summary>
	/// Also reuse committed builds from previous runs. Give each codec its own directory.
	/// Builders read on demand; call <see cref="Flush"/> off the owner thread after a load to write.
	/// </summary>
	public NavBuildCache( long maxBytes, in NavCodec codec, string directory ) : this( maxBytes, codec )
	{
		disk = new Storage( directory );
	}

	/// <summary>
	/// Writes newly built entries still in the cache as one batch. Keeps up to eight batches of
	/// 32 MiB each. Storage failures leave the in-memory cache usable.
	/// </summary>
	public void Flush()
	{
		if ( disk == null ) return;
		lock ( disk )
		{
			List<Entry>? pending = null;
			lock ( entries )
			{
				for ( var node = recent.Last; node != null; node = node.Previous )
				{
					if ( !node.Value.Pending ) continue;
					node.Value.Pending = false;
					(pending ??= new()).Add( node.Value );
				}
			}
			if ( pending != null ) disk.Write( pending );
		}
	}

	// A batch has a fixed-size index entry per build, then independently checksummed records.
	// Only the indices are read on first use. A concurrent replacement can at worst miss: each
	// record also carries its input key under the checksum.
	sealed class Storage( string directory )
	{
		const int Version = 1, Slots = 8, MaxBatch = 32 << 20, MaxRecord = 4 << 20;
		const int HeaderBytes = 8, IndexBytes = SHA256.HashSizeInBytes + 8;
		readonly record struct Location( string Path, DateTime Written, int Offset, int Length );
		readonly Dictionary<Key, Location> index = new();
		bool indexed;
		int next;

		string PathOf( int slot ) => Path.Combine( directory, $"{slot}.navcache" );
		static bool Unavailable( Exception e ) => e is IOException or UnauthorizedAccessException or InvalidDataException;

		void Index()
		{
			var oldest = DateTime.MaxValue;
			Span<byte> key = stackalloc byte[SHA256.HashSizeInBytes];
			for ( int slot = 0; slot < Slots; slot++ )
			{
				try
				{
					var path = PathOf( slot );
					var info = new FileInfo( path );
					var time = info.Exists ? info.LastWriteTimeUtc : DateTime.MinValue;
					if ( time < oldest ) (oldest, next) = (time, slot);
					if ( !info.Exists ) continue;
					using var file = File.Open( path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete );
					using var reader = new BinaryReader( file );
					long size = file.Length;
					if ( size > MaxBatch || reader.ReadInt32() != Version ) continue;
					int count = reader.ReadInt32();
					if ( (uint)count > MaxEntries || HeaderBytes + IndexBytes * count > size ) continue;
					for ( int i = 0; i < count; i++ )
					{
						file.ReadExactly( key );
						int offset = reader.ReadInt32(), length = reader.ReadInt32();
						if ( length is < 64 or > MaxRecord || offset < HeaderBytes + IndexBytes * count || offset > size - length ) continue;
						var id = MemoryMarshal.Read<Key>( key );
						if ( !index.TryGetValue( id, out var other ) || other.Written < time ) index[id] = new( path, time, offset, length );
					}
				}
				catch ( Exception e ) when ( Unavailable( e ) ) { }
			}
			indexed = true;
		}

		internal bool TryRead( NavBuildCache cache, NavBuilder builder, TileJob job, in BuildConfig config, Key key, out Tile? tile )
		{
			tile = null;
			Location location;
			lock ( index )
			{
				if ( !indexed ) Index();
				if ( !index.TryGetValue( key, out location ) ) return false;
			}

			var buffer = ArrayPool<byte>.Shared.Rent( location.Length );
			try
			{
				var data = buffer.AsSpan( 0, location.Length );
				using ( var file = File.Open( location.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete ) )
				{
					file.Position = location.Offset;
					file.ReadExactly( data );
				}
				Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
				SHA256.HashData( data[..^digest.Length], digest );
				if ( !digest.SequenceEqual( data[^digest.Length..] ) || MemoryMarshal.Read<Key>( data ) != key ) return false;
				return Entry.Read( cache, builder, job, config, key, data[digest.Length..^digest.Length], out tile );
			}
			catch ( Exception e ) when ( Unavailable( e ) ) { return false; }
			finally { ArrayPool<byte>.Shared.Return( buffer ); }
		}

		internal void Write( List<Entry> entries )
		{
			try
			{
				Directory.CreateDirectory( directory );
				var temp = Path.Combine( directory, "batch.tmp" );
				var output = new ArrayBufferWriter<byte>();
				using ( var file = File.Open( temp, FileMode.Create, FileAccess.Write, FileShare.None ) )
				{
					using var writer = new BinaryWriter( file );
					file.Position = HeaderBytes + entries.Count * IndexBytes;
					var records = new List<(Key Key, int Offset, int Length)>( entries.Count );
					Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
					foreach ( var entry in entries )
					{
						if ( entry.Bytes > MaxRecord ) continue;
						output.ResetWrittenCount();
						entry.Write( output );
						int size = output.WrittenCount + digest.Length;
						if ( size > MaxRecord || file.Position + size > MaxBatch ) continue;
						records.Add( (entry.Key, (int)file.Position, size) );
						SHA256.HashData( output.WrittenSpan, digest );
						file.Write( output.WrittenSpan );
						file.Write( digest );
					}
					if ( records.Count == 0 ) return;
					file.Position = 0;
					writer.Write( Version );
					writer.Write( records.Count );
					foreach ( var (key, offset, length) in records )
					{
						MemoryMarshal.Write( digest, in key );
						file.Write( digest );
						writer.Write( offset );
						writer.Write( length );
					}
				}
				lock ( index )
				{
					File.Move( temp, PathOf( next ), true );
					index.Clear();
					indexed = false;
				}
			}
			catch ( Exception e ) when ( Unavailable( e ) ) { }
		}
	}
}
