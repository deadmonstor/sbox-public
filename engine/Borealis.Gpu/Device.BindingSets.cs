using Borealis.Gpu.Vulkan;

namespace Borealis.Gpu;

internal sealed class PersistentDescriptorPool( ulong handle )
{
	public readonly ulong Handle = handle;
	public int Sets;
}

/// <summary>
/// A descriptor set that lives until it's destroyed (<see cref="Device.CreateBindingSet"/>), written once and bound by
/// <see cref="CommandList.SetBindingSet"/> as often as needed. Default is none.
/// </summary>
public readonly record struct BindingSetHandle( uint Index, uint Generation )
{
	/// <summary>Whether this names a set (it may since have been destroyed).</summary>
	public bool IsValid => Generation != 0;
}

internal struct BindingSetRecord
{
	public ulong Set;
	public ulong SetLayout;
	public BindingLayoutHandle Layout;
	public BindingSlot[] Slots;
	public PersistentDescriptorPool Pool;
	public bool MissingResource;

	/// <summary>What it holds, as last written, so a resource remade or moved in place can be written again.</summary>
	public List<Binding> Bindings;
}

public sealed unsafe partial class Device
{
	internal readonly HandlePool<BindingSetRecord> BindingSets = new( "binding set" );
	internal ref BindingSetRecord Get( BindingSetHandle handle ) => ref BindingSets.Get( handle.Index, handle.Generation );

	readonly List<PersistentDescriptorPool> bindingSetPools = new();
	readonly Dictionary<BindingLayoutHandle, PersistentLayout> persistentLayouts = new();

	sealed class PersistentLayout( LayoutRecord layout )
	{
		public readonly ulong Handle = layout.SetLayout;
		public readonly BindingSlot[] Slots = layout.Slots;
		public readonly Stack<(PersistentDescriptorPool Pool, ulong Set)> Free = new();
		public int Versions;
		public bool Retired;
	}

	internal BindingSetRecord GetBindingSetForRecording( BindingSetHandle handle )
	{
		lock ( bindingSetPools )
		{
			var record = Get( handle );
			if ( record.MissingResource ) throw new InvalidOperationException( "A persistent binding set refers to a destroyed resource" );
			return record;
		}
	}

	/// <summary>
	/// Make a persistent descriptor set of <paramref name="layout"/> holding <paramref name="bindings"/>. Its contents stay
	/// until <see cref="WriteBindingSet"/> or <see cref="Destroy(BindingSetHandle)"/>.
	/// </summary>
	public BindingSetHandle CreateBindingSet( BindingLayoutHandle layout, ReadOnlySpan<Binding> bindings )
	{
		var gated = EnterGate();
		try
		{
			lock ( bindingSetPools )
			{
				var native = LiveLayout( layout );
				if ( !persistentLayouts.TryGetValue( layout, out var owner ) ) persistentLayouts.Add( layout, owner = new( native ) );
				var record = RentSet( layout, owner, bindings.Length );
				try
				{
					Track( record.Bindings, bindings );
					WriteDescriptors( record.Set, System.Runtime.InteropServices.CollectionsMarshal.AsSpan( record.Bindings ) );
					var (index, generation) = BindingSets.Add( record );
					var handle = new BindingSetHandle( index, generation );
					TrackResources( handle, record.Bindings, add: true );
					return handle;
				}
				catch
				{
					FreeSet( record );
					throw;
				}
			}
		}
		finally
		{
			if ( gated ) ExitGate();
		}
	}

	/// <summary>
	/// Rewrite some bindings for future recordings. Command lists that already bound it retain the previous version.
	/// </summary>
	public void WriteBindingSet( BindingSetHandle bindingSet, ReadOnlySpan<Binding> bindings )
	{
		var gated = EnterGate();
		try
		{
			lock ( bindingSetPools )
			{
				ref var record = ref Get( bindingSet );
				var next = RentSet( record.Layout, persistentLayouts[record.Layout], record.Bindings.Count + bindings.Length );
				try
				{
					next.Bindings.AddRange( record.Bindings );
					Track( next.Bindings, bindings );
					WriteDescriptors( next.Set, System.Runtime.InteropServices.CollectionsMarshal.AsSpan( next.Bindings ) );
				}
				catch
				{
					FreeSet( next );
					throw;
				}

				TrackResources( bindingSet, record.Bindings, add: false );
				TrackResources( bindingSet, next.Bindings, add: true );
				DeferSet( record );
				record = next;
			}
		}
		finally
		{
			if ( gated ) ExitGate();
		}
	}

