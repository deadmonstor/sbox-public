using Borealis.Gpu;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Borealis.Source2.Compression;

/// <summary>
/// meshoptimizer's vertex and index buffer decoders (<c>meshopt_decodeVertexBuffer</c>, <c>meshopt_decodeIndexBuffer</c>),
/// which compiled models store their vertex and index buffers in, called in the engine's <c>meshopt</c> library
/// (<see cref="MeshoptLibrary"/>). The resource compiler encodes nothing else (no index sequences, no filters). The decoders
/// read vertex format versions 0 and 1 (headers <c>0xA0</c>, <c>0xA1</c>) and index format versions 0 and 1 (<c>0xE0</c>,
/// <c>0xE1</c>), and use SSSE3 where the CPU has it.
/// </summary>
/// <remarks>
/// The data is untrusted (a package's): the decoders check the encoded data against its length, and the sizes the
/// library would only assert (it's built without its asserts) are checked here first.
/// </remarks>
public static unsafe class Meshopt
{
	static readonly delegate* unmanaged< byte*, nuint, nuint, byte*, nuint, int > decodeVertexBuffer =
		(delegate* unmanaged< byte*, nuint, nuint, byte*, nuint, int >)MeshoptLibrary.Export( "meshopt_decodeVertexBuffer" );

	static readonly delegate* unmanaged< byte*, nuint, nuint, byte*, nuint, int > decodeIndexBuffer =
		(delegate* unmanaged< byte*, nuint, nuint, byte*, nuint, int >)MeshoptLibrary.Export( "meshopt_decodeIndexBuffer" );

	static readonly nint ZoneVertices = Marshal.StringToCoTaskMemUTF8( "Meshopt Decode Vertices" );
	static readonly nint ZoneIndices = Marshal.StringToCoTaskMemUTF8( "Meshopt Decode Indices" );

	/// <summary>Profiler zones around each buffer's decode (Tracy in the engine), on whichever thread reads the model; null for none.</summary>
	internal static IDeviceProfiler Profiler { get; set; }

	/// <summary>
	/// Decode <paramref name="count"/> vertices of <paramref name="stride"/> bytes (a multiple of 4, at most 256).
	/// </summary>
	public static byte[] DecodeVertexBuffer( ReadOnlySpan<byte> source, int count, int stride )
	{
		if ( stride <= 0 || stride > 256 || stride % 4 != 0 ) throw new InvalidDataException( $"Vertex size {stride} can't be meshopt encoded" );
		if ( count < 0 ) throw new InvalidDataException( $"{count} vertices" );
		if ( source.Length < 1 ) throw new InvalidDataException( "Empty meshopt vertex buffer" );
		if ( (source[0] & 0xF0) != 0xA0 ) throw new InvalidDataException( $"Not a meshopt vertex buffer (header {source[0]:X2})" );
		var version = source[0] & 0x0F;
		if ( version > 1 ) throw Failed( "vertex", source[0], -1 );
		ValidateVertexSize( source, count, stride, version );

		// Every byte is written on success
		var output = GC.AllocateUninitializedArray<byte>( checked(count * stride) );
		int result;
		var profiler = Profiler;
		profiler?.BeginZone( ZoneVertices, 0x40A0FFFF );
		fixed ( byte* destination = output )
		fixed ( byte* encoded = source )
			result = decodeVertexBuffer( destination, (nuint)count, (nuint)stride, encoded, (nuint)source.Length );
		profiler?.EndZone();

		if ( result != 0 ) throw Failed( "vertex", source[0], result );
		return output;
	}

	/// <summary>
	/// Decode a triangle list of <paramref name="count"/> indices, each <paramref name="indexSize"/> bytes (2 or 4).
	/// </summary>
	public static byte[] DecodeIndexBuffer( ReadOnlySpan<byte> source, int count, int indexSize )
	{
		if ( count < 0 || count % 3 != 0 ) throw new InvalidDataException( $"Meshopt index buffers hold triangles; {count} indices isn't" );
		if ( indexSize is not (2 or 4) ) throw new InvalidDataException( $"Index size {indexSize} can't be meshopt encoded" );
		if ( source.Length < 1 ) throw new InvalidDataException( "Empty meshopt index buffer" );
		if ( (source[0] & 0xF0) != 0xE0 ) throw new InvalidDataException( $"Not a meshopt index buffer (header {source[0]:X2})" );
		if ( (source[0] & 0x0F) > 1 ) throw Failed( "index", source[0], -1 );
		// Both versions store one code byte per triangle and a 16-byte codeaux table.
		if ( source.Length < 1 + count / 3 + 16 ) throw Failed( "index", source[0], -2 );

		var output = GC.AllocateUninitializedArray<byte>( checked(count * indexSize) );
		int result;
		var profiler = Profiler;
		profiler?.BeginZone( ZoneIndices, 0x40A0FFFF );
		fixed ( byte* destination = output )
		fixed ( byte* encoded = source )
			result = decodeIndexBuffer( destination, (nuint)count, (nuint)indexSize, encoded, (nuint)source.Length );
		profiler?.EndZone();

		if ( result != 0 ) throw Failed( "index", source[0], result );
		return output;
	}

