using Microsoft.Win32.SafeHandles;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Source2;

/// <summary>
/// Where compiled content is found: folders searched in order for a path like <c>shaders/complex.shader</c>, which
/// resolves to its compiled form (<c>.shader_c</c>), as the engine's GAME search path does.
/// </summary>
public sealed class ContentFiles
{
	// Each list is replaced whole when added to (under gate), never changed in place: the read workers search them without
	// a lock while the main thread adds a map's folder or package
	readonly object gate = new();
	string[] roots = [];
	static readonly StringComparer RootComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
	static readonly StringComparison RootComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
	readonly HashSet<string> permanentRoots = new( RootComparer );
	readonly Dictionary<string, int> mountedRoots = new( RootComparer );
	int listChanges;
	int mapMounts;

	// Distinct from the host's general mount version: model lookups must not reuse a previous map's positive result.
	internal int MapMountVersion => Volatile.Read( ref mapMounts );

	void Append<T>( ref T[] list, T item, object gate )
	{
		lock ( gate )
		{
			Volatile.Write( ref list, [.. list, item] );
			listChanges++;
		}
	}

	/// <summary>
	/// What the host's file system mounts are now, for <see cref="Version"/>: it changes whenever what <see cref="Resolve"/>
	/// and <see cref="ResolveSource"/> find may have (a package mounted or unmounted). Null: they never change.
	/// </summary>
	public Func<long> SourcesVersion { get; set; }

	/// <summary>
	/// Changes whenever what these files find may have: a folder or package added/removed here, or the host's mounts
	/// (<see cref="SourcesVersion"/>). What remembers a path as not found keeps this with it and looks again once it differs.
	/// </summary>
	public (int Lists, long Sources) Version => (Volatile.Read( ref listChanges ), SourcesVersion?.Invoke() ?? 0);

	/// <summary>Search these folders, first first.</summary>
	public ContentFiles( params string[] roots )
	{
		foreach ( var root in roots ) Add( root );
	}

	/// <summary>The folders searched.</summary>
	public IReadOnlyList<string> Roots => roots;

	/// <summary>Search another folder, after the others.</summary>
	public void Add( string root )
	{
		if ( !Directory.Exists( root ) ) return;
		root = Path.TrimEndingDirectorySeparator( Path.GetFullPath( root ) );
		lock ( gate )
		{
			if ( permanentRoots.Add( root ) && !mountedRoots.ContainsKey( root ) ) Append( ref roots, root, gate );
		}
	}

	string[] fallbacks = [];

	/// <summary>
	/// Folders searched last, after <see cref="Resolve"/>: the rest of the engine's GAME search path, which a game's files
	/// come before.
	/// </summary>
	public IReadOnlyList<string> Fallbacks => fallbacks;

	/// <summary>Search another folder last, after the others and <see cref="Resolve"/>.</summary>
	public void AddFallback( string root )
	{
		if ( Directory.Exists( root ) ) Append( ref fallbacks, Path.GetFullPath( root ), gate );
	}

	/// <summary>
	/// The game folder above <paramref name="start"/> (a repo checkout's <c>game/</c>): its <c>core</c> folder, then the
	/// citizen addon's assets when they're there, as the engine mounts them into its core content; empty if none is found.
	/// The rest of the engine's GAME search path are <see cref="Fallbacks"/>: the content addon's assets, then the menu's
	/// assets and the files compiled for them (<c>addons/menu/Transients</c>, which has the <c>sbox_props</c> models the menu
	/// uses, such as tall grass).
	/// </summary>
	public static ContentFiles FindGame( string start = null )
	{
		var directory = new DirectoryInfo( start ?? AppContext.BaseDirectory );
		while ( directory is not null )
		{
			foreach ( var game in (string[])[Path.Combine( directory.FullName, "game" ), directory.FullName] )
			{
				var core = Path.Combine( game, "core" );
				if ( !Directory.Exists( Path.Combine( core, "shaders" ) ) ) continue;
				var files = new ContentFiles( core, Path.Combine( game, "addons", "citizen", "Assets" ) );
				files.AddFallback( Path.Combine( game, "addons", "content", "Assets" ) );
				files.AddFallback( Path.Combine( game, "addons", "menu", "Assets" ) );
				files.AddFallback( Path.Combine( game, "addons", "menu", "Transients" ) );
				return files;
			}

			directory = directory.Parent;
		}

		return new ContentFiles();
	}

