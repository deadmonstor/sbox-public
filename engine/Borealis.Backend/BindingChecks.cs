using Borealis.Gpu;
using Borealis.Source2.Shaders;
using Sandbox.ShaderCompiler;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Borealis.Backend;

/// <summary>
/// Development builds' checks of what a draw or dispatch binds against its shader's reflection, at the first bind of each
/// variant with each attribute set (<see cref="ShaderDrawer.CheckBindings"/>): each mistake that otherwise draws with a
/// black texture, zeros or garbage, said once with the shader and binding it's about.
/// <list type="bullet">
/// <item>A resource given nothing where the attributes hold a value under a near name (a misspelling).</item>
/// <item>A resource given a value of a kind it can't bind (a buffer for a texture).</item>
/// <item>A name the view set owns set on the draw's own attributes, which the shader reads from the view instead.</item>
/// <item>A structured buffer whose elements (<see cref="BufferInfo.Stride"/>) aren't the size the shader reads.</item>
/// <item>A constant buffer's bytes not the size the shader compiled, or a struct (<see cref="Describe"/>) whose fields
/// sit at other offsets than the shader's members of the same names.</item>
/// </list>
/// </summary>
public sealed class BindingChecks
{
	readonly Device gpu;

	// Pairs remembered (lastValues), forgotten wholesale past a bound
	const int CheckedKept = 8192;

	// What was said, so it's said once in the process (each context has a drawer of its own)
	static readonly HashSet<string> said = new();

	// The struct each constant buffer's bytes were written from, where the writer said (Describe)
	static readonly ConditionalWeakTable<byte[], Type> described = new();

	/// <summary>Where problems are said; each once.</summary>
	public Action<string> Report { get; set; } = DefaultReport;

	/// <summary>Where checks made from now on report (<see cref="Report"/>): the engine's log.</summary>
	public static Action<string> DefaultReport { get; set; } = message => Console.Error.WriteLine( $"Borealis.Gpu: {message}" );

	internal BindingChecks( Device gpu ) => this.gpu = gpu;

	/// <summary>
	/// Say that <paramref name="data"/>, a constant buffer's bytes set on attributes, holds a <paramref name="type"/>:
	/// its fields are checked against the shader's members of the same names. Development builds only; the engine's
	/// <c>RenderAttributes.SetData&lt;T&gt;</c> calls it.
	/// </summary>
	public static void Describe( byte[] data, Type type )
	{
		if ( data is null ) return;
		if ( type is null )
		{
			described.Remove( data );
			return;
		}

		if ( described.TryGetValue( data, out var known ) && known == type ) return;
		described.AddOrUpdate( data, type );
	}

	/// <summary>Say that <paramref name="copy"/> holds what <paramref name="source"/> does: a copy of the bytes keeps their struct, an untagged source clears it.</summary>
	public static void CopyDescription( byte[] source, byte[] copy )
	{
		if ( source is null || copy is null || ReferenceEquals( source, copy ) ) return;
		Describe( copy, described.TryGetValue( source, out var type ) ? type : null );
	}

	/// <summary>The struct <paramref name="data"/> was said to hold (<see cref="Describe"/>), or null.</summary>
	public static Type DescriptionOf( byte[] data ) => data is not null && described.TryGetValue( data, out var type ) ? type : null;