	// These constants and group modes are part of meshoptimizer's vertexcodec.cpp wire format.
	static void ValidateVertexSize( ReadOnlySpan<byte> source, int count, int stride, int version )
	{
		var blockSize = Math.Min( 256, (8192 / stride) & ~15 );
		var tailSize = version == 0 ? Math.Max( 32, stride ) : Math.Max( 24, stride + stride / 4 );
		var fullBlocks = count / blockSize;
		var remainder = count % blockSize;
		long minimum = version == 0
			? ((long)fullBlocks * ((blockSize + 63) / 64) + (remainder + 63) / 64) * stride
			: (long)(fullBlocks + (remainder == 0 ? 0 : 1)) * (stride / 4);
		if ( source.Length < 1 + minimum + tailSize ) throw Failed( "vertex", source[0], -2 );

		// Walk encoded lengths, not decoded vertices. The tail is reserved for SIMD lookahead and
		// must not contribute any bytes to a literal run, group, or escape.
		var data = source[1..^tailSize];
		while ( count > 0 )
		{
			var vertices = Math.Min( count, blockSize );
			var groups = (vertices + 15) / 16;
			var headerSize = (groups + 3) / 4;
			var controlSize = version == 0 ? 0 : stride / 4;
			if ( data.Length < controlSize ) throw Failed( "vertex", source[0], -2 );
			var control = data[..controlSize];
			data = data[controlSize..];
			for ( int lane = 0; lane < stride; lane++ )
			{
				var mode = version == 0 ? 0 : (control[lane / 4] >> (2 * (lane % 4))) & 3;
				if ( mode == 2 ) continue; // zero lane
				if ( mode == 3 ) // literal lane, not padded to group size
				{
					if ( data.Length < vertices ) throw Failed( "vertex", source[0], -2 );
					data = data[vertices..];
					continue;
				}

				if ( data.Length < headerSize ) throw Failed( "vertex", source[0], -2 );
				var headers = data[..headerSize];
				data = data[headerSize..];
				for ( int group = 0; group < groups; group++ )
				{
					var code = ((headers[group / 4] >> (2 * (group % 4))) & 3) + mode;
					if ( code == 0 ) continue; // zero group
					var bits = 1 << (version == 0 ? code : code - 1);
					var bytes = bits * 2; // Sixteen values, even in the final partial group.
					if ( data.Length < bytes ) throw Failed( "vertex", source[0], -2 );
					bytes += bits switch
					{
						1 => BitOperations.PopCount( (uint)BinaryPrimitives.ReadUInt16LittleEndian( data ) ),
						2 => Escapes2( BinaryPrimitives.ReadUInt32LittleEndian( data ) ),
						4 => Escapes4( BinaryPrimitives.ReadUInt64LittleEndian( data ) ),
						_ => 0, // raw 8-bit group
					};
					if ( data.Length < bytes ) throw Failed( "vertex", source[0], -2 );
					data = data[bytes..];
				}
			}
			count -= vertices;
		}

		if ( !data.IsEmpty ) throw Failed( "vertex", source[0], -3 );
	}

	// An all-ones packed value uses an extra byte after the group's fixed-width bytes.
	static int Escapes2( uint packed ) => BitOperations.PopCount( (packed & (packed >> 1)) & 0x55555555u );
	static int Escapes4( ulong packed )
	{
		packed &= packed >> 2;
		return BitOperations.PopCount( (packed & (packed >> 1)) & 0x1111111111111111ul );
	}

	static InvalidDataException Failed( string kind, byte header, int result ) => result switch
	{
		-1 => new InvalidDataException( $"Meshopt {kind} codec version {header & 0x0F} isn't supported" ),
		-2 => new InvalidDataException( $"Meshopt {kind} buffer is truncated or malformed" ),
		-3 => new InvalidDataException( $"Meshopt {kind} buffer has data past its end" ),
		_ => new InvalidDataException( $"Meshopt {kind} buffer didn't decode ({result})" ),
	};
}