	long resolveFailures;

	/// <summary>
	/// <see cref="Resolve"/> or <see cref="ResolveSource"/> couldn't read a mount just now (a package mounting or unmounting,
	/// a source folder that failed to lay out): what wasn't found meanwhile is looked for again soon (any thread).
	/// </summary>
	internal void ResolveFailed() => Interlocked.Increment( ref resolveFailures );

	/// <summary>How many times <see cref="ResolveFailed"/> was told: a look across which it moved may have missed only for it.</summary>
	internal long ResolveFailures => Interlocked.Read( ref resolveFailures );

	/// <summary>
	/// Asked after the folders: where the host's own file system has a compiled file on disk, or null. A game package's
	/// files are named by their hash on disk, so only the host knows where its paths are.
	/// </summary>
	public Func<string, string> Resolve { get; set; }

	// Each path asked for as its compiled file's name: texture streaming asks for the same textures again and again, and making the
	// name each time was most of what a map's first seconds of streaming allocated
	readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> compiledNames = new( StringComparer.Ordinal );

	/// <summary><paramref name="path"/> with forward slashes, no leading slash and <c>_c</c> appended unless it's there.</summary>
	string CompiledName( string path )
	{
		if ( compiledNames.TryGetValue( path, out var name ) ) return name;
		name = LogicalName( path );
		if ( !name.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) name += "_c";
		compiledNames.TryAdd( path, name );
		return name;
	}

	static string LogicalName( string path )
	{
		var name = path.Replace( '\\', '/' ).TrimStart( '/' );
		var span = name.AsSpan();
		if ( span.IsEmpty || span.Contains( ':' ) || span.Contains( '\0' ) )
			throw new InvalidDataException( "Invalid logical content path" );
		foreach ( var range in span.Split( '/' ) )
		{
			// Windows may ignore the spaces at the end of a directory component.
			if ( span[range].TrimEnd( ' ' ).SequenceEqual( ".." ) ) throw new InvalidDataException( "Content paths cannot traverse parent directories" );
		}

		return name;
	}

	/// <summary>
	/// The full path of a resource's compiled file (<c>_c</c> appended unless it's there), or null.
	/// </summary>
	public string Find( string path ) => Find( path, out _ );

	/// <summary>Find a compiled resource and indicate whether it came from a primary search folder.</summary>
	public string Find( string path, out bool fromRoot )
	{
		fromRoot = false;
		if ( string.IsNullOrEmpty( path ) ) return null;
		path = CompiledName( path );

		foreach ( var root in roots )
		{
			if ( FindUnderRoot( root, path ) is not { } full ) continue;
			fromRoot = true;
			return full;
		}

		if ( Resolve?.Invoke( path ) is { } resolved && File.Exists( resolved ) ) return MostOf( resolved );

		foreach ( var root in fallbacks )
			if ( FindUnderRoot( root, path ) is { } full ) return full;

		return null;
	}

	/// <summary>
	/// Asked after the folders for a source file (a game's own <c>shaders/x.shader</c>): where the host's file system has it on
	/// disk under its own name, with the files beside it (what it imports, its offline compile <c>x.slang_c</c>), or null.
	/// A package's files are named by their hash on disk, so the host lays them out by name first.
	/// </summary>
	public Func<string, string> ResolveSource { get; set; }

