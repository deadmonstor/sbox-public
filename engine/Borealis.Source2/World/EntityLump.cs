using Borealis.Source2.Models;
using Borealis.Source2.Resources;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;

namespace Borealis.Source2.World;

/// <summary>
/// A compiled map's entity lump (<c>.vents_c</c>, KV3 <c>DATA</c>): its entities' key values and the lumps under it
/// (<c>m_childLumps</c>). Each entity's key values are a binary blob (<c>m_keyValuesData</c>): a version, a count of
/// keys stored by hash and a count stored with their names, then per key its hash (MurmurHash2 of the lower-case name,
/// seed <c>0x31415926</c>), its name for the second kind, its field type and its value. Newer lumps may keep them as
/// KV3 (<c>m_keyValues3Data</c>) instead.
/// </summary>
public sealed class EntityLump
{
	/// <summary>The lump's path, <c>maps/construct_25/entities/default_ents.vents</c>.</summary>
	public string Name { get; init; }

	/// <summary>Its entities.</summary>
	public IReadOnlyList<MapEntity> Entities { get; init; }

	/// <summary>The lumps under it, by path.</summary>
	public IReadOnlyList<string> ChildLumps { get; init; }

	/// <summary>The name it's found by (<c>m_name</c>): <c>default_ents</c>; empty where it has none.</summary>
	public string LumpName { get; init; }

	/// <summary>Read a lump from <paramref name="content"/>.</summary>
	public static EntityLump Load( ContentFiles content, string path )
	{
		var root = Kv3.Read( ResourceFile.Read( content.Read( path ) ).Block( "DATA" ) ) as Dictionary<string, object>
			?? throw new InvalidDataException( $"{path}: DATA isn't an object" );

		var entities = new List<MapEntity>();
		foreach ( var entry in Kv.Objects( root.Get( "m_entityKeyValues" ) ) )
		{
			if ( entry.Get( "m_keyValuesData" ) is byte[] { Length: > 0 } data ) entities.Add( MapEntity.Read( data ) );
			else if ( entry.Get( "m_keyValues3Data" ) is Dictionary<string, object> kv3 ) entities.Add( MapEntity.FromKv3( kv3 ) );
		}

		return new EntityLump { Name = path, Entities = entities, ChildLumps = Kv.Strings( root.Get( "m_childLumps" ) ), LumpName = root.Get( "m_name" ) as string ?? "" };
	}
}

/// <summary>
/// One entity's key values, looked up by name (hashed as the compiler hashed them). Values are as stored: strings,
/// floats, ints, bools, vectors (<see cref="Vector3"/>), colours (four bytes) and so on; the typed getters also read
/// the string forms Hammer writes (<c>"1 2 3"</c>).
/// </summary>
public sealed class MapEntity
{
	readonly Dictionary<uint, object> values;

	MapEntity( Dictionary<uint, object> values ) => this.values = values;

	/// <summary>How many key values it has.</summary>
	public int Count => values.Count;

	/// <summary>Every key value by its key's hash (<see cref="Hash"/>), as stored.</summary>
	public IEnumerable<KeyValuePair<uint, object>> Values => values;

	/// <summary>
	/// A stored value as native's entity key values give it as a string (<c>CVariantBase::AssignTo( char * )</c>): numbers as
	/// <c>%g</c>, vectors and angles as numbers with spaces between, bools as <c>true</c>/<c>false</c>, colours as four
	/// whole numbers. Null for what native has no string for.
	/// </summary>
	public static string Format( object value ) => value switch
	{
		null => null,
		string s => s,
		float f => G( f ),
		double d => G( d ),
		int i => i.ToString( System.Globalization.CultureInfo.InvariantCulture ),
		uint u => u.ToString( System.Globalization.CultureInfo.InvariantCulture ),
		long l => l.ToString( System.Globalization.CultureInfo.InvariantCulture ),
		ulong ul => ul.ToString( System.Globalization.CultureInfo.InvariantCulture ),
		short s => s.ToString( System.Globalization.CultureInfo.InvariantCulture ),
		byte b => ((char)b).ToString(),
		bool b => b ? "true" : "false",
		Vector2 v => $"{G( v.X )} {G( v.Y )}",
		Vector3 v => $"{G( v.X )} {G( v.Y )} {G( v.Z )}",
		Vector4 v => $"{G( v.X )} {G( v.Y )} {G( v.Z )} {G( v.W )}",
		byte[] { Length: 4 } c => $"{c[0]} {c[1]} {c[2]} {c[3]}",
		_ => null,
	};