	/// <summary>
	/// Check a variant's bindings with <paramref name="attributes"/>: each binding again whenever its value (or the struct
	/// its bytes hold) changes from what this pair last had, inherited values included, so a set reused from draw to draw
	/// is checked as it changes and costs a comparison a binding while it doesn't.
	/// </summary>
	internal void Check( ShaderVariant variant, ShaderAttributes attributes )
	{
		if ( variant is null || attributes is null ) return;
		var resources = variant.ResourceSpan;
		CheckedPair last;
		lock ( lastValues )
		{
			if ( !lastValues.TryGetValue( (variant, attributes), out last ) )
			{
				if ( lastValues.Count >= CheckedKept ) lastValues.Clear();
				lastValues[(variant, attributes)] = last = new( resources.Length );
			}
		}

		// A name added or taken away (here or in the set under) may be what a missing binding's misspelling is
		var revision = attributes.Revision;
		var namesChanged = last.Names != revision;
		last.Names = revision;

		var shader = variant.Shader?.Name ?? "a shader";
		for ( int i = 0; i < resources.Length; i++ )
		{
			ref readonly var resource = ref resources[i];

			// What a draw's attributes fill: resources named by attribute, and constant buffers by name (a module's
			// cbuffer reflects as a material variable, and binds from the attributes all the same)
			if ( resource.Variable is not { } variable || string.IsNullOrEmpty( resource.Name ) ) continue;
			if ( variable.Source != VariableSource.Attribute && resource.Kind != ShaderResourceKind.ConstantBuffer ) continue;
			if ( resource.Kind is ShaderResourceKind.MaterialConstants or ShaderResourceKind.Counter ) continue;
			var value = attributes.Get( variable.BindingId );
			var type = value is byte[] bytes ? DescriptionOf( bytes ) : null;
			ref var old = ref last.Values[i];
			if ( ReferenceEquals( old.Value, value ) && old.Type == type && !(value is null && namesChanged) ) continue;
			old = (value, type);

			if ( value is null )
			{
				if ( resource.Kind == ShaderResourceKind.StorageTexture ) Say( $"{Where( shader, resource )} requires a writable texture; none was bound" );
				else if ( NearName( resource.Name, attributes, variant ) is { } near ) Say( $"{Where( shader, resource )} was given nothing, so it reads a placeholder; the attributes have '{near}': misspelled?" );
				continue;
			}

			if ( !Fits( resource.Kind, value ) )
			{
				Say( $"{Where( shader, resource )} is a {KindName( resource.Kind )} and was given {DescribeValue( value )}, which it can't bind; it reads a placeholder" );
				continue;
			}

			if ( resource.Kind is ShaderResourceKind.Texture or ShaderResourceKind.StorageTexture && TextureProblem( resource.Dimension, resource.Kind == ShaderResourceKind.StorageTexture, value ) is { } issue )
				Say( $"{Where( shader, resource )}: {issue}" );
			if ( resource.Kind == ShaderResourceKind.Buffer && value is BufferHandle buffer )
				foreach ( var stage in Stages( variant ) )
					if ( CheckStride( stage, resource, buffer ) ) break;
			if ( resource.Kind == ShaderResourceKind.ConstantBuffer && value is byte[] data ) CheckConstants( variant, resource, data );
		}

		// The view set's names, again whenever the set's values change
		if ( !variant.UsesViewSet ) return;
		var version = attributes.ValuesVersion;
		if ( last.View == version ) return;
		last.View = version;
		CheckViewOwned( shader, attributes );
	}

	sealed class CheckedPair( int count )
	{
		public int Names = int.MinValue;
		public int View = int.MinValue;
		public readonly (object Value, Type Type)[] Values = new (object, Type)[count];
	}

	readonly Dictionary<(ShaderVariant, ShaderAttributes), CheckedPair> lastValues = new();

	internal void ForgetRetiredVariants( ShaderLibrary shaders )
	{
		lock ( lastValues )
			foreach ( var key in lastValues.Keys )
				if ( !shaders.HasCurrentSource( key.Item1 ) ) lastValues.Remove( key );
	}

	string TextureProblem( SpirvImageDimension expected, bool storage, object value )
	{
		var dimension = expected switch
		{
			SpirvImageDimension.Cube => TextureDimension.TextureCube,
			SpirvImageDimension.CubeArray => TextureDimension.TextureCubeArray,
			SpirvImageDimension.Texture2DArray => TextureDimension.Texture2DArray,
			SpirvImageDimension.Texture3D => TextureDimension.Texture3D,
			_ => TextureDimension.Texture2D,
		};
		return TextureProblem( dimension, expected == SpirvImageDimension.Texture2DMS, storage, value );
	}