	/// <summary>
	/// The full path of a source file (<c>shaders/x.shader</c>, as named, no <c>_c</c>): in a folder, else where
	/// <see cref="ResolveSource"/> lays it out, else in a fallback folder; null when there's none.
	/// </summary>
	public string FindSource( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return null;
		path = LogicalName( path );
		foreach ( var root in roots )
			if ( FindUnderRoot( root, path ) is { } full ) return full;

		if ( ResolveSource?.Invoke( path ) is { } resolved && File.Exists( resolved ) ) return resolved;

		foreach ( var root in fallbacks )
			if ( FindUnderRoot( root, path ) is { } full ) return full;

		return null;
	}

	// Configured roots are trusted. A logical name must not leave one through a link, junction or any other redirection
	// beneath it. The host's physical resolver does not go through this path.
	static string FindUnderRoot( string root, string logical )
	{
		var full = Path.GetFullPath( Path.Combine( root, logical ) );
		int start = root.Length + (Path.EndsInDirectorySeparator( root ) ? 0 : 1);

		try
		{
			for ( int links = 0; links <= 32; ++links )
			{
				if ( full.Length <= start || !full.StartsWith( root, RootComparison )
					|| full[start - 1] != Path.DirectorySeparatorChar || !File.Exists( full ) ) return null;

				// Inspect components in order: the final file's attributes cannot see a linked parent.
				var end = full.IndexOf( Path.DirectorySeparatorChar, start );
				while ( end >= 0 )
				{
					if ( (File.GetAttributes( full[..end] ) & FileAttributes.ReparsePoint) != 0 ) break;
					end = full.IndexOf( Path.DirectorySeparatorChar, end + 1 );
				}

				if ( end >= 0 )
				{
					if ( new DirectoryInfo( full[..end] ).ResolveLinkTarget( returnFinalTarget: false ) is not { } target ) return null;
					full = Path.GetFullPath( Path.Combine( target.FullName, full[(end + 1)..] ) );
				}
				else
				{
					if ( (File.GetAttributes( full ) & FileAttributes.ReparsePoint) == 0 ) return full;
					if ( new FileInfo( full ).ResolveLinkTarget( returnFinalTarget: false ) is not { } target ) return null;
					full = target.FullName;
				}
			}
			return null;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			return null;
		}
	}

	/// <summary>
	/// A web-streamed texture's file on disk is the start of it (its smaller mips); the engine keeps the start of the whole
	/// file it has downloaded so far beside it (<c>.resident</c>), finer mips and all: that, when it holds more.
	/// </summary>
	static string MostOf( string file )
	{
		if ( !file.EndsWith( ".vtex_c", StringComparison.OrdinalIgnoreCase ) ) return file;
		var resident = new FileInfo( file + ".resident" );
		return resident.Exists && resident.Length > new FileInfo( file ).Length ? file + ".resident" : file;
	}

	/// <summary>A compiled resource's bytes; throws if it isn't anywhere.</summary>
	public byte[] Read( string path ) => TryRead( path ) ?? throw new FileNotFoundException( $"No compiled {path} under {string.Join( ", ", roots.Concat( packages.Select( x => x.ToString() ) ) )}" );

	Resources.VpkFile[] packages = [];

	/// <summary>
	/// Also search a VPK (a compiled map's), after the folders. Files in folders win, as the engine's search path puts
	/// loose files first.
	/// </summary>
	public void AddPackage( Resources.VpkFile package ) => Append( ref packages, package, gate );

	/// <summary>
	/// Mount and own a map's VPK and optional loose root until the returned lease is disposed. An already-started read
	/// may finish after the mount is removed.
	/// </summary>
	public IDisposable MountPackage( Resources.VpkFile package, string root = null )
	{
		ArgumentNullException.ThrowIfNull( package );
		root = Directory.Exists( root ) ? Path.TrimEndingDirectorySeparator( Path.GetFullPath( root ) ) : null;
		var mount = new MountedPackage( this, package, root );
		lock ( gate )
		{
			if ( root is not null )
			{
				var count = mountedRoots.GetValueOrDefault( root );
				if ( count == 0 && !permanentRoots.Contains( root ) ) Append( ref roots, root, gate );
				mountedRoots[root] = count + 1;
			}

			Append( ref packages, package, gate );
			Interlocked.Increment( ref mapMounts );
		}
		return mount;
	}

