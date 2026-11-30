using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Borealis.Gpu;

/// <summary>
/// NVIDIA Nsight Aftermath GPU crash dumps, as native's renderer had them (aftermathvulkan.cpp): turned on before the
/// device is made, a dump of the GPU's state written when it crashes (<c>aftermath_dumps/&lt;app&gt;_N.nv-gpudmp</c> and its
/// decoded JSON beside it, under <see cref="DeviceOptions.CrashDumpFolder"/>), and the shaders it blames named from the
/// modules the device made: the faulted warp's first. On NVIDIA GPUs where the Aftermath library loads
/// (<c>GFSDK_Aftermath_Lib.x64</c>, shipped on Windows). One per process: Aftermath watches every Vulkan device.
/// </summary>
internal sealed unsafe class Aftermath
{
	const uint VersionApi = 0x215;
	const uint WatchedVulkan = 0x2;
	const uint DeferDebugInfoCallbacks = 0x1;
	const uint DescriptionApplicationName = 0x1, DescriptionApplicationVersion = 0x2;
	const uint DecoderAllInfo = 0x3FFF;
	const int StatusCollectingDataFailed = 2, StatusFinished = 4;

	static bool Succeeded( uint result ) => (result & 0xFFF00000) != 0xBAD00000;

	[StructLayout( LayoutKind.Sequential )]
	struct SpirvCode
	{
		public void* Data;
		public uint Size;
	}

	readonly delegate* unmanaged[Cdecl]< uint, uint, uint, delegate* unmanaged[Cdecl]< void*, uint, void*, void >, delegate* unmanaged[Cdecl]< void*, uint, void*, void >, delegate* unmanaged[Cdecl]< nint, void*, void >, void*, void*, uint > enableGpuCrashDumps;
	readonly delegate* unmanaged[Cdecl]< uint > disableGpuCrashDumps;
	readonly delegate* unmanaged[Cdecl]< int*, uint > getCrashDumpStatus;
	readonly delegate* unmanaged[Cdecl]< uint, void*, uint, nint*, uint > createDecoder;
	readonly delegate* unmanaged[Cdecl]< nint, uint > destroyDecoder;
	readonly delegate* unmanaged[Cdecl]< nint, uint, uint*, uint > getDescriptionSize;
	readonly delegate* unmanaged[Cdecl]< nint, uint, uint, byte*, uint > getDescription;
	readonly delegate* unmanaged[Cdecl]< nint, uint, uint, delegate* unmanaged[Cdecl]< ulong*, delegate* unmanaged[Cdecl]< void*, uint, void >, void*, void >, delegate* unmanaged[Cdecl]< ulong*, delegate* unmanaged[Cdecl]< void*, uint, void >, void*, void >, void*, void*, uint*, uint > generateJson;
	readonly delegate* unmanaged[Cdecl]< nint, uint, byte*, uint > getJson;
	readonly delegate* unmanaged[Cdecl]< uint, SpirvCode*, ulong*, uint > getShaderHashSpirv;
	readonly delegate* unmanaged[Cdecl]< uint, void*, uint, ulong*, uint > getShaderDebugInfoIdentifier;

	// Module metadata can outlive the recent binary cache. Older bytecode comes from the renderer's shader artifacts.
	readonly Dictionary<ulong, (string Name, string Artifact)> shaders = new();
	readonly Dictionary<ulong, byte[]> spirvCache = new();
	readonly Queue<ulong> spirvOrder = new();
	readonly Dictionary<(ulong, ulong), byte[]> debugInfo = new();
	readonly Queue<(ulong, ulong)> debugOrder = new();
	const int ShaderCacheBytes = 16 * 1024 * 1024;
	int spirvBytes, debugBytes;
	readonly object shaderLock = new();
	readonly object dumpLock = new();
	readonly List<string> crashShaderNames = new();
	readonly string dumpFolder;
	readonly string applicationName;
	volatile bool keepSpirv;
	int registrations;
	CrashResult lastDump;
	GCHandle self;

	internal sealed record CrashResult( string DirectoryEntry, string Json, string[] Shaders, string Problem );

	static Aftermath process;
	static readonly object processLock = new();