	string TextureProblem( TextureDimension expected, bool multisampled, bool storage, object value )
	{
		TextureDimension dimension;
		int samples;
		TextureUsage usage;
		string name;
		switch ( value )
		{
			case BackendTexture backend when backend.IsValid && ReferenceEquals( backend.Device.Gpu, gpu ):
				var info = gpu.InfoOf( backend.Handle );
				(dimension, samples, usage, name) = (backend.Dimension, backend.Samples, info.Usage, backend.Name);
				break;
			case TextureHandle texture when gpu.IsAlive( texture ):
				var raw = gpu.InfoOf( texture );
				(dimension, samples, usage, name) = (raw.Dimension, raw.Samples, raw.Usage, raw.Name);
				break;
			case TextureViewHandle view when gpu.TryDescribeTextureView( view, out dimension, out samples, out usage, out name ):
				break;
			default:
				return "the texture or view does not name a live resource on this device";
		}
		if ( dimension != expected || (samples > 1) != multisampled )
			return $"expected {expected}{(multisampled ? " multisampled" : "")}, got '{name}' ({dimension}, {samples} samples)";
		var required = storage ? TextureUsage.Storage : TextureUsage.Sampled;
		return (usage & required) != 0 ? null : $"'{name}' does not support {required} binding";
	}

	readonly ConditionalWeakTable<object, Dictionary<(int Set, int Binding), (object Value, Type Type)>> slotValues = new();

	bool Changed( object stage, int set, int binding, object value )
	{
		var slots = slotValues.GetValue( stage, static _ => new() );
		var key = (set, binding);
		var type = value is byte[] bytes ? DescriptionOf( bytes ) : null;
		if ( slots.TryGetValue( key, out var previous ) && ReferenceEquals( previous.Value, value ) && previous.Type == type ) return false;
		slots[key] = (value, type);
		return true;
	}

	// Used by scene resolvers after the object's layer or the pass selected the value, not by scanning irrelevant attributes.
	internal void CheckScene( ShaderStage stage, in ShaderResource resource, object value )
	{
		if ( stage is null || value is null || !Changed( stage, resource.Set, resource.Binding, value ) ) return;
		switch ( resource.Kind )
		{
			case ShaderResourceKind.Texture:
				if ( value is BackendTexture )
				{
					if ( TextureProblem( resource.Dimension, false, value ) is { } issue ) Say( $"{Where( stage.ToString(), resource )}: {issue}" );
					return;
				}
				break;
			case ShaderResourceKind.Buffer:
				if ( value is GpuBuffer { Resource: BackendBuffer { Live: true } buffer } )
				{
					CheckStride( stage, resource, buffer.Handle );
					return;
				}
				break;
			case ShaderResourceKind.ConstantBuffer:
				if ( value is byte[] bytes )
				{
					CheckConstants( stage, resource, bytes );
					return;
				}
				break;
			default:
				return;
		}
		Say( $"{Where( stage.ToString(), resource )} is a {KindName( resource.Kind )} and was given {DescribeValue( value )}" );
	}

	internal void CheckSurface( CompiledStage stage, ShaderBinding binding, object value, bool scene )
	{
		if ( value is null || !Changed( stage, binding.Set, binding.Binding, value ) ) return;
		string problem = null;
		switch ( binding.Kind )
		{
			case BindingKind.ConstantBuffer:
				if ( value is not byte[] bytes ) problem = $"expected constant buffer bytes, got {DescribeValue( value )}";
				else if ( binding.Size > 0 && binding.Size != bytes.Length ) problem = $"expected {binding.Size} bytes, got {bytes.Length}";
				break;
			case BindingKind.Buffer:
				var buffer = value switch
				{
					GpuBuffer { Resource: BackendBuffer { Live: true } native } when scene => native.Handle,
					BufferHandle raw when !scene => raw,
					_ => default,
				};
				if ( !buffer.IsValid ) problem = $"expected a live buffer, got {DescribeValue( value )}";
				else if ( binding.BufferType == BufferBindingKind.Structured )
				{
					var stride = gpu.StrideOf( buffer );
					foreach ( var reflected in surfaceReflection.GetValue( stage, static s => SpirvReflection.Read( s.Spirv ) ).Bindings )
					{
						if ( reflected.Set != binding.Set || reflected.Binding != binding.Binding ) continue;
						if ( reflected.ElementStride != 0 && stride != 0 && reflected.ElementStride != stride )
							problem = $"reads {reflected.ElementStride}-byte elements, but '{gpu.NameOf( buffer )}' has {stride}-byte elements";
						break;
					}
				}
				break;
			case BindingKind.Texture or BindingKind.StorageTexture:
				if ( scene ? value is BackendTexture : value is TextureHandle or TextureViewHandle )
					problem = TextureProblem( BackendContext.Dimension( binding.Shape ), binding.Kind == BindingKind.StorageTexture, value );
				else
					problem = $"expected a texture, got {DescribeValue( value )}";
				break;
		}
		if ( problem is not null ) Say( $"{stage.Entry}: binding {binding.Set}.{binding.Binding} '{binding.Name}': {problem}" );
	}

