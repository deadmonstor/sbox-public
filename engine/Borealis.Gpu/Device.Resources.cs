using Borealis.Gpu.Memory;
using Borealis.Gpu.Vulkan;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Borealis.Gpu;

internal struct BufferRecord
{
	public ulong Buffer;
	public Allocation Memory;
	public long Size;
	public BufferUsage Usage;
	public MemoryLocation Location;
	public string Name;

	/// <summary>Bytes of one element, as made (<see cref="BufferInfo.Stride"/>); 0 where it didn't say.</summary>
	public int Stride;

	/// <summary>Its slot in the bindless raw buffer array plus one, or 0 when it isn't there.</summary>
	public int BindlessSlot;

	/// <summary>Never moved (<see cref="Device.RelocateDraining"/>): the device's own, whose Vulkan buffer is written where nothing tracks it.</summary>
	public bool Pinned;
}

/// <summary>
/// A texture's single-mip, single-layer views for rendering into, made when first drawn to.
/// </summary>
internal sealed class AttachmentViews
{
	// Reads are concurrent; native creation is serialized so only one view wins a cache miss.
	public readonly System.Collections.Concurrent.ConcurrentDictionary<int, ulong> Views = new( 1, 4 );
}

internal struct TextureRecord
{
	public ulong Image;
	public Allocation Memory;
	public TextureInfo Info;
	public VkFormat Format;
	public uint Aspect;
	public int ArrayLayers;

	/// <summary>The default view: every mip and layer, linear format, the texture's dimension.</summary>
	public ulong View;

	/// <summary>The default view's sRGB twin, or <see cref="View"/> for formats without one.</summary>
	public ulong SrgbView;

	/// <summary>Mip 0 as a storage view, for storage textures.</summary>
	public ulong StorageView;

	/// <summary>The linear view's bindless index (sRGB is one more), or -1.</summary>
	public int BindlessIndex;

	/// <summary>The storage view's bindless storage index, or -1.</summary>
	public int StorageIndex;

	/// <summary>A swap chain image: its image belongs to the swap chain.</summary>
	public bool External;

	public AttachmentViews Attachments;

	/// <summary>The layouts its image is in, as submitted barriers left them.</summary>
	public SubresourceLayouts Layouts;

	/// <summary>Never moved: the device's own, whose views are written where nothing tracks them (the bindless defaults).</summary>
	public bool Pinned;
}

internal struct ViewRecord
{
	public ulong View;
	public TextureHandle Texture;
	public int BindlessIndex;
	public int StorageIndex;
	public TextureUsage Roles;

	/// <summary>What it was made with, to make it again over a texture moved in place.</summary>
	public TextureViewInfo Info;
}

internal struct SamplerRecord
{
	public ulong Sampler;
	public int Index;
	public SamplerInfo Info;
	public float Anisotropy;
	public float MipBias;
}

internal struct ShaderRecord
{
	public ulong Module;

	/// <summary>Its SPIR-V's hash, with pipeline libraries: parts are keyed and recorded by it.</summary>
	public UInt128 Hash;

	/// <summary>Whether it discards (OpKill, OpTerminateInvocation, OpDemoteToHelperInvocation), where that's looked for (<see cref="Device.LinksDiscardsOptimised"/>).</summary>
	public bool Discards;
	public byte[] SpirvForManifest;
}

internal struct LayoutRecord
{
	public ulong SetLayout;
	public BindingSlot[] Slots;
}

// The Vulkan handle can be reused after a set layout is destroyed while a pipeline layout made with it still lives.
internal readonly record struct PipelineSetLayout( ulong Handle, BindingLayoutHandle Identity, BindingSlot[] Slots );
internal readonly record struct PipelineSetLayouts( PipelineSetLayout First, PipelineSetLayout Second, PipelineSetLayout Third, PipelineSetLayout Fourth, bool Independent );

internal struct PipelineRecord
{
	public ulong Pipeline;
	public ulong Layout;
	public int BindPoint;

	/// <summary>A graphics pipeline's dynamic render state (<see cref="RenderStateBits"/>), set when it's bound.</summary>
	public ulong RenderState;

	/// <summary>The shared native link when this pipeline was made from libraries.</summary>
	public SharedPipelineLink Link;

	public ulong NativePipeline
	{
		get
		{
			var link = Volatile.Read( ref Link );
			return link is null ? Volatile.Read( ref Pipeline ) : Volatile.Read( ref link.Pipeline );
		}
	}

	/// <summary>Its optimised link has replaced the fast one.</summary>
	public bool Optimised;

	/// <summary>Workers are making it (<see cref="GraphicsPipelineInfo.SkipUntilReady"/>): <see cref="Pipeline"/> is 0 until then.</summary>
	public bool Pending;
	public Exception Failure;

	/// <summary>Its name (its shader and variant), for the device-loss report's pipelines in flight.</summary>
	public string Name;
}

public sealed unsafe partial class Device
{
	internal readonly HandlePool<BufferRecord> Buffers = new( "buffer" );
	internal readonly HandlePool<TextureRecord> Textures = new( "texture" );
	internal readonly HandlePool<ViewRecord> Views = new( "texture view" );
	internal readonly HandlePool<SamplerRecord> Samplers = new( "sampler" );
	internal readonly HandlePool<ShaderRecord> Shaders = new( "shader" );
	internal readonly HandlePool<LayoutRecord> Layouts = new( "binding layout" );
	internal readonly HandlePool<PipelineRecord> Pipelines = new( "pipeline" );

	// One owner for the lifetime of each custom view. The lock covers native creation and parent/child retirement order.
	readonly Dictionary<TextureHandle, HashSet<TextureViewHandle>> textureViews = new();

	internal BindlessTable Bindless { get; }

	ulong pipelineCache;
	ulong emptySetLayout;

	/// <summary>The view set's layout (<see cref="ShaderAbi.ViewSet"/>), set 5 of every pipeline layout.</summary>
	public BindingLayoutHandle ViewSetLayout { get; private set; }

	/// <summary>
	/// The view set command lists bind when none was given (<see cref="CommandList.SetViewSet"/>): zeroed buffers, which
	/// shaders read as no lights, no sun and no volumes.
	/// </summary>
	public BindingSetHandle DefaultViewSet { get; private set; }
	readonly Dictionary<((BindingLayoutHandle, BindingLayoutHandle, BindingLayoutHandle, BindingLayoutHandle) Sets, bool Independent, uint PushStages), ulong> pipelineLayouts = new();
	readonly Dictionary<ulong, PipelineSetLayouts> pipelineLayoutSets = new();
	readonly List<ulong> retiredPipelineLayouts = new();

	// What each pipeline layout's sets 0 to 3 hold (their slots), so parts made with identically defined layouts are shared
	readonly Dictionary<ulong, UInt128> pipelineLayoutHashes = new();

	/// <summary>The hash of what a pipeline layout's sets hold (<see cref="SetsHash"/>).</summary>
	internal UInt128 LayoutHash( ulong pipelineLayout )
	{
		lock ( pipelineLayouts ) return pipelineLayoutHashes[pipelineLayout];
	}

	/// <summary>Whether every cached pipeline layout has its hash and none was made from a destroyed set layout, for tests.</summary>
	internal bool PipelineLayoutsConsistent
	{
		get
		{
			lock ( pipelineLayouts )
			{
				bool Alive( BindingLayoutHandle handle ) => !handle.IsValid || Layouts.IsAlive( handle.Index, handle.Generation );
				foreach ( var (key, layout) in pipelineLayouts )
				{
					if ( !pipelineLayoutHashes.ContainsKey( layout ) ) return false;
					var (a, b, c, d) = key.Sets;
					if ( !Alive( a ) || !Alive( b ) || !Alive( c ) || !Alive( d ) ) return false;
				}

				return true;
			}
		}
	}

	/// <summary>The slots of sets 0 to 3, a missing set as an empty one.</summary>
	internal BindingSlot[][] SlotsOf( BindingLayoutHandle[] sets )
	{
		var slots = new BindingSlot[ShaderAbi.BindlessSet][];
		for ( int s = 0; s < slots.Length; s++ ) slots[s] = sets is not null && s < sets.Length && sets[s].IsValid ? LiveLayout( sets[s] ).Slots : [];
		return slots;
	}

	UInt128 SetsHash( BindingLayoutHandle[] sets )
	{
		var key = new PartKeyWriter( 0, stackalloc byte[256] );
		foreach ( var set in SlotsOf( sets ) )
		{
			key.Add( set.Length );
			foreach ( var slot in set )
			{
				key.Add( slot.Binding );
				key.Add( (int)slot.Type );
				key.Add( (int)slot.Stages );
				key.Add( slot.Count );
			}
		}

		return key.Hash();
	}

	static UInt128 SpirvHash( ReadOnlySpan<byte> spirv )
	{
		Span<byte> digest = stackalloc byte[32];
		System.Security.Cryptography.SHA256.HashData( spirv, digest );
		var hash = new UInt128( System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian( digest ), System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian( digest[8..] ) );
		return hash == 0 ? 1 : hash;
	}

	/// <summary>The set layouts of sets 0 to 3 a pipeline layout was made from.</summary>
	internal PipelineSetLayouts SetLayoutsOf( ulong pipelineLayout )
	{
		lock ( pipelineLayouts ) return pipelineLayoutSets[pipelineLayout];
	}

	internal ref BufferRecord Get( BufferHandle handle ) => ref Buffers.Get( handle.Index, handle.Generation );
	internal ref TextureRecord Get( TextureHandle handle ) => ref Textures.Get( handle.Index, handle.Generation );
	internal ref ViewRecord Get( TextureViewHandle handle ) => ref Views.Get( handle.Index, handle.Generation );
	internal ref SamplerRecord Get( SamplerHandle handle ) => ref Samplers.Get( handle.Index, handle.Generation );
	internal ref PipelineRecord Get( PipelineHandle handle ) => ref Pipelines.Get( handle.Index, handle.Generation );
	internal ref LayoutRecord Get( BindingLayoutHandle handle ) => ref Layouts.Get( handle.Index, handle.Generation );

	// A binding layout's record for a pipeline layout made with it now: one being destroyed on another thread throws as a destroyed
	// one does, also when its record is read after the pool cleared it and before its generation moved on
	LayoutRecord LiveLayout( BindingLayoutHandle handle )
	{
		var record = Get( handle );
		if ( record.SetLayout == 0 || record.Slots is null ) throw new ArgumentException( $"binding layout {handle.Index} was destroyed" );
		return record;
	}

	/// <summary>Bytes of device memory allocated from the driver, and handed out to resources.</summary>
	public (long Reserved, long Used) MemoryUsage => ((long)Allocator.Reserved, (long)Allocator.Used);

	//
	// Buffers
	//

	/// <summary>
	/// Create a buffer. <see cref="MemoryLocation.Upload"/> and <see cref="MemoryLocation.Readback"/> buffers stay mapped
	/// (<see cref="Map(BufferHandle)"/>).
	/// </summary>
	public BufferHandle CreateBuffer( in BufferInfo info )
	{
		ArgumentOutOfRangeException.ThrowIfLessThan( info.Size, 1 );

		uint usage = Vulkan.Vk.BufferTransferSrc | Vulkan.Vk.BufferTransferDst;
		if ( (info.Usage & BufferUsage.Vertex) != 0 ) usage |= Vulkan.Vk.BufferVertex;
		if ( (info.Usage & BufferUsage.Index) != 0 ) usage |= Vulkan.Vk.BufferIndex;
		if ( (info.Usage & BufferUsage.Uniform) != 0 ) usage |= Vulkan.Vk.BufferUniform;
		if ( (info.Usage & BufferUsage.Storage) != 0 ) usage |= Vulkan.Vk.BufferStorage;
		if ( (info.Usage & BufferUsage.Indirect) != 0 ) usage |= Vulkan.Vk.BufferIndirect;
		if ( bufferAddresses ) usage |= Vulkan.Vk.BufferShaderDeviceAddress;

		fixed ( uint* families = queueFamilies )
		{
			var create = new VkBufferCreateInfo
			{
				sType = VkStructureType.BufferCreateInfo,
				size = (ulong)info.Size,
				usage = usage,
				sharingMode = queueFamilies.Length > 1 ? 1 : 0,
				queueFamilyIndexCount = (uint)queueFamilies.Length,
				pQueueFamilyIndices = families,
			};

			ulong buffer;
			using ( Enter( "vkCreateBuffer" ) ) Vk.vkCreateBuffer( Vk.Device, &create, null, &buffer ).Check( "vkCreateBuffer" );

			VkMemoryRequirements requirements;
			Vk.vkGetBufferMemoryRequirements( Vk.Device, buffer, &requirements );

			Allocation memory = default;
			try
			{
				memory = Allocator.Allocate( requirements, info.Memory, image: false, content: info.Content );
				using ( BindingMemory( VkObjectType.Buffer, buffer, info.Name, memory ) ) Vk.vkBindBufferMemory( Vk.Device, buffer, memory.Memory, memory.Offset ).Check( "vkBindBufferMemory" );
				if ( bufferAddresses ) NoteBufferAddress( buffer, info.Name, info.Size, memory );
			}
			catch ( Exception e )
			{
				Vk.vkDestroyBuffer( Vk.Device, buffer, null );
				FreeMemory( memory );
				if ( e is GpuException ) ReportAllocationFailure( info.Name, requirements, image: false, target: false, info.Usage, info.Memory );
				throw;
			}

			SetName( VkObjectType.Buffer, buffer, info.Name );
			var (index, generation) = Buffers.Add( new BufferRecord { Buffer = buffer, Memory = memory, Size = info.Size, Usage = info.Usage, Location = info.Memory, Name = info.Name, Stride = info.Stride } );
			var handle = new BufferHandle( index, generation );
			Allocator.SetOwner( memory, OwnerOf( handle ) );
			return handle;
		}
	}