	/// <summary>
	/// Aftermath for the process, turned on the first time it's asked for on an NVIDIA GPU (before the device is made), or
	/// null: not NVIDIA, no library, or it wouldn't start. <paramref name="why"/> says why not.
	/// </summary>
	public static Aftermath ForProcess( uint vendorId, string dumpFolder, string applicationName, bool keepSpirv, out string why )
	{
		why = null;
		if ( vendorId != 0x10DE )
		{
			why = "not an NVIDIA GPU";
			return null;
		}

		if ( Environment.GetEnvironmentVariable( "NV_AFTERMATH_FORCE_OFF" ) == "1" )
		{
			why = "NV_AFTERMATH_FORCE_OFF is set";
			return null;
		}

		lock ( processLock )
		{
			if ( process is { } running )
			{
				if ( keepSpirv ) running.keepSpirv = true;
				return running;
			}

			if ( !TryLoad( out var library ) )
			{
				why = "the Aftermath library (GFSDK_Aftermath_Lib.x64) isn't installed";
				return null;
			}

			try
			{
				var aftermath = new Aftermath( library, dumpFolder, applicationName ) { keepSpirv = keepSpirv };
				why = aftermath.Enable();
				if ( why is null ) return process = aftermath;
			}
			catch ( EntryPointNotFoundException e ) { why = e.Message; }
			finally
			{
				if ( process is null ) NativeLibrary.Free( library );
			}
			return null;
		}
	}

	static bool TryLoad( out nint library )
	{
		var name = OperatingSystem.IsWindows() ? "GFSDK_Aftermath_Lib.x64.dll" : "libGFSDK_Aftermath_Lib.x64.so";
		if ( NativeLibrary.TryLoad( name, out library ) ) return true;

		// The managed assemblies are in game/bin/managed; native libraries beside the engine's
		var platform = OperatingSystem.IsWindows() ? "win64" : "linuxsteamrt64";
		var beside = System.IO.Path.Combine( AppContext.BaseDirectory, "..", platform, name );
		return NativeLibrary.TryLoad( beside, out library );
	}

	Aftermath( nint library, string dumpFolder, string applicationName )
	{
		this.dumpFolder = dumpFolder;
		this.applicationName = string.IsNullOrEmpty( applicationName ) ? "sbox" : applicationName;
		nint Need( string name ) => NativeLibrary.GetExport( library, name );
		enableGpuCrashDumps = (delegate* unmanaged[Cdecl]< uint, uint, uint, delegate* unmanaged[Cdecl]< void*, uint, void*, void >, delegate* unmanaged[Cdecl]< void*, uint, void*, void >, delegate* unmanaged[Cdecl]< nint, void*, void >, void*, void*, uint >)Need( "GFSDK_Aftermath_EnableGpuCrashDumps" );
		disableGpuCrashDumps = (delegate* unmanaged[Cdecl]< uint >)Need( "GFSDK_Aftermath_DisableGpuCrashDumps" );
		getCrashDumpStatus = (delegate* unmanaged[Cdecl]< int*, uint >)Need( "GFSDK_Aftermath_GetCrashDumpStatus" );
		createDecoder = (delegate* unmanaged[Cdecl]< uint, void*, uint, nint*, uint >)Need( "GFSDK_Aftermath_GpuCrashDump_CreateDecoder" );
		destroyDecoder = (delegate* unmanaged[Cdecl]< nint, uint >)Need( "GFSDK_Aftermath_GpuCrashDump_DestroyDecoder" );
		getDescriptionSize = (delegate* unmanaged[Cdecl]< nint, uint, uint*, uint >)Need( "GFSDK_Aftermath_GpuCrashDump_GetDescriptionSize" );
		getDescription = (delegate* unmanaged[Cdecl]< nint, uint, uint, byte*, uint >)Need( "GFSDK_Aftermath_GpuCrashDump_GetDescription" );
		generateJson = (delegate* unmanaged[Cdecl]< nint, uint, uint, delegate* unmanaged[Cdecl]< ulong*, delegate* unmanaged[Cdecl]< void*, uint, void >, void*, void >, delegate* unmanaged[Cdecl]< ulong*, delegate* unmanaged[Cdecl]< void*, uint, void >, void*, void >, void*, void*, uint*, uint >)Need( "GFSDK_Aftermath_GpuCrashDump_GenerateJSON" );
		getJson = (delegate* unmanaged[Cdecl]< nint, uint, byte*, uint >)Need( "GFSDK_Aftermath_GpuCrashDump_GetJSON" );
		getShaderHashSpirv = (delegate* unmanaged[Cdecl]< uint, SpirvCode*, ulong*, uint >)Need( "GFSDK_Aftermath_GetShaderHashSpirv" );
		getShaderDebugInfoIdentifier = (delegate* unmanaged[Cdecl]< uint, void*, uint, ulong*, uint >)Need( "GFSDK_Aftermath_GetShaderDebugInfoIdentifier" );
	}