	/// <summary>A number as C's <c>%g</c> writes it: six significant digits, no trailing zeros, an exponent of two digits or more.</summary>
	public static string G( double value )
	{
		if ( value == 0 ) return value.ToString( System.Globalization.CultureInfo.InvariantCulture ) == "-0" ? "-0" : "0";
		if ( double.IsNaN( value ) ) return "nan";
		if ( double.IsInfinity( value ) ) return value > 0 ? "inf" : "-inf";

		// %g: scientific when the exponent is below -4 or at least the precision
		var exponent = (int)Math.Floor( Math.Log10( Math.Abs( value ) ) );
		var rounded = double.Parse( value.ToString( "E5", System.Globalization.CultureInfo.InvariantCulture ), System.Globalization.CultureInfo.InvariantCulture );
		if ( rounded != 0 ) exponent = (int)Math.Floor( Math.Log10( Math.Abs( rounded ) ) );
		if ( exponent < -4 || exponent >= 6 )
		{
			var mantissa = (rounded / Math.Pow( 10, exponent )).ToString( "0.#####", System.Globalization.CultureInfo.InvariantCulture );
			return $"{mantissa}e{(exponent < 0 ? '-' : '+')}{Math.Abs( exponent ):00}";
		}

		var decimals = Math.Max( 0, 5 - exponent );
		return rounded.ToString( decimals == 0 ? "0" : "0." + new string( '#', decimals ), System.Globalization.CultureInfo.InvariantCulture );
	}

	static readonly uint ClassKey = Hash( "classname" ), OriginKey = Hash( "origin" ), AnglesKey = Hash( "angles" );

	/// <summary>Its class, <c>light_spot</c>.</summary>
	public string ClassName => StringValue( this[ClassKey], null );

	/// <summary>A key's value, or null.</summary>
	public object this[string key] => this[Hash( key )];

	object this[uint key] => values.GetValueOrDefault( key );

	/// <summary>A key's value as a string, or <paramref name="fallback"/>.</summary>
	public string String( string key, string fallback = null ) => StringValue( this[key], fallback );

	static string StringValue( object value, string fallback ) => value switch
	{
		null => fallback,
		string s => s,
		object o => System.Convert.ToString( o, System.Globalization.CultureInfo.InvariantCulture ),
	};

	/// <summary>A key's value as a number, or <paramref name="fallback"/>.</summary>
	public float Float( string key, float fallback = 0 ) => FloatValue( this[key], fallback );

	static float FloatValue( object value, float fallback ) => value switch
	{
		float f => f,
		double d => (float)d,
		int i => i,
		uint u => u,
		long l => l,
		ulong ul => ul,
		short s => s,
		byte b => b,
		bool b => b ? 1 : 0,
		string s when float.TryParse( s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f ) => f,
		_ => fallback,
	};

	/// <summary>
	/// A key's value as a whole number, exactly where it's stored as one (a light probe volume's <c>handshake</c> is past
	/// what a float holds), or <paramref name="fallback"/>.
	/// </summary>
	public int Int( string key, int fallback = 0 ) => this[key] switch
	{
		int i => i,
		uint u => unchecked((int)u),
		long l => unchecked((int)l),
		ulong ul => unchecked((int)ul),
		double d => (int)d,
		string s when long.TryParse( s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var l ) => unchecked((int)l),
		null => fallback,
		var value => (int)FloatValue( value, fallback ),
	};

	/// <summary>A key's value as a bool: true, or a non-zero number.</summary>
	public bool Bool( string key, bool fallback = false ) => this[key] switch
	{
		null => fallback,
		bool b => b,
		string s when bool.TryParse( s, out var b ) => b,
		var value => FloatValue( value, fallback ? 1 : 0 ) != 0,
	};

	/// <summary>A key's value as three numbers (a vector, angles), or <paramref name="fallback"/>.</summary>
	public Vector3 Vector( string key, Vector3 fallback = default ) => VectorValue( this[key], fallback );

	static Vector3 VectorValue( object value, Vector3 fallback )
	{
		switch ( value )
		{
			case Vector3 v: return v;
			case Vector4 v: return new Vector3( v.X, v.Y, v.Z );
			case string s:
				return TryComponents( s, 3, out var parsed ) ? new Vector3( parsed.X, parsed.Y, parsed.Z ) : fallback;
			default: return fallback;
		}
	}

	/// <summary>A colour as four 0-255 components (alpha 255 when it has three), or <paramref name="fallback"/>.</summary>
	public Vector4 Color( string key, Vector4 fallback = default )
	{
		switch ( this[key] )
		{
			case byte[] { Length: >= 4 } c: return new Vector4( c[0], c[1], c[2], c[3] );
			case Vector3 v: return new Vector4( v, 255 );
			case Vector4 v: return v;
			case string s:
				return TryComponents( s, 4, out var parsed ) ? parsed : fallback;
			default: return fallback;
		}
	}

	static bool TryComponents( ReadOnlySpan<char> text, int max, out Vector4 value )
	{
		Span<float> components = stackalloc float[4];
		components[3] = 255;
		var count = 0;
		foreach ( var range in text.Split( ' ' ) )
		{
			var part = text[range];
			if ( part.IsEmpty ) continue;
			if ( !float.TryParse( part, System.Globalization.NumberStyles.Float | System.Globalization.NumberStyles.AllowThousands,
				System.Globalization.CultureInfo.InvariantCulture, out components[count] ) )
			{
				value = default;
				return false;
			}
			if ( ++count == max ) break;
		}

		value = count < 3 ? default : new Vector4( components[0], components[1], components[2], components[3] );
		return count >= 3;
	}