	/// <summary>
	/// All of a coherent host-visible buffer. Use <see cref="Map(BufferHandle,long,int)"/> for buffers larger than a span.
	/// Keep the buffer alive and synchronize GPU use for as long as the returned span is in use.
	/// </summary>
	public Span<byte> Map( BufferHandle buffer ) => MapRange( buffer, 0, -1 );

	/// <summary>
	/// A byte range of a coherent host-visible buffer. Writes are seen by subsequently submitted work; reads see what
	/// finished work wrote. Keep the buffer alive and synchronize GPU use for as long as the returned span is in use.
	/// </summary>
	public Span<byte> Map( BufferHandle buffer, long offset, int length )
	{
		ArgumentOutOfRangeException.ThrowIfNegative( length );
		return MapRange( buffer, offset, length );
	}

	Span<byte> MapRange( BufferHandle buffer, long offset, int length )
	{
		var gated = EnterGate();
		try
		{
			ref var record = ref Get( buffer );
			var mapped = record.Memory.Mapped;
			if ( mapped == 0 ) throw new InvalidOperationException( $"Buffer {record.Name} in {record.Location} memory isn't coherently mapped" );
			if ( length < 0 ) length = checked((int)record.Size);
			if ( offset < 0 || offset > record.Size - length ) throw new ArgumentOutOfRangeException( nameof( offset ) );

			// A Span can outlive the gate. Don't move device buffers after handing their address to the caller.
			if ( record.Location == MemoryLocation.Device && !record.Pinned )
			{
				Allocator.Pin( record.Memory );
				record.Pinned = true;
			}
			return new Span<byte>( (void*)(mapped + checked((nint)offset)), length );
		}
		finally
		{
			if ( gated ) ExitGate();
		}
	}

	/// <summary>A buffer's size in bytes.</summary>
	public long SizeOf( BufferHandle buffer ) => Get( buffer ).Size;

	/// <summary>Bytes of one of a buffer's elements, as it was made with (<see cref="BufferInfo.Stride"/>); 0 where it didn't say.</summary>
	public int StrideOf( BufferHandle buffer ) => Get( buffer ).Stride;

	/// <summary>A buffer's name, as it was made with.</summary>
	public string NameOf( BufferHandle buffer ) => Get( buffer ).Name;

	/// <summary>Whether a handle names a buffer that hasn't been destroyed.</summary>
	public bool IsAlive( BufferHandle buffer ) => Buffers.IsAlive( buffer.Index, buffer.Generation );

	//
	// Textures
	//

	/// <summary>
	/// Create a texture. Its contents are undefined, and it's in <see cref="ImageLayout.Undefined"/>.
	/// </summary>
	public TextureHandle CreateTexture( in TextureInfo info )
		=> CreateTextureCore( info, addBindless: true );

	/// <summary>Create an unpublished image for <see cref="Replace"/>; it has native views but no public bindless slots.</summary>
	public TextureHandle CreateTextureReplacement( in TextureInfo info )
		=> CreateTextureCore( info, addBindless: false );

	TextureHandle CreateTextureCore( in TextureInfo info, bool addBindless )
	{
		ArgumentOutOfRangeException.ThrowIfLessThan( info.Width, 1 );
		ArgumentOutOfRangeException.ThrowIfLessThan( info.Height, 1 );

		var desc = NormalizeTextureInfo( info );

		var format = ResolveFormat( desc.Format );
		var arrayLayers = TextureArrayLayers( desc.Dimension, desc.Layers );

		var srgbPair = desc.Format.HasSrgb();
		var usage = TextureImageUsage( desc.Usage );
		var flags = TextureImageFlags( desc.Format, desc.Dimension );
		var imageType = TextureImageType( desc.Dimension );
		if ( !SupportsTexture( desc, arrayLayers ) )
		{
			throw new NotSupportedException( $"Texture '{desc.Name}': {desc.Format} {desc.Dimension} ({desc.Usage}), {desc.Width}x{desc.Height}x{desc.Depth}, {arrayLayers} layers, {desc.Mips} mips, {desc.Samples} samples is not supported" );
		}

		ulong image;
		Allocation memory = default;
		fixed ( uint* families = queueFamilies )
		{
			var create = new VkImageCreateInfo
			{
				sType = VkStructureType.ImageCreateInfo,
				flags = flags,
				imageType = imageType,
				format = format,
				extent = new VkExtent3D { width = (uint)desc.Width, height = (uint)desc.Height, depth = (uint)desc.Depth },
				mipLevels = (uint)desc.Mips,
				arrayLayers = (uint)arrayLayers,
				samples = (uint)desc.Samples,
				usage = usage,
				sharingMode = queueFamilies.Length > 1 ? 1 : 0,
				queueFamilyIndexCount = (uint)queueFamilies.Length,
				pQueueFamilyIndices = families,
			};

			using ( Enter( "vkCreateImage" ) ) Vk.vkCreateImage( Vk.Device, &create, null, &image ).Check( $"vkCreateImage ({desc.Name}, {desc.Format} {desc.Width}x{desc.Height})" );

			VkMemoryRequirements requirements;
			Vk.vkGetImageMemoryRequirements( Vk.Device, image, &requirements );

			try
			{
				var target = (desc.Usage & (TextureUsage.ColorTarget | TextureUsage.DepthTarget | TextureUsage.Storage)) != 0;
				memory = Allocator.Allocate( requirements, MemoryLocation.Device, image: true, target, desc.Content );
				using ( BindingMemory( VkObjectType.Image, image, desc.Name, memory ) ) Vk.vkBindImageMemory( Vk.Device, image, memory.Memory, memory.Offset ).Check( "vkBindImageMemory" );
			}
			catch ( Exception e )
			{
				Vk.vkDestroyImage( Vk.Device, image, null );
				FreeMemory( memory );
				if ( e is GpuException ) ReportAllocationFailure( desc.Name, requirements, image: true, (desc.Usage & (TextureUsage.ColorTarget | TextureUsage.DepthTarget | TextureUsage.Storage)) != 0, BufferUsage.None, MemoryLocation.Device );
				throw;
			}
		}

		SetName( VkObjectType.Image, image, desc.Name );
		var record = new TextureRecord
		{
			Image = image,
			Memory = memory,
			Info = desc,
			Format = format,
			Aspect = desc.Format.Aspect(),
			ArrayLayers = (int)arrayLayers,
			BindlessIndex = -1,
			StorageIndex = -1,
		};

		var depth = desc.Format.IsDepth();
		var sampledAspect = depth ? Vulkan.Vk.AspectDepth : Vulkan.Vk.AspectColor;
		var linear = depth ? format : desc.Format.Linear().ToVk();

		var gated = false;
		try
		{
			if ( (desc.Usage & TextureUsage.Sampled) != 0 )
			{
				record.View = MakeView( image, ViewType( desc.Dimension ), linear, sampledAspect, 0, (uint)desc.Mips, 0, (uint)arrayLayers, srgbPair ? Vulkan.Vk.ImageSampled : 0 );
				record.SrgbView = srgbPair ? MakeView( image, ViewType( desc.Dimension ), desc.Format.Srgb().ToVk(), sampledAspect, 0, (uint)desc.Mips, 0, (uint)arrayLayers, Vulkan.Vk.ImageSampled ) : record.View;
			}

			if ( (desc.Usage & TextureUsage.Storage) != 0 )
			{
				var storageType = desc.Dimension switch
				{
					TextureDimension.Texture3D => Vulkan.Vk.ViewType3D,
					TextureDimension.Texture2D => Vulkan.Vk.ViewType2D,
					_ => Vulkan.Vk.ViewType2DArray,
				};

				record.StorageView = MakeView( image, storageType, linear, Vulkan.Vk.AspectColor, 0, 1, 0, (uint)arrayLayers, srgbPair ? Vulkan.Vk.ImageStorage : 0 );
			}

			if ( addBindless && (record.View != 0 || record.StorageView != 0) )
			{
				// Ordinary slot writes and their rollback must not land in a mover's staged set.
				gated = EnterGate();
				if ( record.StorageView != 0 ) record.StorageIndex = Bindless.AddStorage( record.StorageView );
				if ( record.View != 0 ) record.BindlessIndex = Bindless.AddTexture( record.View, record.SrgbView );
			}
		}
		catch
		{
			FreeTexture( record );
			throw;
		}
		finally
		{
			if ( gated ) ExitGate();
		}

		var (index, generation) = Textures.Add( record );
		var handle = new TextureHandle( index, generation );
		Allocator.SetOwner( memory, OwnerOf( handle ) );
		return handle;
	}

	/// <summary>
	/// A swap chain image as a texture: the swap chain owns the image, the device its views.
	/// </summary>
	internal TextureHandle AddExternalTexture( ulong image, in TextureInfo info, VkFormat format )
	{
		var (index, generation) = Textures.Add( new TextureRecord
		{
			Image = image,
			Info = info,
			Format = format,
			Aspect = Vulkan.Vk.AspectColor,
			ArrayLayers = 1,
			BindlessIndex = -1,
			StorageIndex = -1,
			External = true,
		} );

		return new TextureHandle( index, generation );
	}

	/// <summary>
	/// Forget a swap chain image now: the swap chain waits for the GPU before it lets its images go.
	/// </summary>
	internal void RemoveExternalTexture( TextureHandle texture )
	{
		lock ( textureViews )
		{
			TextureRecord record;
			lock ( bindingSetPools )
			{
				record = Textures.Remove( texture.Index, texture.Generation );
				InvalidateSets( BoundResource.Of( texture ) );
			}
			RetireTextureViews( texture, immediate: true );
			if ( record.Attachments is { } attachments ) foreach ( var (_, view) in attachments.Views ) Vk.vkDestroyImageView( Vk.Device, view, null );
		}
	}

	VkFormat ResolveFormat( Format format )
	{
		var vk = format.ToVk();
		if ( vk == VkFormat.Undefined ) throw new ArgumentException( $"Format {format} has no Vulkan form" );

		// AMD has no D24S8; native makes the same swap (CTextureManagerVulkan::CreateVulkanImageInternal)
		if ( vk == VkFormat.D24UnormS8Uint && QueryTextureFormat( vk, Vulkan.Vk.ImageType2D, TextureImageUsage( TextureUsage.DepthTarget | TextureUsage.Sampled ), 0 ) is null )
			return VkFormat.D32SfloatS8Uint;

		return vk;
	}

	static int TextureImageType( TextureDimension dimension ) => dimension == TextureDimension.Texture3D ? Vulkan.Vk.ImageType3D : Vulkan.Vk.ImageType2D;

	static uint TextureImageFlags( Format format, TextureDimension dimension )
	{
		var flags = format.HasSrgb() ? Vulkan.Vk.ImageCreateMutableFormat | Vulkan.Vk.ImageCreateExtendedUsage : 0;
		if ( dimension is TextureDimension.TextureCube or TextureDimension.TextureCubeArray ) flags |= Vulkan.Vk.ImageCreateCubeCompatible;
		return flags;
	}

	static uint TextureImageUsage( TextureUsage usage )
	{
		var flags = Vulkan.Vk.ImageTransferSrc | Vulkan.Vk.ImageTransferDst;
		if ( (usage & TextureUsage.Sampled) != 0 ) flags |= Vulkan.Vk.ImageSampled;
		if ( (usage & TextureUsage.Storage) != 0 ) flags |= Vulkan.Vk.ImageStorage;
		if ( (usage & TextureUsage.ColorTarget) != 0 ) flags |= Vulkan.Vk.ImageColorAttachment;
		if ( (usage & TextureUsage.DepthTarget) != 0 ) flags |= Vulkan.Vk.ImageDepthStencilAttachment;
		return flags;
	}