	readonly ConditionalWeakTable<CompiledStage, SpirvReflection> surfaceReflection = new();

	static string Where( string shader, in ShaderResource resource ) => $"{shader}: binding {resource.Set}.{resource.Binding} '{resource.Name}'";

	bool CheckStride( ShaderStage stage, in ShaderResource resource, BufferHandle buffer )
	{
		if ( stage.Reflection is not { } reflection || !buffer.IsValid ) return false;
		foreach ( var binding in reflection.Bindings )
		{
			if ( binding.Set != resource.Set || binding.Binding != resource.Binding || binding.ElementStride == 0 ) continue;
			var type = resource.Variable?.Type ?? VariableType.Undefined;
			if ( type is VariableType.ByteAddressBuffer or VariableType.RWByteAddressBuffer ) return true;
			if ( binding.ElementStride <= 4 && type is not (VariableType.StructuredBuffer or VariableType.RWStructuredBuffer or VariableType.AppendStructuredBuffer or VariableType.ConsumeStructuredBuffer or VariableType.RWStructuredBufferWithCounter) ) return true;
			var given = gpu.StrideOf( buffer );
			if ( given > 0 && binding.ElementStride != given ) Say( $"{Where( stage.ToString(), resource )} reads {binding.ElementStride}-byte elements, and was given '{gpu.NameOf( buffer )}' of {given}-byte elements: its struct doesn't match the shader's" );
			return true;
		}
		return false;
	}

	void CheckConstants( ShaderVariant variant, in ShaderResource resource, byte[] data )
	{
		foreach ( var stage in Stages( variant ) )
			if ( CheckConstants( stage, resource, data ) ) return;
	}

	bool CheckConstants( ShaderStage stage, in ShaderResource resource, byte[] data )
	{
		var name = resource.Variable?.Name;
		foreach ( var layout in stage.Program?.ConstantBuffers ?? [] )
		{
			if ( !string.Equals( layout.Name, name, StringComparison.OrdinalIgnoreCase ) && !string.Equals( layout.Name, resource.Name, StringComparison.OrdinalIgnoreCase ) ) continue;
			if ( layout.Size > 0 && data.Length != layout.Size ) Say( $"{Where( stage.ToString(), resource )} is {layout.Size} bytes, and was given {data.Length}" );
			if ( described.TryGetValue( data, out var type ) ) CompareFields( type, layout, Members( stage, layout, resource ), data.Length, Where( stage.ToString(), resource ) );
			return true;
		}
		return false;
	}

	// A constant buffer's members by name and offset: the compiled layout's, or where it has none (a module's) the SPIR-V's
	static IEnumerable<(string Name, int Offset)> Members( ShaderStage stage, ConstantBufferLayout layout, ShaderResource resource )
	{
		if ( layout.Members is { Length: > 0 } members ) return members.Select( m => (m.Name, m.Offset) );
		var block = stage.Reflection?.Blocks.FirstOrDefault( b => b.Set == resource.Set && b.Binding == resource.Binding );
		return block is null ? [] : block.Members.Select( m => (m.Name, m.Offset) );
	}

	void CompareFields( Type type, ConstantBufferLayout layout, IEnumerable<(string Name, int Offset)> members, int bytes, string where )
	{
		if ( bytes < layout.Size ) Say( $"{where} is {layout.Size} bytes, and was given a {type.Name} of {bytes}" );
		if ( FieldOffsets( type ) is not { } fields )
		{
			Say( $"{where} was given a {type.Name}, whose layout in memory isn't declared (sequential or explicit with only plain fields): its fields can't be checked against the shader's" );
			return;
		}

		foreach ( var (fieldName, offset) in fields )
		{
			foreach ( var member in members )
			{
				if ( !SameMember( member.Name, fieldName ) ) continue;
				if ( offset != member.Offset ) Say( $"{where}: {member.Name} is at byte {member.Offset}, and {type.Name}.{fieldName} at {offset}: the shader reads another field there" );
				break;
			}
		}
	}

