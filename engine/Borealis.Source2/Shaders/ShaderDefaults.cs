using Borealis.Gpu;
using System.Buffers.Binary;
using System.Numerics;

namespace Borealis.Source2.Shaders;

/// <summary>
/// What to bind where nothing better is known: black textures of every dimension, zeroed buffers, a default vertex
/// stream reading <c>(0, 0, 0, 1)</c> as native's input layouts do for streams a mesh doesn't have, and samplers made
/// from shaders' sampler states. Owned by a device; thread-safe.
/// </summary>
public sealed class ShaderDefaults : IDisposable
{
	readonly Device gpu;
	readonly Dictionary<SpirvImageDimension, TextureHandle> textures = new();
	readonly Dictionary<SpirvImageDimension, TextureHandle> storageTextures = new();
	readonly Dictionary<SamplerInfo, SamplerHandle> samplers = new();

	/// <summary>Bytes of zeros the zeroed storage buffer holds.</summary>
	public const int BufferSize = 64 * 1024;

	/// <summary>Bytes of zeros the zeroed uniform buffer holds: the smallest uniform range every device allows.</summary>
	public const int UniformSize = 16 * 1024;

	/// <summary>A zeroed uniform buffer.</summary>
	public BufferHandle Uniform { get; }

	/// <summary>A zeroed storage buffer.</summary>
	public BufferHandle Storage { get; }

	/// <summary>
	/// A vertex stream read with a stride of 0: <c>(0, 0, 0, 1)</c> as floats, zeros at <see cref="ZeroDefaultOffset"/>
	/// for texture coordinates, and <c>(0, 0, 0, 1)</c> as integers (<see cref="MapVertices"/>).
	/// </summary>
	public BufferHandle VertexDefaults { get; }