	readonly System.Collections.Concurrent.ConcurrentDictionary<(VkFormat Format, int Type, uint Usage, uint Flags), VkImageFormatProperties?> textureFormats = new();
	readonly System.Collections.Concurrent.ConcurrentDictionary<VkFormat, uint> formatFeatures = new();

	VkImageFormatProperties? QueryTextureFormat( VkFormat format, int imageType, uint usage, uint flags )
		=> textureFormats.GetOrAdd( (format, imageType, usage, flags), static ( key, device ) =>
		{
			VkImageFormatProperties supported;
			var result = device.Instance.vkGetPhysicalDeviceImageFormatProperties( device.PhysicalDevice, key.Format, key.Type, 0, key.Usage, key.Flags, &supported );
			if ( result == VkResult.ErrorFormatNotSupported ) return null;
			result.Check( "vkGetPhysicalDeviceImageFormatProperties" );
			return supported;
		}, this );

	uint ViewFeatures( VkFormat format ) => formatFeatures.GetOrAdd( format, static ( vkFormat, device ) =>
	{
		VkFormatProperties properties;
		device.Instance.vkGetPhysicalDeviceFormatProperties( device.PhysicalDevice, vkFormat, &properties );
		return properties.optimalTilingFeatures;
	}, this );

	VkImageFormatProperties? TextureCapabilities( Format format, TextureDimension dimension, TextureUsage usage )
	{
		if ( format.ToVk() == VkFormat.Undefined ) return null;
		if ( dimension == TextureDimension.TextureCubeArray && !cubeArrayViews ) return null;
		var native = ResolveFormat( format );
		if ( format.HasSrgb() )
		{
			uint view = 0;
			if ( (usage & TextureUsage.Sampled) != 0 ) view |= Vulkan.Vk.FormatFeatureSampledImage;
			if ( (usage & TextureUsage.ColorTarget) != 0 ) view |= Vulkan.Vk.FormatFeatureColorAttachment;
			if ( view != 0 && (ViewFeatures( format.Srgb().ToVk() ) & view) != view ) return null;
			if ( (usage & TextureUsage.Storage) != 0 ) view |= Vulkan.Vk.FormatFeatureStorageImage;
			if ( view != 0 && (ViewFeatures( format.Linear().ToVk() ) & view) != view ) return null;
		}
		return QueryTextureFormat( native, TextureImageType( dimension ), TextureImageUsage( usage ), TextureImageFlags( format, dimension ) );
	}

	/// <summary>Whether a single-sampled 2D image can be made with this exact format and usage.</summary>
	public bool Supports( Format format, TextureUsage usage ) => (SupportedSampleCounts( format, usage ) & 1) != 0;

	/// <summary>Whether a single-sampled texture of this shape can be made with this exact format and usage.</summary>
	public bool Supports( Format format, TextureUsage usage, TextureDimension dimension )
		=> TextureCapabilities( format, dimension, usage ) is { } supported && (supported.sampleCounts & 1) != 0
			&& (dimension is not (TextureDimension.TextureCube or TextureDimension.TextureCubeArray) || supported.maxArrayLayers >= 6);

	/// <summary>Whether the device supports an image's format, usage, extent, layers, mips and sample count.</summary>
	public bool SupportsTexture( in TextureInfo info )
	{
		var desc = NormalizeTextureInfo( info );
		return SupportsTexture( desc, TextureArrayLayers( desc.Dimension, desc.Layers ) );
	}

	static TextureInfo NormalizeTextureInfo( TextureInfo info )
	{
		info.Depth = Math.Max( info.Depth, 1 );
		info.Layers = Math.Max( info.Layers, 1 );
		info.Mips = Math.Max( info.Mips, 1 );
		info.Samples = Math.Max( info.Samples, 1 );
		return info;
	}

	static long TextureArrayLayers( TextureDimension dimension, int layers ) => dimension switch
	{
		TextureDimension.Texture3D => 1,
		TextureDimension.TextureCube or TextureDimension.TextureCubeArray => 6L * layers,
		_ => layers,
	};

	bool SupportsTexture( in TextureInfo desc, long arrayLayers )
	{
		var cube = desc.Dimension is TextureDimension.TextureCube or TextureDimension.TextureCubeArray;
		var largest = Math.Max( desc.Depth, Math.Max( desc.Width, desc.Height ) );
		return desc.Width > 0 && desc.Height > 0
			&& TextureCapabilities( desc.Format, desc.Dimension, desc.Usage ) is { } supported
			&& (uint)desc.Width <= supported.maxExtent.width && (uint)desc.Height <= supported.maxExtent.height && (uint)desc.Depth <= supported.maxExtent.depth
			&& arrayLayers <= int.MaxValue && arrayLayers <= supported.maxArrayLayers && (uint)desc.Mips <= supported.maxMipLevels
			&& desc.Mips <= 1 + System.Numerics.BitOperations.Log2( (uint)largest )
			&& System.Numerics.BitOperations.IsPow2( desc.Samples ) && (supported.sampleCounts & (uint)desc.Samples) != 0
			&& (desc.Samples == 1 || desc.Mips == 1 && !cube && desc.Dimension != TextureDimension.Texture3D)
			&& (!cube || desc.Width == desc.Height) && (desc.Dimension != TextureDimension.TextureCube || arrayLayers == 6)
			&& (desc.Dimension != TextureDimension.Texture2D || arrayLayers == 1);
	}

	/// <summary>The available Vulkan sample-count bits for a 2D texture's format and usage, or 0 if unsupported.</summary>
	public uint SupportedSampleCounts( Format format, TextureUsage usage )
		=> TextureCapabilities( format, TextureDimension.Texture2D, usage ) is { } supported ? supported.sampleCounts : 0;

	/// <summary>
	/// Whether a blit (<c>CommandList.Blit</c>) can write <paramref name="format"/>. Not every format a device draws to can be
	/// blitted into (RG11B10 on Lavapipe can't): copies of the same format don't need it.
	/// </summary>
	public bool SupportsBlitInto( Format format )
	{
		var vk = format.ToVk();
		if ( vk == VkFormat.Undefined ) return false;

		VkFormatProperties properties;
		Instance.vkGetPhysicalDeviceFormatProperties( PhysicalDevice, ResolveFormat( format ), &properties );
		return (properties.optimalTilingFeatures & Vulkan.Vk.FormatFeatureBlitDst) != 0;
	}

	/// <summary>The Vulkan format a <see cref="Format"/> is created as here (D24S8 may become D32S8).</summary>
	internal VkFormat VkFormatOf( Format format ) => format == Format.Unknown ? VkFormat.Undefined : ResolveFormat( format );

	static int ViewType( TextureDimension dimension ) => dimension switch
	{
		TextureDimension.Texture2DArray => Vulkan.Vk.ViewType2DArray,
		TextureDimension.TextureCube => Vulkan.Vk.ViewTypeCube,
		TextureDimension.TextureCubeArray => Vulkan.Vk.ViewTypeCubeArray,
		TextureDimension.Texture3D => Vulkan.Vk.ViewType3D,
		_ => Vulkan.Vk.ViewType2D,
	};

	internal ulong MakeView( ulong image, int viewType, VkFormat format, uint aspect, uint baseMip, uint mips, uint baseLayer, uint layers, uint usage )
	{
		var usageInfo = new VkImageViewUsageCreateInfo { sType = VkStructureType.ImageViewUsageCreateInfo, usage = usage };
		var info = new VkImageViewCreateInfo
		{
			sType = VkStructureType.ImageViewCreateInfo,
			pNext = usage != 0 ? &usageInfo : null,
			image = image,
			viewType = viewType,
			format = format,
			subresourceRange = new VkImageSubresourceRange { aspectMask = aspect, baseMipLevel = baseMip, levelCount = mips, baseArrayLayer = baseLayer, layerCount = layers },
		};

		ulong view;
		Vk.vkCreateImageView( Vk.Device, &info, null, &view ).Check( "vkCreateImageView" );
		return view;
	}

	/// <summary>
	/// The view a rendering scope draws to: one mip and layer, linear or sRGB. Made once per texture and kept.
	/// </summary>
	internal ulong AttachmentView( TextureHandle texture, int mip, int layer, bool srgb )
	{
		ref var record = ref Get( texture );
		var key = mip | (layer << 8) | (srgb ? 1 << 24 : 0);
		// Made with the first: most textures are only sampled
		var attachments = record.Attachments ?? Interlocked.CompareExchange( ref record.Attachments, new AttachmentViews(), null ) ?? record.Attachments;
		if ( attachments.Views.TryGetValue( key, out var view ) ) return view;

		lock ( attachments )
		{
			var views = attachments.Views;
			if ( views.TryGetValue( key, out view ) ) return view;

			var format = record.External ? record.Format : srgb ? record.Info.Format.Srgb().ToVk() : record.Info.Format.Linear().ToVk();
			if ( !record.External && record.Info.Format.IsDepth() ) format = record.Format;

			var usage = 0u;
			if ( !record.External && record.Info.Format.HasSrgb() )
			{
				usage = (record.Info.Usage & TextureUsage.ColorTarget) != 0 ? Vulkan.Vk.ImageColorAttachment : Vulkan.Vk.ImageDepthStencilAttachment;
			}

			view = MakeView( record.Image, Vulkan.Vk.ViewType2D, format, record.Aspect, (uint)mip, 1, (uint)layer, 1, usage );
			views[key] = view;
			return view;
		}
	}

	/// <summary>
	/// Another view of a texture: a mip or layer range, another dimension or format. Add it to the bindless table with
	/// <paramref name="bindless"/>.
	/// </summary>
	public TextureViewHandle CreateView( TextureHandle texture, in TextureViewInfo info, bool bindless = false )
		=> CreateViewWithRoles( texture, info, bindless ? TextureUsage.Sampled | TextureUsage.Storage : default );

	/// <summary>Make a range view with only the bindless slot the dispatch reads.</summary>
	public TextureViewHandle CreateBindlessView( TextureHandle texture, in TextureViewInfo info, bool storage )
		=> CreateViewWithRoles( texture, info, storage ? TextureUsage.Storage : TextureUsage.Sampled );

	TextureViewHandle CreateViewWithRoles( TextureHandle texture, in TextureViewInfo info, TextureUsage bindless )
	{
		var gated = EnterGate();
		try
		{
			lock ( textureViews )
			{
				ref var record = ref Get( texture );
				var view = MakeViewOf( record, info, out var roles );
				var viewRecord = new ViewRecord { View = view, Texture = texture, BindlessIndex = -1, StorageIndex = -1, Roles = roles, Info = info };
				TextureViewHandle handle = default;
				try
				{
					var slots = bindless & roles;
					if ( (slots & TextureUsage.Sampled) != 0 ) viewRecord.BindlessIndex = Bindless.AddTexture( view, view );
					if ( (slots & TextureUsage.Storage) != 0 ) viewRecord.StorageIndex = Bindless.AddStorage( view );
					if ( !textureViews.TryGetValue( texture, out var children ) ) textureViews[texture] = children = new();
					var (index, generation) = Views.Add( viewRecord );
					handle = new TextureViewHandle( index, generation );
					children.Add( handle );
					return handle;
				}
				catch
				{
					if ( handle.IsValid ) Views.Remove( handle.Index, handle.Generation );
					FreeView( viewRecord );
					throw;
				}
			}
		}
		finally
		{
			if ( gated ) ExitGate();
		}
	}

	static bool ViewFits( in TextureRecord record, in TextureViewInfo info )
		=> info.BaseMip >= 0 && info.BaseMip < record.Info.Mips && info.MipCount >= 0 && info.MipCount <= record.Info.Mips - info.BaseMip
		&& info.BaseLayer >= 0 && info.BaseLayer < record.ArrayLayers && info.LayerCount >= 0 && info.LayerCount <= record.ArrayLayers - info.BaseLayer;

