using System.Threading;
using Borealis.Gpu.Vulkan;

namespace Borealis.Gpu;

/// <summary>
/// The bindless descriptor set every pipeline has at set 4, laid out as s&amp;box's shaders declare
/// <c>g_globalLateBoundBindlessSet</c> (<see cref="ShaderAbi"/>): samplers at 29, the vertex cache at 49, pipeline
/// texture indices at 60, sampled textures at 62 and storage textures at 190. Textures take linear/sRGB pairs of slots.
/// Every binding is partially bound and update-after-bind; a freed slot is reused only once the device has finished
/// the frames that could read it (the device defers removals). Texture slots 0 and 1 are never handed out: s&amp;box's
/// shaders read a texture index of 0 as none (an image-less UI box, a disabled pipeline texture), as native's table does.
/// Empty slots are initialized, but are not type-generic null descriptors: the image fallback is 2D RGBA8, and the raw
/// buffer fallback is a small bounded range. Only use indices published for the shader's image type, format and dimension;
/// represent absence explicitly when the fallback is incompatible. Storage writes to an absent slot are never valid.
/// </summary>
internal sealed unsafe class BindlessTable : IDisposable
{
	readonly Device device;
	readonly VkDeviceApi vk;
	ulong pool, set;
	readonly uint descriptorLimit, descriptorsPerVersion;
	uint versionCount;
	(ulong Pool, ulong Set) staged;
	readonly object writeLock = new();

	readonly SlotAllocator textures;
	readonly SlotAllocator samplers;
	readonly SlotAllocator storage;
	readonly SlotAllocator buffers;

	/// <summary>How many raw buffers binding 63 holds.</summary>
	public const int BufferCount = 1024;

	public ulong SetLayout { get; }
	public ulong Set => Volatile.Read( ref set );

	readonly bool buffersUpdateAfterBind;

	/// <summary>Whether the storage buffer bindings update after bind (the device has it), or only while unused (the fallback).</summary>
	public bool BuffersUpdateAfterBind => buffersUpdateAfterBind;

	// What a slot that holds nothing points at (SetDefaults), or 0 before it's run
	ulong defaultTexture, defaultStorage, defaultSampler, defaultBuffer, defaultBufferSize;

	/// <summary>
	/// Hands out slots from <paramref name="first"/>: never-used ones first, then freed ones.
	/// </summary>
	sealed class SlotAllocator( int capacity, int stride, string kind, int first = 0 )
	{
		readonly Stack<int> free = new();
		int next = first;

		/// <summary>How many slots the array has.</summary>
		public int Capacity => capacity;

		/// <summary>The first slot never handed out: it and every slot after it hold nothing.</summary>
		public int Next
		{
			get { lock ( free ) return next; }
		}

		public int Allocate() => TryAllocate( out var slot ) ? slot : throw new GpuException( $"The bindless table is out of {kind} slots ({capacity})" );

		/// <summary>A slot, or false when no more than <paramref name="reserve"/> are left.</summary>
		public bool TryAllocate( out int slot, int reserve = 0 )
		{
			lock ( free )
			{
				slot = -1;
				if ( free.Count + (capacity - next) / stride <= reserve ) return false;
				if ( free.TryPop( out slot ) ) return true;
				slot = next;
				next += stride;
				return true;
			}
		}

		public void Release( int slot )
		{
			lock ( free ) free.Push( slot );
		}
	}