	string Enable()
	{
		self = GCHandle.Alloc( this );
		var result = enableGpuCrashDumps( VersionApi, WatchedVulkan, DeferDebugInfoCallbacks, &OnCrashDump, &OnShaderDebugInfo, &OnDescription, null, (void*)GCHandle.ToIntPtr( self ) );
		if ( Succeeded( result ) ) return null;
		self.Free();
		return $"GFSDK_Aftermath_EnableGpuCrashDumps returned 0x{result:X}";
	}

	static Aftermath From( void* user ) => GCHandle.FromIntPtr( (nint)user ).Target as Aftermath;

	/// <summary>
	/// Note a shader module the device made: its name, by the hash Aftermath's dump names it with. Once per module, on the
	/// thread making it.
	/// </summary>
	public void AddShader( ReadOnlySpan<byte> spirv, string name, string artifact = null )
	{
		ulong hash;
		fixed ( byte* code = spirv )
		{
			var shader = new SpirvCode { Data = code, Size = (uint)spirv.Length };
			if ( !Succeeded( getShaderHashSpirv( VersionApi, &shader, &hash ) ) ) return;
		}

		lock ( shaderLock )
		{
			if ( !shaders.TryGetValue( hash, out var known ) || known.Artifact is null && artifact is not null )
				shaders[hash] = (name ?? "", artifact);
			if ( keepSpirv ) Cache( spirvCache, spirvOrder, ref spirvBytes, hash, spirv );
		}
	}

	// Enable the SDK before creating VkDevice, but count only devices whose construction succeeds.
	internal void RegisterDevice() => Interlocked.Increment( ref registrations );

	// The SDK delivers process-global dumps, without the originating VkDevice. Once more than one renderer has
	// registered, keep writing dumps but don't attribute them to a specific device.
	public CrashResult ReadCrashDump()
	{
		if ( Volatile.Read( ref registrations ) != 1 )
			return new( null, null, [], "more than one device used the process-global SDK; attribution unavailable" );

		var deadline = Environment.TickCount64 + 5000;
		int status = 0;
		if ( !Succeeded( getCrashDumpStatus( &status ) ) )
			return new( null, null, [], "could not read the Aftermath capture status" );
		while ( status != StatusCollectingDataFailed && status != StatusFinished && Environment.TickCount64 < deadline )
		{
			Thread.Sleep( 50 );
			if ( !Succeeded( getCrashDumpStatus( &status ) ) ) break;
		}

		if ( Volatile.Read( ref registrations ) != 1 || !Monitor.TryEnter( dumpLock ) )
			return new( null, null, [], "attribution unavailable or dump still being decoded" );
		try { return lastDump ?? new( null, null, [], "no dump delivered" ); }
		finally { Monitor.Exit( dumpLock ); }
	}

	static void Cache<T>( Dictionary<T, byte[]> entries, Queue<T> order, ref int bytes, T key, ReadOnlySpan<byte> data )
	{
		if ( data.Length > ShaderCacheBytes || entries.ContainsKey( key ) ) return;
		while ( bytes + data.Length > ShaderCacheBytes )
		{
			entries.Remove( order.Dequeue(), out var evicted );
			bytes -= evicted.Length;
		}
		entries.Add( key, data.ToArray() );
		order.Enqueue( key );
		bytes += data.Length;
	}

	[UnmanagedCallersOnly( CallConvs = [typeof( System.Runtime.CompilerServices.CallConvCdecl )] )]
	static void OnCrashDump( void* dump, uint size, void* user )
	{
		try { From( user )?.CrashDump( new ReadOnlySpan<byte>( dump, (int)size ) ); }
		catch ( Exception e ) { From( user )?.RecordDecodeFailure( e ); }
	}

	[UnmanagedCallersOnly( CallConvs = [typeof( System.Runtime.CompilerServices.CallConvCdecl )] )]
	static void OnShaderDebugInfo( void* info, uint size, void* user )
	{
		try { From( user )?.ShaderDebugInfo( info, size ); }
		catch ( Exception ) { }
	}

	[UnmanagedCallersOnly( CallConvs = [typeof( System.Runtime.CompilerServices.CallConvCdecl )] )]
	static void OnDescription( nint addDescription, void* user )
	{
		try
		{
			if ( From( user ) is not { } aftermath ) return;
			var add = (delegate* unmanaged[Cdecl]< uint, byte*, void >)addDescription;
			fixed ( byte* name = Encoding.UTF8.GetBytes( aftermath.applicationName + "\0" ) ) add( DescriptionApplicationName, name );
			fixed ( byte* version = "2\0"u8 ) add( DescriptionApplicationVersion, version );
		}
		catch ( Exception ) { }
	}

