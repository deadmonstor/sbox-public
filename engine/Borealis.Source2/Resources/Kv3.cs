using Borealis.Source2.Compression;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace Borealis.Source2.Resources;

/// <summary>
/// Binary KeyValues3 (version 2, <c>0x4B563302</c>), which compiled materials and most other resources keep in their
/// <c>DATA</c> block: a header, then LZ4 or Zstandard compressed sections of bytes, 32-bit and 64-bit values, strings
/// and one type byte per value. Values read as <see cref="Dictionary{TKey,TValue}"/> (objects), <c>object[]</c>
/// (arrays), <see cref="string"/>, <see cref="long"/>, <see cref="ulong"/>, <see cref="double"/>, <see cref="float"/>,
/// <see cref="int"/>, <see cref="uint"/>, <see cref="bool"/>, <c>byte[]</c> (binary blobs) and null.
/// </summary>
/// <remarks>
/// Binary blobs (an entity lump's key values, a material's dynamic expressions) come after the main section: their
/// lengths follow the types in it, then <c>0xFFEEDD00</c>, then (LZ4) each compressed chunk's length as a ushort. The
/// chunks are one LZ4 stream, each up to the header's frame size, matches reaching back into the chunks before.
/// </remarks>
public static class Kv3
{
	const uint Version2 = 0x4B563302;
	const uint Trailer = 0xFFEEDD00;

	// One budget per KV3 block, including its logical decoded payload and conservative managed allocation charges.
	const int MaxResourceBytes = 128 << 20;

	/// <summary>Arrays and objects nested deeper than this are corrupt; reading them would run the stack out.</summary>
	const int MaxDepth = 256;

	// Typed constant arrays can consume no value-stream bytes per entry.
	const int MaxEntries = 4_194_304;

	/// <summary>A header field that's a size or a count: from 0 to <see cref="MaxResourceBytes"/>.</summary>
	static int Size( ReadOnlySpan<byte> header, int at, string name )
	{
		var value = BinaryPrimitives.ReadUInt32LittleEndian( header[at..] );
		if ( value > MaxResourceBytes ) throw new InvalidDataException( $"KV3 {name} {value} is out of range" );
		return (int)value;
	}

	/// <summary>Read a KV3 block's root value. A corrupt block throws <see cref="InvalidDataException"/>.</summary>
	public static object Read( ReadOnlySpan<byte> block ) => Read( block, null );

	internal static Dictionary<string, object> ReadObject( ReadOnlySpan<byte> block, Projection projection )
		=> Read( block, projection ) as Dictionary<string, object>;

	static object Read( ReadOnlySpan<byte> block, Projection projection )
	{
		if ( block.Length < 64 ) throw new InvalidDataException( "KV3 block is too short" );
		var magic = BinaryPrimitives.ReadUInt32LittleEndian( block );
		if ( magic != Version2 ) throw new InvalidDataException( $"KV3 format {magic:X8} isn't supported (only version 2)" );

		var compression = BinaryPrimitives.ReadUInt32LittleEndian( block[20..] );
		var frameSize = (int)BinaryPrimitives.ReadUInt16LittleEndian( block[26..] );
		var byteCount = Size( block, 28, "byte count" );
		var intCount = Size( block, 32, "int count" );
		var eightCount = Size( block, 36, "eight-byte count" );
		var stringsAndTypes = Size( block, 40, "string and type size" );
		var size = Size( block, 48, "size" );
		var packed = Size( block, 52, "compressed size" );
		var blockCount = Size( block, 56, "blob count" );
		var blockTotal = Size( block, 60, "blob size" );
		var decodedSize = (long)size + blockTotal;
		if ( decodedSize > MaxResourceBytes ) throw new InvalidDataException( $"KV3 data and blobs of {decodedSize} bytes exceed {MaxResourceBytes}" );
		if ( blockCount == 0 && blockTotal != 0 ) throw new InvalidDataException( "KV3 declares blob bytes without any blobs" );
		var layout = new Layout( byteCount, intCount, eightCount, stringsAndTypes, size, blockCount );