	readonly Dictionary<ulong, int> bindingIndices = new();
	static ulong BindingIndexKey( in Binding binding ) => (ulong)(uint)binding.Slot << 32 | (uint)binding.ArrayElement;

	// Lists of what persistent sets hold, kept for the next set: view sets are made and destroyed every frame
	readonly Stack<List<Binding>> freeBindingLists = new();

	/// <summary>What a persistent set holds after <paramref name="bindings"/> are written to it; allocates nothing once the list has room.</summary>
	void Track( List<Binding> held, ReadOnlySpan<Binding> bindings )
	{
		if ( held.Count + bindings.Length > 16 )
		{
			bindingIndices.Clear();
			for ( int i = 0; i < held.Count; i++ ) bindingIndices[BindingIndexKey( held[i] )] = i;
			foreach ( ref readonly var binding in bindings )
			{
				var key = BindingIndexKey( binding );
				if ( bindingIndices.TryAdd( key, held.Count ) ) held.Add( binding );
				else held[bindingIndices[key]] = binding;
			}
			return;
		}

		foreach ( ref readonly var binding in bindings )
		{
			var i = held.Count - 1;
			while ( i >= 0 && (held[i].Slot != binding.Slot || held[i].ArrayElement != binding.ArrayElement) ) i--;
			if ( i >= 0 ) held[i] = binding;
			else held.Add( binding );
		}
	}

	readonly List<Binding> rewrites = new();
	readonly HashSet<BindingSetHandle> setsToRewrite = new();

	internal readonly record struct BoundResource( int Kind, uint Index, uint Generation )
	{
		public static BoundResource Of( BufferHandle handle ) => new( 1, handle.Index, handle.Generation );
		public static BoundResource Of( TextureHandle handle ) => new( 2, handle.Index, handle.Generation );
		public static BoundResource Of( TextureViewHandle handle ) => new( 3, handle.Index, handle.Generation );
		public static BoundResource Of( SamplerHandle handle ) => new( 4, handle.Index, handle.Generation );
		public static BoundResource Of( in Binding binding ) => binding.Type switch
		{
			BindingType.SampledTexture or BindingType.StorageTexture => binding.View.IsValid ? Of( binding.View ) : Of( binding.Texture ),
			BindingType.UniformBuffer or BindingType.UniformBufferDynamic or BindingType.StorageBuffer => Of( binding.Buffer ),
			_ => Of( binding.Sampler ),
		};
	}

	readonly Dictionary<BoundResource, HashSet<BindingSetHandle>> setsByResource = new();
	readonly Stack<HashSet<BindingSetHandle>> freeSetOwners = new();

	void TrackResources( BindingSetHandle handle, List<Binding> bindings, bool add )
	{
		foreach ( var binding in bindings )
		{
			var resource = BoundResource.Of( binding );
			if ( add )
			{
				if ( !setsByResource.TryGetValue( resource, out var uses ) )
					setsByResource.Add( resource, uses = freeSetOwners.TryPop( out var free ) ? free : new() );
				uses.Add( handle );
			}
			else if ( setsByResource.TryGetValue( resource, out var uses ) && uses.Remove( handle ) && uses.Count == 0 )
			{
				setsByResource.Remove( resource );
				freeSetOwners.Push( uses );
			}
		}
	}

	// Under bindingSetPools, together with removal of the resource's live handle.
	void InvalidateSets( BoundResource resource )
	{
		if ( !setsByResource.Remove( resource, out var uses ) ) return;
		foreach ( var handle in uses ) Get( handle ).MissingResource = true;
		uses.Clear();
		freeSetOwners.Push( uses );
	}

	void AddSetUsers( BoundResource resource )
	{
		if ( setsByResource.TryGetValue( resource, out var uses ) ) setsToRewrite.UnionWith( uses );
	}