	/// <summary>
	/// A struct's fields and where they are in the bytes <c>SetData&lt;T&gt;</c> uploads (its memory, as
	/// <c>MemoryMarshal.AsBytes</c> reads it), or null where that isn't fixed: an auto layout (a tuple), or fields whose
	/// marshalled layout isn't their memory's (a bool, a char). Found once a type.
	/// </summary>
	internal static (string Name, int Offset)[] FieldOffsets( Type type ) => fieldOffsets.GetValue( type, static type =>
	{
		if ( !type.IsLayoutSequential && !type.IsExplicitLayout ) return null;
		var fields = type.GetFields( System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance );
		var offsets = new (string, int)[fields.Length];
		try
		{
			for ( int i = 0; i < fields.Length; i++ )
			{
				if ( fields[i].FieldType == typeof( bool ) || fields[i].FieldType == typeof( char ) ) return null;
				offsets[i] = (fields[i].Name, (int)Marshal.OffsetOf( type, fields[i].Name ));
			}

			return Marshal.SizeOf( type ) == SizeOfManaged( type ) ? offsets : null;
		}
		catch ( ArgumentException )
		{
			return null;
		}
	} );

	static readonly ConditionalWeakTable<Type, (string Name, int Offset)[]> fieldOffsets = new();

	// The size the struct's memory has (what's uploaded), against its marshalled size: different, and offsets can't be trusted
	static int SizeOfManaged( Type type ) => (int)typeof( System.Runtime.CompilerServices.Unsafe ).GetMethod( nameof( System.Runtime.CompilerServices.Unsafe.SizeOf ) ).MakeGenericMethod( type ).Invoke( null, null );

	static readonly HashSet<string> viewOwned = ViewOwnedNames();