		var body = block[64..];
		ReadOnlySpan<byte> data, blobSource;
		switch ( compression )
		{
			case 0:
				if ( size > body.Length ) throw new InvalidDataException( $"KV3 data of {size} bytes runs past the block" );
				data = body[..size];
				blobSource = body[size..];
				break;
			case 1:
				// LZ4 expands a byte to 255 at the most
				if ( packed > body.Length || size > packed * 255L + 64 ) throw new InvalidDataException( $"KV3 LZ4 data of {packed} bytes to {size}" );
				data = Lz4.Decompress( body[..packed], size );
				blobSource = body[packed..];
				break;
			case 2:
				// The packed bytes include the main and blob frames; a blob stream also has an outer trailer.
				if ( packed > body.Length ) throw new InvalidDataException( $"KV3 zstd data of {packed} bytes run past the block" );
				if ( blockCount > 0 ) RequireTrailer( body[packed..], "packed blob stream" );
				var all = Zstd.Decompress( body[..packed], (int)decodedSize );
				data = all.AsSpan( 0, size );
				blobSource = all.AsSpan( size );
				break;
			default:
				throw new InvalidDataException( $"KV3 compression {compression}" );
		}

		var lengths = data[layout.TypesEnd..];
		var blobs = BlobData( lengths, blockCount, blockTotal, compression, frameSize, blobSource );
		var parser = new Parser( data, layout, lengths[..(blockCount * 4)], blobs, (int)(MaxResourceBytes - decodedSize), projection is not null );

		return parser.Root( projection );
	}

	readonly struct Layout
	{
		public readonly int ByteCount, IntCount, EightCount;
		public readonly int IntsStart, EightsStart, StringsStart, TypesEnd;

		public Layout( int byteCount, int intCount, int eightCount, int stringsAndTypes, int size, int blobCount )
		{
			long ints = (byteCount + 3L) & ~3L;
			long eights = (ints + intCount * 4L + 7) & ~7L;
			long strings = eights + eightCount * 8L;
			var typesEnd = strings + stringsAndTypes;
			var minimum = typesEnd + blobCount * 4L + 4; // length table and main trailer
			if ( intCount == 0 || stringsAndTypes == 0 || blobCount > MaxEntries || minimum > size )
				throw new InvalidDataException( $"KV3 sections of at least {minimum} bytes do not fit the declared layout of {size} bytes" );

			ByteCount = byteCount;
			IntCount = intCount;
			EightCount = eightCount;
			IntsStart = (int)ints;
			EightsStart = (int)eights;
			StringsStart = (int)strings;
			TypesEnd = (int)typesEnd;
		}
	}

	static void RequireTrailer( ReadOnlySpan<byte> tail, string section )
	{
		if ( tail.Length < 4 || BinaryPrimitives.ReadUInt32LittleEndian( tail ) != Trailer )
			throw new InvalidDataException( $"KV3 {section} is not followed by its trailer" );
	}

