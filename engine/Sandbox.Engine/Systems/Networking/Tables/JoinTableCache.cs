using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Sandbox.Network;

/// <summary>
/// The previous join's file contents, in the order advertised to this host. Only the host supplies names.
/// </summary>
internal sealed class JoinTableCache
{
	const int MaxEntries = 3072;
	const int MaxBytes = 32 * 1024 * 1024;
	const int MinEntry = 256;
	const int MaxPacks = 16;

	internal readonly record struct Digest( ulong A, ulong B, ulong C, ulong D )
	{
		internal static Digest Of( byte[] bytes )
		{
			Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
			SHA256.HashData( bytes, hash );
			return MemoryMarshal.Read<Digest>( hash );
		}
	}

	readonly string path;
	byte[][] contents = [];
	internal byte[] Manifest { get; private set; } = [];
	int hits;

	JoinTableCache( string path ) => this.path = path;

	internal static Task<JoinTableCache> OpenAsync( Connection host )
	{
		if ( AssetDownloadCache.HostFolder is not { } root || HostAssetCache.ServerKey( host ) is not { } key )
			return Task.FromResult<JoinTableCache>( null );

		var cache = new JoinTableCache( Path.Combine( root, "tables", key + ".bin" ) );
		return Task.Run( () =>
		{
			cache.Load();
			return cache;
		} );
	}

	void Load()
	{
		if ( !File.Exists( path ) ) return;
		try
		{
			using var file = File.OpenRead( path );
			using var reader = new BinaryReader( file );
			var count = reader.ReadInt32();
			if ( count is <= 0 or > MaxEntries ) return;

			var data = new byte[count][];
			var manifest = new byte[count * SHA256.HashSizeInBytes];
			var hashes = MemoryMarshal.Cast<byte, Digest>( manifest );
			var remaining = MaxBytes;
			for ( int i = 0; i < count; i++ )
			{
				var length = reader.ReadInt32();
				if ( length < MinEntry || length > StringTable.MaxEntryBytes || length > remaining ) return;
				remaining -= length;
				data[i] = new byte[length];
				file.ReadExactly( data[i] );
				hashes[i] = Digest.Of( data[i] );
			}

			contents = data;
			Manifest = manifest;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { }
	}

	internal sealed class Index
	{
		readonly Dictionary<Digest, int> slots;
		readonly int[] next;

		Index( ReadOnlySpan<Digest> hashes )
		{
			slots = new( hashes.Length );
			for ( int i = 0; i < hashes.Length; i++ )
			{
				if ( slots.TryAdd( hashes[i], i ) ) continue;

				// Identical files can occur under several names. Consume a different slot for each.
				next ??= new int[hashes.Length];
				next[i] = slots[hashes[i]] + 1;
				slots[hashes[i]] = i;
			}
		}

		internal static Index From( byte[] manifest )
		{
			if ( manifest is not { Length: > 0 } || manifest.Length > MaxEntries * SHA256.HashSizeInBytes || manifest.Length % SHA256.HashSizeInBytes != 0 )
				return null;

			return new Index( MemoryMarshal.Cast<byte, Digest>( manifest ) );
		}

		internal bool Take( Digest digest, out int slot )
		{
			if ( !slots.Remove( digest, out slot ) ) return false;
			if ( next is not null && next[slot] != 0 ) slots.Add( digest, next[slot] - 1 );
			return true;
		}
	}

	internal static bool Eligible( byte[] data ) => data.Length is >= MinEntry and <= StringTable.MaxEntryBytes;

	internal byte[] Take( int slot )
	{
		if ( (uint)slot >= contents.Length || contents[slot] is not { } data ) return null;
		contents[slot] = null;
		hits++;
		return data;
	}

	internal void Save( List<StringTable> tables )
	{
		var data = new List<byte[]>();
		var remaining = MaxBytes;
		foreach ( var table in tables )
		{
			if ( !table.CacheOnJoin ) continue;
			foreach ( var entry in table.Entries.Values )
			{
				if ( !Eligible( entry.Data ) || entry.Data.Length > remaining ) continue;
				data.Add( entry.Data );
				remaining -= entry.Data.Length;
				if ( data.Count == MaxEntries ) break;
			}
			if ( data.Count == MaxEntries ) break;
		}

		if ( data.Count == 0 ) return;
		var unchanged = hits == contents.Length && hits == data.Count;
		var destination = path;
		_ = Task.Run( () => Store( destination, unchanged ? null : data ) );
	}

	static void Store( string path, List<byte[]> data )
	{
		try
		{
			if ( data is null )
			{
				File.SetLastWriteTimeUtc( path, DateTime.UtcNow );
				return;
			}

			var folder = Directory.CreateDirectory( Path.GetDirectoryName( path ) );
			var temp = path + "." + Guid.NewGuid().ToString( "N" );
			try
			{
				using ( var writer = new BinaryWriter( File.Create( temp ) ) )
				{
					writer.Write( data.Count );
					foreach ( var bytes in data )
					{
						writer.Write( bytes.Length );
						writer.Write( bytes );
					}
				}
				File.Move( temp, path, overwrite: true );
			}
			finally
			{
				File.Delete( temp );
			}

			foreach ( var old in folder.EnumerateFiles( "*.bin" ).OrderByDescending( f => f.LastWriteTimeUtc ).Skip( MaxPacks ) )
				old.Delete();
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			Log.Trace( $"Couldn't cache join tables: {e.Message}" );
		}
	}
}