	/// <summary>
	/// Write again every binding of every persistent set that names a resource <paramref name="names"/> picks: one remade
	/// or moved in place, whose Vulkan object changed under the same handle. Only while no work that uses the sets is
	/// pending. Allocates nothing once its scratch has room. Returns the bindings written.
	/// </summary>
	int RewriteSets<T>( T names ) where T : IBindingFilter
	{
		lock ( bindingSetPools )
		{
			var written = 0;
			names.Collect( this );
			try
			{
				foreach ( var handle in setsToRewrite )
				{
					ref var record = ref Get( handle );
					if ( record.MissingResource ) continue;
					rewrites.Clear();
					foreach ( var binding in record.Bindings ) if ( names.Names( binding ) ) rewrites.Add( binding );
					WriteDescriptors( record.Set, System.Runtime.InteropServices.CollectionsMarshal.AsSpan( rewrites ) );
					written += rewrites.Count;
				}
				return written;
			}
			finally
			{
				rewrites.Clear();
				setsToRewrite.Clear();
			}
		}
	}

	readonly List<(BindingSetHandle Handle, BindingSetRecord Next)> descriptorVersions = new();
	readonly Dictionary<TextureViewHandle, ulong> replacementViews = new();
	readonly Dictionary<SamplerHandle, SamplerRecord> samplerVersions = new();

	int PrepareDescriptorVersions<T>( T names ) where T : IBindingFilter
	{
		lock ( bindingSetPools )
		{
			var changed = 0;
			names.Collect( this );
			try
			{
				foreach ( var handle in setsToRewrite )
				{
					ref var old = ref Get( handle );
					if ( old.MissingResource ) continue;
					var next = RentSet( old.Layout, persistentLayouts[old.Layout], old.Bindings.Count );
					try
					{
						next.Bindings.AddRange( old.Bindings );
						WriteDescriptors( next.Set, System.Runtime.InteropServices.CollectionsMarshal.AsSpan( next.Bindings ), stagedResources: true );
						descriptorVersions.Add( (handle, next) );
						foreach ( var binding in next.Bindings ) if ( names.Names( binding ) ) changed++;
					}
					catch
					{
						FreeSet( next );
						throw;
					}
				}
				return changed;
			}
			finally
			{
				setsToRewrite.Clear();
			}
		}
	}

	void PublishDescriptorVersions()
	{
		lock ( bindingSetPools )
		{
			foreach ( var (handle, next) in descriptorVersions )
			{
				ref var old = ref Get( handle );
				DeferSet( old );
				old = next;
			}
			descriptorVersions.Clear();
		}
		Bindless.PublishVersion();
	}

	void CancelDescriptorVersions()
	{
		foreach ( var (_, next) in descriptorVersions ) FreeSet( next );
		descriptorVersions.Clear();
		Bindless.CancelVersion();
	}

	bool TryPrepareBindlessPublication( QueueWaitReason reason, out bool waited, out SyncPoint graphics, out SyncPoint compute )
	{
		Flush();
		graphics = LastFlushed( QueueType.Graphics );
		compute = Capabilities.AsyncCompute ? LastFlushed( QueueType.Compute ) : default;
		waited = false;
		var idle = (!graphics.IsValid || SeenToFinish( graphics )) && (!compute.IsValid || SeenToFinish( compute ));
		if ( IsLost ) return false;
		if ( idle || Bindless.TryStageVersion() ) return true;

		// Only devices without spare update-after-bind descriptor capacity (or an exhausted pool) need an idle fallback.
		waited = WaitSubmitted( reason );
		return waited;
	}

	/// <summary>Which bindings <see cref="RewriteSets"/> writes again.</summary>
	internal interface IBindingFilter
	{
		void Collect( Device device );
		bool Names( in Binding binding );
	}

	/// <summary>Destroy a persistent set once the GPU is done with it.</summary>
	public void Destroy( BindingSetHandle bindingSet )
	{
		var gated = EnterGate();
		try
		{
			lock ( bindingSetPools )
			{
				var record = BindingSets.Remove( bindingSet.Index, bindingSet.Generation );
				TrackResources( bindingSet, record.Bindings, add: false );
				DeferSet( record );
			}
		}
		finally
		{
			if ( gated ) ExitGate();
		}
	}

	BindingSetRecord RentSet( BindingLayoutHandle layout, PersistentLayout owner, int capacity )
	{
		var (pool, set) = owner.Free.TryPop( out var spare ) ? spare : AllocatePersistentSet( owner.Handle );
		var held = freeBindingLists.TryPop( out var list ) ? list : new List<Binding>( capacity );
		owner.Versions++;
		return new BindingSetRecord { Set = set, SetLayout = owner.Handle, Pool = pool, Layout = layout, Slots = owner.Slots, Bindings = held };
	}

