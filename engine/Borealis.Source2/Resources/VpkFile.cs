using Microsoft.Win32.SafeHandles;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Borealis.Source2.Resources;

/// <summary>
/// A Valve pak (<c>.vpk</c>, version 1 or 2), which compiled maps ship in: a directory tree of files by extension, then
/// folder, then name, each with a few preloaded bytes and the rest either after the tree in the same file (archive
/// <c>0x7FFF</c>) or in a numbered archive beside it (<c>name_000.vpk</c> for <c>name_dir.vpk</c>). Paths are lower-case
/// with forward slashes, <c>maps/construct_25/world.vwrld_c</c>. Reading is thread-safe.
/// </summary>
public sealed class VpkFile : IDisposable
{
	const uint Signature = 0x55AA1234;
	const ushort InDirectory = 0x7FFF;
	const int MaxPathBytes = 4096;
	const int MaxDirectoryPathChars = 32 * 1024 * 1024;
	static long nextIdentity;
	readonly long identity = System.Threading.Interlocked.Increment( ref nextIdentity );

	readonly record struct Entry( ushort Archive, uint Offset, uint Length, int PreloadOffset, ushort PreloadLength );

	readonly string path;
	readonly byte[] tree;
	readonly long dataStart;
	readonly Dictionary<string, Entry> entries = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<int, SafeFileHandle> archives = new();
	readonly object sync = new();
	bool disposed;
	int readers;

	VpkFile( string path )
	{
		this.path = path;
		using var file = File.OpenRead( path );
		Span<byte> header = stackalloc byte[28];
		file.ReadExactly( header[..12] );
		if ( BinaryPrimitives.ReadUInt32LittleEndian( header ) != Signature ) throw new InvalidDataException( $"{path} isn't a VPK" );

		var version = BinaryPrimitives.ReadUInt32LittleEndian( header[4..] );
		var treeSize = BinaryPrimitives.ReadUInt32LittleEndian( header[8..] );
		var headerSize = version switch
		{
			1 => 12,
			2 => 28,
			_ => throw new InvalidDataException( $"{path}: VPK version {version} isn't supported" ),
		};

		if ( version == 2 ) file.ReadExactly( header[12..28] );
		dataStart = headerSize + (long)treeSize;
		if ( treeSize > Array.MaxLength || dataStart > file.Length ) throw new InvalidDataException( $"{path}: directory tree runs off the end" );
		var dataLength = version == 2 ? BinaryPrimitives.ReadUInt32LittleEndian( header[12..] ) : file.Length - dataStart;
		if ( version == 2 )
		{
			// Inline members must leave room for all declared MD5 and signature sections that follow.
			var otherSections = (long)BinaryPrimitives.ReadUInt32LittleEndian( header[16..] )
				+ BinaryPrimitives.ReadUInt32LittleEndian( header[20..] ) + BinaryPrimitives.ReadUInt32LittleEndian( header[24..] );
			if ( dataLength + otherSections > file.Length - dataStart )
				throw new InvalidDataException( $"{path}: VPK v2 sections run off the end" );
		}
		tree = new byte[(int)treeSize];
		file.ReadExactly( tree );

		var position = 0;
		int pathChars = 0;
		string Next()
		{
			var available = Math.Min( tree.Length - position, MaxPathBytes + 1 );
			var length = tree.AsSpan( position, available ).IndexOf( (byte)0 );
			if ( length < 0 ) throw new InvalidDataException( $"{path}: directory string is too long or unterminated" );
			var end = position + length;
			var text = Encoding.UTF8.GetString( tree, position, length );
			position = end + 1;
			return text;
		}

		while ( Next() is { Length: > 0 } extension )
		{
			while ( Next() is { Length: > 0 } folder )
			{
				while ( Next() is { Length: > 0 } name )
				{
					if ( tree.Length - position < 18 ) throw new InvalidDataException( $"{path}: incomplete directory entry" );
					var at = tree.AsSpan( position );
					var preload = BinaryPrimitives.ReadUInt16LittleEndian( at[4..] );
					var archive = BinaryPrimitives.ReadUInt16LittleEndian( at[6..] );
					var offset = BinaryPrimitives.ReadUInt32LittleEndian( at[8..] );
					var length = BinaryPrimitives.ReadUInt32LittleEndian( at[12..] );
					if ( BinaryPrimitives.ReadUInt16LittleEndian( at[16..] ) != 0xffff ) throw new InvalidDataException( $"{path}: invalid directory entry terminator" );
					position += 18;
					if ( preload > tree.Length - position ) throw new InvalidDataException( $"{path}: entry preload runs off the directory" );
					if ( length != 0 && archive == InDirectory && (long)offset + length > dataLength )
						throw new InvalidDataException( $"{path}: inline member runs off the data section" );

					var chars = name.Length + 1 + extension.Length + (folder == " " ? 0 : folder.Length + 1);
					if ( chars > MaxPathBytes || chars > MaxDirectoryPathChars - pathChars ) throw new InvalidDataException( $"{path}: directory path budget exceeded" );
					pathChars += chars;
					var full = folder == " " ? $"{name}.{extension}" : $"{folder}/{name}.{extension}";
					entries[full] = new Entry( archive, offset, length, position, preload );
					position += preload;
				}
			}
		}
	}