	void UnmountPackage( Resources.VpkFile package, string root )
	{
		lock ( gate )
		{
			RemoveAt( ref packages, Array.IndexOf( packages, package ) );
			if ( root is not null )
			{
				var count = mountedRoots[root] - 1;
				if ( count > 0 ) mountedRoots[root] = count;
				else
				{
					mountedRoots.Remove( root );
					if ( !permanentRoots.Contains( root ) )
					{
						for ( int i = 0; i < roots.Length; i++ )
						{
							if ( !RootComparer.Equals( roots[i], root ) ) continue;
							RemoveAt( ref roots, i );
							break;
						}
					}
				}
			}
			Interlocked.Increment( ref mapMounts );
		}

		package.Dispose();
	}

	void RemoveAt<T>( ref T[] items, int index )
	{
		if ( index < 0 ) return;
		var remaining = new T[items.Length - 1];
		items.AsSpan( 0, index ).CopyTo( remaining );
		items.AsSpan( index + 1 ).CopyTo( remaining.AsSpan( index ) );
		Volatile.Write( ref items, remaining );
		listChanges++;
	}

	sealed class MountedPackage( ContentFiles owner, Resources.VpkFile package, string root ) : IDisposable
	{
		public void Dispose() => Interlocked.Exchange( ref owner, null )?.UnmountPackage( package, root );
	}

	/// <summary>The VPKs searched after the folders.</summary>
	public IReadOnlyList<Resources.VpkFile> Packages => packages;

	/// <summary>A compiled resource's bytes from the folders or packages (<c>_c</c> appended unless it's there), or null.</summary>
	public byte[] TryRead( string path )
	{
		if ( Find( path ) is { } file ) return File.ReadAllBytes( file );
		var packages = this.packages;
		if ( packages.Length == 0 || string.IsNullOrEmpty( path ) ) return null;

		path = CompiledName( path );
		foreach ( var package in packages )
		{
			if ( package.Read( path ) is { } data ) return data;
		}

		return null;
	}

	/// <summary>
	/// The first <paramref name="most"/> bytes of a compiled resource (all of it when it's shorter) from the folders or
	/// packages, as <see cref="TryRead"/> finds it, or null.
	/// </summary>
	public byte[] TryReadPrefix( string path, long most )
	{
		if ( Find( path ) is { } file )
		{
			using var stream = new FileStream( file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan );
			var data = new byte[(int)Math.Min( stream.Length, Math.Max( most, 0 ) )];
			stream.ReadExactly( data );
			return data;
		}

		var packages = this.packages;
		if ( packages.Length == 0 || string.IsNullOrEmpty( path ) ) return null;

		path = CompiledName( path );
		foreach ( var package in packages )
		{
			if ( package.ReadPrefix( path, most ) is { } data ) return data;
		}

		return null;
	}

	/// <summary>
	/// As <see cref="TryReadPrefix"/>, into a <see cref="ContentBuffers"/> piece of the bytes read (give it back with
	/// <see cref="ContentBuffers.Return"/>), or none: for streaming reads, which mustn't make garbage.
	/// <see cref="long.MaxValue"/> reads the whole file.
	/// </summary>
	public ContentBuffer TryReadPrefixPooled( string path, long most )
	{
		string found = null;
		return TryReadPrefixPooled( path, most, ref found );
	}