	void RetireBindingLayout( BindingLayoutHandle layout, ulong native )
	{
		if ( persistentLayouts.TryGetValue( layout, out var owner ) )
		{
			owner.Retired = true;
			while ( owner.Free.TryPop( out var spare ) ) ReleaseNativeSet( spare.Pool, spare.Set );
			if ( owner.Versions != 0 ) return;
			persistentLayouts.Remove( layout );
		}
		Defer( () => Vk.vkDestroyDescriptorSetLayout( Vk.Device, native, null ) );
	}

	void FreeSet( in BindingSetRecord record )
	{
		lock ( bindingSetPools )
		{
			if ( record.Bindings is { } held )
			{
				held.Clear();
				freeBindingLists.Push( held );
			}

			var owner = persistentLayouts[record.Layout];
			owner.Versions--;
			if ( !owner.Retired ) owner.Free.Push( (record.Pool, record.Set) );
			else
			{
				ReleaseNativeSet( record.Pool, record.Set );
				if ( owner.Versions == 0 )
				{
					persistentLayouts.Remove( record.Layout );
					Vk.vkDestroyDescriptorSetLayout( Vk.Device, owner.Handle, null );
				}
			}
		}
	}

	/// <summary>
	/// <see cref="DefaultViewSet"/> over zeroed buffers of its own, so a pipeline whose shaders read the view set can draw
	/// on any list.
	/// </summary>
	void CreateDefaultViewSet()
	{
		const int uniformSize = 16 * 1024, storageSize = 64 * 1024;
		var uniform = CreateBuffer( new BufferInfo { Size = uniformSize, Usage = BufferUsage.Uniform, Name = "View set placeholder constants" } );
		var storage = CreateBuffer( new BufferInfo { Size = storageSize, Usage = BufferUsage.Storage, Name = "View set placeholder buffer" } );
		var zeros = new byte[storageSize];
		WriteBuffer( uniform, zeros.AsSpan( 0, uniformSize ) );
		WriteBuffer( storage, zeros );

		var bindings = new Binding[ShaderAbi.ViewSetBindings.Length];
		for ( int i = 0; i < bindings.Length; i++ )
		{
			var (binding, type, _) = ShaderAbi.ViewSetBindings[i];
			bindings[i] = type == BindingType.UniformBuffer ? Binding.Uniform( binding, uniform, 0, uniformSize ) : Binding.Storage( binding, storage );
		}

		DefaultViewSet = CreateBindingSet( ViewSetLayout, bindings );
	}

	/// <summary>
	/// The resources bindless slots that hold nothing point at (<see cref="BindlessTable.SetDefaults"/>): a transparent black
	/// 1x1 texture and storage texture, a point sampler and a zeroed buffer of the device's own.
	/// </summary>
	void CreateBindlessDefaults()
	{
		const int bufferSize = 256;
		var texture = CreateTexture( TextureInfo.Texture2D( 1, 1, Format.RGBA8Unorm, name: "Bindless default texture" ) );
		WriteTexture( texture, stackalloc byte[4] );

		var storageInfo = TextureInfo.Texture2D( 1, 1, Format.RGBA8Unorm, name: "Bindless default storage texture" );
		storageInfo.Usage = TextureUsage.Storage | TextureUsage.CopyDestination;
		var storage = CreateTexture( storageInfo );
		var list = BeginCommandList( QueueType.Graphics, "Bindless defaults" );
		list.Barrier( new TextureBarrier { Texture = storage, OldLayout = ImageLayout.Undefined, NewLayout = ImageLayout.CopyDestination, SourceStage = PipelineStage.AllCommands, SourceAccess = MemoryAccess.None, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferWrite, MipCount = 1, LayerCount = 1 } );
		list.ClearTexture( storage );
		list.Barrier( new TextureBarrier { Texture = storage, OldLayout = ImageLayout.CopyDestination, NewLayout = ImageLayout.General, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.AllCommands, DestinationAccess = MemoryAccess.ShaderRead, MipCount = 1, LayerCount = 1 } );
		SubmitAndRecycle( list );

		var sampler = CreateSampler( SamplerInfo.Point() );
		var buffer = CreateBuffer( new BufferInfo { Size = bufferSize, Usage = BufferUsage.Storage, Name = "Bindless default buffer" } );
		WriteBuffer( buffer, new byte[bufferSize] );

		// What empty slots point at stays where it is, and so do their blocks
		Get( buffer ).Pinned = true;
		Get( texture ).Pinned = true;
		Get( storage ).Pinned = true;
		Allocator.Pin( Get( buffer ).Memory );
		Allocator.Pin( Get( texture ).Memory );
		Allocator.Pin( Get( storage ).Memory );
		Bindless.SetDefaults( Get( texture ).View, Get( storage ).StorageView, Get( sampler ).Sampler, Get( buffer ).Buffer, bufferSize );
	}