	// Validate the entire blob stream, but keep its data contiguous and copy only blobs returned by the public reader.
	static ReadOnlySpan<byte> BlobData( ReadOnlySpan<byte> lengths, int count, int expectedBytes, uint compression, int frameSize, ReadOnlySpan<byte> source )
	{
		var lengthsEnd = count * 4;
		RequireTrailer( lengths[lengthsEnd..], "main section" );
		var chunks = lengths[(lengthsEnd + 4)..];
		if ( count == 0 || compression != 1 )
		{
			if ( !chunks.IsEmpty ) throw new InvalidDataException( "KV3 has extra data after its main trailer" );
			if ( count == 0 ) return default;
		}
		long total = 0;
		for ( int i = 0; i < count; i++ )
		{
			var length = BlobLength( lengths, i );
			total += length;
			if ( total > expectedBytes ) throw new InvalidDataException( $"KV3 blobs of {total} bytes exceed {expectedBytes} declared" );
		}

		if ( total != expectedBytes ) throw new InvalidDataException( $"KV3 blobs of {total} bytes instead of {expectedBytes} declared" );

		if ( compression != 1 )
		{
			if ( total > source.Length ) throw new InvalidDataException( $"KV3 blobs of {total} bytes run past their {source.Length}" );
			if ( compression == 0 ) RequireTrailer( source[expectedBytes..], "raw blob stream" );
			return source[..expectedBytes];
		}

		// LZ4: one stream, in chunks of up to a frame each; a chunk expands 255 times at the most
		if ( (chunks.Length & 1) != 0 ) throw new InvalidDataException( "KV3 compressed blob chunk lengths are truncated" );
		var packedLength = 0;
		for ( int i = 0; i < chunks.Length; i += 2 )
		{
			var chunk = BinaryPrimitives.ReadUInt16LittleEndian( chunks[i..] );
			if ( chunk == 0 || chunk > source.Length - packedLength ) throw new InvalidDataException( $"KV3 blob chunk of {chunk} bytes is invalid" );
			packedLength += chunk;
		}

		RequireTrailer( source[packedLength..], "compressed blob stream" );
		if ( (packedLength == 0 && total != 0) || total > packedLength * 255L + 64 )
			throw new InvalidDataException( $"KV3 LZ4 blobs of {packedLength} bytes to {total}" );
		var output = new byte[total];
		var at = 0;
		var position = 0;
		for ( int i = 0; i < count; i++ )
		{
			var end = position + (int)BlobLength( lengths, i );
			while ( position < end )
			{
				if ( chunks.Length < 2 ) throw new InvalidDataException( "KV3 is missing a compressed blob chunk length" );
				var chunk = BinaryPrimitives.ReadUInt16LittleEndian( chunks );
				chunks = chunks[2..];
				var written = Lz4.Decompress( source.Slice( at, chunk ), output.AsSpan( 0, position + Math.Min( end - position, Math.Max( frameSize, 1 ) ) ), position );
				at += chunk;
				if ( written <= position ) throw new InvalidDataException( "KV3 blob chunk decompressed to nothing" );
				position = written;
			}
		}
		if ( !chunks.IsEmpty ) throw new InvalidDataException( "KV3 has unused compressed blob chunks" );

		return output;
	}

	static uint BlobLength( ReadOnlySpan<byte> lengths, int index ) => BinaryPrimitives.ReadUInt32LittleEndian( lengths[(index * 4)..] );

	// A static selection describes what the typed resource readers inspect. Non-selected contents are still validated.
	internal sealed class Projection
	{
		internal static readonly Projection Scalar = new( keepScalar: true );
		internal static readonly Projection Presence = new();
		internal static readonly Projection AnyObject = new();
		internal static readonly Projection Skip = new();

		internal readonly Dictionary<string, Projection> Members;
		internal readonly Projection Element;
		internal readonly int Limit;
		internal readonly bool KeepScalar;
		readonly int maxMemberLength;

		Projection( Dictionary<string, Projection> members = null, Projection element = null, int limit = int.MaxValue, bool keepScalar = false, int maxMemberLength = 0 )
		{
			Members = members;
			Element = element;
			Limit = limit;
			KeepScalar = keepScalar;
			this.maxMemberLength = maxMemberLength;
		}

		internal static Projection Object( params (string Name, Projection Projection)[] fields )
		{
			var members = new Dictionary<string, Projection>( fields.Length, StringComparer.Ordinal );
			var longest = 0;
			foreach ( var (name, projection) in fields )
			{
				members.Add( name, projection );
				longest = Math.Max( longest, name.Length );
			}

			return new( members: members, maxMemberLength: longest );
		}

		internal static Projection Array( Projection element, int limit = int.MaxValue ) => new( element: element, limit: limit );
		internal static Projection ScalarOrArray( Projection element, int limit ) => new( element: element, limit: limit, keepScalar: true );

		internal bool TryMember( ReadOnlySpan<byte> key, out string name, out Projection projection )
		{
			// At most three bytes per UTF-16 code unit, including invalid UTF-8 decoded as replacement characters.
			// Bound the stack buffer by the schema, not the input, and reuse the schema's spelling of matching keys.
			if ( key.Length <= 3L * maxMemberLength )
			{
				Span<char> chars = stackalloc char[key.Length];
				var length = Encoding.UTF8.GetChars( key, chars );
				return Members.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue( chars[..length], out name, out projection );
			}

			name = null;
			projection = null;
			return false;
		}
	}