	/// <summary>Open a VPK's directory (the <c>_dir.vpk</c> of a split one).</summary>
	public static VpkFile Open( string path ) => new( Path.GetFullPath( path ) );

	/// <summary>Every file's path.</summary>
	public IEnumerable<string> Files => entries.Keys;

	/// <summary>How many files it holds.</summary>
	public int Count => entries.Count;

	/// <summary>Whether it holds <paramref name="file"/>.</summary>
	public bool Contains( string file ) => entries.ContainsKey( Normalise( file ) );

	/// <summary>A file's bytes, or null when it isn't there.</summary>
	public byte[] Read( string file )
	{
		if ( !entries.TryGetValue( Normalise( file ), out var entry ) ) return null;

		using var read = BeginRead();
		if ( !read.Active ) return null;
		var length = PrefixLength( entry, long.MaxValue );
		if ( !OpenRead( entry, length, out var handle, out var offset ) ) return null;
		var data = new byte[length];
		tree.AsSpan( entry.PreloadOffset, entry.PreloadLength ).CopyTo( data );
		return ReadAt( handle, offset, data.AsSpan( entry.PreloadLength ) ) ? data : null;
	}

	/// <summary>
	/// The first <paramref name="most"/> bytes of a file (all of it when it's shorter), or null when it isn't in the
	/// package.
	/// </summary>
	public byte[] ReadPrefix( string file, long most )
	{
		if ( !entries.TryGetValue( Normalise( file ), out var entry ) ) return null;

		using var read = BeginRead();
		if ( !read.Active ) return null;
		var length = PrefixLength( entry, most );
		if ( !OpenRead( entry, length, out var handle, out var offset ) ) return null;
		var data = new byte[length];
		var preload = Math.Min( entry.PreloadLength, data.Length );
		tree.AsSpan( entry.PreloadOffset, preload ).CopyTo( data );
		return ReadAt( handle, offset, data.AsSpan( preload ) ) ? data : null;
	}

	/// <summary>
	/// As <see cref="ReadPrefix"/>, into a <see cref="ContentBuffers"/> piece of the bytes read: give it back with
	/// <see cref="ContentBuffers.Return"/>. None when there's no such file.
	/// </summary>
	public ContentBuffer ReadPrefixPooled( string file, long most )
	{
		if ( !entries.TryGetValue( Normalise( file ), out var entry ) ) return default;

		using var read = BeginRead();
		if ( !read.Active ) return default;
		var length = PrefixLength( entry, most );
		if ( !OpenRead( entry, length, out var handle, out var offset ) ) return default;
		var data = ContentBuffers.Rent( length );
		try
		{
			var span = data.Span;
			var preload = Math.Min( (int)entry.PreloadLength, length );
			tree.AsSpan( entry.PreloadOffset, preload ).CopyTo( span );
			if ( ReadAt( handle, offset, span[preload..] ) ) return data;
		}
		catch
		{
			ContentBuffers.Return( data );
			throw;
		}

		ContentBuffers.Return( data );
		return default;
	}

	internal bool TryReadGrowingPrefix( string file, string path, int initial, ContentFiles.PrefixProbe probe, int state, Action<string, int> beforeRead, out ContentBuffer data )
	{
		data = default;
		if ( !entries.TryGetValue( Normalise( file ), out var entry ) ) return false;

		using var read = BeginRead();
		if ( !read.Active ) return false;
		var preload = tree.AsSpan( entry.PreloadOffset, entry.PreloadLength );
		if ( !OpenRead( entry, preload.Length + (entry.Length != 0 ? 1 : 0), out var handle, out var offset ) ) return false;
		data = ContentFiles.GrowPrefix( handle, offset, preload, preload.Length + (long)entry.Length, path, initial, probe, state, beforeRead );
		return true;
	}