	(PersistentDescriptorPool Pool, ulong Set) AllocatePersistentSet( ulong setLayout )
	{
		for ( int attempt = 0; ; attempt++ )
		{
			if ( bindingSetPools.Count > 0 )
			{
				var pool = bindingSetPools[^1];
				var allocate = new VkDescriptorSetAllocateInfo { sType = VkStructureType.DescriptorSetAllocateInfo, descriptorPool = pool.Handle, descriptorSetCount = 1, pSetLayouts = &setLayout };
				ulong set;
				var result = Vk.vkAllocateDescriptorSets( Vk.Device, &allocate, &set );
				if ( result == VkResult.Success )
				{
					pool.Sets++;
					return (pool, set);
				}
				if ( result is not (VkResult.ErrorOutOfPoolMemory or VkResult.ErrorFragmentedPool) || attempt > 0 ) result.Check( "vkAllocateDescriptorSets" );
			}

			bindingSetPools.Add( new PersistentDescriptorPool( CreatePersistentPool() ) );
		}
	}

	void ReleaseNativeSet( PersistentDescriptorPool pool, ulong set )
	{
		Vk.vkFreeDescriptorSets( Vk.Device, pool.Handle, 1, &set ).Check( "vkFreeDescriptorSets" );
		if ( --pool.Sets != 0 ) return;
		bindingSetPools.Remove( pool );
		Vk.vkDestroyDescriptorPool( Vk.Device, pool.Handle, null );
	}