	/// <summary>A view of <paramref name="record"/>'s image as <paramref name="info"/> asks, and whether it can be a storage view.</summary>
	ulong MakeViewOf( in TextureRecord record, in TextureViewInfo info, out TextureUsage roles )
	{
		if ( !ViewFits( record, info ) ) throw new ArgumentOutOfRangeException( nameof( info ), $"The view's mip or layer range does not fit '{record.Info.Name}'" );
		var format = info.Format == Format.Unknown ? record.Info.Format.Linear().ToVk() : info.Format.ToVk();
		if ( record.Info.Format.IsDepth() ) format = record.Format;

		var mips = info.MipCount > 0 ? (uint)info.MipCount : (uint)(record.Info.Mips - info.BaseMip);
		var layers = info.LayerCount > 0 ? (uint)info.LayerCount : (uint)(record.ArrayLayers - info.BaseLayer);
		var aspect = record.Info.Format.IsDepth() ? Vulkan.Vk.AspectDepth : Vulkan.Vk.AspectColor;

		roles = record.Info.Usage & (TextureUsage.Sampled | TextureUsage.Storage);
		var usage = 0u;
		if ( record.Info.Format.HasSrgb() && info.Format != Format.Unknown && info.Format == info.Format.Srgb() && info.Format != info.Format.Linear() )
		{
			roles &= ~TextureUsage.Storage;
			if ( (record.Info.Usage & TextureUsage.Sampled) != 0 ) usage = Vulkan.Vk.ImageSampled;
			else if ( (record.Info.Usage & TextureUsage.ColorTarget) != 0 ) usage = Vulkan.Vk.ImageColorAttachment;
			else usage = Vulkan.Vk.ImageTransferSrc | Vulkan.Vk.ImageTransferDst;
		}

		if ( mips != 1 || info.Dimension is TextureDimension.TextureCube or TextureDimension.TextureCubeArray ) roles &= ~TextureUsage.Storage;
		return MakeView( record.Image, ViewType( info.Dimension ), format, aspect, (uint)info.BaseMip, mips, (uint)info.BaseLayer, layers, usage );
	}

	/// <summary>What a texture was created with.</summary>
	public TextureInfo InfoOf( TextureHandle texture ) => Get( texture ).Info;

	/// <summary>Describe a live texture view's dimension, sampling and allowed descriptor uses.</summary>
	public bool TryDescribeTextureView( TextureViewHandle view, out TextureDimension dimension, out int samples, out TextureUsage usage, out string name )
	{
		lock ( textureViews )
		{
			if ( Views.IsAlive( view.Index, view.Generation ) )
			{
				ref readonly var record = ref Get( view );
				ref readonly var texture = ref Get( record.Texture );
				(dimension, samples, usage, name) = (record.Info.Dimension, texture.Info.Samples, record.Roles, texture.Info.Name);
				return true;
			}
		}

		dimension = default;
		samples = 0;
		usage = default;
		name = null;
		return false;
	}

	/// <summary>Whether a handle names a texture that hasn't been destroyed.</summary>
	public bool IsAlive( TextureHandle texture ) => Textures.IsAlive( texture.Index, texture.Generation );

	/// <summary>
	/// Whether <paramref name="texture"/>'s memory is in a shared block less than <paramref name="fullness"/> used: what an
	/// unload left behind keeps such blocks from going back, and a texture that can be made again elsewhere (a streamed
	/// one's next image) lets them drain.
	/// </summary>
	public bool InSparseBlock( TextureHandle texture, double fullness )
	{
		if ( !IsAlive( texture ) ) return false;
		var block = Get( texture ).Memory.Block;
		return block is { Dedicated: false } && block.Used < block.Size * fullness;
	}

	/// <summary>
	/// Whether <paramref name="texture"/>'s memory is in a block the allocator is emptying (<see cref="MemoryAllocator.Defragment"/>):
	/// one that can be made again elsewhere (<see cref="Relocate"/>, then swapped in) should be, so the block goes back to the
	/// driver.
	/// </summary>
	public bool InDrainingBlock( TextureHandle texture ) => IsAlive( texture ) && Allocator.Draining( Get( texture ).Memory );

	/// <summary>Bytes of memory a texture's image takes.</summary>
	public long MemorySizeOf( TextureHandle texture ) => (long)Get( texture ).Memory.Size;

	/// <summary>Whether the allocator is emptying any block (<see cref="InDrainingBlock"/>), so a look for what to move is worth it.</summary>
	public bool Defragmenting => Allocator.AnyDrainingContent;

	/// <summary>
	/// A copy of a texture (every mip, layer and slice of a volume) in new memory, which the allocator places in room its other
	/// blocks have, outside the blocks it's emptying: recorded into this thread's <see cref="DeferUploads"/> list, or submitted
	/// and waited for outside one. Both are left in <paramref name="layout"/>, the layout <paramref name="texture"/> is in. The
	/// caller swaps the copy in for what draws from then on and destroys the original, which the GPU may still be reading for
	/// frames in flight. Null when there's no room without a new block, and for textures it can't copy (multisampled, swap
	/// chain images).
	/// </summary>
	public TextureHandle Relocate( TextureHandle texture, ImageLayout layout = ImageLayout.ShaderRead )
		=> RelocateCore( texture, layout, addBindless: true );

	/// <summary>Copy a texture for <see cref="Replace"/>, without claiming public bindless slots for the donor.</summary>
	public TextureHandle RelocateReplacement( TextureHandle texture, ImageLayout layout )
		=> RelocateCore( texture, layout, addBindless: false );