	public BindlessTable( Device device, int textureCount, int samplerCount, int storageCount, bool storageBufferUpdateAfterBind, uint descriptorLimit )
	{
		this.device = device;
		vk = device.Vk;
		buffersUpdateAfterBind = storageBufferUpdateAfterBind;
		textures = new SlotAllocator( textureCount, 2, "texture", first: 2 );
		samplers = new SlotAllocator( samplerCount, 1, "sampler" );
		storage = new SlotAllocator( storageCount, 1, "storage texture" );
		buffers = new SlotAllocator( BufferCount, 1, "raw buffer" );
		this.descriptorLimit = descriptorLimit;
		descriptorsPerVersion = (uint)(textureCount + samplerCount + storageCount + BufferCount + 2);

		var all = device.StageAll;
		var bindings = stackalloc VkDescriptorSetLayoutBinding[6];
		bindings[0] = new VkDescriptorSetLayoutBinding { binding = ShaderAbi.BindlessSamplers, descriptorType = VkDescriptorType.Sampler, descriptorCount = (uint)samplerCount, stageFlags = all };
		bindings[1] = new VkDescriptorSetLayoutBinding { binding = ShaderAbi.BindlessVertexCache, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1, stageFlags = Vulkan.Vk.StageVertex | Vulkan.Vk.StageCompute };
		bindings[2] = new VkDescriptorSetLayoutBinding { binding = ShaderAbi.BindlessPipelineTextures, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1, stageFlags = all };
		bindings[3] = new VkDescriptorSetLayoutBinding { binding = ShaderAbi.BindlessTextures, descriptorType = VkDescriptorType.SampledImage, descriptorCount = (uint)textureCount, stageFlags = all };
		bindings[4] = new VkDescriptorSetLayoutBinding { binding = ShaderAbi.BindlessStorageTextures, descriptorType = VkDescriptorType.StorageImage, descriptorCount = (uint)storageCount, stageFlags = Vulkan.Vk.StageCompute };
		bindings[5] = new VkDescriptorSetLayoutBinding { binding = ShaderAbi.BindlessBuffers, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = BufferCount, stageFlags = all };

		// Picked as the device is made: without update-after-bind for storage buffers (the device admits none it lacks the
		// rest for), the buffer bindings still update while unused, which descriptorBindingUpdateUnusedWhilePending (required)
		// allows: a raw buffer slot handed out is one no recorded or pending work reads, so it can be written while earlier
		// work runs and after the table is bound. A partially bound binding with neither flag invalidated every command
		// buffer that had the table bound, and made the write illegal while one was pending
		var updatable = Vulkan.Vk.BindingPartiallyBound | Vulkan.Vk.BindingUpdateAfterBind | Vulkan.Vk.BindingUpdateUnusedWhilePending;
		var bufferFlags = storageBufferUpdateAfterBind ? updatable : Vulkan.Vk.BindingPartiallyBound | Vulkan.Vk.BindingUpdateUnusedWhilePending;
		var flags = stackalloc uint[6] { updatable, bufferFlags, bufferFlags, updatable, updatable, bufferFlags };
		var flagsInfo = new VkDescriptorSetLayoutBindingFlagsCreateInfo { sType = VkStructureType.DescriptorSetLayoutBindingFlagsCreateInfo, bindingCount = 6, pBindingFlags = flags };

		var layoutInfo = new VkDescriptorSetLayoutCreateInfo
		{
			sType = VkStructureType.DescriptorSetLayoutCreateInfo,
			pNext = &flagsInfo,
			flags = Vulkan.Vk.SetLayoutUpdateAfterBindPool,
			bindingCount = 6,
			pBindings = bindings,
		};

		ulong layout;
		vk.vkCreateDescriptorSetLayout( vk.Device, &layoutInfo, null, &layout ).Check( "vkCreateDescriptorSetLayout (bindless)" );
		SetLayout = layout;

		try
		{
			(pool, set) = CreateVersion();
		}
		catch
		{
			vk.vkDestroyDescriptorSetLayout( vk.Device, layout, null );
			throw;
		}
	}