	ulong CreatePersistentPool()
	{
		var sizes = stackalloc VkDescriptorPoolSize[6];
		sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.UniformBuffer, descriptorCount = 2048 };
		sizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.UniformBufferDynamic, descriptorCount = 4096 };
		sizes[2] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 8192 };
		sizes[3] = new VkDescriptorPoolSize { type = VkDescriptorType.SampledImage, descriptorCount = 16384 };
		sizes[4] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = 256 };
		sizes[5] = new VkDescriptorPoolSize { type = VkDescriptorType.Sampler, descriptorCount = 8192 };
		var info = new VkDescriptorPoolCreateInfo { sType = VkStructureType.DescriptorPoolCreateInfo, flags = Vulkan.Vk.PoolFreeDescriptorSet, maxSets = 1024, poolSizeCount = 6, pPoolSizes = sizes };
		ulong created;
		Vk.vkCreateDescriptorPool( Vk.Device, &info, null, &created ).Check( "vkCreateDescriptorPool" );
		return created;
	}

	void DestroyBindingSetPools()
	{
		lock ( bindingSetPools )
		{
			foreach ( var pool in bindingSetPools ) Vk.vkDestroyDescriptorPool( Vk.Device, pool.Handle, null );
			foreach ( var owner in persistentLayouts.Values )
				if ( owner.Retired ) Vk.vkDestroyDescriptorSetLayout( Vk.Device, owner.Handle, null );
			bindingSetPools.Clear();
			persistentLayouts.Clear();
		}
	}

	/// <summary>Write <paramref name="bindings"/> into a descriptor set.</summary>
	internal void WriteDescriptors( ulong descriptorSet, ReadOnlySpan<Binding> bindings, bool stagedResources = false )
	{
		const int batchSize = 32;
		while ( !bindings.IsEmpty )
		{
			var count = Math.Min( batchSize, bindings.Length );
			WriteDescriptorBatch( descriptorSet, bindings[..count], stagedResources );
			bindings = bindings[count..];
		}
	}

	void WriteDescriptorBatch( ulong descriptorSet, ReadOnlySpan<Binding> bindings, bool stagedResources )
	{
		var writes = stackalloc VkWriteDescriptorSet[Math.Max( bindings.Length, 1 )];
		var buffers = stackalloc VkDescriptorBufferInfo[Math.Max( bindings.Length, 1 )];
		var images = stackalloc VkDescriptorImageInfo[Math.Max( bindings.Length, 1 )];

		for ( int i = 0; i < bindings.Length; i++ )
		{
			ref readonly var binding = ref bindings[i];
			writes[i] = new VkWriteDescriptorSet
			{
				sType = VkStructureType.WriteDescriptorSet,
				dstSet = descriptorSet,
				dstBinding = (uint)binding.Slot,
				dstArrayElement = (uint)binding.ArrayElement,
				descriptorCount = 1,
			};

			switch ( binding.Type )
			{
				case BindingType.UniformBuffer:
				case BindingType.UniformBufferDynamic:
				case BindingType.StorageBuffer:
					{
						ref var buffer = ref Get( binding.Buffer );
						buffers[i] = new VkDescriptorBufferInfo { buffer = buffer.Buffer, offset = (ulong)binding.Offset, range = binding.Size > 0 ? (ulong)binding.Size : Vulkan.Vk.WholeSize };
						writes[i].descriptorType = binding.Type switch
						{
							BindingType.UniformBuffer => VkDescriptorType.UniformBuffer,
							BindingType.UniformBufferDynamic => VkDescriptorType.UniformBufferDynamic,
							_ => VkDescriptorType.StorageBuffer,
						};
						writes[i].pBufferInfo = &buffers[i];
						break;
					}

				case BindingType.SampledTexture:
					{
						var view = ImageViewFor( binding, TextureUsage.Sampled, stagedResources );
						if ( view == 0 ) throw NoView( binding, "sampled" );
						var imageLayout = binding.Layout == ImageLayout.Undefined ? VkImageLayout.ReadOnlyOptimal : binding.Layout.ToVk();
						images[i] = new VkDescriptorImageInfo { imageView = view, imageLayout = imageLayout };
						writes[i].descriptorType = VkDescriptorType.SampledImage;
						writes[i].pImageInfo = &images[i];
						break;
					}

				case BindingType.StorageTexture:
					{
						var view = ImageViewFor( binding, TextureUsage.Storage, stagedResources );
						if ( view == 0 ) throw NoView( binding, "storage" );
						images[i] = new VkDescriptorImageInfo { imageView = view, imageLayout = VkImageLayout.General };
						writes[i].descriptorType = VkDescriptorType.StorageImage;
						writes[i].pImageInfo = &images[i];
						break;
					}

				default:
					var sampler = stagedResources && samplerVersions.TryGetValue( binding.Sampler, out var next ) ? next.Sampler : Get( binding.Sampler ).Sampler;
					images[i] = new VkDescriptorImageInfo { sampler = sampler };
					writes[i].descriptorType = VkDescriptorType.Sampler;
					writes[i].pImageInfo = &images[i];
					break;
			}
		}

		Vk.vkUpdateDescriptorSets( Vk.Device, (uint)bindings.Length, writes, 0, null );
	}

	ulong ImageViewFor( in Binding binding, TextureUsage role, bool stagedResources )
	{
		if ( binding.View.IsValid )
		{
			ref var view = ref Get( binding.View );
			if ( (view.Roles & role) == 0 ) throw new ArgumentException( $"Binding {binding.Slot}: the view does not support {role}" );
			return stagedResources && replacementViews.TryGetValue( binding.View, out var made ) ? made : view.View;
		}

		var texture = binding.Texture;
		if ( stagedResources && takingImageOf.TryGetValue( texture, out var replacement ) ) texture = replacement;
		ref var record = ref Get( texture );
		return role == TextureUsage.Storage ? record.StorageView : binding.Srgb ? record.SrgbView : record.View;
	}

	// Without the null descriptor feature an empty view is undefined behaviour on the GPU (a write through one can fault): the
	// binding is refused on the CPU instead
	ArgumentException NoView( in Binding binding, string kind ) => new( $"Binding {binding.Slot}: {Get( binding.Texture ).Info.Name ?? "a texture"} has no {kind} view (made without {(kind == "storage" ? "TextureUsage.Storage" : "TextureUsage.Sampled")})" );
}