	/// <summary>
	/// Open a file to read it while others may replace it: the engine's downloader publishes a web texture's <c>.resident</c>
	/// by deleting and renaming over the one a stream is reading, which a handle shared only for reading stops on Windows.
	/// </summary>
	internal static Microsoft.Win32.SafeHandles.SafeFileHandle OpenShared( string file ) =>
		File.OpenHandle( file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan );

	/// <summary>
	/// As <see cref="TryReadPrefixPooled(string, long)"/>, from <paramref name="found"/> when it's set and still there (where
	/// this path was found before), else from where it's found now, which it's set to (null for a package's). Something read
	/// again and again (a streamed texture's mips) finds its file once: finding it makes a path for each folder looked in.
	/// </summary>
	public ContentBuffer TryReadPrefixPooled( string path, long most, ref string found ) => TryReadPrefixPooled( path, most, ref found, out _ );

	/// <summary>
	/// As <see cref="TryReadPrefixPooled(string, long, ref string)"/>, with the length of the file read as it was opened
	/// (-1 for a package's, or none): what was there when it was read, whatever the file holds by the time this returns.
	/// </summary>
	public ContentBuffer TryReadPrefixPooled( string path, long most, ref string found, out long fileLength )
	{
		fileLength = -1;
		if ( found is null || !File.Exists( found ) ) found = Find( path );
		if ( found is { } file )
		{
			using var handle = OpenShared( file );
			fileLength = RandomAccess.GetLength( handle );
			var length = (int)Math.Min( fileLength, Math.Max( most, 0 ) );
			var data = ContentBuffers.Rent( length );
			try
			{
				var span = data.Span;
				for ( int read = 0; read < length; )
				{
					var got = RandomAccess.Read( handle, span[read..], read );
					if ( got <= 0 ) throw new EndOfStreamException( $"{file} ended while it was read" );
					read += got;
				}
			}
			catch
			{
				ContentBuffers.Return( data );
				throw;
			}

			return data;
		}

		var packages = this.packages;
		if ( packages.Length == 0 || string.IsNullOrEmpty( path ) ) return default;

		path = CompiledName( path );
		foreach ( var package in packages )
		{
			if ( package.ReadPrefixPooled( path, most ) is { IsNull: false } data ) return data;
		}

		return default;
	}

	internal delegate long PrefixProbe( ReadOnlySpan<byte> prefix, int state );

	internal delegate TResult OpenReader<TState, TResult>( OpenedSource source, TState state ) where TResult : class;

	internal readonly record struct ReadRevision( (int, long) Version, string File, long Package, string Member, long Length, FileStamp Stamp )
	{
		internal bool Stable => Stamp.Known || Package != 0 && Stamp == default;
	}

	// The caller holds the loose handle or the archive read lease across both layout and payload reads.
	internal readonly ref struct OpenedSource
	{
		readonly SafeFileHandle handle;
		readonly long offset;
		readonly ReadOnlySpan<byte> preload;
		readonly string path;
		readonly ReadRevision revision;

		internal OpenedSource( SafeFileHandle handle, long offset, ReadOnlySpan<byte> preload, string path, ReadRevision revision )
		{
			this.handle = handle;
			this.offset = offset;
			this.preload = preload;
			this.path = path;
			this.revision = revision;
		}

		internal string Path => path;
		internal ReadRevision Revision => revision;
		internal bool Changed => handle is not null && revision.Stamp.Known && FileStamp.Of( handle ) != revision.Stamp;

		internal ContentBuffer ReadPrefix( int initial, PrefixProbe probe, int state, Action<string, int> beforeRead )
			=> GrowPrefix( handle, offset, preload, revision.Length, path, initial, probe, state, beforeRead );

		internal bool ReadAt( long position, Span<byte> into )
		{
			if ( position < 0 || into.Length > revision.Length - position ) return false;
			if ( position < preload.Length )
			{
				var count = Math.Min( into.Length, preload.Length - (int)position );
				preload.Slice( (int)position, count ).CopyTo( into );
				position += count;
				into = into[count..];
			}

			position += offset - preload.Length;
			while ( !into.IsEmpty )
			{
				var read = RandomAccess.Read( handle, into, position );
				if ( read <= 0 ) return false;
				into = into[read..];
				position += read;
			}
			return true;
		}
	}