	internal bool TryReadOpened<TState, TResult>( string file, string path, ContentFiles.OpenReader<TState, TResult> reader, TState state,
		ref ContentFiles.ReadRevision revision, out TResult result ) where TResult : class
	{
		result = null;
		if ( !entries.TryGetValue( file, out var entry ) ) return false;

		using var read = BeginRead();
		if ( !read.Active ) return false;
		var preload = tree.AsSpan( entry.PreloadOffset, entry.PreloadLength );
		if ( !OpenRead( entry, preload.Length + (entry.Length != 0 ? 1 : 0), out var handle, out var offset ) ) return false;
		revision = revision with
		{
			Package = identity,
			Member = file,
			Length = preload.Length + (long)entry.Length,
			Stamp = handle is not null ? ContentFiles.FileStamp.Of( handle ) : default,
		};
		result = reader?.Invoke( new ContentFiles.OpenedSource( handle, offset, preload, path, revision ), state );
		return true;
	}

	int PrefixLength( Entry entry, long most )
	{
		var length = Math.Min( entry.PreloadLength + (long)entry.Length, Math.Max( most, 0 ) );
		if ( length > Array.MaxLength ) throw new InvalidDataException( $"{path}: requested member is too large ({length} bytes)" );
		return (int)length;
	}

	// Validate the full member extent before its first body allocation, even when reading only a prefix.
	bool OpenRead( Entry entry, int length, out SafeFileHandle handle, out long offset )
	{
		handle = null;
		offset = 0;
		if ( length <= entry.PreloadLength ) return true;

		handle = Archive( entry.Archive );
		if ( handle is null ) return false;
		offset = (entry.Archive == InDirectory ? dataStart : 0) + entry.Offset;
		try
		{
			if ( entry.Length > RandomAccess.GetLength( handle ) - offset ) throw new InvalidDataException( $"{path}: archive {entry.Archive} ends inside a file" );
		}
		catch ( ObjectDisposedException )
		{
			return false;
		}
		return true;
	}

	// Positional reads on a shared handle: readers on many threads needn't queue behind one another.
	bool ReadAt( SafeFileHandle handle, long offset, Span<byte> into )
	{
		try
		{
			while ( into.Length > 0 )
			{
				var read = RandomAccess.Read( handle, into, offset );
				if ( read <= 0 ) throw new EndOfStreamException( $"{path}: archive ends inside a file" );
				into = into[read..];
				offset += read;
			}
		}
		catch ( ObjectDisposedException )
		{
			return false;
		}

		return true;
	}

	SafeFileHandle Archive( int index )
	{
		lock ( sync )
		{
			if ( archives.TryGetValue( index, out var open ) ) return open;

			var file = index == InDirectory
				? path
				: path.EndsWith( "_dir.vpk", StringComparison.OrdinalIgnoreCase )
					? $"{path[..^"_dir.vpk".Length]}_{index:000}.vpk"
					: throw new InvalidDataException( $"{path} refers to archive {index} but isn't a split VPK's directory" );

			var handle = File.OpenHandle( file, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess );
			archives[index] = handle;
			return handle;
		}
	}

	ReadLease BeginRead()
	{
		lock ( sync )
		{
			if ( disposed ) return default;
			readers++;
			return new ReadLease( this );
		}
	}

	void EndRead()
	{
		lock ( sync )
		{
			if ( --readers == 0 && disposed ) CloseArchives();
		}
	}

	readonly struct ReadLease( VpkFile owner ) : IDisposable
	{
		public bool Active => owner is not null;
		public void Dispose() => owner?.EndRead();
	}

	static string Normalise( string file ) => file.Replace( '\\', '/' ).TrimStart( '/' );

	/// <summary>Close the archives it opened.</summary>
	public void Dispose()
	{
		lock ( sync )
		{
			disposed = true;
			if ( readers == 0 ) CloseArchives();
		}
	}

	void CloseArchives()
	{
		foreach ( var handle in archives.Values ) handle.Dispose();
		archives.Clear();
	}

	/// <inheritdoc/>
	public override string ToString() => $"{Path.GetFileName( path )} ({entries.Count} files)";
}