	static HashSet<string> ViewOwnedNames()
	{
		var names = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (_, _, attribute) in ShaderAbi.ViewSetBindings ) names.Add( attribute );
		foreach ( var (attribute, _, _) in ShaderAbi.ViewEnvironmentBlocks ) names.Add( attribute );
		foreach ( var lookup in ShaderAbi.ViewEnvironmentLookups ) names.Add( lookup );
		return names;
	}

	static readonly int[] viewOwnedIds = [.. viewOwned.Select( AttributeIds.Of )];

	void CheckViewOwned( string shader, ShaderAttributes attributes )
	{
		// Only the draw's own values: the view's (its block's) show through from under them
		if ( attributes.Under is null ) return;
		foreach ( var id in viewOwnedIds )
		{
			if ( attributes.Own( id ) ) Say( $"{shader}: '{AttributeIds.NameOf( id )}' is set on the draw, but the view set owns it: the shader reads the view's, not this" );
		}
	}

	static IEnumerable<ShaderStage> Stages( ShaderVariant variant )
	{
		if ( variant.Vertex is { } vertex ) yield return vertex;
		if ( variant.Pixel is { } pixel ) yield return pixel;
		if ( variant.Compute is { } compute ) yield return compute;
		if ( variant.Task is { } task ) yield return task;
		if ( variant.Mesh is { } mesh ) yield return mesh;
	}

	void Say( string message )
	{
		lock ( said )
		{
			if ( !said.Add( message ) ) return;
		}

		Report?.Invoke( message );
	}

	/// <summary>
	/// A scene draw's texture of another shape than the shader's binding (a cube for a <c>Texture2D</c>, multisampled for
	/// one that isn't), which binds the placeholder instead: said once, in development builds, by the binding's name.
	/// </summary>
	internal static void WrongShape( string binding, TextureDimension expected, bool multisampled, BackendTexture texture )
	{
		if ( !ShaderDrawer.CheckBindingsByDefault ) return;
		SayOnce( $"binding '{binding}' is a {expected}{(multisampled ? " (multisampled)" : "")} and was given '{texture.Name}', a {texture.Dimension}{(texture.Samples > 1 ? $" of {texture.Samples} samples" : "")}, which it can't bind; it reads a placeholder" );
	}

	/// <summary>Say a binding problem found elsewhere (the view set's blocks) through <see cref="DefaultReport"/>, once in the process.</summary>
	public static void SayOnce( string message )
	{
		lock ( said )
		{
			if ( !said.Add( message ) ) return;
		}

		DefaultReport?.Invoke( message );
	}

	static bool Fits( ShaderResourceKind kind, object value ) => kind switch
	{
		ShaderResourceKind.Texture => value is TextureHandle or TextureViewHandle,
		ShaderResourceKind.StorageTexture => value is TextureHandle or TextureViewHandle,
		ShaderResourceKind.Buffer => value is BufferHandle,
		ShaderResourceKind.ConstantBuffer => value is byte[],
		_ => true,
	};

	static string KindName( ShaderResourceKind kind ) => kind switch
	{
		ShaderResourceKind.Texture => "texture",
		ShaderResourceKind.StorageTexture => "storage texture",
		ShaderResourceKind.Buffer => "buffer",
		ShaderResourceKind.ConstantBuffer => "constant buffer",
		_ => kind.ToString(),
	};

	static string DescribeValue( object value ) => value switch
	{
		TextureHandle or TextureViewHandle => "a texture",
		BufferHandle => "a buffer",
		byte[] => "constant buffer bytes",
		float[] => "a number",
		BindlessTexture => "a bindless texture's index",
		_ => value.GetType().Name,
	};

	/// <summary>A name among the attributes a letter or two from <paramref name="name"/>, ignoring case and underscores; null if none.</summary>
	static string NearName( string name, ShaderAttributes attributes, ShaderVariant variant )
	{
		var wanted = Plain( name );
		if ( wanted.Length < 4 ) return null;
		foreach ( var (other, _) in attributes.Values )
		{
			// A name the shader reads itself is another binding, not a misspelling of this one
			if ( Reads( variant, other ) ) continue;
			var plain = Plain( other );
			if ( plain == wanted ) return other;
			if ( Math.Abs( plain.Length - wanted.Length ) <= 2 && Distance( plain, wanted ) <= 2 ) return other;
		}

		return null;
	}

	static bool Reads( ShaderVariant variant, string name )
	{
		foreach ( ref readonly var resource in variant.ResourceSpan )
		{
			if ( string.Equals( resource.Name, name, StringComparison.OrdinalIgnoreCase ) ) return true;
		}

		foreach ( var stage in Stages( variant ) )
		{
			foreach ( var (variable, _) in stage.MaterialConstants )
			{
				if ( string.Equals( variable.Attribute, name, StringComparison.OrdinalIgnoreCase ) ) return true;
			}
		}

		return false;
	}

	static string Plain( string name ) => name.Replace( "_", "" ).ToLowerInvariant();

	// Shader members are often the field's name with a g_ and a type letter or two before it (g_vTint for Tint)
	internal static bool SameMember( string member, string field )
	{
		if ( string.IsNullOrEmpty( member ) ) return false;
		var m = member.StartsWith( "g_", StringComparison.Ordinal ) ? member[2..] : member;
		if ( string.Equals( m, field, StringComparison.OrdinalIgnoreCase ) ) return true;
		var prefix = m.Length - field.Length;
		return prefix is > 0 and <= 2 && m.EndsWith( field, StringComparison.OrdinalIgnoreCase ) && m[..prefix].All( char.IsLower ) && char.IsUpper( m[prefix] );
	}

	static int Distance( string a, string b )
	{
		Span<int> row = stackalloc int[b.Length + 1];
		for ( int j = 0; j <= b.Length; j++ ) row[j] = j;
		for ( int i = 1; i <= a.Length; i++ )
		{
			var diagonal = row[0];
			row[0] = i;
			for ( int j = 1; j <= b.Length; j++ )
			{
				var above = row[j];
				row[j] = Math.Min( Math.Min( row[j] + 1, row[j - 1] + 1 ), diagonal + (a[i - 1] == b[j - 1] ? 0 : 1) );
				diagonal = above;
			}
		}

		return row[b.Length];
	}
}