	/// <summary>Defaults on <paramref name="gpu"/>.</summary>
	public ShaderDefaults( Device gpu )
	{
		this.gpu = gpu;
		try
		{
			Uniform = gpu.CreateBuffer( new BufferInfo { Size = UniformSize, Usage = BufferUsage.Uniform, Name = "Default constants" } );
			Storage = gpu.CreateBuffer( new BufferInfo { Size = BufferSize, Usage = BufferUsage.Storage, Name = "Default storage" } );
			VertexDefaults = gpu.CreateBuffer( new BufferInfo { Size = 48, Usage = BufferUsage.Vertex, Name = "Default vertex stream" } );
			var list = gpu.BeginCommandList( QueueType.Graphics, "Initialize shader defaults" );
			try
			{
				list.FillBuffer( Uniform, 0 );
				list.FillBuffer( Storage, 0 );
				Span<byte> defaults = stackalloc byte[48];
				defaults.Clear();
				BinaryPrimitives.WriteSingleLittleEndian( defaults[12..], 1 );
				BinaryPrimitives.WriteInt32LittleEndian( defaults[44..], 1 );
				list.UpdateBuffer( VertexDefaults, defaults );
				list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite );

				var baseInfo = TextureInfo.Texture2D( 1, 1, Format.RGBA8Unorm );
				var storageUsage = baseInfo.Usage | TextureUsage.Storage;
				foreach ( var (shape, dimension) in (ReadOnlySpan<(SpirvImageDimension, TextureDimension)>)
				[
					(SpirvImageDimension.Texture2D, TextureDimension.Texture2D),
					(SpirvImageDimension.Texture2DArray, TextureDimension.Texture2DArray),
					(SpirvImageDimension.Texture3D, TextureDimension.Texture3D),
					(SpirvImageDimension.Cube, TextureDimension.TextureCube),
					(SpirvImageDimension.CubeArray, TextureDimension.TextureCubeArray),
				] )
				{
					var info = baseInfo;
					info.Dimension = dimension;
					if ( !gpu.Supports( info.Format, info.Usage, dimension ) ) continue;
					info.Name = $"Default {shape}";
					textures.Add( shape, gpu.CreateTexture( info ) );
					Clear( list, textures[shape], storage: false );
					if ( !gpu.Supports( info.Format, storageUsage, dimension ) ) continue;
					info.Usage = storageUsage;
					info.Name = $"Default storage {shape}";
					storageTextures.Add( shape, gpu.CreateTexture( info ) );
					Clear( list, storageTextures[shape], storage: true );
				}

				var msaa = TextureInfo.RenderTarget( 1, 1, Format.RGBA8Unorm, name: "Default Texture2DMS" );
				msaa.Usage |= TextureUsage.Sampled;
				var counts = gpu.SupportedSampleCounts( msaa.Format, msaa.Usage ) & ~1u;
				if ( counts != 0 )
				{
					msaa.Samples = (counts & 4) != 0 ? 4 : 1 << BitOperations.TrailingZeroCount( counts );
					var texture = gpu.CreateTexture( msaa );
					textures.Add( SpirvImageDimension.Texture2DMS, texture );
					Clear( list, texture, storage: false );
				}
			}
			catch
			{
				list.Discard();
				throw;
			}

			gpu.Wait( gpu.Submit( list ) );
		}
		catch
		{
			Dispose();
			throw;
		}
	}

	static void Clear( CommandList list, TextureHandle texture, bool storage )
	{
		list.Barrier( TextureBarrier.Transition( texture, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.AllCommands, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
		list.ClearTexture( texture );
		list.Barrier( TextureBarrier.Transition( texture, ImageLayout.CopyDestination, storage ? ImageLayout.General : ImageLayout.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferWrite,
			PipelineStage.AllCommands, storage ? MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite : MemoryAccess.MemoryRead ) );
	}

	static SpirvImageDimension KnownShape( SpirvImageDimension dimension ) =>
		dimension is SpirvImageDimension.Texture3D or SpirvImageDimension.Texture2DArray or SpirvImageDimension.Cube or SpirvImageDimension.CubeArray
			? dimension : SpirvImageDimension.Texture2D;

	/// <summary>A precleared black (zero) texture of a dimension.</summary>
	public TextureHandle Texture( SpirvImageDimension dimension )
	{
		if ( dimension != SpirvImageDimension.Texture2DMS ) dimension = KnownShape( dimension );
		lock ( textures )
			return textures.TryGetValue( dimension, out var texture ) ? texture : throw new NotSupportedException( $"No sampled default for {dimension}" );
	}

	/// <summary>
	/// A precleared texture of a dimension for a storage binding nothing fills, kept in <see cref="ImageLayout.General"/>.
	/// Kept separately from <see cref="Texture"/> so writes cannot modify the black that sampled bindings read.
	/// </summary>
	public TextureHandle StorageTexture( SpirvImageDimension dimension )
	{
		lock ( storageTextures )
			return storageTextures.TryGetValue( KnownShape( dimension ), out var texture ) ? texture : throw new NotSupportedException( $"No storage default for {dimension}" );
	}

	/// <summary>A sampler, made once per distinct description.</summary>
	public SamplerHandle Sampler( in SamplerInfo info )
	{
		lock ( samplers )
		{
			if ( samplers.TryGetValue( info, out var sampler ) ) return sampler;
			sampler = gpu.CreateSampler( info );
			samplers[info] = sampler;
			return sampler;
		}
	}

	/// <summary>
	/// A placeholder binding for a resource nothing else fills: zeros, black, or its sampler.
	/// </summary>
	public Binding For( in ShaderResource resource ) => resource.Type switch
	{
		BindingType.UniformBuffer => Binding.Uniform( resource.Binding, Uniform, 0, UniformSize ),
		BindingType.StorageBuffer => Binding.Storage( resource.Binding, Storage ),
		BindingType.Sampler => Binding.SamplerState( resource.Binding, Sampler( resource.Sampler ) ),
		BindingType.StorageTexture => Binding.StorageTexture( resource.Binding, StorageTexture( resource.Dimension ) ),
		_ => Binding.Sampled( resource.Binding, Texture( resource.Dimension ) ),
	};

	/// <summary>Where <see cref="VertexDefaults"/> holds zeros, which texture coordinates a mesh lacks read.</summary>
	public const int ZeroDefaultOffset = 16;
	const int IntegerDefaultOffset = 32;

	/// <summary>
	/// Vertex attributes for a variant's inputs: those <paramref name="streams"/> supplies, and the rest from
	/// <see cref="VertexDefaults"/> at buffer <paramref name="defaultBuffer"/> (stride 0), as native does for streams
	/// a mesh lacks: <c>(0, 0, 0, 1)</c>, and zeros for a texture coordinate. Shaders take a zero there as "not painted":
	/// a vertex paint tint (<c>VertexPaintTintColor</c>, TEXCOORD5) whose alpha is 0 is white, so a mesh without vertex
	/// paint draws its material as it is (with 1 there it was black).
	/// </summary>
	public static VertexAttribute[] MapVertices( IReadOnlyList<VertexInput> inputs, Func<VertexInput, VertexAttribute?> streams, int defaultBuffer )
	{
		var attributes = new VertexAttribute[inputs.Count];
		for ( int i = 0; i < inputs.Count; i++ )
		{
			var input = inputs[i];
			var format = input.Kind switch { SpirvScalar.Float => VertexFormat.Float4, SpirvScalar.Int => VertexFormat.Int4, _ => VertexFormat.UInt4 };
			var offset = input.Semantic == VertexSemantic.TexCoord ? ZeroDefaultOffset : input.Kind == SpirvScalar.Float ? 0 : IntegerDefaultOffset;
			attributes[i] = streams( input ) is { } attribute
				? attribute with { Location = input.Location }
				: new VertexAttribute( input.Location, defaultBuffer, format, offset );
		}

		return attributes;
	}

	/// <summary>
	/// Write <paramref name="value"/> into a constant buffer laid out as <paramref name="layout"/> says, at the member
	/// named <paramref name="member"/>; false if there's no such member.
	/// </summary>
	public static bool Write( ConstantBufferLayout layout, Span<byte> buffer, string member, ReadOnlySpan<float> value )
	{
		foreach ( var m in layout.Members )
		{
			if ( !string.Equals( m.Name, member, StringComparison.Ordinal ) ) continue;
			for ( int i = 0; i < value.Length && m.Offset + i * 4 + 4 <= buffer.Length; i++ ) BinaryPrimitives.WriteSingleLittleEndian( buffer[(m.Offset + i * 4)..], value[i] );
			return true;
		}

		return false;
	}

	/// <summary>A matrix as the 16 floats a constant buffer member takes (row-major, as Borealis's mirrors write them).</summary>
	public static float[] Floats( in Matrix4x4 m ) => [m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44];

	/// <summary>Destroy what was made.</summary>
	public void Dispose()
	{
		lock ( textures )
		{
			foreach ( var texture in textures.Values ) gpu.Destroy( texture );
			textures.Clear();
		}

		lock ( storageTextures )
		{
			foreach ( var texture in storageTextures.Values ) gpu.Destroy( texture );
			storageTextures.Clear();
		}

		lock ( samplers )
		{
			foreach ( var sampler in samplers.Values ) gpu.Destroy( sampler );
			samplers.Clear();
		}

		if ( Uniform.IsValid ) gpu.Destroy( Uniform );
		if ( Storage.IsValid ) gpu.Destroy( Storage );
		if ( VertexDefaults.IsValid ) gpu.Destroy( VertexDefaults );
	}
}