	/// <summary>Its position (<c>origin</c>).</summary>
	public Vector3 Origin => VectorValue( this[OriginKey], default );

	/// <summary>Its pitch, yaw and roll in degrees (<c>angles</c>).</summary>
	public Vector3 Angles => VectorValue( this[AnglesKey], default );

	/// <summary>The hash a key is stored by: MurmurHash2 of its lower-case name, seed <c>0x31415926</c>.</summary>
	public static uint Hash( string key )
	{
		const uint M = 0x5bd1e995;
		Span<char> lower = key.Length <= 128 ? stackalloc char[key.Length] : new char[key.Length];
		var written = key.AsSpan().ToLowerInvariant( lower );
		var capacity = Encoding.UTF8.GetMaxByteCount( written );
		Span<byte> data = capacity <= 512 ? stackalloc byte[capacity] : new byte[capacity];
		var length = Encoding.UTF8.GetBytes( lower[..written], data );
		var h = 0x31415926u ^ (uint)length;
		var i = 0;
		for ( ; length >= 4; i += 4, length -= 4 )
		{
			var k = BinaryPrimitives.ReadUInt32LittleEndian( data[i..] ) * M;
			k ^= k >> 24;
			k *= M;
			h = h * M ^ k;
		}

		if ( length == 3 ) h ^= (uint)data[i + 2] << 16;
		if ( length >= 2 ) h ^= (uint)data[i + 1] << 8;
		if ( length >= 1 ) h = (h ^ data[i]) * M;

		h ^= h >> 13;
		h *= M;
		h ^= h >> 15;
		return h;
	}

	internal static MapEntity Read( byte[] data )
	{
		var reader = new ByteReader( data );
		if ( reader.UInt() != 1 ) throw new InvalidDataException( "Unsupported map entity blob version" );
		var hashed = reader.UInt();
		var named = reader.UInt();
		if ( hashed * 8L + named * 9L > reader.Remaining ) throw new InvalidDataException( "Map entity keys run past the blob" );
		var values = new Dictionary<uint, object>( (int)(hashed + named) );

		for ( int i = 0; i < hashed; i++ )
		{
			var hash = reader.UInt();
			values[hash] = Value( reader, reader.UInt() );
		}

		for ( int i = 0; i < named; i++ )
		{
			reader.UInt();
			var name = reader.Terminated();
			values[Hash( name )] = Value( reader, reader.UInt() );
		}

		return new MapEntity( values );
	}

	internal static MapEntity FromKv3( Dictionary<string, object> kv3 )
	{
		var source = kv3.Get( "values" ) as Dictionary<string, object> ?? kv3;
		var values = new Dictionary<uint, object>( source.Count );
		foreach ( var (name, value) in source )
			values[Hash( name )] = value is object[] a && a.All( v => v is double or float or long or int ) ? Vector3Of( a ) : value;
		return new MapEntity( values );
	}

	static object Vector3Of( object[] a ) => a.Length switch
	{
		3 => new Vector3( (float)Kv.Number( a[0] ), (float)Kv.Number( a[1] ), (float)Kv.Number( a[2] ) ),
		4 => new Vector4( (float)Kv.Number( a[0] ), (float)Kv.Number( a[1] ), (float)Kv.Number( a[2] ), (float)Kv.Number( a[3] ) ),
		_ => a,
	};

	/// <summary>A value by its field type (<c>fieldtype_t</c>).</summary>
	static object Value( ByteReader reader, uint type ) => type switch
	{
		1 or 15 => reader.Float(), // float, time
		2 or 17 or 28 or 30 or 31 or 53 => reader.Terminated(), // string, sound name, resource, C string, script, utl string
		3 or 14 or 39 or 45 or 46 => new Vector3( reader.Float(), reader.Float(), reader.Float() ), // vector, position, angles, direction
		4 or 27 => new Vector4( reader.Float(), reader.Float(), reader.Float(), reader.Float() ), // quaternion, vector4
		5 => reader.Int(), // int
		6 => reader.Byte() != 0, // bool
		7 => reader.Short(),
		8 => reader.Byte(), // char
		9 => reader.Bytes( 4 ), // colour, four bytes
		13 or 16 or 37 or 38 => reader.UInt(), // handle, tick, uint, token
		25 => new Vector2( reader.Float(), reader.Float() ),
		26 => reader.Long(), // int64
		33 => reader.ULong(), // uint64
		34 => BitConverter.Int64BitsToDouble( reader.Long() ), // double
		20 or 21 => reader.Bytes( 64 ), // matrices
		22 => reader.Bytes( 48 ),
		_ => throw new InvalidDataException( $"Entity key value type {type} isn't read" ),
	};
}