	(ulong Pool, ulong Set) CreateVersion()
	{
		var sizes = stackalloc VkDescriptorPoolSize[4];
		sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.Sampler, descriptorCount = (uint)samplers.Capacity };
		sizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 2 + BufferCount };
		sizes[2] = new VkDescriptorPoolSize { type = VkDescriptorType.SampledImage, descriptorCount = (uint)textures.Capacity };
		sizes[3] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = (uint)storage.Capacity };

		var poolInfo = new VkDescriptorPoolCreateInfo
		{
			sType = VkStructureType.DescriptorPoolCreateInfo,
			flags = Vulkan.Vk.PoolUpdateAfterBind,
			maxSets = 1,
			poolSizeCount = 4,
			pPoolSizes = sizes,
		};

		ulong createdPool;
		vk.vkCreateDescriptorPool( vk.Device, &poolInfo, null, &createdPool ).Check( "vkCreateDescriptorPool (bindless)" );
		try
		{
			var layout = SetLayout;
			var allocate = new VkDescriptorSetAllocateInfo { sType = VkStructureType.DescriptorSetAllocateInfo, descriptorPool = createdPool, descriptorSetCount = 1, pSetLayouts = &layout };
			ulong createdSet;
			vk.vkAllocateDescriptorSets( vk.Device, &allocate, &createdSet ).Check( "vkAllocateDescriptorSets (bindless)" );
			device.SetName( VkObjectType.DescriptorSet, createdSet, "Bindless" );
			versionCount++;
			return (createdPool, createdSet);
		}
		catch
		{
			vk.vkDestroyDescriptorPool( vk.Device, createdPool, null );
			throw;
		}
	}

	// Only the maintenance owner stages a table, with the recording gate closed. The old table is read-only
	// to those recordings; Vulkan permits copying its descriptors into a different, unpublished set.
	public bool TryStageVersion()
	{
		lock ( writeLock )
		{
			if ( (ulong)(versionCount + 1) * descriptorsPerVersion > descriptorLimit ) return false;
			try { staged = CreateVersion(); }
			catch ( GpuException e ) when ( e.Result is (int)VkResult.ErrorOutOfDeviceMemory or (int)VkResult.ErrorOutOfHostMemory or (int)VkResult.ErrorFragmentedPool or (int)VkResult.ErrorOutOfPoolMemory )
			{
				return false;
			}

			var copies = stackalloc VkCopyDescriptorSet[6]
			{
				CopyBinding( ShaderAbi.BindlessSamplers, (uint)samplers.Capacity ),
				CopyBinding( ShaderAbi.BindlessVertexCache, 1 ),
				CopyBinding( ShaderAbi.BindlessPipelineTextures, 1 ),
				CopyBinding( ShaderAbi.BindlessTextures, (uint)textures.Capacity ),
				CopyBinding( ShaderAbi.BindlessStorageTextures, (uint)storage.Capacity ),
				CopyBinding( ShaderAbi.BindlessBuffers, BufferCount ),
			};
			vk.vkUpdateDescriptorSets( vk.Device, 0, null, 6, copies );
			return true;
		}
	}

	VkCopyDescriptorSet CopyBinding( uint binding, uint count ) => new()
	{
		sType = VkStructureType.CopyDescriptorSet,
		srcSet = set,
		srcBinding = binding,
		dstSet = staged.Set,
		dstBinding = binding,
		descriptorCount = count,
	};

	public void PublishVersion()
	{
		lock ( writeLock )
		{
			if ( staged.Pool == 0 ) return;
			var oldPool = pool;
			pool = staged.Pool;
			Volatile.Write( ref set, staged.Set );
			staged = default;
			device.DeferBindlessPool( oldPool );
		}
	}

	public void CancelVersion()
	{
		lock ( writeLock )
		{
			if ( staged.Pool == 0 ) return;
			ReleaseVersion( staged.Pool );
			staged = default;
		}
	}

	internal void ReleaseVersion( ulong retiringPool )
	{
		lock ( writeLock )
		{
			vk.vkDestroyDescriptorPool( vk.Device, retiringPool, null );
			versionCount--;
		}
	}

	void Write( uint binding, uint element, VkDescriptorType type, VkDescriptorImageInfo* image, VkDescriptorBufferInfo* buffer, uint count = 1 )
	{
		var write = new VkWriteDescriptorSet
		{
			sType = VkStructureType.WriteDescriptorSet,
			dstBinding = binding,
			dstArrayElement = element,
			descriptorCount = count,
			descriptorType = type,
			pImageInfo = image,
			pBufferInfo = buffer,
		};

		lock ( writeLock )
		{
			write.dstSet = staged.Set != 0 ? staged.Set : set;
			vk.vkUpdateDescriptorSets( vk.Device, 1, &write, 0, null );
		}
	}

	/// <summary>
	/// Add a texture's linear and sRGB views (the same view for formats without sRGB) and return the linear one's slot.
	/// </summary>
	public int AddTexture( ulong linear, ulong srgb )
	{
		int slot;
		try { slot = textures.Allocate(); }
		catch ( GpuException e )
		{
			device.TexturesOutOfSpace( e.Message );
			throw;
		}

		SetTexture( slot, linear, srgb );
		return slot;
	}

	/// <summary>Point a slot pair at other views. The recorded version must be idle, or a new version must be staged.</summary>
	public void SetTexture( int slot, ulong linear, ulong srgb )
	{
		var info = stackalloc VkDescriptorImageInfo[2] { new() { imageView = linear, imageLayout = VkImageLayout.ReadOnlyOptimal }, new() { imageView = srgb, imageLayout = VkImageLayout.ReadOnlyOptimal } };
		Write( ShaderAbi.BindlessTextures, (uint)slot, VkDescriptorType.SampledImage, info, null, count: 2 );
	}

	public void RemoveTexture( int slot )
	{
		WriteDefaultTexture( slot );
		textures.Release( slot );
	}

	/// <summary>Point a texture slot pair at the default texture.</summary>
	void WriteDefaultTexture( int slot )
	{
		if ( defaultTexture == 0 ) return;
		SetTexture( slot, defaultTexture, defaultTexture );
	}

	public int AddStorage( ulong view )
	{
		var slot = storage.Allocate();
		var info = new VkDescriptorImageInfo { imageView = view, imageLayout = VkImageLayout.General };
		Write( ShaderAbi.BindlessStorageTextures, (uint)slot, VkDescriptorType.StorageImage, &info, null );
		return slot;
	}

	/// <summary>Point a storage slot at another view, as <see cref="SetTexture"/>.</summary>
	public void SetStorage( int slot, ulong view )
	{
		var info = new VkDescriptorImageInfo { imageView = view, imageLayout = VkImageLayout.General };
		Write( ShaderAbi.BindlessStorageTextures, (uint)slot, VkDescriptorType.StorageImage, &info, null );
	}

	public void RemoveStorage( int slot )
	{
		if ( defaultStorage != 0 )
		{
			var info = new VkDescriptorImageInfo { imageView = defaultStorage, imageLayout = VkImageLayout.General };
			Write( ShaderAbi.BindlessStorageTextures, (uint)slot, VkDescriptorType.StorageImage, &info, null );
		}

		storage.Release( slot );
	}

	public int AddSampler( ulong sampler )
	{
		var slot = samplers.Allocate();
		var info = new VkDescriptorImageInfo { sampler = sampler };
		Write( ShaderAbi.BindlessSamplers, (uint)slot, VkDescriptorType.Sampler, &info, null );
		return slot;
	}

	/// <summary>Point a sampler slot at another sampler (the same sampler remade with new state).</summary>
	public void SetSampler( int slot, ulong sampler )
	{
		var info = new VkDescriptorImageInfo { sampler = sampler };
		Write( ShaderAbi.BindlessSamplers, (uint)slot, VkDescriptorType.Sampler, &info, null );
	}

	public void RemoveSampler( int slot )
	{
		if ( defaultSampler != 0 )
		{
			var info = new VkDescriptorImageInfo { sampler = defaultSampler };
			Write( ShaderAbi.BindlessSamplers, (uint)slot, VkDescriptorType.Sampler, &info, null );
		}

		samplers.Release( slot );
	}

	/// <summary>
	/// Add a range of a storage buffer to the raw buffer array (binding 63) and return its slot: at any time, as the slot
	/// is one no recorded or submitted work reads.
	/// </summary>
	public int AddBuffer( ulong buffer, ulong offset, ulong size ) => TryAddBuffer( buffer, offset, size, out var slot ) ? slot : throw new GpuException( $"The bindless table is out of raw buffer slots ({BufferCount})" );

	/// <summary>As <see cref="AddBuffer"/>, or false when no more than <paramref name="reserve"/> raw buffer slots are left.</summary>
	public bool TryAddBuffer( ulong buffer, ulong offset, ulong size, out int slot, int reserve = 0 )
	{
		if ( !buffers.TryAllocate( out slot, reserve ) ) return false;
		var info = new VkDescriptorBufferInfo { buffer = buffer, offset = offset, range = size == 0 ? Vulkan.Vk.WholeSize : size };
		Write( ShaderAbi.BindlessBuffers, (uint)slot, VkDescriptorType.StorageBuffer, null, &info );
		return true;
	}

	/// <summary>Point a raw buffer slot at another buffer: the same one moved in place. Only while no work that uses the table is pending.</summary>
	public void SetBufferSlot( int slot, ulong buffer, ulong size )
	{
		var info = new VkDescriptorBufferInfo { buffer = buffer, range = size == 0 ? Vulkan.Vk.WholeSize : size };
		Write( ShaderAbi.BindlessBuffers, (uint)slot, VkDescriptorType.StorageBuffer, null, &info );
	}

	public void RemoveBuffer( int slot )
	{
		// Called as the buffer is retired, once no submitted work can read it: the slot is unused, so it's written either way
		// (without update-after-bind, as an unused descriptor), and a stale index reads the default, not a destroyed buffer
		if ( defaultBuffer != 0 )
		{
			var info = new VkDescriptorBufferInfo { buffer = defaultBuffer, range = defaultBufferSize };
			Write( ShaderAbi.BindlessBuffers, (uint)slot, VkDescriptorType.StorageBuffer, null, &info );

			// A list that bound the table before this (recording across the frame that retired the buffer) binds it again
			// before it next draws or dispatches, so a stale index reads the default, not a descriptor captured at its bind
			if ( !buffersUpdateAfterBind ) System.Threading.Interlocked.Increment( ref device.BindlessEpoch );
		}

		buffers.Release( slot );
	}

	/// <summary>
	/// What slots that hold nothing point at from now on: a sampled view (in <see cref="ImageLayout.ShaderRead"/>), a
	/// storage view (in <see cref="ImageLayout.General"/>), a sampler and a storage buffer. Texture slots 0 and 1, every
	/// slot of each array not yet handed out, and the vertex cache and pipeline texture buffers are pointed at them now.
	/// Before any work that uses the table is submitted.
	/// </summary>
	public void SetDefaults( ulong texture, ulong storageView, ulong sampler, ulong buffer, ulong bufferSize )
	{
		defaultTexture = texture;
		defaultStorage = storageView;
		defaultSampler = sampler;
		defaultBuffer = buffer;
		defaultBufferSize = bufferSize;
		WriteDefaultTexture( 0 );

		var image = new VkDescriptorImageInfo { imageView = texture, imageLayout = VkImageLayout.ReadOnlyOptimal };
		WriteRest( ShaderAbi.BindlessTextures, VkDescriptorType.SampledImage, textures, image, default );
		WriteRest( ShaderAbi.BindlessStorageTextures, VkDescriptorType.StorageImage, storage, new VkDescriptorImageInfo { imageView = storageView, imageLayout = VkImageLayout.General }, default );
		WriteRest( ShaderAbi.BindlessSamplers, VkDescriptorType.Sampler, samplers, new VkDescriptorImageInfo { sampler = sampler }, default );
		WriteRest( ShaderAbi.BindlessBuffers, VkDescriptorType.StorageBuffer, buffers, default, new VkDescriptorBufferInfo { buffer = buffer, range = bufferSize } );

		SetBuffer( ShaderAbi.BindlessVertexCache, buffer, bufferSize );
		SetBuffer( ShaderAbi.BindlessPipelineTextures, buffer, bufferSize );
	}

	/// <summary>Point every slot of an array from the first never handed out to its end at a default, in one write.</summary>
	void WriteRest( uint binding, VkDescriptorType type, SlotAllocator slots, VkDescriptorImageInfo image, VkDescriptorBufferInfo buffer )
	{
		var first = slots.Next;
		var count = slots.Capacity - first;
		if ( count <= 0 ) return;

		var isBuffer = type == VkDescriptorType.StorageBuffer;
		var images = isBuffer ? null : new VkDescriptorImageInfo[count];
		var buffers = isBuffer ? new VkDescriptorBufferInfo[count] : null;
		if ( isBuffer ) Array.Fill( buffers, buffer );
		else Array.Fill( images, image );

		fixed ( VkDescriptorImageInfo* i = images )
		fixed ( VkDescriptorBufferInfo* b = buffers )
		{
			var write = new VkWriteDescriptorSet
			{
				sType = VkStructureType.WriteDescriptorSet,
				dstSet = Set,
				dstBinding = binding,
				dstArrayElement = (uint)first,
				descriptorCount = (uint)count,
				descriptorType = type,
				pImageInfo = i,
				pBufferInfo = b,
			};

			lock ( writeLock ) vk.vkUpdateDescriptorSets( vk.Device, 1, &write, 0, null );
		}
	}

	/// <summary>
	/// Point binding 49 (vertex cache) or 60 (pipeline texture indices) at a buffer. Only between frames: these aren't
	/// safe to change while work that reads them is in flight.
	/// </summary>
	public void SetBuffer( int binding, ulong buffer, ulong size )
	{
		var info = new VkDescriptorBufferInfo { buffer = buffer, range = size == 0 ? Vulkan.Vk.WholeSize : size };
		Write( (uint)binding, 0, VkDescriptorType.StorageBuffer, null, &info );
	}

	internal void ResetBuffer( int binding ) => SetBuffer( binding, defaultBuffer, defaultBufferSize );

	/// <summary>Stop pointing freed slots at the defaults: the device is going, and they go with it.</summary>
	public void ForgetDefaults() => defaultTexture = defaultStorage = defaultSampler = defaultBuffer = 0;

	public void Dispose()
	{
		CancelVersion();
		ReleaseVersion( pool );
		vk.vkDestroyDescriptorSetLayout( vk.Device, SetLayout, null );
	}
}