	[UnmanagedCallersOnly( CallConvs = [typeof( System.Runtime.CompilerServices.CallConvCdecl )] )]
	static void OnShaderDebugInfoLookup( ulong* identifier, delegate* unmanaged[Cdecl]< void*, uint, void > set, void* user )
	{
		try
		{
			if ( From( user ) is not { } aftermath ) return;
			byte[] data;
			var key = (identifier[0], identifier[1]);
			lock ( aftermath.shaderLock ) aftermath.debugInfo.TryGetValue( key, out data );
			data ??= ReadArtifact( aftermath.DumpPath( $"shader-{key.Item1:x16}-{key.Item2:x16}.nvdbg" ) );
			if ( data is null ) return;
			fixed ( byte* p = data ) set( p, (uint)data.Length );
		}
		catch ( Exception ) { }
	}

	[UnmanagedCallersOnly( CallConvs = [typeof( System.Runtime.CompilerServices.CallConvCdecl )] )]
	static void OnShaderLookup( ulong* hash, delegate* unmanaged[Cdecl]< void*, uint, void > set, void* user )
	{
		try
		{
			if ( From( user ) is not { } aftermath ) return;
			(string Name, string Artifact) shader;
			byte[] bytes;
			lock ( aftermath.shaderLock )
			{
				if ( !aftermath.shaders.TryGetValue( *hash, out shader ) ) return;
				aftermath.spirvCache.TryGetValue( *hash, out bytes );
			}
			if ( !aftermath.crashShaderNames.Contains( shader.Name ) ) aftermath.crashShaderNames.Add( shader.Name );
			bytes ??= ReadArtifact( shader.Artifact );
			if ( bytes is null ) return;
			fixed ( byte* p = bytes ) set( p, (uint)bytes.Length );
			aftermath.Write( $"shader-{*hash:x16}-{SafeName( shader.Name )}.spv", bytes );
		}
		catch ( Exception ) { }
	}

	void ShaderDebugInfo( void* info, uint size )
	{
		var id = stackalloc ulong[2];
		if ( !Succeeded( getShaderDebugInfoIdentifier( VersionApi, info, size, id ) ) ) return;
		var data = new ReadOnlySpan<byte>( info, checked((int)size) );
		lock ( shaderLock ) Cache( debugInfo, debugOrder, ref debugBytes, (id[0], id[1]), data );
		Write( $"shader-{id[0]:x16}-{id[1]:x16}.nvdbg", data );
	}

	void CrashDump( ReadOnlySpan<byte> dump )
	{
		lock ( dumpLock )
		{
			crashShaderNames.Clear();
			var dumpPath = Write( $"{SafeName( applicationName )}.nv-gpudmp", dump, numbered: true );
			lastDump = new( dumpPath, null, [], "Aftermath could not create a decoder for the raw dump" );
			nint decoder;
			fixed ( byte* p = dump )
			{
				if ( !Succeeded( createDecoder( VersionApi, p, (uint)dump.Length, &decoder ) ) ) return;
			}

			try
			{
				lastDump = new( dumpPath, null, [], "Aftermath could not generate JSON for the raw dump" );

				uint jsonSize = 0;
				var user = (void*)GCHandle.ToIntPtr( self );
				if ( !Succeeded( generateJson( decoder, DecoderAllInfo, 0, &OnShaderDebugInfoLookup, &OnShaderLookup, null, user, &jsonSize ) )
					|| jsonSize == 0 || jsonSize > 64 * 1024 * 1024 ) return;
				var json = new byte[jsonSize];
				fixed ( byte* j = json )
				{
					if ( !Succeeded( getJson( decoder, jsonSize, j ) ) ) return;
				}
				var text = NameShaders( Encoding.UTF8.GetString( json ).TrimEnd( '\0' ) );
				var path = dumpPath is null ? null : Write( System.IO.Path.GetFileName( dumpPath ) + ".json", Encoding.UTF8.GetBytes( text ) );
				lastDump = new( dumpPath, path, [.. crashShaderNames], null );
			}
			finally
			{
				destroyDecoder( decoder );
			}
		}
	}

	void RecordDecodeFailure( Exception error )
	{
		lock ( dumpLock )
		{
			var details = error.Message;
			lastDump = new( lastDump?.DirectoryEntry, null, [], $"Aftermath decode failed: {details[..Math.Min( details.Length, 512 )]}" );
		}
	}

