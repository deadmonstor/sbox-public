using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Sandbox.Network;

/// <summary>
/// Cached file contents advertised to this host, followed by a local-only manifest for speculative reads.
/// </summary>
internal sealed class JoinTableCache
{
	const int MaxEntries = 3072;
	const int MaxBytes = 32 * 1024 * 1024;
	const int MinEntry = 256;
	const int MaxPacks = 16;
	const int MaxLargeManifestBytes = 1024 * 1024;
	const long MaxPrecheckBytes = 512 * 1024 * 1024;

	readonly string path;
	byte[][] contents = [];
	internal byte[] Manifest { get; private set; } = [];
	internal NetworkAssetManifest LargeFiles { get; private set; }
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
			if ( count is < 0 or > MaxEntries ) return;

			var data = new byte[count][];
			var manifest = new byte[count * SHA256.HashSizeInBytes];
			var hashes = MemoryMarshal.Cast<byte, Sha256Digest>( manifest );
			var remaining = MaxBytes;
			for ( int i = 0; i < count; i++ )
			{
				var length = reader.ReadInt32();
				if ( length < MinEntry || length > StringTable.MaxEntryBytes || length > remaining ) return;
				remaining -= length;
				data[i] = new byte[length];
				file.ReadExactly( data[i] );
				hashes[i] = Sha256Digest.Of( data[i] );
			}

			contents = data;
			Manifest = manifest;

			// Older packs end here. A damaged suffix doesn't invalidate the independently hashed slots.
			var lengthLeft = file.Length - file.Position;
			if ( lengthLeft is <= 0 or > MaxLargeManifestBytes ) return;

			var assets = NetworkAssetManifest.Decode( reader.ReadBytes( (int)lengthLeft ), default );
			if ( assets.Files.Count > MaxEntries ) return;
			var budget = MaxPrecheckBytes;
			foreach ( var info in assets.Files.Values )
			{
				if ( info.Size > budget ) return;
				budget -= info.Size;
			}
			LargeFiles = assets;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or InvalidDataException ) { }
	}

	internal sealed class Index
	{
		readonly Dictionary<Sha256Digest, int> slots;
		readonly int[] next;

		Index( ReadOnlySpan<Sha256Digest> hashes )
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

			return new Index( MemoryMarshal.Cast<byte, Sha256Digest>( manifest ) );
		}

		internal bool Take( Sha256Digest digest, out int slot )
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

	static Dictionary<string, LargeNetworkFiles.LargeFileInfo> CaptureLargeFiles( StringTable table )
	{
		if ( table is null || table.Entries.Count < 2 ) return null;

		var files = new Dictionary<string, LargeNetworkFiles.LargeFileInfo>( Math.Min( MaxEntries, table.Entries.Count ) );
		var remaining = MaxLargeManifestBytes - sizeof( byte ) - sizeof( int );
		var entrySize = Marshal.SizeOf<LargeNetworkFiles.LargeFileInfo>();
		var budget = MaxPrecheckBytes;
		foreach ( var entry in table.Entries.Values )
		{
			if ( entry.Data?.Length != entrySize || !NetworkAssetManifest.IsAsset( entry.Name ) ) continue;
			var info = MemoryMarshal.Read<LargeNetworkFiles.LargeFileInfo>( entry.Data );
			if ( info.Size <= 0 || info.Size > budget ) continue;

			remaining -= sizeof( int ) + System.Text.Encoding.UTF8.GetByteCount( entry.Name ) + entrySize;
			if ( remaining < 0 ) break;
			budget -= info.Size;
			files.Add( entry.Name, info );
			if ( files.Count == MaxEntries ) break;
		}
		return files.Count > 0 ? files : null;
	}

	internal void Save( List<StringTable> tables, StringTable largeFiles )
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

		var files = CaptureLargeFiles( largeFiles );
		var previous = LargeFiles?.Bytes;
		if ( data.Count == 0 && files is null && previous is null ) return;

		var slotsUnchanged = hits == contents.Length && hits == data.Count;
		var destination = path;
		_ = Task.Run( () =>
		{
			var suffix = files is null ? null : NetworkAssetManifest.Encode( files );
			var unchanged = slotsUnchanged && suffix.AsSpan().SequenceEqual( previous );
			Store( destination, unchanged ? null : data, suffix );
		} );
	}

	static void Store( string path, List<byte[]> data, byte[] suffix )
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
					if ( suffix is not null ) writer.Write( suffix );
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