	/// <summary>A member of an object, or null.</summary>
	public static object Get( this Dictionary<string, object> obj, string name ) => obj.TryGetValue( name, out var value ) ? value : null;

	/// <summary>
	/// Reads the values from their sections: bytes, ints, eight-byte values, strings, then the types. Every read is checked
	/// against its section, so a corrupt index or count throws <see cref="InvalidDataException"/>.
	/// </summary>
	ref struct Parser
	{
		readonly ReadOnlySpan<byte> data;
		readonly int intsStart, eightsStart, typesStart;
		readonly int byteCount, intCount, eightCount;
		readonly string[] strings;
		readonly int[] stringOffsets;
		int nextByte, nextInt, nextEight, nextType, nextBlob, nextBlobOffset, depth, entries, remainingBytes;

		// Projected type mismatches retain nullness and runtime shape without retaining any discarded contents.
		static readonly object Present = true;
		static readonly Dictionary<string, object> EmptyObject = new( StringComparer.Ordinal );

		/// <summary>Where the strings and types section ends and any blob lengths begin.</summary>
		public readonly int EndOfTypes;

		readonly ReadOnlySpan<byte> BlobLengths;
		readonly ReadOnlySpan<byte> BlobData;
		int BlobCount => BlobLengths.Length / 4;

		public Parser( ReadOnlySpan<byte> data, Layout layout, ReadOnlySpan<byte> lengths, ReadOnlySpan<byte> blobs, int budget, bool selective )
		{
			this.data = data;
			byteCount = layout.ByteCount;
			intCount = layout.IntCount;
			eightCount = layout.EightCount;
			intsStart = layout.IntsStart;
			eightsStart = layout.EightsStart;
			EndOfTypes = layout.TypesEnd;
			BlobLengths = lengths;
			BlobData = blobs;
			remainingBytes = budget;

			// The first integer is the string count; each string takes a byte at least
			nextInt = 0;
			var position = layout.StringsStart;
			var count = TakeEntries( Count( EndOfTypes - position ) );
			Charge( 24 + 8L * count );
			strings = new string[count];
			if ( selective )
			{
				Charge( AlignedBytes( 24 + 4L * (count + 1) ) );
				stringOffsets = new int[count + 1];
			}
			for ( int i = 0; i < strings.Length; i++ )
			{
				var length = data[position..EndOfTypes].IndexOf( (byte)0 );
				if ( length < 0 ) throw new InvalidDataException( $"KV3 string {i} isn't terminated" );
				if ( selective ) stringOffsets[i] = position;
				else strings[i] = DecodeString( data.Slice( position, length ) );
				position += length + 1;
			}

			if ( selective ) stringOffsets[^1] = position;
			typesStart = position;
		}

		static long AlignedBytes( long bytes ) => (bytes + 7) & ~7L;

		void Charge( long bytes )
		{
			if ( bytes > remainingBytes ) throw new InvalidDataException( $"KV3 exceeds its {MaxResourceBytes}-byte decoded and materialized budget" );
			remainingBytes -= (int)bytes;
		}

		string DecodeString( ReadOnlySpan<byte> bytes )
		{
			// UTF-8 can't expand to more UTF-16 code units than its encoded length.
			if ( bytes.IsEmpty ) return "";
			Charge( AlignedBytes( 26 + 2L * bytes.Length ) );
			return Encoding.UTF8.GetString( bytes );
		}

		Dictionary<string, object> AllocateObject( int capacity )
		{
			// Cover the 64-bit dictionary, buckets and entries, including prime-capacity rounding.
			Charge( 128 + 72L * capacity );
			return new( capacity, StringComparer.Ordinal );
		}

		static int Take( ref int next, int count, int bound, string lane )
		{
			var at = next;
			if ( count > bound - at ) throw new InvalidDataException( $"KV3 reads {lane} {at} of {bound}" );
			next += count;
			return at;
		}

		int Int() => BinaryPrimitives.ReadInt32LittleEndian( data[(intsStart + 4 * Take( ref nextInt, 1, intCount, "int" ))..] );

		/// <summary>An int that counts something, each taking at least a byte of the <paramref name="most"/> there are.</summary>
		int Count( int most )
		{
			var count = Int();
			if ( count < 0 || count > most ) throw new InvalidDataException( $"KV3 count {count} is out of range 0..{most}" );
			return count;
		}

		int TakeEntries( int count )
		{
			if ( count > MaxEntries - entries ) throw new InvalidDataException( $"KV3 exceeds {MaxEntries} entries" );
			entries += count;
			return count;
		}

		ReadOnlySpan<byte> Eight() => data.Slice( eightsStart + 8 * Take( ref nextEight, 1, eightCount, "eight-byte value" ), 8 );

		byte Byte() => data[Take( ref nextByte, 1, byteCount, "byte" )];

		ReadOnlySpan<byte> Blob( int count )
		{
			if ( count > BlobCount - nextBlob ) throw new InvalidDataException( "KV3 blob value without a blob" );
			var at = nextBlobOffset;
			var end = nextBlob + count;
			while ( nextBlob < end ) nextBlobOffset += (int)BlobLength( BlobLengths, nextBlob++ );
			return BlobData.Slice( at, nextBlobOffset - at );
		}

		byte Type()
		{
			if ( typesStart + nextType >= EndOfTypes ) throw new InvalidDataException( "KV3 types run past their section" );
			var type = data[typesStart + nextType++];
			if ( (type & 0x80) != 0 )
			{
				if ( typesStart + nextType >= EndOfTypes ) throw new InvalidDataException( "KV3 type has no flag byte" );
				nextType++;
			}
			return (byte)(type & 0x7F);
		}

		void CheckString( int index )
		{
			if ( index >= strings.Length ) throw new InvalidDataException( $"KV3 string {index} of {strings.Length}" );
		}

		ReadOnlySpan<byte> StringBytes( int index )
		{
			CheckString( index );
			return index < 0 ? [] : data.Slice( stringOffsets[index], stringOffsets[index + 1] - stringOffsets[index] - 1 );
		}

		string String( int index )
		{
			if ( index < 0 ) return "";
			CheckString( index );
			return strings[index] ??= DecodeString( data.Slice( stringOffsets[index], stringOffsets[index + 1] - stringOffsets[index] - 1 ) );
		}

		public object Root( Projection projection )
		{
			var root = Value( Type(), projection );
			// V2 aligns the value lanes, not the strings/types section: its declared length ends before the trailer.
			if ( typesStart + nextType != EndOfTypes ) throw new InvalidDataException( "KV3 has unused type bytes after its root" );
			if ( nextBlob != BlobCount ) throw new InvalidDataException( "KV3 has unused blobs after its root" );
			return root;
		}

		object Value( byte type, Projection projection )
		{
			if ( type is 8 or 9 or 10 )
			{
				if ( ++depth > MaxDepth ) throw new InvalidDataException( $"KV3 values nested deeper than {MaxDepth}" );
				try
				{
					return Container( type, projection );
				}
				finally
				{
					depth--;
				}
			}

			if ( projection is { KeepScalar: false } )
			{
				SkipScalars( type, 1 );
				return type == 1 || projection == Projection.Skip || projection == Projection.AnyObject ? null : Present;
			}

			if ( type is >= 2 and <= 5 or >= 11 and <= 19 ) Charge( 24 ); // boxed scalar
			switch ( type )
			{
				case 1: return null;
				case 2: return Byte() != 0;
				case 3: return BinaryPrimitives.ReadInt64LittleEndian( Eight() );
				case 4: return BinaryPrimitives.ReadUInt64LittleEndian( Eight() );
				case 5: return BinaryPrimitives.ReadDoubleLittleEndian( Eight() );
				case 6: return String( Int() );
				case 7:
					var blob = Blob( 1 );
					if ( projection is not null || blob.IsEmpty ) return Array.Empty<byte>();
					Charge( AlignedBytes( 24L + blob.Length ) );
					return blob.ToArray();
				case 11: return Int();
				case 12: return (uint)Int();
				case 13: return true;
				case 14: return false;
				case 15: return 0L;
				case 16: return 1L;
				case 17: return 0.0;
				case 18: return 1.0;
				case 19: return BitConverter.Int32BitsToSingle( Int() );
				default: throw new InvalidDataException( $"KV3 value type {type} isn't supported" );
			}
		}

		// Arrays and objects consume a type per member; typed arrays instead consume their element's value stream.
		object Container( byte type, Projection projection )
		{
			switch ( type )
			{
				case 8:
					return ReadArray( TakeEntries( Count( EndOfTypes - typesStart - nextType ) ), -1, projection );
				case 9:
					return ReadObject( TakeEntries( Count( Math.Min( intCount - nextInt - 1, EndOfTypes - typesStart - nextType ) ) ), projection );
				default:
					var length = Count( MaxEntries );
					var elementType = Type();
					var remaining = elementType switch
					{
						2 => byteCount - nextByte,
						3 or 4 or 5 => eightCount - nextEight,
						7 => BlobCount - nextBlob,
						6 or 8 or 9 or 10 or 11 or 12 or 19 => intCount - nextInt,
						_ => MaxEntries - entries,
					};
					if ( length > remaining ) throw new InvalidDataException( "KV3 typed array exceeds its element stream" );
					return ReadArray( TakeEntries( length ), elementType, projection );
			}
		}

		object ReadObject( int count, Projection projection )
		{
			if ( projection is null )
			{
				var full = AllocateObject( count );
				for ( int i = 0; i < count; i++ )
				{
					var name = String( Int() );
					full[name] = Value( Type(), null );
				}

				return full;
			}

			if ( projection.Members is null )
			{
				for ( int i = 0; i < count; i++ )
				{
					CheckString( Int() );
					Skip( Type() );
				}

				return projection == Projection.Skip || projection == Projection.AnyObject ? null : EmptyObject;
			}

			var result = AllocateObject( Math.Min( count, projection.Members.Count ) );
			for ( int i = 0; i < count; i++ )
			{
				if ( projection.TryMember( StringBytes( Int() ), out var name, out var member ) ) result[name] = Value( Type(), member );
				else Skip( Type() );
			}

			return result;
		}

		object ReadArray( int count, int elementType, Projection projection )
		{
			if ( projection == Projection.AnyObject )
			{
				// Only direct object elements count; nevertheless validate all elements, including those after a match.
				if ( elementType >= 0 )
				{
					SkipArray( count, elementType );
					return count > 0 && elementType == 9 ? Present : null;
				}

				var any = false;
				for ( int i = 0; i < count; i++ )
				{
					var type = Type();
					any |= type == 9;
					Skip( type );
				}

				return any ? Present : null;
			}

			if ( projection is { Element: null } )
			{
				SkipArray( count, elementType );
				return projection == Projection.Skip ? null : Array.Empty<object>();
			}

			var kept = Math.Min( count, projection?.Limit ?? count );
			Charge( 24 + 8L * kept );
			var result = new object[kept];
			var element = projection?.Element;
			for ( int i = 0; i < kept; i++ ) result[i] = Value( elementType < 0 ? Type() : (byte)elementType, element );
			SkipArray( count - kept, elementType );
			return result;
		}

		void Skip( byte type ) => Value( type, Projection.Skip );

		void SkipArray( int count, int elementType )
		{
			if ( count == 0 ) return;
			if ( elementType < 0 )
			{
				for ( int i = 0; i < count; i++ ) Skip( Type() );
			}
			else if ( elementType is 8 or 9 or 10 )
			{
				for ( int i = 0; i < count; i++ ) Skip( (byte)elementType );
			}
			else
			{
				SkipScalars( (byte)elementType, count );
			}
		}

		void SkipScalars( byte type, int count )
		{
			switch ( type )
			{
				case 1 or 13 or 14 or 15 or 16 or 17 or 18: break;
				case 2: Take( ref nextByte, count, byteCount, "byte" ); break;
				case 3 or 4 or 5: Take( ref nextEight, count, eightCount, "eight-byte value" ); break;
				case 6:
					for ( int i = 0; i < count; i++ ) CheckString( Int() );
					break;
				case 7: Blob( count ); break;
				case 11 or 12 or 19: Take( ref nextInt, count, intCount, "int" ); break;
				default: throw new InvalidDataException( $"KV3 value type {type} isn't supported" );
			}
		}
	}
}