	static byte[] ReadArtifact( string path )
	{
		if ( path is null ) return null;
		try
		{
			using var file = System.IO.File.OpenRead( path );
			if ( file.Length > ShaderCacheBytes ) return null;
			var data = new byte[file.Length];
			file.ReadExactly( data );
			return data;
		}
		catch ( Exception e ) when ( e is System.IO.IOException or UnauthorizedAccessException ) { return null; }
	}

	/// <summary>
	/// Aftermath only knows the driver's names for shaders (<c>compute_02</c>): add our names beside them in the JSON, and
	/// list each shader it holds that we made, the faulted warp's first (the one the crash is tagged and grouped by).
	/// </summary>
	string NameShaders( string json )
	{
		string faulted = null;
		var warps = json.IndexOf( "\"Faulted Warps\"", StringComparison.Ordinal );
		if ( warps >= 0 )
		{
			const string pc = "\"Shader GPU PC Address\": \"";
			var at = json.IndexOf( pc, warps, StringComparison.Ordinal );
			if ( at >= 0 )
			{
				var start = at + pc.Length;
				var end = json.IndexOfAny( [' ', '"'], start );
				if ( end > start ) faulted = json[start..end];
			}
		}

		var named = new StringBuilder( json );
		const string hashKey = "\"Shader hash\": ", nameKey = "\"Shader name\": \"";
		for ( var scan = json.IndexOf( hashKey, StringComparison.Ordinal ); scan >= 0; scan = json.IndexOf( hashKey, scan + 1, StringComparison.Ordinal ) )
		{
			var digits = scan + hashKey.Length;
			var digitsEnd = digits;
			while ( digitsEnd < json.Length && char.IsAsciiDigit( json[digitsEnd] ) ) digitsEnd++;
			if ( !ulong.TryParse( json.AsSpan( digits, digitsEnd - digits ), out var hash ) ) continue;
			var nameAt = json.IndexOf( nameKey, scan, StringComparison.Ordinal );
			if ( nameAt < 0 ) break;
			var nameStart = nameAt + nameKey.Length;
			var nameEnd = json.IndexOf( '"', nameStart );
			if ( nameEnd < 0 ) break;
			var driverName = json[nameStart..nameEnd];

			string ours;
			lock ( shaderLock ) ours = shaders.TryGetValue( hash, out var shader ) ? shader.Name : null;
			if ( string.IsNullOrEmpty( ours ) ) continue;
			named.Replace( $"\"{driverName}\"", $"\"{driverName} [{SafeName( ours )}]\"" );

			// The decoder only asks for a shader's binary when it wants it, so the names are listed here too
			var existing = crashShaderNames.IndexOf( ours );
			if ( driverName == faulted && existing != 0 )
			{
				if ( existing > 0 ) crashShaderNames.RemoveAt( existing );
				crashShaderNames.Insert( 0, ours );
			}
			else if ( existing < 0 ) crashShaderNames.Add( ours );
		}

		return named.ToString();
	}

	static string SafeName( string name )
	{
		if ( string.IsNullOrEmpty( name ) ) return "unknown";
		var safe = new StringBuilder( name.Length );
		foreach ( var c in name ) safe.Append( c is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' ? '_' : c );
		return safe.ToString();
	}

	string DumpPath( string name ) => dumpFolder is null ? null : System.IO.Path.Combine( dumpFolder, "aftermath_dumps", name );

	/// <summary>Write bytes directly; numbered names reserve the first unused filename without overwriting a dump.</summary>
	string Write( string name, ReadOnlySpan<byte> data, bool numbered = false )
	{
		if ( dumpFolder is null ) return null;
		try
		{
			var directory = System.IO.Path.Combine( dumpFolder, "aftermath_dumps" );
			System.IO.Directory.CreateDirectory( directory );
			for ( int i = 0; i < 1000; i++ )
			{
				var entry = numbered ? $"{System.IO.Path.GetFileNameWithoutExtension( name )}_{i}{System.IO.Path.GetExtension( name )}" : name;
				var path = DumpPath( entry );
				try
				{
					using var file = new System.IO.FileStream( path, numbered ? System.IO.FileMode.CreateNew : System.IO.FileMode.Create, System.IO.FileAccess.Write );
					file.Write( data );
				}
				catch ( System.IO.IOException ) when ( numbered && System.IO.File.Exists( path ) ) { continue; }
				return path;
			}
		}
		catch ( Exception e ) when ( e is System.IO.IOException or UnauthorizedAccessException )
		{
		}

		return null;
	}
}