	TextureHandle RelocateCore( TextureHandle texture, ImageLayout layout, bool addBindless )
	{
		ref var record = ref Get( texture );
		var info = record.Info;
		if ( record.External || info.Samples > 1 ) return default;
		var layers = record.ArrayLayers;
		var bytes = (long)record.Memory.Size;
		var from = record.Memory;

		// Made before anything reads the record again: making it can move the records
		TextureHandle copy;
		MemoryAllocator.ExistingBlocksOnly = true;
		// A donor must leave its source block; an ordinary copy only avoids it when it is draining.
		MemoryAllocator.RelocatingFrom = !addBindless || Allocator.Draining( from ) ? from.Block : null;
		try
		{
			copy = CreateTextureCore( info, addBindless );
		}
		catch ( GpuException e ) when ( e.Result == (int)VkResult.ErrorFragmentedPool )
		{
			// No room for it: the block it's in won't empty, so it stops draining now rather than after DrainFrames
			Allocator.Abandon( from );
			return default;
		}
		catch ( GpuException e ) when ( e.Result == (int)MemoryAllocator.DrainBlockComing )
		{
			// The block the drain makes is being made on a worker: tried again on a later pass
			return default;
		}
		finally
		{
			MemoryAllocator.ExistingBlocksOnly = false;
			MemoryAllocator.RelocatingFrom = null;
		}

		CommandList deferred = null;
		CommandList list = null;
		var returned = false;
		try
		{
			deferred = DeferredUploads();
			list = deferred ?? BeginCommandList( QueueType.Graphics, "Relocate" );
			list.Barrier( TextureBarrier.Transition( texture, layout, ImageLayout.CopySource, PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferRead ) );
			list.Barrier( TextureBarrier.Transition( copy, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.AllCommands, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
			for ( int mip = 0; mip < info.Mips; mip++ ) list.CopyImage( texture, copy, mip, 0, layers );
			list.Barrier( TextureBarrier.Transition( texture, ImageLayout.CopySource, layout, PipelineStage.Transfer, MemoryAccess.TransferRead, PipelineStage.AllCommands, MemoryAccess.MemoryRead ) );
			list.Barrier( TextureBarrier.Transition( copy, ImageLayout.CopyDestination, layout, PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead ) );
			if ( deferred is null )
			{
				if ( !SubmitAndRecycle( list ) ) return default;
			}
			else Interlocked.Add( ref deferredBytes, bytes );
			returned = true;
			return copy;
		}
		finally
		{
			if ( !returned )
			{
				if ( deferred is not null || list?.Submitted.IsValid == true ) Destroy( copy );
				else
				{
					try { list?.Discard(); }
					finally
					{
						var gated = EnterGate();
						try { FreeTexture( Textures.Remove( copy.Index, copy.Generation ) ); }
						finally { if ( gated ) ExitGate(); }
					}
				}
			}
		}
	}

	/// <summary>
	/// Copy <paramref name="mips"/> mips of a 2D texture, every layer, from <paramref name="sourceMip"/> on into another's
	/// from <paramref name="destinationMip"/> on, on the GPU: a streamed texture's new image takes the mips its old one holds
	/// rather than having them read and written again. The source is in <paramref name="layout"/> and is left in it; the
	/// destination's mips go from undefined to <see cref="ImageLayout.ShaderRead"/>. Recorded with this thread's
	/// <see cref="DeferUploads"/> scope when it has one, or submitted and waited for. Same format and layers, and the mips'
	/// sizes must match. The bytes copied.
	/// </summary>
	public long CopyMips( TextureHandle source, ImageLayout layout, int sourceMip, TextureHandle destination, int destinationMip, int mips )
	{
		var from = InfoOf( source );
		var to = InfoOf( destination );
		if ( source == destination ) throw new ArgumentException( $"{from.Name}'s mips can't be copied into itself" );
		if ( from.Dimension != TextureDimension.Texture2D || to.Dimension != TextureDimension.Texture2D || from.Format != to.Format || from.Layers != to.Layers || from.Samples > 1 || to.Samples > 1 ) throw new ArgumentException( $"{from.Name}'s mips can't be copied into {to.Name}: copies are between single-sampled 2D textures of one format and layer count" );
		ArgumentOutOfRangeException.ThrowIfNegative( sourceMip );
		ArgumentOutOfRangeException.ThrowIfNegative( destinationMip );
		ArgumentOutOfRangeException.ThrowIfGreaterThan( sourceMip + mips, from.Mips, nameof( mips ) );
		ArgumentOutOfRangeException.ThrowIfGreaterThan( destinationMip + mips, to.Mips, nameof( mips ) );
		if ( Math.Max( from.Width >> sourceMip, 1 ) != Math.Max( to.Width >> destinationMip, 1 ) || Math.Max( from.Height >> sourceMip, 1 ) != Math.Max( to.Height >> destinationMip, 1 ) ) throw new ArgumentException( $"{from.Name} mip {sourceMip} isn't the size of {to.Name} mip {destinationMip}" );
		if ( mips <= 0 ) return 0;

		var layers = Get( source ).ArrayLayers;
		long bytes = 0;
		var deferred = DeferredUploads();
		var list = deferred ?? BeginCommandList( QueueType.Graphics, "CopyMips" );
		try
		{
			list.Barrier( new TextureBarrier { Texture = source, OldLayout = layout, NewLayout = ImageLayout.CopySource, SourceStage = PipelineStage.AllCommands, SourceAccess = MemoryAccess.MemoryWrite, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferRead, BaseMip = sourceMip, MipCount = mips, LayerCount = layers } );
			list.Barrier( new TextureBarrier { Texture = destination, OldLayout = ImageLayout.Undefined, NewLayout = ImageLayout.CopyDestination, SourceStage = PipelineStage.AllCommands, SourceAccess = MemoryAccess.None, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferWrite, BaseMip = destinationMip, MipCount = mips, LayerCount = layers } );
			for ( int mip = 0; mip < mips; mip++ )
			{
				for ( int layer = 0; layer < layers; layer++ ) list.CopyTextureSubresource( source, sourceMip + mip, layer, destination, destinationMip + mip, layer );
				bytes += (long)from.Format.RowPitch( Math.Max( from.Width >> (sourceMip + mip), 1 ) ) * from.Format.Rows( Math.Max( from.Height >> (sourceMip + mip), 1 ) ) * layers;
			}

			list.Barrier( new TextureBarrier { Texture = source, OldLayout = ImageLayout.CopySource, NewLayout = layout, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferRead, DestinationStage = PipelineStage.AllCommands, DestinationAccess = MemoryAccess.MemoryRead, BaseMip = sourceMip, MipCount = mips, LayerCount = layers } );
			list.Barrier( new TextureBarrier { Texture = destination, OldLayout = ImageLayout.CopyDestination, NewLayout = ImageLayout.ShaderRead, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.AllCommands, DestinationAccess = MemoryAccess.MemoryRead, BaseMip = destinationMip, MipCount = mips, LayerCount = layers } );
		}
		catch
		{
			if ( deferred is null ) list.Discard();
			throw;
		}

		if ( deferred is null ) SubmitAndRecycle( list );
		return bytes;
	}

	/// <summary>
	/// A sampled texture's index in the bindless table (<c>Bindless::GetTexture2D</c> and friends); its sRGB view is at
	/// the next index (<c>GetTexture2DSrgb</c>). -1 if it isn't sampled.
	/// </summary>
	public int BindlessIndex( TextureHandle texture ) => Get( texture ).BindlessIndex;

	/// <summary>A view's index in the bindless table, or -1 if it wasn't added.</summary>
	public int BindlessIndex( TextureViewHandle view ) => Get( view ).BindlessIndex;

	/// <summary>A storage texture's mip 0 in the bindless storage table (<c>Bindless::GetRWTexture2D</c>), or -1.</summary>
	public int StorageIndex( TextureHandle texture ) => Get( texture ).StorageIndex;

	/// <summary>A view's index in the bindless storage table, or -1.</summary>
	public int StorageIndex( TextureViewHandle view ) => Get( view ).StorageIndex;

	//
	// Samplers
	//

	/// <summary>
	/// Create a sampler and add it to the bindless sampler table (<see cref="SamplerIndex"/>). Its anisotropy is at most the
	/// device's and <see cref="AnisotropyLimit"/>; an anisotropic one also takes <see cref="GlobalMipBias"/>.
	/// </summary>
	public SamplerHandle CreateSampler( in SamplerInfo info )
	{
		var gated = EnterGate();
		try
		{
			var sampler = MakeSampler( info, out var anisotropy, out var mipBias );
			var slot = -1;
			SamplerHandle handle;
			try
			{
				slot = Bindless.AddSampler( sampler );
				var (index, generation) = Samplers.Add( new SamplerRecord { Sampler = sampler, Index = slot, Info = info, Anisotropy = anisotropy, MipBias = mipBias } );
				handle = new SamplerHandle( index, generation );
			}
			catch
			{
				if ( slot >= 0 ) Bindless.RemoveSampler( slot );
				Vk.vkDestroySampler( Vk.Device, sampler, null );
				throw;
			}
			if ( info.MaxAnisotropy > 1 )
			{
				lock ( anisotropicSamplers ) anisotropicSamplers.Add( handle );
			}

			return handle;
		}
		finally
		{
			if ( gated ) ExitGate();
		}
	}

	/// <summary>The anisotropy a sampler filters with, after the device's limit and <see cref="AnisotropyLimit"/>.</summary>
	internal float SamplerAnisotropy( SamplerHandle sampler ) => Get( sampler ).Anisotropy;

	/// <summary>The mip bias a sampler samples with: its own, and <see cref="GlobalMipBias"/> where that applies.</summary>
	internal float SamplerMipBias( SamplerHandle sampler ) => Get( sampler ).MipBias;

	// Samplers made anisotropic, remade when the limit or the global mip bias changes
	readonly HashSet<SamplerHandle> anisotropicSamplers = new();
	float requestedAnisotropyLimit = float.MaxValue;
	float requestedGlobalMipBias;

	/// <summary>
	/// The most anisotropy any sampler filters with: the player's setting (native's <c>r_max_anisotropy</c>), unlimited
	/// (the device's own maximum) until it's set. Change it with <see cref="SetAnisotropyLimit"/>.
	/// </summary>
	public float AnisotropyLimit { get; private set; } = float.MaxValue;

	/// <summary>
	/// Limit every sampler's anisotropy, as native clamps each anisotropic sampler to <c>r_max_anisotropy</c>. Samplers made
	/// anisotropic are remade in place: their handles and bindless slots stay, and the persistent sets that bind them are
	/// versioned. If the device gate is busy, retries at the next <see cref="BeginFrame"/>.
	/// </summary>
	public void SetAnisotropyLimit( float limit )
	{
		limit = Math.Max( limit, 1 );
		if ( limit.Equals( Volatile.Read( ref requestedAnisotropyLimit ) ) ) return;
		Volatile.Write( ref requestedAnisotropyLimit, limit );
		ApplySamplerSettings();
	}

	/// <summary>
	/// A mip bias added to each anisotropic sampler's own, as native's render device adds its global texture mip bias: not
	/// to comparison samplers, nor those made with <see cref="SamplerInfo.FixedMipBias"/>. 0 until it's set. The temporal
	/// upscalers set it while they run (<c>log2( scale ) - 1</c>), so textures keep the display size's detail. Change it with
	/// <see cref="SetGlobalMipBias"/>.
	/// </summary>
	public float GlobalMipBias { get; private set; }

	/// <summary>
	/// Set <see cref="GlobalMipBias"/>. The samplers it applies to are remade in place, as <see cref="SetAnisotropyLimit"/>
	/// remakes them: handles and bindless slots stay and the persistent sets are versioned for new recordings.
	/// If the device gate is busy, retries at the next <see cref="BeginFrame"/>.
	/// </summary>
	public void SetGlobalMipBias( float bias )
	{
		if ( !float.IsFinite( bias ) ) bias = 0;
		if ( bias == Volatile.Read( ref requestedGlobalMipBias ) ) return;
		Volatile.Write( ref requestedGlobalMipBias, bias );
		ApplySamplerSettings();
	}

	void ApplySamplerSettings()
	{
		if ( IsLost || (Volatile.Read( ref requestedAnisotropyLimit ).Equals( AnisotropyLimit ) &&
			Volatile.Read( ref requestedGlobalMipBias ) == GlobalMipBias) || !TryBeginMove() ) return;

		try
		{
			var limit = Volatile.Read( ref requestedAnisotropyLimit );
			var bias = Volatile.Read( ref requestedGlobalMipBias );
			var limitChanged = !limit.Equals( AnisotropyLimit );
			if ( !limitChanged && bias == GlobalMipBias ) return;

			if ( !RemakeAnisotropicSamplers( limit, bias, biasedOnly: !limitChanged ) ) return;
			AnisotropyLimit = limit;
			GlobalMipBias = bias;
		}
		finally
		{
			EndMove();
		}
	}

	// Anisotropic samplers only, as native's: those are the material textures'. Vulkan adds a sampler's bias to explicit-LOD
	// reads too, and those (probes, environment maps, blur chains) sample through linear or point samplers.
	static bool TakesGlobalMipBias( in SamplerInfo info ) => info.MaxAnisotropy > 1 && info.Compare == CompareFunction.Never && !info.FixedMipBias;

	// Every anisotropic sampler remade in place, or only those the global mip bias reaches
	bool RemakeAnisotropicSamplers( float limit, float bias, bool biasedOnly )
	{
		if ( anisotropicSamplers.Count == 0 ) return true;
		samplerVersions.EnsureCapacity( anisotropicSamplers.Count );
		try
		{
			foreach ( var handle in anisotropicSamplers )
			{
				var next = Get( handle );
				if ( biasedOnly && !TakesGlobalMipBias( next.Info ) ) continue;
				next.Sampler = MakeSampler( next.Info, limit, bias, out next.Anisotropy, out next.MipBias );
				samplerVersions.Add( handle, next );
			}
			if ( samplerVersions.Count == 0 ) return true;
			if ( !TryPrepareBindlessPublication( QueueWaitReason.Replacement, out _, out _, out _ ) ) return false;
			var written = PrepareDescriptorVersions( new SamplersIn( samplerVersions ) );

			foreach ( var (handle, next) in samplerVersions )
			{
				ref var record = ref Get( handle );
				var old = record.Sampler;
				Bindless.SetSampler( next.Index, next.Sampler );
				record = next;
				Defer( new Garbage( GarbageKind.Sampler, -1, old ) );
			}
			samplerVersions.Clear();
			PublishDescriptorVersions();
			SamplerBindingsRewritten += written;
			return true;
		}
		finally
		{
			foreach ( var next in samplerVersions.Values ) Vk.vkDestroySampler( Vk.Device, next.Sampler, null );
			samplerVersions.Clear();
			CancelDescriptorVersions();
		}
	}

	readonly struct SamplersIn( Dictionary<SamplerHandle, SamplerRecord> samplers ) : IBindingFilter
	{
		public void Collect( Device device )
		{
			foreach ( var handle in samplers.Keys ) device.AddSetUsers( BoundResource.Of( handle ) );
		}

		public bool Names( in Binding binding ) => binding.Type == BindingType.Sampler && samplers.ContainsKey( binding.Sampler );
	}

	/// <summary>
	/// Sampler bindings of persistent sets <see cref="SetAnisotropyLimit"/> and <see cref="SetGlobalMipBias"/> have rewritten,
	/// for the tests.
	/// </summary>
	internal int SamplerBindingsRewritten { get; private set; }

	ulong MakeSampler( in SamplerInfo info, out float anisotropy, out float mipBias )
		=> MakeSampler( info, AnisotropyLimit, GlobalMipBias, out anisotropy, out mipBias );

	ulong MakeSampler( in SamplerInfo info, float limit, float bias, out float anisotropy, out float mipBias )
	{
		static int Address( AddressMode mode ) => mode switch { AddressMode.Mirror => 1, AddressMode.Clamp => 2, AddressMode.Border => 3, _ => 0 };

		anisotropy = Math.Max( Math.Min( Math.Min( info.MaxAnisotropy, Capabilities.MaxAnisotropy ), limit ), 1 );
		mipBias = info.MipBias + (TakesGlobalMipBias( info ) ? bias : 0);
		mipBias = Math.Clamp( mipBias, -Limits.maxSamplerLodBias, Limits.maxSamplerLodBias );
		var create = new VkSamplerCreateInfo
		{
			sType = VkStructureType.SamplerCreateInfo,
			magFilter = (int)info.MagFilter,
			minFilter = (int)info.MinFilter,
			mipmapMode = (int)info.MipFilter,
			addressModeU = Address( info.AddressU ),
			addressModeV = Address( info.AddressV ),
			addressModeW = Address( info.AddressW ),
			mipLodBias = mipBias,
			anisotropyEnable = anisotropy > 1 ? 1u : 0u,
			maxAnisotropy = anisotropy,
			compareEnable = info.Compare != CompareFunction.Never ? 1u : 0u,
			compareOp = (int)info.Compare,
			minLod = info.MinLod,
			maxLod = info.MaxLod,
		};

		ulong sampler;
		Vk.vkCreateSampler( Vk.Device, &create, null, &sampler ).Check( "vkCreateSampler" );
		return sampler;
	}

	/// <summary>A sampler's index in the bindless sampler table (<c>Bindless::GetSampler</c>).</summary>
	public int SamplerIndex( SamplerHandle sampler ) => Get( sampler ).Index;

	//
	// Shaders, layouts, pipelines
	//

	/// <summary>
	/// Make a shader module from SPIR-V.
	/// </summary>
	public ShaderHandle CreateShader( ReadOnlySpan<byte> spirv, string name = null )
	{
		if ( spirv.Length < 20 || spirv.Length % 4 != 0 || MemoryMarshal.Read<uint>( spirv ) != 0x07230203 )
			throw new ArgumentException( $"Shader {name} isn't SPIR-V" );

		var hash = pipelineLibraries ? SpirvHash( spirv ) : 0;
		if ( partManifest is null ) return CreateShaderModule( spirv, name, hash, recordSource: false );

		lock ( replayModules )
		{
			if ( replayModules.Remove( hash, out var warm ) )
			{
				aftermath?.AddShader( spirv, name, SpirvPath( hash ) );
				return warm;
			}
			creatingModules[hash] = creatingModules.GetValueOrDefault( hash ) + 1;
		}

		try
		{
			return CreateShaderModule( spirv, name, hash, recordSource: true );
		}
		finally
		{
			lock ( replayModules )
			{
				var creating = creatingModules[hash] - 1;
				if ( creating == 0 ) creatingModules.Remove( hash );
				else creatingModules[hash] = creating;
			}
		}
	}

	ShaderHandle CreateShaderModule( ReadOnlySpan<byte> spirv, string name, UInt128 hash, bool recordSource )
	{

		fixed ( byte* code = spirv )
		{
			var info = new VkShaderModuleCreateInfo { sType = VkStructureType.ShaderModuleCreateInfo, codeSize = (nuint)spirv.Length, pCode = (uint*)code };
			ulong module;
			using ( Zone( ZoneShaderModule ) ) Vk.vkCreateShaderModule( Vk.Device, &info, null, &module ).Check( $"vkCreateShaderModule ({name})" );
			SetName( VkObjectType.ShaderModule, module, name );
			aftermath?.AddShader( spirv, name, pipelineLibraries && spirvFolder is not null ? SpirvPath( hash ) : null );
			var source = recordSource && !System.IO.File.Exists( SpirvPath( hash ) ) ? spirv.ToArray() : null;
			var (index, generation) = Shaders.Add( new ShaderRecord { Module = module, Hash = hash, Discards = LinksDiscardsOptimised && Discards( spirv ), SpirvForManifest = source } );
			var handle = new ShaderHandle( index, generation );
			if ( pipelineLibraries ) ShaderMade( handle, hash, spirv );
			return handle;
		}
	}

	static VkDescriptorType DescriptorType( BindingType type ) => type switch
	{
		BindingType.UniformBuffer => VkDescriptorType.UniformBuffer,
		BindingType.StorageBuffer => VkDescriptorType.StorageBuffer,
		BindingType.SampledTexture => VkDescriptorType.SampledImage,
		BindingType.StorageTexture => VkDescriptorType.StorageImage,
		BindingType.UniformBufferDynamic => VkDescriptorType.UniformBufferDynamic,
		_ => VkDescriptorType.Sampler,
	};

	/// <summary>
	/// Describe a descriptor set that's filled per draw or dispatch (<see cref="CommandList.SetBindings"/>).
	/// </summary>
	public BindingLayoutHandle CreateBindingLayout( ReadOnlySpan<BindingSlot> slots )
		=> CreateBindingLayoutCore( slots, checkReplaySupport: false );

	BindingLayoutHandle CreateBindingLayoutCore( ReadOnlySpan<BindingSlot> slots, bool checkReplaySupport )
	{
		const int StackBindings = 32;
		Span<VkDescriptorSetLayoutBinding> bindings = slots.Length <= StackBindings
			? stackalloc VkDescriptorSetLayoutBinding[slots.Length]
			: new VkDescriptorSetLayoutBinding[slots.Length];
		for ( int i = 0; i < slots.Length; i++ )
		{
			bindings[i] = new VkDescriptorSetLayoutBinding
			{
				binding = (uint)slots[i].Binding,
				descriptorType = DescriptorType( slots[i].Type ),
				descriptorCount = (uint)Math.Max( slots[i].Count, 1 ),
				stageFlags = (uint)slots[i].Stages,
			};
		}

		ulong layout;
		fixed ( VkDescriptorSetLayoutBinding* nativeBindings = bindings )
		{
			var info = new VkDescriptorSetLayoutCreateInfo { sType = VkStructureType.DescriptorSetLayoutCreateInfo, bindingCount = (uint)slots.Length, pBindings = nativeBindings };
			if ( checkReplaySupport )
			{
				var support = new VkDescriptorSetLayoutSupport { sType = VkStructureType.DescriptorSetLayoutSupport };
				Vk.vkGetDescriptorSetLayoutSupport( Vk.Device, &info, &support );
				if ( support.supported == 0 ) throw new ArgumentException( "The device cannot create the recorded descriptor set layout" );
			}
			Vk.vkCreateDescriptorSetLayout( Vk.Device, &info, null, &layout ).Check( "vkCreateDescriptorSetLayout" );
		}

		var canonical = slots.ToArray();
		Array.Sort( canonical, static ( a, b ) => a.Binding.CompareTo( b.Binding ) );
		for ( int i = 0; i < canonical.Length; i++ )
			if ( canonical[i].Count < 1 ) canonical[i] = canonical[i] with { Count = 1 };
		var (index, generation) = Layouts.Add( new LayoutRecord { SetLayout = layout, Slots = canonical } );
		return new BindingLayoutHandle( index, generation );
	}

	/// <summary>Called between reading a pipeline layout's set handles and looking it up, for tests of a set destroyed meanwhile.</summary>
	internal Action PipelineLayoutSetsRead;

	PipelineSetLayout SetLayoutOf( BindingLayoutHandle[] sets, int set )
	{
		if ( sets is not null && set < sets.Length && sets[set] is { IsValid: true } handle )
		{
			var record = LiveLayout( handle );
			return new( record.SetLayout, handle, record.Slots );
		}
		return new( emptySetLayout, default, [] );
	}

	/// <summary>
	/// The pipeline layout of pipelines with these sets. With graphics pipeline libraries enabled, graphics layouts use
	/// <c>VK_PIPELINE_LAYOUT_CREATE_INDEPENDENT_SETS_BIT_EXT</c> even for pipelines made whole: AMD's driver read push
	/// constants wrong otherwise. Vulkan forbids the flag for compute pipelines. Push constants are visible to
	/// <see cref="ComputePushStages"/> in compute layouts and to <see cref="StageAll"/> in graphics ones.
	/// </summary>
	internal ulong PipelineLayout( BindingLayoutHandle[] sets, bool graphics )
	{
		if ( sets is { Length: > ShaderAbi.BindlessSet } ) throw new ArgumentException( $"Sets 0 to {ShaderAbi.BindlessSet - 1} are the pipeline's; set {ShaderAbi.BindlessSet} is the bindless table" );

		var metadata = new PipelineSetLayouts( SetLayoutOf( sets, 0 ), SetLayoutOf( sets, 1 ), SetLayoutOf( sets, 2 ), SetLayoutOf( sets, 3 ), graphics && pipelineLibraries );
		var key = (Sets: (metadata.First.Identity, metadata.Second.Identity, metadata.Third.Identity, metadata.Fourth.Identity), metadata.Independent, PushStages: graphics ? StageAll : ComputePushStages);
		PipelineLayoutSetsRead?.Invoke();
		lock ( pipelineLayouts )
		{
			// Recheck live generations after acquiring the cache lock and before returning a hit.
			foreach ( var set in sets ?? [] ) if ( set.IsValid ) _ = LiveLayout( set );
			if ( pipelineLayouts.TryGetValue( key, out var existing ) ) return existing;
			var hash = SetsHash( sets );

			// Its own sets' storage buffers beside the fixed sets', within the device's limit: past it the layout is invalid
			var own = 0;
			for ( int set = 0; sets is not null && set < sets.Length; set++ )
			{
				if ( !sets[set].IsValid ) continue;
				foreach ( var slot in LiveLayout( sets[set] ).Slots ) if ( slot.Type == BindingType.StorageBuffer ) own += Math.Max( slot.Count, 1 );
			}

			if ( PipelineStorageBufferProblem( own, StorageBuffersPerLayout ) is { } problem ) throw new GpuException( $"A pipeline layout can't be made: {problem}" );

			var setLayouts = stackalloc ulong[ShaderAbi.SetCount] { metadata.First.Handle, metadata.Second.Handle, metadata.Third.Handle, metadata.Fourth.Handle, Bindless.SetLayout, Get( ViewSetLayout ).SetLayout };
			var push = new VkPushConstantRange { stageFlags = key.PushStages, size = ShaderAbi.PushConstantSize };
			var info = new VkPipelineLayoutCreateInfo
			{
				sType = VkStructureType.PipelineLayoutCreateInfo,
				flags = key.Independent ? Vulkan.Vk.PipelineLayoutIndependentSets : 0,
				setLayoutCount = ShaderAbi.SetCount,
				pSetLayouts = setLayouts,
				pushConstantRangeCount = 1,
				pPushConstantRanges = &push,
			};

			ulong layout;
			using ( MakingLayout() ) Vk.vkCreatePipelineLayout( Vk.Device, &info, null, &layout ).Check( "vkCreatePipelineLayout" );
			pipelineLayouts[key] = layout;
			pipelineLayoutSets[layout] = metadata;
			pipelineLayoutHashes[layout] = hash;
			return layout;
		}
	}

	/// <summary>
	/// Create a compute pipeline, through the device's pipeline cache.
	/// </summary>
	public PipelineHandle CreateComputePipeline( in ComputePipelineInfo info )
	{
		var layout = PipelineLayout( info.Sets, graphics: false );
		var started = System.Diagnostics.Stopwatch.GetTimestamp();

		// Made ahead (QueueComputePipeline, or the part manifest; a builder making it now is waited for), else made here and recorded
		var line = ComputeLine( info );
		var pipeline = line is null ? 0 : TakeComputeAhead( line );
		if ( pipeline == 0 )
		{
			var compileStart = System.Diagnostics.Stopwatch.GetTimestamp();
			using ( Zone( ZonePipeline ) ) pipeline = MakeCompute( info, layout );
			Interlocked.Add( ref computeTicks, System.Diagnostics.Stopwatch.GetTimestamp() - compileStart );
			Interlocked.Increment( ref computeMade );
		}

		CountPipeline( started );
		if ( line is not null && partManifest is not null )
		{
			var hash = ShaderHash( info.Shader );
			if ( partManifest.Use( line, hash ) ) WriteSpirv( info.Shader, hash );
		}
		SetName( VkObjectType.Pipeline, pipeline, info.Name );
		if ( shaderStatistics ) KeepStatistics( pipeline, info.Name );

		var (index, generation) = Pipelines.Add( new PipelineRecord { Pipeline = pipeline, Layout = layout, BindPoint = Vulkan.Vk.BindPointCompute, Name = info.Name } );
		return new PipelineHandle( index, generation );
	}

	ulong MakeCompute( in ComputePipelineInfo info, ulong layout )
	{
		// A shader isn't destroyed while a pipeline is made from it on another thread (Destroy( ShaderHandle ) waits)
		shaderUse.EnterReadLock();
		try
		{
			return MakeComputeWithShader( info, layout );
		}
		finally
		{
			shaderUse.ExitReadLock();
		}
	}

	ulong MakeComputeWithShader( in ComputePipelineInfo info, ulong layout )
	{
		using var strings = new NativeStrings();
		VkSpecializationInfo specialization;
		var create = new VkComputePipelineCreateInfo
		{
			sType = VkStructureType.ComputePipelineCreateInfo,
			stage = new VkPipelineShaderStageCreateInfo
			{
				sType = VkStructureType.PipelineShaderStageCreateInfo,
				stage = Vulkan.Vk.StageCompute,
				module = Shaders.Get( info.Shader.Index, info.Shader.Generation ).Module,
				pName = strings.Add( info.Entry ?? "main" ),
				pSpecializationInfo = Specialize( info.Constants, &specialization, strings ),
			},
			layout = layout,
			basePipelineIndex = -1,
			flags = shaderStatistics ? CaptureStatistics : 0,
		};

		ulong pipeline;
		using ( Enter( "vkCreateComputePipelines" ) ) using ( InCall( "vkCreateComputePipelines"u8, info.Name ) ) Vk.vkCreateComputePipelines( Vk.Device, pipelineCache, 1, &create, null, &pipeline ).Check( $"vkCreateComputePipelines ({info.Name})" );
		return pipeline;
	}

	/// <summary>
	/// Fill <paramref name="info"/> with <paramref name="constants"/>, each a 32-bit value, keeping the memory alive in
	/// <paramref name="strings"/>; null when there are none.
	/// </summary>
	static VkSpecializationInfo* Specialize( SpecializationConstant[] constants, VkSpecializationInfo* info, NativeStrings strings )
	{
		if ( constants is not { Length: > 0 } ) return null;

		var entries = (VkSpecializationMapEntry*)strings.Allocate( constants.Length * sizeof( VkSpecializationMapEntry ) );
		var values = (uint*)strings.Allocate( constants.Length * sizeof( uint ) );
		for ( int i = 0; i < constants.Length; i++ )
		{
			entries[i] = new VkSpecializationMapEntry { constantID = constants[i].Id, offset = (uint)(i * sizeof( uint )), size = sizeof( uint ) };
			values[i] = constants[i].Value;
		}

		*info = new VkSpecializationInfo { mapEntryCount = (uint)constants.Length, pMapEntries = entries, dataSize = (nuint)(constants.Length * sizeof( uint )), pData = values };
		return info;
	}

	void CreatePipelineCache( byte[] data )
	{
		var empty = new VkDescriptorSetLayoutCreateInfo { sType = VkStructureType.DescriptorSetLayoutCreateInfo };
		ulong layout;
		Vk.vkCreateDescriptorSetLayout( Vk.Device, &empty, null, &layout ).Check( "vkCreateDescriptorSetLayout" );
		emptySetLayout = layout;

		// Every pipeline layout has the view set, so shaders built against it bind whether or not they read it
		Span<BindingSlot> viewSlots = stackalloc BindingSlot[ShaderAbi.ViewSetBindings.Length];
		for ( int i = 0; i < viewSlots.Length; i++ )
		{
			var (binding, type, _) = ShaderAbi.ViewSetBindings[i];
			viewSlots[i] = new BindingSlot( binding, type, (ShaderStages)StageAll );
		}

		ViewSetLayout = CreateBindingLayout( viewSlots );

		fixed ( byte* initial = data )
		{
			var info = new VkPipelineCacheCreateInfo { sType = VkStructureType.PipelineCacheCreateInfo, initialDataSize = (nuint)(data?.Length ?? 0), pInitialData = initial };
			ulong cache;

			// Data from another driver or GPU is rejected; start empty then
			PipelineCacheLoaded = data is { Length: > 0 };
			if ( Vk.vkCreatePipelineCache( Vk.Device, &info, null, &cache ) != VkResult.Success )
			{
				PipelineCacheLoaded = false;
				info.initialDataSize = 0;
				info.pInitialData = null;
				Vk.vkCreatePipelineCache( Vk.Device, &info, null, &cache ).Check( "vkCreatePipelineCache" );
			}

			pipelineCache = cache;
		}

		if ( PipelineCacheLoaded ) savedCache = (data.Length, PipelineCacheFile.Checksum( data ));
	}

	readonly object pipelineCacheLock = new();
	(int Size, ulong Checksum) savedCache;

	nuint CacheSize()
	{
		nuint size;
		return Vk.vkGetPipelineCacheData( Vk.Device, pipelineCache, &size, null ) == VkResult.Success ? size : 0;
	}

	string pipelineCachePath;
	int pipelinesMade, pipelinesSaved, computeMade;
	long pipelineTicks, computeTicks;

	/// <summary>Whether the device started from saved pipeline cache data the driver took.</summary>
	public bool PipelineCacheLoaded { get; private set; }

	/// <summary>The pipeline cache's file (<see cref="DeviceOptions.PipelineCacheFolder"/>), or null.</summary>
	public string PipelineCachePath => pipelineCachePath;

	/// <summary>Pipelines made so far and the milliseconds spent making them, for start-up and first-use measurements.</summary>
	public (int Made, double Ms) PipelineCreation => (Volatile.Read( ref pipelinesMade ), Volatile.Read( ref pipelineTicks ) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);

	/// <summary>The compute pipelines among <see cref="PipelineCreation"/>, and the milliseconds spent making them.</summary>
	public (int Made, double Ms) ComputePipelineCreation => (Volatile.Read( ref computeMade ), Volatile.Read( ref computeTicks ) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);

	void CountPipeline( long started )
	{
		Interlocked.Add( ref pipelineTicks, System.Diagnostics.Stopwatch.GetTimestamp() - started );
		Interlocked.Increment( ref pipelinesMade );
	}

	/// <summary>
	/// Save the pipeline cache to its file (<see cref="DeviceOptions.PipelineCacheFolder"/>) if pipelines were made since
	/// it was loaded or last saved; false when there's no file, nothing new, or it couldn't be written. Safe to call from
	/// any thread while pipelines are made. The device saves it when disposed too.
	/// </summary>
	public bool SavePipelineCache()
	{
		lock ( pipelineCacheLock )
		{
			if ( pipelineCachePath is null || pipelineCache == 0 ) return false;
			partManifest?.Save();

			// Parts and optimised links go into the cache too, including links completed by background threads.
			var made = Volatile.Read( ref pipelinesMade ) + Volatile.Read( ref partsMade ) + Volatile.Read( ref optimisedMade );
			if ( made == pipelinesSaved ) return false;

			var size = CacheSize();
			if ( size == 0 || size > PipelineCacheFile.MaxBytes ) return false;

			// Big maps can produce hundreds of MiB: don't put a second serialized copy on the large object heap.
			var data = (byte*)System.Runtime.InteropServices.NativeMemory.Alloc( size );
			try
			{
				if ( Vk.vkGetPipelineCacheData( Vk.Device, pipelineCache, &size, data ) != VkResult.Success ) return false;
				var contents = new ReadOnlySpan<byte>( data, (int)size );
				var snapshot = (contents.Length, PipelineCacheFile.Checksum( contents ));
				if ( snapshot == savedCache )
				{
					pipelinesSaved = made;
					return false;
				}

				if ( !PipelineCacheFile.Save( pipelineCachePath, contents ) ) return false;
				savedCache = snapshot;
				pipelinesSaved = made;
				return true;
			}
			finally
			{
				System.Runtime.InteropServices.NativeMemory.Free( data );
			}
		}
	}

	/// <summary>
	/// The pipeline cache's contents, to save and pass back as <see cref="DeviceOptions.PipelineCacheData"/>.
	/// </summary>
	public byte[] GetPipelineCacheData()
	{
		lock ( pipelineCacheLock )
		{
			ObjectDisposedException.ThrowIf( pipelineCache == 0, this );
			for ( int attempt = 0; ; attempt++ )
			{
				nuint size;
				Vk.vkGetPipelineCacheData( Vk.Device, pipelineCache, &size, null ).Check( "vkGetPipelineCacheData" );
				if ( size == 0 ) return [];
				var data = GC.AllocateUninitializedArray<byte>( checked((int)size) );
				VkResult result;
				fixed ( byte* p = data ) result = Vk.vkGetPipelineCacheData( Vk.Device, pipelineCache, &size, p );
				if ( result == VkResult.Incomplete )
				{
					if ( attempt < 2 ) continue;
					throw new GpuException( "vkGetPipelineCacheData could not return a complete cache snapshot" );
				}
				Check( result, "vkGetPipelineCacheData" );
				return size == (nuint)data.Length ? data : data.AsSpan( 0, (int)size ).ToArray();
			}
		}
	}

	void DestroyPipelineCache()
	{
		foreach ( var layout in pipelineLayouts.Values ) Vk.vkDestroyPipelineLayout( Vk.Device, layout, null );
		foreach ( var layout in retiredPipelineLayouts ) Vk.vkDestroyPipelineLayout( Vk.Device, layout, null );
		pipelineLayouts.Clear();
		retiredPipelineLayouts.Clear();
		Vk.vkDestroyDescriptorSetLayout( Vk.Device, emptySetLayout, null );
		lock ( pipelineCacheLock )
		{
			if ( pipelineCache == 0 ) return;
			Vk.vkDestroyPipelineCache( Vk.Device, pipelineCache, null );
			pipelineCache = 0;
		}
	}

	//
	// Destruction: deferred until every queue has finished the frame it was destroyed in
	//

	// Queue order matters (views before their images), but large payloads don't have to move with the queue tags.
	enum GarbageKind : byte { Callback, Set, Buffer, Texture, View, ImageView, Sampler, BindlessPool }

	readonly record struct Garbage( GarbageKind Kind, int Index = 0, ulong Native = 0, Action Free = null, ulong Graphics = 0, ulong Compute = 0 )
	{
		public Garbage Tagged( ulong graphics, ulong compute ) => this with { Graphics = graphics, Compute = compute };
	}

	sealed class RetirePayloads<T> where T : struct
	{
		readonly List<T> records = new();
		readonly Stack<int> free = new();

		public int Store( in T record )
		{
			lock ( records )
			{
				if ( free.TryPop( out var index ) ) records[index] = record;
				else
				{
					index = records.Count;
					records.Add( record );
				}
				return index;
			}
		}

		public T Take( int index )
		{
			lock ( records )
			{
				var record = records[index];
				records[index] = default;
				free.Push( index );
				return record;
			}
		}
	}

	readonly RetirePayloads<BindingSetRecord> retiredSets = new();
	readonly RetirePayloads<BufferRecord> retiredBuffers = new();
	readonly RetirePayloads<TextureRecord> retiredTextures = new();
	readonly RetirePayloads<ViewRecord> retiredViews = new();

	readonly List<Garbage> garbage = new();

	/// <summary>What was destroyed this frame, tagged when the frame closes.</summary>
	readonly List<Garbage> destroyedThisFrame = new();

	// What a collection frees, outside the lock
	readonly List<Garbage> due = new();

	/// <summary>
	/// Free something once the GPU has finished the frame it was destroyed in: every list of the frame, those still
	/// recording or held for a later submission as well as those submitted, since any of them may use it. A frame's lists
	/// all have their timeline values once <see cref="BeginFrame"/> has flushed them, so it's tagged then.
	/// </summary>
	internal void Defer( Action free ) => Defer( new Garbage( GarbageKind.Callback, Free: free ) );
	internal void DeferBindlessPool( ulong pool ) => Defer( new Garbage( GarbageKind.BindlessPool, Native: pool ) );

	void Defer( in Garbage item )
	{
		lock ( garbage ) destroyedThisFrame.Add( item );
	}

	void Defer( in BufferRecord record )
	{
		var bytes = VideoBytes( record.Memory );
		if ( bytes > 0 ) Interlocked.Add( ref retiringBytes, bytes );
		Defer( new Garbage( GarbageKind.Buffer, retiredBuffers.Store( record ), record.Buffer ) );
	}

	void Defer( in TextureRecord record, Action retired = null )
	{
		var bytes = VideoBytes( record.Memory );
		if ( bytes > 0 ) Interlocked.Add( ref retiringBytes, bytes );
		Defer( new Garbage( GarbageKind.Texture, retiredTextures.Store( record ), record.Image, Free: retired ) );
	}

	void Defer( in ViewRecord record ) => Defer( new Garbage( GarbageKind.View, retiredViews.Store( record ) ) );

	long retiringBytes;

	/// <summary>Retired resources freed at once that leave a breadcrumb (<see cref="Breadcrumb"/>): a bulk unload's, not a frame's few.</summary>
	const int BulkFreeBreadcrumb = 64;

	/// <summary>
	/// An allocation's bytes if its memory type is device-local, mapped or not (an integrated GPU's memory, host-visible
	/// video memory); 0 for system memory. What <see cref="RetiringBytes"/> and the replacements' bytes count.
	/// </summary>
	internal static long VideoBytes( in Allocation memory ) => memory.Block is { DeviceLocal: true } ? (long)memory.Size : 0;

	/// <summary>
	/// Bytes of device-local memory (<see cref="VideoBytes"/>) held by buffers and textures destroyed and not freed yet: waiting for the GPU to
	/// finish the frames that may use them. Memory a load or a stream's swap has let go of but can't reuse yet.
	/// </summary>
	public long RetiringBytes => Interlocked.Read( ref retiringBytes );

	/// <summary>Return a persistent binding set to its layout's free list once the GPU is done with it, as <see cref="Defer(Action)"/>.</summary>
	void DeferSet( in BindingSetRecord set ) => Defer( new Garbage( GarbageKind.Set, retiredSets.Store( set ) ) );

	/// <summary>The queues' values what was destroyed in the frame <see cref="BeginFrame"/> last closed waits for, for the tests.</summary>
	internal (ulong Graphics, ulong Compute) LastGarbageTag { get; private set; }

	/// <summary>Tag what was destroyed this frame with every queue's last value, once the frame's lists are all submitted.</summary>
	void TagDestroyed( bool force = false )
	{
		lock ( garbage )
		{
			if ( destroyedThisFrame.Count == 0 ) return;
			var pinned = !force && carried.Count != 0;
			if ( !force && GateUsers != carried.Count ) return;
			if ( pinned )
				foreach ( var list in carried )
					if ( !list.ConfinedUploads ) return;

			var (graphics, compute) = (graphicsQueue.Flushed, computeQueue.Flushed);
			var kept = 0;
			for ( int i = 0; i < destroyedThisFrame.Count; i++ )
			{
				var item = destroyedThisFrame[i];
				if ( pinned && IsPinnedUpload( item ) ) destroyedThisFrame[kept++] = item;
				else garbage.Add( item.Tagged( graphics, compute ) );
			}
			destroyedThisFrame.RemoveRange( kept, destroyedThisFrame.Count - kept );
			LastGarbageTag = (graphics, compute);
		}
	}

	bool IsPinnedUpload( in Garbage item )
	{
		// An opaque callback can own a transfer resource too; wait until those lists are resolved for it.
		if ( item.Kind == GarbageKind.Callback ) return true;
		if ( item.Kind is not (GarbageKind.Buffer or GarbageKind.Texture) ) return false;
		var key = (item.Native, item.Kind == GarbageKind.Texture);
		foreach ( var list in carried )
			if ( list.UploadPins?.Contains( key ) == true ) return true;
		return false;
	}

	void CollectGarbage( bool force = false )
	{
		if ( force ) TagDestroyed( force: true );
		var graphics = graphicsQueue.Completed;
		var compute = computeQueue.Completed;

		lock ( due )
		{
			// One pass: what's due goes, what isn't moves down over it (a bulk unload frees tens of thousands at once)
			lock ( garbage )
			{
				var kept = 0;
				for ( int i = 0; i < garbage.Count; i++ )
				{
					var item = garbage[i];
					if ( !force && (item.Graphics > graphics || item.Compute > compute) )
					{
						if ( kept != i ) garbage[kept] = item;
						kept++;
						continue;
					}

					due.Add( item );
				}

				garbage.RemoveRange( kept, garbage.Count - kept );
			}

			long freed = 0;
			foreach ( ref readonly var item in System.Runtime.InteropServices.CollectionsMarshal.AsSpan( due ) )
			{
				switch ( item.Kind )
				{
					case GarbageKind.Callback: item.Free(); break;
					case GarbageKind.Set: FreeSet( retiredSets.Take( item.Index ) ); break;
					case GarbageKind.Buffer:
						var buffer = retiredBuffers.Take( item.Index );
						freed += VideoBytes( buffer.Memory );
						FreeBuffer( buffer );
						break;
					case GarbageKind.Texture:
						var texture = retiredTextures.Take( item.Index );
						freed += VideoBytes( texture.Memory );
						FreeTexture( texture );
						item.Free?.Invoke();
						break;
					case GarbageKind.View: FreeView( retiredViews.Take( item.Index ) ); break;
					case GarbageKind.ImageView: Vk.vkDestroyImageView( Vk.Device, item.Native, null ); break;
					case GarbageKind.Sampler:
						if ( item.Index >= 0 ) Bindless.RemoveSampler( item.Index );
						Vk.vkDestroySampler( Vk.Device, item.Native, null );
						break;
					case GarbageKind.BindlessPool: Bindless.ReleaseVersion( item.Native ); break;
				}
			}

			if ( due.Count >= BulkFreeBreadcrumb ) Breadcrumb( "retired resources freed, KiB of video memory:", freed >> 10 );
			due.Clear();
			if ( freed > 0 ) Interlocked.Add( ref retiringBytes, -freed );
		}
	}

	/// <summary>Destroy a buffer once the GPU is done with it.</summary>
	public void Destroy( BufferHandle buffer )
	{
		BufferRecord record;
		var gated = EnterGate();
		try
		{
			lock ( bindingSetPools )
			{
				record = Buffers.Remove( buffer.Index, buffer.Generation );
				InvalidateSets( BoundResource.Of( buffer ) );
			}
		}
		finally
		{
			if ( gated ) ExitGate();
		}

		Defer( record );
	}

	void FreeBuffer( in BufferRecord record )
	{
		if ( record.BindlessSlot > 0 ) Bindless.RemoveBuffer( record.BindlessSlot - 1 );
		Vk.vkDestroyBuffer( Vk.Device, record.Buffer, null );
		FreeMemory( record.Memory );
	}

	/// <summary>Destroy a texture, its views and its bindless entries once the GPU is done with it.</summary>
	public void Destroy( TextureHandle texture ) => Destroy( texture, null );

	/// <summary>Destroy a texture, then invoke <paramref name="retired"/> when its native allocation has been freed.</summary>
	public void Destroy( TextureHandle texture, Action retired )
	{
		TextureRecord record;
		var gated = EnterGate();
		try
		{
			lock ( textureViews )
			{
				if ( Get( texture ).External ) throw new InvalidOperationException( "Swap chain images belong to their swap chain" );
				lock ( bindingSetPools )
				{
					record = Textures.Remove( texture.Index, texture.Generation );
					InvalidateSets( BoundResource.Of( texture ) );
				}
				RetireTextureViews( texture, immediate: false );
				Defer( record, retired );
				if ( CancelReplacement( texture, record.Memory ) is { IsValid: true } waiting ) Destroy( waiting );
			}
		}
		finally
		{
			if ( gated ) ExitGate();
		}
	}

	void FreeTexture( in TextureRecord record )
	{
		if ( record.BindlessIndex >= 0 ) Bindless.RemoveTexture( record.BindlessIndex );
		if ( record.StorageIndex >= 0 ) Bindless.RemoveStorage( record.StorageIndex );
		if ( record.Attachments is { } attachments ) foreach ( var (_, view) in attachments.Views ) Vk.vkDestroyImageView( Vk.Device, view, null );
		if ( record.SrgbView != record.View ) Vk.vkDestroyImageView( Vk.Device, record.SrgbView, null );
		if ( record.View != 0 ) Vk.vkDestroyImageView( Vk.Device, record.View, null );
		if ( record.StorageView != 0 ) Vk.vkDestroyImageView( Vk.Device, record.StorageView, null );
		Vk.vkDestroyImage( Vk.Device, record.Image, null );
		FreeMemory( record.Memory );
	}

	/// <summary>Destroy a view once the GPU is done with it.</summary>
	public void Destroy( TextureViewHandle view )
		=> DestroyView( view, allowRetired: false );

	/// <summary>Retire a cached view if its owner has not already retired it with the parent texture.</summary>
	public bool TryDestroy( TextureViewHandle view )
		=> DestroyView( view, allowRetired: true );

	bool DestroyView( TextureViewHandle view, bool allowRetired )
	{
		// Queue the view before releasing the owner lock, so its image cannot be queued ahead of it.
		var gated = EnterGate();
		try
		{
			lock ( textureViews )
			{
				if ( allowRetired && !Views.IsAlive( view.Index, view.Generation ) ) return false;

				ViewRecord record;
				lock ( bindingSetPools )
				{
					record = Views.Remove( view.Index, view.Generation );
					InvalidateSets( BoundResource.Of( view ) );
				}
				if ( textureViews.TryGetValue( record.Texture, out var children ) && children.Remove( view ) && children.Count == 0 )
					textureViews.Remove( record.Texture );
				Defer( record );
				return true;
			}
		}
		finally
		{
			if ( gated ) ExitGate();
		}
	}

	void RetireTextureViews( TextureHandle texture, bool immediate )
	{
		if ( !textureViews.Remove( texture, out var children ) ) return;
		foreach ( var child in children )
		{
			ViewRecord record;
			lock ( bindingSetPools )
			{
				record = Views.Remove( child.Index, child.Generation );
				InvalidateSets( BoundResource.Of( child ) );
			}
			if ( immediate ) FreeView( record );
			else Defer( record );
		}
	}

	void FreeView( in ViewRecord record )
	{
		if ( record.BindlessIndex >= 0 ) Bindless.RemoveTexture( record.BindlessIndex );
		if ( record.StorageIndex >= 0 ) Bindless.RemoveStorage( record.StorageIndex );
		Vk.vkDestroyImageView( Vk.Device, record.View, null );
	}

	/// <summary>Destroy a sampler once the GPU is done with it.</summary>
	public void Destroy( SamplerHandle sampler )
	{
		var gated = EnterGate();
		try
		{
			lock ( anisotropicSamplers ) anisotropicSamplers.Remove( sampler );
			SamplerRecord record;
			lock ( bindingSetPools )
			{
				record = Samplers.Remove( sampler.Index, sampler.Generation );
				InvalidateSets( BoundResource.Of( sampler ) );
			}
			Defer( new Garbage( GarbageKind.Sampler, record.Index, record.Sampler ) );
		}
		finally
		{
			if ( gated ) ExitGate();
		}
	}

	/// <summary>
	/// Destroy a shader module. Pipelines made from it keep working; one still waiting to be made from it on the builder
	/// threads (<see cref="GraphicsPipelineInfo.SkipUntilReady"/>) fails, reported once, unless it's destroyed first.
	/// </summary>
	public void Destroy( ShaderHandle shader )
	{
		// The record and module go on a worker once no pipeline is being made from a shader, so the caller never waits for one
		// and a pipeline being made meanwhile still finds its shader
		lock ( partLock )
		{
			var record = Shaders.Get( shader.Index, shader.Generation );
			if ( !shadersGoing.Add( shader ) ) throw new ArgumentException( $"shader {shader.Index} was destroyed or never existed" );
			lock ( moduleDestroys )
			{
				moduleDestroys.RemoveAll( t => t.IsCompleted );
				moduleDestroys.Add( Task.Run( () =>
				{
					shaderUse.EnterWriteLock();
					try
					{
						lock ( partLock )
						{
							Shaders.Remove( shader.Index, shader.Generation );
							shadersGoing.Remove( shader );
						}

						Vk.vkDestroyShaderModule( Vk.Device, record.Module, null );
					}
					finally
					{
						shaderUse.ExitWriteLock();
					}
				} ) );
			}

			DropParts( record.Hash );
		}
	}

	/// <summary>Destroy a binding layout once the GPU is done with it.</summary>
	public void Destroy( BindingLayoutHandle layout )
	{
		// Pipeline layouts made with the retired generation live on for pipelines that already own them.
		lock ( pipelineLayouts )
		{
			lock ( bindingSetPools )
			{
				var record = Layouts.Remove( layout.Index, layout.Generation );
				RetireBindingLayout( layout, record.SetLayout );
			}

			List<((BindingLayoutHandle, BindingLayoutHandle, BindingLayoutHandle, BindingLayoutHandle) Sets, bool Independent, uint PushStages)> stale = null;
			foreach ( var key in pipelineLayouts.Keys )
			{
				var (a, b, c, d) = key.Sets;
				if ( a == layout || b == layout || c == layout || d == layout ) (stale ??= new()).Add( key );
			}

			foreach ( var key in stale ?? [] )
			{
				retiredPipelineLayouts.Add( pipelineLayouts[key] );
				pipelineLayouts.Remove( key );
			}
		}
	}

	/// <summary>Destroy a pipeline once the GPU is done with it.</summary>
	public void Destroy( PipelineHandle pipeline )
	{
		// Under the parts' lock, so an optimised link finishing now either replaces the pipeline first or sees it gone
		PipelineRecord record;
		lock ( partLock ) record = Pipelines.Remove( pipeline.Index, pipeline.Generation );
		if ( record.Link is { } link ) ReleaseLink( link );
		else if ( record.Pipeline != 0 ) Defer( () => Vk.vkDestroyPipeline( Vk.Device, record.Pipeline, null ) );
	}

	readonly List<Task> moduleDestroys = new();

	// Shaders destroyed whose records haven't gone yet (under partLock, with their parts).
	readonly HashSet<ShaderHandle> shadersGoing = new();

	void DestroyAllResources()
	{
		// Wait outside the locks: workers may still have to remove shaders under partLock.
		Task[] destroying;
		lock ( moduleDestroys ) destroying = [.. moduleDestroys];
		Task.WaitAll( destroying );
		DestroyBindingSetPools();
		var pipelines = Pipelines.All();
		foreach ( var record in pipelines )
		{
			if ( record.Pipeline != 0 ) Vk.vkDestroyPipeline( Vk.Device, record.Pipeline, null );
		}

		DestroyParts();
		foreach ( var record in Shaders.All() ) Vk.vkDestroyShaderModule( Vk.Device, record.Module, null );
		foreach ( var record in Layouts.All() ) Vk.vkDestroyDescriptorSetLayout( Vk.Device, record.SetLayout, null );
		foreach ( var record in Samplers.All() ) Vk.vkDestroySampler( Vk.Device, record.Sampler, null );
		foreach ( var record in Views.All() ) Vk.vkDestroyImageView( Vk.Device, record.View, null );
		foreach ( var record in Textures.All() )
		{
			if ( !record.External ) FreeTexture( record );
		}

		foreach ( var record in Buffers.All() )
		{
			Vk.vkDestroyBuffer( Vk.Device, record.Buffer, null );
			FreeMemory( record.Memory );
		}
	}

	/// <summary>
	/// Every live texture's description and the device memory it holds (none for a swap chain's images), for resource
	/// viewers.
	/// </summary>
	public List<(TextureInfo Info, long Bytes)> ListTextures()
	{
		var all = Textures.All();
		var list = new List<(TextureInfo Info, long Bytes)>( all.Count );
		foreach ( var record in all )
			list.Add( (record.Info, record.External || record.Memory.Block is null ? 0 : (long)record.Memory.Size) );
		return list;
	}

	/// <summary>
	/// Every live texture's handle, description and the device memory it holds, and every live buffer's handle, name, size,
	/// use and memory, for profiling what lives how long.
	/// </summary>
	public (List<(TextureHandle Handle, TextureInfo Info, long Bytes)> Textures, List<(BufferHandle Handle, string Name, long Size, BufferUsage Usage, MemoryLocation Location, long Bytes)> Buffers) ListResources()
	{
		var textures = new List<(TextureHandle, TextureInfo, long)>();
		foreach ( var (index, generation, record) in Textures.AllWithHandles() )
			textures.Add( (new TextureHandle( index, generation ), record.Info, record.External || record.Memory.Block is null ? 0 : (long)record.Memory.Size) );

		var buffers = new List<(BufferHandle, string, long, BufferUsage, MemoryLocation, long)>();
		foreach ( var (index, generation, record) in Buffers.AllWithHandles() )
			buffers.Add( (new BufferHandle( index, generation ), record.Name, record.Size, record.Usage, record.Location, record.Memory.Block is null ? 0 : (long)record.Memory.Size) );

		return (textures, buffers);
	}

	/// <summary>
	/// Describe what's alive, for leak checks: counts of each kind of resource.
	/// </summary>
	public string DescribeResources()
	{
		// Made again only when a count in it changes: the engine's frame stats ask every second
		var counts = (Buffers.Count, Textures.Count, Views.Count, Samplers.Count, Shaders.Count, Layouts.Count, Pipelines.Count, Allocator.Used >> 20, Allocator.Reserved >> 20);
		if ( described is { } last && last.Counts == counts ) return last.Text;

		var text = new StringBuilder();
		text.Append( $"{counts.Item1} buffers, {counts.Item2} textures, {counts.Item3} views, {counts.Item4} samplers, " );
		text.Append( $"{counts.Item5} shaders, {counts.Item6} layouts, {counts.Item7} pipelines; " );
		text.Append( $"{counts.Item8} MiB used of {counts.Item9} MiB reserved" );
		var made = text.ToString();
		described = (counts, made);
		return made;
	}

	((int, int, int, int, int, int, int, ulong, ulong) Counts, string Text)? described;
}