	internal TResult TryReadOpened<TState, TResult>( string path, OpenReader<TState, TResult> reader, TState state, ref string found, out ReadRevision revision )
		where TResult : class
	{
		var version = Version;
		revision = new( version, null, 0, null, -1, default );
		if ( found is null || !File.Exists( found ) ) found = Find( path );
		if ( found is { } file )
		{
			revision = revision with { File = file };
			using var handle = OpenShared( file );
			revision = revision with { Length = RandomAccess.GetLength( handle ), Stamp = FileStamp.Of( handle ) };
			return reader?.Invoke( new OpenedSource( handle, 0, default, path, revision ), state );
		}

		var packages = this.packages;
		if ( packages.Length == 0 || string.IsNullOrEmpty( path ) ) return null;
		var compiled = CompiledName( path );
		foreach ( var package in packages )
		{
			if ( package.TryReadOpened( compiled, path, reader, state, ref revision, out var result ) ) return result;
		}
		return null;
	}

	internal ReadRevision InspectRevision( string path )
	{
		string found = null;
		ReadRevision revision = default;
		try { TryReadOpened<int, object>( path, null, 0, ref found, out revision ); }
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or InvalidDataException ) { }
		return revision;
	}

	// Path, length and mtime aren't enough: a same-sized replacement can preserve its timestamp, and an
	// in-place edit can restore it. Use the opened file's identity and change time, or don't reuse ranges.
	internal readonly record struct FileStamp( bool Known, ulong Volume, ulong IdLow, ulong IdHigh, long Modified, long Changed, uint ModifiedNanos, uint ChangedNanos )
	{
		const int FileBasicInfo = 0, FileIdInfo = 18;
		const int AtEmptyPath = 0x1000;
		const uint StatxRevision = 0x100 | 0x80 | 0x40; // ino, ctime, mtime

		[StructLayout( LayoutKind.Explicit, Size = 40 )]
		struct BasicInfo
		{
			[FieldOffset( 16 )] public long Modified;
			[FieldOffset( 24 )] public long Changed;
		}

		[StructLayout( LayoutKind.Sequential )]
		struct FileId
		{
			public ulong Volume, Low, High;
		}

		[DllImport( "kernel32.dll", EntryPoint = "GetFileInformationByHandleEx" )]
		static extern int GetBasicInfo( SafeFileHandle handle, int info, out BasicInfo result, uint size );

		[DllImport( "kernel32.dll", EntryPoint = "GetFileInformationByHandleEx" )]
		static extern int GetFileId( SafeFileHandle handle, int info, out FileId result, uint size );

		// The kernel's statx layout does not depend on the Unix architecture.
		[StructLayout( LayoutKind.Explicit, Size = 256 )]
		struct Statx
		{
			[FieldOffset( 0 )] public uint Mask;
			[FieldOffset( 32 )] public ulong Inode;
			[FieldOffset( 96 )] public long Changed;
			[FieldOffset( 104 )] public uint ChangedNanos;
			[FieldOffset( 112 )] public long Modified;
			[FieldOffset( 120 )] public uint ModifiedNanos;
			[FieldOffset( 136 )] public uint DeviceMajor;
			[FieldOffset( 140 )] public uint DeviceMinor;
		}

		[DllImport( "libc", EntryPoint = "statx" )]
		static extern int StatX( int fd, string path, int flags, uint mask, out Statx result );

		internal static unsafe FileStamp Of( SafeFileHandle handle )
		{
			if ( OperatingSystem.IsWindows()
				&& GetFileId( handle, FileIdInfo, out var id, (uint)sizeof( FileId ) ) != 0 && (id.Low | id.High) != 0
				&& GetBasicInfo( handle, FileBasicInfo, out var info, (uint)sizeof( BasicInfo ) ) != 0 && info.Changed != 0 )
				return new( true, id.Volume, id.Low, id.High, info.Modified, info.Changed, 0, 0 );
			if ( OperatingSystem.IsLinux() )
			{
				try
				{
					if ( StatX( handle.DangerousGetHandle().ToInt32(), "", AtEmptyPath, StatxRevision, out var st ) == 0
						&& (st.Mask & StatxRevision) == StatxRevision && st.Inode != 0 )
						return new( true, ((ulong)st.DeviceMajor << 32) | st.DeviceMinor, st.Inode, 0, st.Modified, st.Changed, st.ModifiedNanos, st.ChangedNanos );
				}
				catch ( EntryPointNotFoundException ) { } // Older libc: the checked full-prefix read still works.
			}
			return new( false, 0, 0, 0, File.GetLastWriteTimeUtc( handle ).Ticks, 0, 0, 0 );
		}
	}

	// A full mip chain can require 1 GiB of decoded data plus its compiled metadata.
	internal const int MaxPrefixBytes = (1 << 30) + (16 << 20);

	// Keep one handle and one generation for the complete read, even if a download replaces its .resident file.
	internal ContentBuffer TryReadGrowingPrefix( string path, int initial, PrefixProbe probe, int state, Action<string, int> beforeRead, ref string found, out long fileLength )
	{
		fileLength = -1;
		beforeRead?.Invoke( path, 0 );
		if ( found is null || !File.Exists( found ) ) found = Find( path );
		if ( found is { } file )
		{
			using var handle = OpenShared( file );
			fileLength = RandomAccess.GetLength( handle );
			return GrowPrefix( handle, 0, default, fileLength, path, initial, probe, state, beforeRead );
		}

		var packages = this.packages;
		if ( packages.Length == 0 || string.IsNullOrEmpty( path ) ) return default;
		var compiled = CompiledName( path );
		foreach ( var package in packages )
		{
			if ( package.TryReadGrowingPrefix( compiled, path, initial, probe, state, beforeRead, out var data ) ) return data;
		}

		return default;
	}

	internal static ContentBuffer GrowPrefix( Microsoft.Win32.SafeHandles.SafeFileHandle handle, long offset, ReadOnlySpan<byte> preload,
		long fileLength, string path, long needed, PrefixProbe probe, int state, Action<string, int> beforeRead )
	{
		ContentBuffer data = default;
		try
		{
			for ( int i = 0; i < 5; i++ )
			{
				var size = Math.Min( needed, fileLength );
				if ( size > MaxPrefixBytes ) throw new InvalidDataException( $"{path}: texture prefix exceeds {MaxPrefixBytes} bytes" );
				int previous = data.Length, length = (int)size;
				if ( data.IsNull || length > data.Capacity )
				{
					var larger = ContentBuffers.Rent( length );
					data.Span.CopyTo( larger.Span );
					ContentBuffers.Return( data );
					data = larger;
				}
				else
				{
					data = data.WithLength( length );
				}

				var extra = data.Span[previous..];
				if ( previous < preload.Length )
				{
					var count = Math.Min( extra.Length, preload.Length - previous );
					preload.Slice( previous, count ).CopyTo( extra );
					extra = extra[count..];
					previous += count;
				}

				var position = offset + previous - preload.Length;
				while ( !extra.IsEmpty )
				{
					var read = RandomAccess.Read( handle, extra, position );
					if ( read <= 0 ) return default;
					extra = extra[read..];
					position += read;
				}

				needed = probe( data.Span, state );
				if ( needed <= length )
				{
					var result = data;
					data = default;
					return result;
				}
				if ( length == fileLength || i == 4 ) break;
				beforeRead?.Invoke( path, i + 1 );
			}
			return default;
		}
		finally
		{
			ContentBuffers.Return( data );
		}
	}
}
